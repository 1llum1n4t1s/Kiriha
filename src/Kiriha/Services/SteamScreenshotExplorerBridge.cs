using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>
/// Steam の「ディスクから開く」が直接起動した Explorer を検出し、同じ場所を Kiriha で開く。
/// Steam は既定フォルダーアプリを経由せず SHOpenFolderAndSelectItems を呼ぶため、この経路だけを補う。
/// </summary>
internal sealed partial class SteamScreenshotExplorerBridge : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint EventObjectCreate = 0x8000;
    private const uint EventObjectDestroy = 0x8001;
    private const uint EventObjectNameChange = 0x800C;
    private const int ObjIdWindow = 0;
    private const uint WineventOutOfContext = 0x0000;
    private const uint WineventSkipOwnProcess = 0x0002;
    private const uint WmClose = 0x0010;
    private const uint WmQuit = 0x0012;
    private const int SwHide = 0;
    private const uint GaRoot = 2;
    private const uint PmNoRemove = 0x0000;
    private const uint CoinitApartmentThreaded = 0x2;
    private const long SteamProbeWindowMilliseconds = 5_000;
    private const uint ClsctxInprocServer = 0x1;
    private const uint ClsctxLocalServer = 0x4;
    private const ushort DispatchPropertyGet = 0x2;
    private const ushort VtI4 = 3;
    private const ushort VtBstr = 8;
    private const ushort VtI8 = 20;
    private const ushort VtUi4 = 19;
    private const ushort VtUi8 = 21;
    private const ushort VtInt = 22;
    private const ushort VtUint = 23;

    private static readonly Guid ClsidShellWindows = new("9ba05972-f6a8-11cf-a442-00a0c90a8f39");
    private static readonly Guid IidIShellWindows = new("85cb6900-4d95-11cf-960c-0080c7f4ee85");
    private static readonly ConcurrentDictionary<nint, WeakReference<SteamScreenshotExplorerBridge>> HookOwners = new();
    private static readonly ConcurrentDictionary<uint, WeakReference<SteamScreenshotExplorerBridge>> MonitorThreadOwners = new();

    [ThreadStatic]
    private static SteamScreenshotExplorerBridge? _enumeratingBridge;

    private readonly Action<string> _openFolder;
    private readonly SynchronizationContext? _callbackContext;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new(false);
    private readonly HashSet<nint> _initialExplorerWindows = [];
    private readonly HashSet<nint> _newExplorerWindows = [];
    private readonly Dictionary<nint, HashSet<string>> _notifiedPaths = [];
    private nint _foregroundHook;
    private nint _objectHook;
    private uint _threadId;
    private string? _lastForegroundProcessName;
    private long _steamProbeDeadlineMilliseconds;
    private int _disposed;

    public SteamScreenshotExplorerBridge(Action<string> openFolder)
    {
        ArgumentNullException.ThrowIfNull(openFolder);
        _openFolder = openFolder;
        _callbackContext = SynchronizationContext.Current;
        _thread = new Thread(MonitorThread)
        {
            IsBackground = true,
            Name = "Kiriha-SteamScreenshotExplorerBridge",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();

        if (!_started.Wait(TimeSpan.FromSeconds(3)))
        {
            Logger.Log("Steam スクリーンショット用 Explorer 監視の開始を確認できませんでした", LogLevel.Warning);
        }
    }

    /// <summary>Explorer の LocationURL をローカルファイルシステムパスへ変換する。</summary>
    internal static bool TryConvertLocationUrlToPath(string? locationUrl, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(locationUrl)
            || !Uri.TryCreate(locationUrl, UriKind.Absolute, out var uri)
            || !uri.IsFile
            || uri.Query.Length != 0
            || uri.Fragment.Length != 0)
        {
            return false;
        }

        try
        {
            path = Path.GetFullPath(uri.LocalPath);
            return Path.IsPathFullyQualified(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            path = "";
            return false;
        }
    }

    /// <summary>
    /// Steam スクリーンショットフォルダーかを判定する。インストール先のフォルダー名は任意とし、
    /// userdata 以降の Steam 固有構造だけを大小文字を区別せず照合する。
    /// </summary>
    internal static bool IsSteamScreenshotPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var parts = fullPath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 7)
        {
            return false;
        }

        var tail = parts.Length - 6;
        return string.Equals(parts[tail], "userdata", StringComparison.OrdinalIgnoreCase)
               && IsAsciiDigits(parts[tail + 1])
               && string.Equals(parts[tail + 2], "760", StringComparison.Ordinal)
               && string.Equals(parts[tail + 3], "remote", StringComparison.OrdinalIgnoreCase)
               && IsAsciiDigits(parts[tail + 4])
               && string.Equals(parts[tail + 5], "screenshots", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAsciiDigits(string value)
        => value.Length > 0 && value.All(static character => character is >= '0' and <= '9');

    /// <summary>Explorer を開く直前のプロセスが Steam 本体または Web UI か。</summary>
    internal static bool IsSteamForegroundProcess(string? processName)
        => string.Equals(processName, "steam.exe", StringComparison.OrdinalIgnoreCase)
           || string.Equals(processName, "steamwebhelper.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>初回の Explorer foreground でパス未確定だった場合の再試行期限内か。</summary>
    internal static bool IsSteamProbeActive(long deadlineMilliseconds, long nowMilliseconds)
        => deadlineMilliseconds > 0 && nowMilliseconds <= deadlineMilliseconds;

    private unsafe void MonitorThread()
    {
        var initialized = CoInitializeEx(0, CoinitApartmentThreaded) >= 0;
        try
        {
            _threadId = GetCurrentThreadId();
            _ = PeekMessageW(out _, 0, 0, 0, PmNoRemove);
            MonitorThreadOwners[_threadId] = new WeakReference<SteamScreenshotExplorerBridge>(this);
            _lastForegroundProcessName = TryGetTopLevelProcessName(GetForegroundWindow());

            _foregroundHook = SetWinEventHook(
                EventSystemForeground,
                EventSystemForeground,
                0,
                &WinEvent,
                0,
                0,
                WineventOutOfContext | WineventSkipOwnProcess);
            RegisterOwnedHook(_foregroundHook);

            _objectHook = SetWinEventHook(
                EventObjectCreate,
                EventObjectNameChange,
                0,
                &WinEvent,
                0,
                0,
                WineventOutOfContext | WineventSkipOwnProcess);
            RegisterOwnedHook(_objectHook);

            if (_foregroundHook == 0 || _objectHook == 0)
            {
                Logger.Log("Steam スクリーンショット用 Explorer 監視の一部を登録できませんでした", LogLevel.Warning);
            }

            // フックを先に登録してから初期一覧を取る。逆順だと、その隙間に作られた既存 Explorer を
            // 見失い、後の Steam 操作で再利用された際に新規ウィンドウと誤判定してしまう。
            _enumeratingBridge = this;
            try
            {
                _ = EnumWindows(&EnumWindow, 0);
            }
            finally
            {
                _enumeratingBridge = null;
            }

            _started.Set();
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            while (GetMessageW(out var message, 0, 0, 0) > 0)
            {
                _ = TranslateMessage(in message);
                _ = DispatchMessageW(in message);
            }
        }
        catch (Exception ex)
        {
            Logger.LogException("Steam スクリーンショット用 Explorer 監視でエラーが発生しました", ex);
        }
        finally
        {
            _started.Set();
            UnregisterHook(ref _foregroundHook);
            UnregisterHook(ref _objectHook);
            MonitorThreadOwners.TryRemove(_threadId, out _);
            if (initialized)
            {
                CoUninitialize();
            }
        }
    }

    private void RegisterOwnedHook(nint hook)
    {
        if (hook != 0)
        {
            HookOwners[hook] = new WeakReference<SteamScreenshotExplorerBridge>(this);
        }
    }

    private static void UnregisterHook(ref nint hook)
    {
        var current = hook;
        hook = 0;
        if (current == 0)
        {
            return;
        }

        HookOwners.TryRemove(current, out _);
        _ = UnhookWinEvent(current);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnumWindow(nint hwnd, nint parameter)
    {
        if (_enumeratingBridge is { } bridge && IsCabinetWindow(hwnd))
        {
            bridge._initialExplorerWindows.Add(hwnd);
        }

        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void WinEvent(
        nint hook,
        uint eventType,
        nint hwnd,
        int objectId,
        int childId,
        uint eventThread,
        uint eventTime)
    {
        SteamScreenshotExplorerBridge? bridge = null;
        if (HookOwners.TryGetValue(hook, out var owner))
        {
            owner.TryGetTarget(out bridge);
        }

        if (bridge is null
            && MonitorThreadOwners.TryGetValue(GetCurrentThreadId(), out owner))
        {
            owner.TryGetTarget(out bridge);
        }

        bridge?.HandleWinEvent(eventType, hwnd, objectId, childId);
    }

    private void HandleWinEvent(uint eventType, nint hwnd, int objectId, int childId)
    {
        if (Volatile.Read(ref _disposed) != 0 || hwnd == 0)
        {
            return;
        }

        try
        {
            if (eventType == EventSystemForeground)
            {
                HandleForegroundEvent(hwnd);
                return;
            }

            if (eventType == EventObjectDestroy && objectId == ObjIdWindow && childId == 0)
            {
                _initialExplorerWindows.Remove(hwnd);
                _newExplorerWindows.Remove(hwnd);
                _notifiedPaths.Remove(hwnd);
                return;
            }

            if (eventType is not (EventObjectCreate or EventObjectNameChange)
                || objectId != ObjIdWindow
                || childId != 0
                || !IsCabinetWindow(hwnd))
            {
                return;
            }

            if (!HasSteamOrigin(Environment.TickCount64))
            {
                // Steam 起点でない時点から存在するウィンドウは、後でタブとして再利用されても閉じない。
                _initialExplorerWindows.Add(hwnd);
                return;
            }

            // CREATE 時点ではクラス名がまだ付いていないことがあるため、最初に Explorer と確認できた
            // イベントで、Steam 起点より前から知られていた HWND かどうかを判定する。
            if (!_initialExplorerWindows.Contains(hwnd))
            {
                _newExplorerWindows.Add(hwnd);
            }

            if (TryHandleSteamExplorer(hwnd))
            {
                // CREATE / NAMECHANGE で先に処理できた場合も、一つの Steam 操作を別の Explorer へ
                // 使い回さないよう起点情報をここで消費する。
                ConsumeSteamOrigin();
            }
        }
        catch (Exception ex)
        {
            Logger.LogException("Steam スクリーンショット用 Explorer の処理に失敗しました", ex);
        }
    }

    private void HandleForegroundEvent(nint hwnd)
    {
        if (!IsCabinetWindow(hwnd))
        {
            _lastForegroundProcessName = TryGetTopLevelProcessName(hwnd);
            _steamProbeDeadlineMilliseconds = 0;
            return;
        }

        // Explorer 自身を現在値へ書き込む前に、直前のトップレベルウィンドウを起点として評価する。
        // パスがまだ ShellWindows に現れていなければ、この時点からだけ短い再試行期限を設ける。
        var now = Environment.TickCount64;
        var directSteamOrigin = IsSteamForegroundProcess(_lastForegroundProcessName);
        var activeProbe = IsSteamProbeActive(_steamProbeDeadlineMilliseconds, now);
        if (directSteamOrigin || activeProbe)
        {
            if (!_initialExplorerWindows.Contains(hwnd))
            {
                _newExplorerWindows.Add(hwnd);
            }

            if (TryHandleSteamExplorer(hwnd))
            {
                ConsumeSteamOrigin();
                return;
            }

            if (directSteamOrigin)
            {
                _steamProbeDeadlineMilliseconds = now + SteamProbeWindowMilliseconds;
            }
        }
        else
        {
            // Steam 操作より前から見えていた Explorer は、後で同じ HWND が再利用されても閉じない。
            _initialExplorerWindows.Add(hwnd);
        }

        // 直接の Steam 起点は期限付き probe へ移したので、以後は期限判定だけを使う。
        _lastForegroundProcessName = null;
    }

    private bool HasSteamOrigin(long nowMilliseconds)
        => IsSteamForegroundProcess(_lastForegroundProcessName)
           || IsSteamProbeActive(_steamProbeDeadlineMilliseconds, nowMilliseconds);

    private void ConsumeSteamOrigin()
    {
        _lastForegroundProcessName = null;
        _steamProbeDeadlineMilliseconds = 0;
    }

    private bool TryHandleSteamExplorer(nint hwnd)
    {
        if (!TryGetExplorerLocation(hwnd, out var locationUrl)
            || !TryConvertLocationUrlToPath(locationUrl, out var path)
            || !IsSteamScreenshotPath(path)
            || !MarkNotified(hwnd, path))
        {
            return false;
        }

        var closeWindow = _newExplorerWindows.Contains(hwnd);
        if (closeWindow)
        {
            _ = ShowWindow(hwnd, SwHide);
        }

        DispatchOpenFolder(path);

        if (closeWindow)
        {
            _ = PostMessageW(hwnd, WmClose, 0, 0);
        }

        return true;
    }

    private static string? TryGetTopLevelProcessName(nint hwnd)
    {
        if (hwnd == 0)
        {
            return null;
        }

        try
        {
            var root = GetAncestor(hwnd, GaRoot);
            _ = GetWindowThreadProcessId(root != 0 ? root : hwnd, out var processId);
            if (processId == 0 || processId > int.MaxValue)
            {
                return null;
            }

            using var process = Process.GetProcessById((int)processId);
            var processName = process.ProcessName;
            return processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? processName
                : processName + ".exe";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private bool MarkNotified(nint hwnd, string path)
    {
        if (!_notifiedPaths.TryGetValue(hwnd, out var paths))
        {
            paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _notifiedPaths.Add(hwnd, paths);
        }

        return paths.Add(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    private void DispatchOpenFolder(string path)
    {
        void Invoke()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                _openFolder(path);
            }
            catch (Exception ex)
            {
                Logger.LogException($"Steam スクリーンショットフォルダーを Kiriha で開けませんでした: {path}", ex);
            }
        }

        if (_callbackContext is null)
        {
            Invoke();
        }
        else
        {
            _callbackContext.Post(static state => ((Action)state!).Invoke(), (Action)Invoke);
        }
    }

    private static unsafe bool IsCabinetWindow(nint hwnd)
    {
        const int capacity = 64;
        var className = stackalloc char[capacity];
        var length = GetClassNameW(hwnd, className, capacity);
        return length == "CabinetWClass".Length
               && new ReadOnlySpan<char>(className, length).Equals("CabinetWClass", StringComparison.Ordinal);
    }

    private static unsafe bool TryGetExplorerLocation(nint targetHwnd, out string locationUrl)
    {
        locationUrl = "";
        var hr = CoCreateInstance(
            in ClsidShellWindows,
            0,
            ClsctxInprocServer | ClsctxLocalServer,
            in IidIShellWindows,
            out var shellWindows);
        if (hr < 0 || shellWindows == 0)
        {
            return false;
        }

        try
        {
            if (!TryGetShellWindowsCount(shellWindows, out var count)
                || count is < 0 or > 4096)
            {
                return false;
            }

            for (var index = 0; index < count; index++)
            {
                if (!TryGetShellWindowsItem(shellWindows, index, out var browser))
                {
                    continue;
                }

                try
                {
                    if (!TryGetProperty(browser, "HWND", out var hwndResult))
                    {
                        continue;
                    }

                    try
                    {
                        if (!TryGetHandle(hwndResult, out var browserHwnd)
                            || browserHwnd != targetHwnd
                            || !TryGetProperty(browser, "LocationURL", out var urlResult))
                        {
                            continue;
                        }

                        try
                        {
                            if (urlResult.Type == VtBstr && urlResult.Pointer != 0)
                            {
                                locationUrl = Marshal.PtrToStringBSTR(urlResult.Pointer);
                                return locationUrl.Length > 0;
                            }
                        }
                        finally
                        {
                            _ = VariantClear(ref urlResult);
                        }
                    }
                    finally
                    {
                        _ = VariantClear(ref hwndResult);
                    }
                }
                finally
                {
                    ReleaseComPointer(browser);
                }
            }

            return false;
        }
        finally
        {
            ReleaseComPointer(shellWindows);
        }
    }

    private static unsafe bool TryGetShellWindowsCount(nint shellWindows, out int count)
    {
        count = 0;
        var table = *(nint**)shellWindows;
        var getCount = (delegate* unmanaged[Stdcall]<nint, int*, int>)table[7];
        fixed (int* countPointer = &count)
        {
            return getCount(shellWindows, countPointer) >= 0;
        }
    }

    private static unsafe bool TryGetShellWindowsItem(nint shellWindows, int index, out nint browser)
    {
        browser = 0;
        var argument = new Variant { Type = VtI4, Int32 = index };
        var table = *(nint**)shellWindows;
        var getItem = (delegate* unmanaged[Stdcall]<nint, Variant, nint*, int>)table[8];
        fixed (nint* browserPointer = &browser)
        {
            return getItem(shellWindows, argument, browserPointer) >= 0 && browser != 0;
        }
    }

    /// <summary>生 COM ポインターを RCW を介さず解放する。</summary>
    private static unsafe void ReleaseComPointer(nint pointer)
    {
        if (pointer == 0)
        {
            return;
        }

        var table = *(nint**)pointer;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)table[2];
        _ = release(pointer);
    }

    private static bool TryGetProperty(nint dispatch, string name, out Variant result)
    {
        var noArgument = default(Variant);
        return TryInvoke(dispatch, name, DispatchPropertyGet, ref noArgument, out result, hasArgument: false);
    }

    private static unsafe bool TryInvoke(
        nint dispatch,
        string name,
        ushort flags,
        ref Variant argument,
        out Variant result,
        bool hasArgument = true)
    {
        result = default;
        if (dispatch == 0 || !TryGetDispatchId(dispatch, name, out var dispatchId))
        {
            return false;
        }

        var parameters = default(DispatchParameters);
        fixed (Variant* argumentPointer = &argument)
        {
            if (hasArgument)
            {
                parameters.Arguments = argumentPointer;
                parameters.ArgumentCount = 1;
            }

            var empty = Guid.Empty;
            var table = *(nint**)dispatch;
            var invoke = (delegate* unmanaged[Stdcall]<nint, int, Guid*, uint, ushort, DispatchParameters*, Variant*, nint, nint, int>)table[6];
            int invokeResult;
            fixed (Variant* resultPointer = &result)
            {
                invokeResult = invoke(dispatch, dispatchId, &empty, 0, flags, &parameters, resultPointer, 0, 0);
            }

            if (invokeResult >= 0)
            {
                return true;
            }

            _ = VariantClear(ref result);
            result = default;
            return false;
        }
    }

    private static unsafe bool TryGetDispatchId(nint dispatch, string name, out int dispatchId)
    {
        dispatchId = 0;
        var empty = Guid.Empty;
        fixed (char* nameCharacters = name)
        {
            var namePointer = (nint)nameCharacters;
            var table = *(nint**)dispatch;
            var getIds = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, uint, uint, int*, int>)table[5];
            fixed (int* dispatchIdPointer = &dispatchId)
            {
                return getIds(dispatch, &empty, &namePointer, 1, 0, dispatchIdPointer) >= 0;
            }
        }
    }

    private static bool TryGetHandle(Variant value, out nint handle)
    {
        switch (value.Type)
        {
            case VtI4:
            case VtUi4:
            case VtInt:
            case VtUint:
                handle = (nint)(nuint)value.UInt32;
                return true;
            case VtI8:
            case VtUi8:
                handle = (nint)value.Int64;
                return true;
            default:
                handle = 0;
                return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _started.Wait(TimeSpan.FromSeconds(3));
        var threadId = Volatile.Read(ref _threadId);
        if (threadId != 0)
        {
            _ = PostThreadMessageW(threadId, WmQuit, 0, 0);
        }

        if (Thread.CurrentThread != _thread)
        {
            if (_thread.Join(TimeSpan.FromSeconds(3)))
            {
                _started.Dispose();
            }
            else
            {
                Logger.Log("Steam スクリーンショット用 Explorer 監視を期限内に終了できませんでした", LogLevel.Warning);
            }
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct Variant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
        [FieldOffset(8)] public int Int32;
        [FieldOffset(8)] public uint UInt32;
        [FieldOffset(8)] public long Int64;
        [FieldOffset(8)] public ulong UInt64;
    }

    private unsafe struct DispatchParameters
    {
        public Variant* Arguments;
        public int* NamedArguments;
        public uint ArgumentCount;
        public uint NamedArgumentCount;
    }

    private readonly struct NativePoint
    {
        public readonly int X;
        public readonly int Y;
    }

    private readonly struct NativeMessage
    {
        public readonly nint Hwnd;
        public readonly uint Message;
        public readonly nuint WParam;
        public readonly nint LParam;
        public readonly uint Time;
        public readonly NativePoint Point;
        public readonly uint Private;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid classId,
        nint outer,
        uint context,
        in Guid interfaceId,
        out nint instance);

    [LibraryImport("oleaut32.dll")]
    private static partial int VariantClear(ref Variant variant);

    [LibraryImport("user32.dll")]
    private static unsafe partial int EnumWindows(
        delegate* unmanaged[Stdcall]<nint, nint, int> callback,
        nint parameter);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int GetClassNameW(nint hwnd, char* className, int capacity);

    [LibraryImport("user32.dll")]
    private static unsafe partial nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint module,
        delegate* unmanaged[Stdcall]<nint, uint, nint, int, int, uint, uint, void> callback,
        uint processId,
        uint threadId,
        uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWinEvent(nint hook);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessageW(out NativeMessage message, nint hwnd, uint filterMin, uint filterMax, uint remove);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out NativeMessage message, nint hwnd, uint filterMin, uint filterMax);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(in NativeMessage message);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(in NativeMessage message);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessageW(uint threadId, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hwnd, int command);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint hwnd, uint flags);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();
}
