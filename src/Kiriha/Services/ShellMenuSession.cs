using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Kiriha.Services;

internal sealed class ShellMenuItem
{
    public string Text { get; init; } = string.Empty;

    public string? Shortcut { get; init; }

    public int CommandId { get; init; }

    public string? Verb { get; init; }

    public bool IsSeparator { get; init; }

    public bool IsEnabled { get; init; } = true;

    public bool IsChecked { get; init; }

    public bool IsDefault { get; init; }

    internal nint BitmapHandle { get; init; }

    public IReadOnlyList<ShellMenuItem> Children { get; init; } = [];
}

internal sealed partial class ShellMenuSession : IDisposable
{
    private static readonly Guid IidIDataObject = new("0000010E-0000-0000-C000-000000000046");

    private const uint CmfNormal = 0x0000;
    private const uint CmfCanRename = 0x0010;
    private const uint CmfExtendedVerbs = 0x0100;

    private const uint MiimState = 0x0001;
    private const uint MiimId = 0x0002;
    private const uint MiimSubMenu = 0x0004;
    private const uint MiimString = 0x0040;
    private const uint MiimBitmap = 0x0080;
    private const uint MiimFType = 0x0100;

    private const uint MftSeparator = 0x0800;
    private const uint MftOwnerDraw = 0x0100;

    private const uint MfsGrayed = 0x0003;
    private const uint MfsChecked = 0x0008;
    private const uint MfsDefault = 0x1000;

    private const uint WmInitMenuPopup = 0x0117;

    private const uint GcsVerbW = 4;

    private const int MaxDepth = 8;
    private const int MaxItemsPerMenu = 512;

    private readonly nint _hwnd;
    private readonly List<nint> _pidls;
    private readonly nint[] _children;
    private readonly string? _workingDirectory;
    private readonly List<Bitmap> _icons = [];
    private readonly Dictionary<int, string?> _verbs = [];
    private readonly bool _includeSubmenus;

    private IShellFolder? _folder;
    private IContextMenu? _menu;
    private nint _hmenu;
    private bool _disposed;

    private ShellMenuSession(
        nint hwnd,
        List<nint> pidls,
        nint[] children,
        IShellFolder folder,
        IContextMenu menu,
        nint hmenu,
        string? workingDirectory,
        bool includeSubmenus)
    {
        _hwnd = hwnd;
        _pidls = pidls;
        _children = children;
        _folder = folder;
        _menu = menu;
        _hmenu = hmenu;
        _workingDirectory = workingDirectory;
        _includeSubmenus = includeSubmenus;
        Items = [];
    }

    public IReadOnlyList<ShellMenuItem> Items { get; private set; }

    private static int _warmedUp;

    private static readonly ManualResetEventSlim WarmUpCompleted = new(initialState: false);

    private static int _warmUpGivenUp;

    [ThreadStatic]
    private static bool _isWarmUpThread;

    private static readonly TimeSpan WarmUpWaitTimeout = TimeSpan.FromSeconds(5);

    public static void WarmUp()
    {
        if (Interlocked.Exchange(ref _warmedUp, 1) != 0)
        {
            return;
        }

        var thread = new Thread(WarmUpCore)
        {
            IsBackground = true,
            Name = "Kiriha-ShellMenuWarmUp",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    internal static void WaitForWarmUp()
    {
        if (Volatile.Read(ref _warmedUp) == 0 || WarmUpCompleted.IsSet || _isWarmUpThread)
        {
            return;
        }

        if (Volatile.Read(ref _warmUpGivenUp) != 0)
        {
            return;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var completed = WaitUnlessGivenUp(WarmUpCompleted, WarmUpWaitTimeout, ref _warmUpGivenUp);
        Logger.Log(
            completed
                ? $"シェルメニューの先読み完了を待機: {sw.ElapsedMilliseconds}ms"
                : $"シェルメニューの先読み待ちがタイムアウト: {sw.ElapsedMilliseconds}ms"
                  + "（以後は待たない。一部のシェル拡張が出ない可能性）",
            completed ? LogLevel.Info : LogLevel.Warning);
    }

    internal static bool WaitUnlessGivenUp(ManualResetEventSlim completed, TimeSpan timeout, ref int givenUp)
    {
        if (Volatile.Read(ref givenUp) != 0)
        {
            return false;
        }

        if (completed.Wait(timeout))
        {
            return true;
        }

        Volatile.Write(ref givenUp, 1);
        return false;
    }

    private static void WarmUpCore()
    {
        _isWarmUpThread = true;
        try
        {
            var path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (path.Length == 0 || !Directory.Exists(path))
            {
                path = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            }

            if (path.Length == 0)
            {
                return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var session = Create(0, [path], extendedVerbs: false, includeSubmenus: true);
            Logger.Log(
                session is null
                    ? "シェルメニューの先読みに失敗（初回の右クリックで一部のシェル拡張が出ない可能性）"
                    : $"シェルメニューを先読み: {sw.ElapsedMilliseconds}ms, {session.Items.Count} 項目",
                session is null ? LogLevel.Warning : LogLevel.Info);
        }
        catch (Exception ex)
        {
            Logger.Log($"シェルメニューの先読みに失敗: {ex.Message}", LogLevel.Warning);
        }
        finally
        {
            WarmUpCompleted.Set();
        }
    }

    public static ShellMenuSession? Create(
        nint hwnd,
        IReadOnlyList<string> paths,
        bool extendedVerbs,
        bool includeSubmenus,
        bool isBackground = false)
    {
        if ((isBackground && paths.Count != 1) || !WindowsPathIdentity.HaveSameParentDirectory(paths))
        {
            return null;
        }

        WaitForWarmUp();

        var targets = ShellContextMenuService.ParsePaths(paths);
        var pidls = targets.Pidls;
        try
        {
            if (pidls.Count == 0)
            {
                return null;
            }

            var session = CreateCore(
                hwnd, pidls, ShellContextMenuService.ResolveWorkingDirectory(targets.Parsed[0], isBackground),
                extendedVerbs, includeSubmenus, isBackground);
            if (session is null)
            {
                foreach (var pidl in pidls)
                {
                    Marshal.FreeCoTaskMem(pidl);
                }
            }

            return session;
        }
        catch (Exception ex)
        {
            Logger.Log($"シェルメニューの取得に失敗: {ex.Message}", LogLevel.Warning);
            foreach (var pidl in pidls)
            {
                Marshal.FreeCoTaskMem(pidl);
            }

            return null;
        }
    }

    private static ShellMenuSession? CreateCore(
        nint hwnd,
        List<nint> pidls,
        string? workingDirectory,
        bool extendedVerbs,
        bool includeSubmenus,
        bool isBackground)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!ShellContextMenuService.TryBindContextMenu(
                hwnd, pidls, isBackground, out var folder, out var menu, out var children))
        {
            return null;
        }

        var hmenu = CreatePopupMenu();
        if (hmenu == 0)
        {
            ComRelease.Release(menu);
            ComRelease.Release(folder);
            return null;
        }

        var flags = CmfNormal | CmfCanRename | (extendedVerbs ? CmfExtendedVerbs : 0);
        if (menu.QueryContextMenu(hmenu, 0, 1, 0x7FFF, flags) < 0)
        {
            DestroyMenu(hmenu);
            ComRelease.Release(menu);
            ComRelease.Release(folder);
            return null;
        }

        if (sw.ElapsedMilliseconds > 1000)
        {
            Logger.Log(
                $"シェルメニューの構築が遅延: {sw.ElapsedMilliseconds}ms"
                + " (シェル拡張の不調の可能性。クラウドストレージや AV の常駐プロセス再起動で直ることがあります)",
                LogLevel.Warning);
        }

        var session = new ShellMenuSession(
            hwnd, pidls, children, folder, menu, hmenu, workingDirectory, includeSubmenus);
        session.RemoveOwnVerbItems();
        session.Items = session.ReadMenu(hmenu, depth: 0);
        return session;
    }

    private void RemoveOwnVerbItems()
    {
        const uint mfByPosition = 0x0400;
        for (var i = GetMenuItemCount(_hmenu) - 1; i >= 0; i--)
        {
            var id = GetMenuItemID(_hmenu, i);
            if (id > 0 && string.Equals(
                    TryGetVerb(id), WindowsIntegrationService.ContextMenuVerb, StringComparison.OrdinalIgnoreCase))
            {
                DeleteMenu(_hmenu, (uint)i, mfByPosition);
            }
        }
    }

    private unsafe List<ShellMenuItem> ReadMenu(nint hmenu, int depth)
    {
        var results = new List<ShellMenuItem>();
        var count = Math.Min(GetMenuItemCount(hmenu), MaxItemsPerMenu);
        for (var i = 0; i < count; i++)
        {
            var info = new MenuItemInfoW
            {
                Size = (uint)sizeof(MenuItemInfoW),
                Mask = MiimFType | MiimState | MiimId | MiimSubMenu | MiimBitmap,
            };
            if (!GetMenuItemInfo(hmenu, (uint)i, true, ref info))
            {
                continue;
            }

            if ((info.Type & MftSeparator) != 0)
            {
                results.Add(new ShellMenuItem { IsSeparator = true });
                continue;
            }

            if (info.SubMenu != 0 && !_includeSubmenus)
            {
                continue;
            }

            var text = ReadMenuText(hmenu, i);
            if (text is null && (info.Type & MftOwnerDraw) != 0)
            {
                text = TryGetHelpText(info.Id);
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var (display, shortcut) = SplitAccelerator(text);
            var children = info.SubMenu != 0 && depth < MaxDepth
                ? ReadSubMenu(info.SubMenu, i, depth)
                : [];

            if (info.SubMenu != 0 && children.Count == 0)
            {
                continue;
            }

            results.Add(new ShellMenuItem
            {
                Text = display,
                Shortcut = shortcut,
                CommandId = info.SubMenu != 0 ? 0 : (int)info.Id,
                Verb = info.SubMenu == 0 || info.Id is > 0 and <= 0x7FFF ? TryGetVerb((int)info.Id) : null,
                IsEnabled = (info.State & MfsGrayed) == 0,
                IsChecked = (info.State & MfsChecked) != 0,
                IsDefault = (info.State & MfsDefault) != 0,
                BitmapHandle = info.BitmapItem,
                Children = children,
            });
        }

        return results;
    }

    private List<ShellMenuItem> ReadSubMenu(nint hSubMenu, int position, int depth)
    {
        try
        {
            if (_menu is IContextMenu3 menu3)
            {
                menu3.HandleMenuMsg2(WmInitMenuPopup, hSubMenu, position, out _);
            }
            else if (_menu is IContextMenu2 menu2)
            {
                menu2.HandleMenuMsg(WmInitMenuPopup, hSubMenu, position);
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"サブメニューの初期化に失敗: {ex.Message}", LogLevel.Debug);
        }

        return ReadMenu(hSubMenu, depth + 1);
    }

    private static unsafe string? ReadMenuText(nint hmenu, int position)
    {
        var probe = new MenuItemInfoW
        {
            Size = (uint)sizeof(MenuItemInfoW),
            Mask = MiimString,
        };
        if (!GetMenuItemInfo(hmenu, (uint)position, true, ref probe) || probe.Cch == 0)
        {
            return null;
        }

        var length = (int)probe.Cch + 1;
        var buffer = new char[length];
        fixed (char* p = buffer)
        {
            var info = new MenuItemInfoW
            {
                Size = (uint)sizeof(MenuItemInfoW),
                Mask = MiimString,
                TypeData = (nint)p,
                Cch = (uint)length,
            };
            if (!GetMenuItemInfo(hmenu, (uint)position, true, ref info))
            {
                return null;
            }

            return new string(buffer, 0, (int)info.Cch);
        }
    }

    private static (string Text, string? Shortcut) SplitAccelerator(string raw)
    {
        var tab = raw.IndexOf('\t');
        var text = tab >= 0 ? raw[..tab] : raw;
        var shortcut = tab >= 0 && tab + 1 < raw.Length ? raw[(tab + 1)..].Trim() : null;
        return (StripMnemonic(text), string.IsNullOrWhiteSpace(shortcut) ? null : shortcut);
    }

    internal static string StripMnemonic(string text)
    {
        text = MnemonicSuffixRegex().Replace(text, string.Empty);
        if (!text.Contains('&'))
        {
            return text.Trim();
        }

        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '&')
            {
                sb.Append(text[i]);
                continue;
            }

            if (i + 1 < text.Length && text[i + 1] == '&')
            {
                sb.Append('&');
                i++;
            }
        }

        return sb.ToString().Trim();
    }

    [GeneratedRegex(@"[(（]\s*&.\s*[)）]")]
    private static partial Regex MnemonicSuffixRegex();

    private string? TryGetVerb(int cmd)
    {
        if (_menu is null || cmd <= 0)
        {
            return null;
        }

        if (_verbs.TryGetValue(cmd, out var cached))
        {
            return cached;
        }

        unsafe
        {
            var buffer = stackalloc char[260];
            if (_menu.GetCommandString((nuint)(cmd - 1), GcsVerbW, 0, (nint)buffer, 260) < 0)
            {
                _verbs[cmd] = null;
                return null;
            }

            var result = ReadNullTerminated(buffer, 260);
            _verbs[cmd] = result;
            return result;
        }
    }

    internal Bitmap? GetIcon(ShellMenuItem item) => ConvertMenuBitmap(item.BitmapHandle);

    private string? TryGetHelpText(uint cmd)
    {
        const uint gcsHelpTextW = 5;
        if (_menu is null || cmd == 0)
        {
            return null;
        }

        unsafe
        {
            var buffer = stackalloc char[260];
            if (_menu.GetCommandString((nuint)(cmd - 1), gcsHelpTextW, 0, (nint)buffer, 260) < 0)
            {
                return null;
            }

            return ReadNullTerminated(buffer, 260);
        }
    }

    private static unsafe string? ReadNullTerminated(char* buffer, int capacity)
    {
        var length = 0;
        while (length < capacity && buffer[length] != '\0')
        {
            length++;
        }

        return length == 0 ? null : new string(buffer, 0, length);
    }

    private unsafe Bitmap? ConvertMenuBitmap(nint hbitmap)
    {
        if (hbitmap is 0 || (hbitmap >= -1 && hbitmap <= 11))
        {
            return null;
        }

        var bm = default(BitmapStruct);
        if (GetObject(hbitmap, sizeof(BitmapStruct), (nint)(&bm)) == 0 || bm.Width <= 0 || bm.Height == 0)
        {
            return null;
        }

        var width = bm.Width;
        var height = Math.Abs(bm.Height);
        if (width > 256 || height > 256)
        {
            return null;
        }

        var buffer = new byte[width * height * 4];
        var hdc = GetDC(0);
        if (hdc == 0)
        {
            return null;
        }

        try
        {
            var header = new BitmapInfoHeader
            {
                Size = (uint)sizeof(BitmapInfoHeader),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32,
            };
            fixed (byte* p = buffer)
            {
                if (GetDIBits(hdc, hbitmap, 0, (uint)height, (nint)p, ref header, 0) == 0)
                {
                    return null;
                }
            }
        }
        finally
        {
            ReleaseDC(0, hdc);
        }

        NormalizeMenuBitmapAlpha(buffer);

        var bitmap = new WriteableBitmap(
            new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var locked = bitmap.Lock())
        {
            var stride = width * 4;
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(buffer, y * stride, locked.Address + (y * locked.RowBytes), stride);
            }
        }

        _icons.Add(bitmap);
        return bitmap;
    }

    internal static void NormalizeMenuBitmapAlpha(byte[] buffer)
    {
        var hasAlpha = false;
        for (var i = 3; i < buffer.Length; i += 4)
        {
            if (buffer[i] != 0)
            {
                hasAlpha = true;
                break;
            }
        }

        if (hasAlpha)
        {
            var premultiplied = true;
            for (var i = 0; i < buffer.Length; i += 4)
            {
                var alpha = buffer[i + 3];
                if (buffer[i] > alpha || buffer[i + 1] > alpha || buffer[i + 2] > alpha)
                {
                    premultiplied = false;
                    break;
                }
            }

            if (premultiplied) return;

            for (var i = 0; i < buffer.Length; i += 4)
            {
                var a = buffer[i + 3];
                if (a == 255) continue;
                buffer[i] = (byte)(buffer[i] * a / 255);
                buffer[i + 1] = (byte)(buffer[i + 1] * a / 255);
                buffer[i + 2] = (byte)(buffer[i + 2] * a / 255);
            }
        }
        else
        {
            for (var i = 3; i < buffer.Length; i += 4)
            {
                buffer[i] = 255;
            }
        }
    }

    public bool Invoke(int commandId)
    {
        if (_disposed || _menu is null || commandId <= 0)
        {
            return false;
        }

        Logger.Log($"シェルメニュー項目を実行: cmd={commandId}", LogLevel.Debug);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var hr = ShellContextMenuService.InvokeCommandInDirectory(_menu, _hwnd, verbName: null, commandId - 1, _workingDirectory);
        if (sw.ElapsedMilliseconds > 1000 || hr < 0)
        {
            Logger.Log(
                $"シェルメニュー項目の実行結果: cmd={commandId}, HRESULT=0x{hr:X8}, 所要 {sw.ElapsedMilliseconds}ms"
                + (sw.ElapsedMilliseconds > 1000 ? " (シェル拡張の不調の可能性)" : string.Empty),
                LogLevel.Warning);
        }

        return hr >= 0;
    }

    public bool InvokeVerb(string verb)
    {
        if (_disposed || _menu is null)
        {
            return false;
        }

        var hr = ShellContextMenuService.InvokeCommandInDirectory(_menu, _hwnd, verb, commandId: 0, _workingDirectory);
        if (hr < 0)
        {
            Logger.Log($"Shell verb \"{verb}\" の実行失敗: HRESULT=0x{hr:X8}", LogLevel.Warning);
        }

        return hr >= 0;
    }

    public unsafe bool TryShowMultiFileProperties()
    {
        if (_disposed || _folder is null || _pidls.Count <= 1)
        {
            return false;
        }

        fixed (nint* pChildren = _children)
        {
            if (_folder.GetUIObjectOf(_hwnd, (uint)_children.Length, (nint)pChildren, IidIDataObject, 0, out var dataPtr) < 0
                || dataPtr == 0)
            {
                return false;
            }

            var hr = SHMultiFileProperties(dataPtr, 0);
            Marshal.Release(dataPtr);
            if (hr < 0)
            {
                Logger.Log($"複数選択のプロパティ表示に失敗: HRESULT=0x{hr:X8}", LogLevel.Warning);
            }

            return hr >= 0;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Items = [];

        if (_hmenu != 0)
        {
            DestroyMenu(_hmenu);
            _hmenu = 0;
        }

        foreach (var icon in _icons)
        {
            icon.Dispose();
        }

        _icons.Clear();
        _verbs.Clear();

        ComRelease.Release(_menu);
        ComRelease.Release(_folder);
        _menu = null;
        _folder = null;

        foreach (var pidl in _pidls)
        {
            Marshal.FreeCoTaskMem(pidl);
        }

        _pidls.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MenuItemInfoW
    {
        public uint Size;
        public uint Mask;
        public uint Type;
        public uint State;
        public uint Id;
        public nint SubMenu;
        public nint BitmapChecked;
        public nint BitmapUnchecked;
        public nuint ItemData;
        public nint TypeData;
        public uint Cch;
        public nint BitmapItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapStruct
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public nint Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHMultiFileProperties(nint pdtobj, uint flags);

    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint hMenu);

    [LibraryImport("user32.dll")]
    private static partial int GetMenuItemCount(nint hMenu);

    [LibraryImport("user32.dll")]
    private static partial int GetMenuItemID(nint hMenu, int pos);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteMenu(nint hMenu, uint position, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMenuItemInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMenuItemInfo(nint hMenu, uint item,
        [MarshalAs(UnmanagedType.Bool)] bool byPosition, ref MenuItemInfoW info);

    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint hwnd, nint hdc);

    [LibraryImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static partial int GetObject(nint handle, int c, nint pv);

    [LibraryImport("gdi32.dll")]
    private static partial int GetDIBits(nint hdc, nint hbm, uint start, uint lines,
        nint bits, ref BitmapInfoHeader header, uint usage);
}

[GeneratedComInterface]
[Guid("000214F4-0000-0000-C000-000000000046")]
internal partial interface IContextMenu2 : IContextMenu
{
    [PreserveSig]
    int HandleMenuMsg(uint msg, nint wParam, nint lParam);
}

[GeneratedComInterface]
[Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719")]
internal partial interface IContextMenu3 : IContextMenu2
{
    [PreserveSig]
    int HandleMenuMsg2(uint msg, nint wParam, nint lParam, out nint result);
}
