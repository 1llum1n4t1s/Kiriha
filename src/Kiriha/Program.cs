using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Kiriha.Services;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Velopack;

namespace Kiriha;

internal static partial class Program
{
    private const string InstanceMutexName = "Local\\Kiriha.SingleInstance";
    private const string ActivationPipeNamePrefix = "Kiriha.Activate.Session";
    private static readonly string ActivationPipeName = BuildActivationPipeName(GetCurrentSessionId());
    private const string AppUserModelId = "velopack.Kiriha";
    private const string LegacyStartMenuFolderName = "1llum1n4t1s";
    private static readonly ActivationInbox Activations = new();

    private static readonly TimeSpan ActivationUiWait = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ActivationAckWait = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ActivationForwardDeadline = TimeSpan.FromSeconds(30);

    internal const int MaxRestartArgumentsLength = 32767 - 2048;

    private const int MaxActivationArgumentLength = 32767;

    private const string MediumIntegritySddl = "S:(ML;;NW;;;ME)";
    private const uint SddlRevision1 = 1;
    private const int SeKernelObject = 6;
    private const uint LabelSecurityInformation = 0x00000010;

    public static string[] StartupArgs { get; private set; } = [];

    internal static string[] MigrationRestartArguments()
    {
        string[] all = [.. StartupArgs, .. Activations.PauseAndGetPending()];
        var fitted = FitCommandLine(all, MaxRestartArgumentsLength);
        if (fitted.Length < all.Length)
        {
            Logger.Log($"移行後の再起動へ渡せる長さを超えたため、{all.Length - fitted.Length} 件の起動引数を引き継ぎません", LogLevel.Warning);
        }

        return fitted;
    }

    internal static string[] FitCommandLine(string[] args, int maxLength)
    {
        var length = 0;
        var count = 0;
        foreach (var arg in args)
        {
            length += arg.Contains('"')
                ? (arg.Length * 2) + 3
                : arg.Length + 3 + (arg.Length - arg.TrimEnd('\\').Length);
            if (length > maxLength) break;
            count++;
        }

        return args[..count];
    }

    internal static string BuildActivationPipeName(int sessionId)
        => $"{ActivationPipeNamePrefix}.{sessionId}";

    private static int GetCurrentSessionId()
    {
        using var process = Process.GetCurrentProcess();
        return process.SessionId;
    }

    [STAThread]
    public static void Main(string[] args)
    {
        TrySetCurrentProcessAppUserModelId();

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) Logger.LogException("致命的なエラー（AppDomain）", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Logger.LogException("未観測のタスク例外", e.Exception);
            e.SetObserved();
        };

        VelopackApp.Build()
            .OnAfterInstallFastCallback(_ =>
            {
                MigrateLegacyStartMenuShortcut();
            })
            .OnAfterUpdateFastCallback(_ =>
            {
                MigrateLegacyStartMenuShortcut();
            })
            .OnBeforeUninstallFastCallback(_ =>
            {
                WindowsIntegrationService.SetStartupEnabled(false);
                WindowsIntegrationService.DisableShellIntegration();
            })
            .Run();

        args = args.Select(ToAbsoluteDirectoryArgument).ToArray();
        StartupArgs = args;
        MoveCurrentDirectoryOutsideInstallTree();

        try
        {
            WaitForSetup();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            StartupErrorReporter.Show("Text.Setup.Failed", ex);
            Environment.ExitCode = 1;
            return;
        }

        MigrateLegacyStartMenuShortcut();

        using var instanceMutex = new Mutex(initiallyOwned: false, InstanceMutexName);
        var isFirstInstance = TryAcquireInstanceMutex(instanceMutex);
        if (!isFirstInstance && !ForwardToExistingInstance(args, instanceMutex))
        {
            return;
        }

        try
        {
            AppStoragePaths.Initialize();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            StartupErrorReporter.Show("Text.StorageMigration.Failed", ex);
            Environment.ExitCode = 1;
            return;
        }
        Logger.Initialize();
        Logger.Log($"Kiriha {typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "?"} を起動しました（{RuntimeInformation.OSDescription}、{RuntimeInformation.ProcessArchitecture}、UI言語 {System.Globalization.CultureInfo.CurrentUICulture.Name}）");

        _ = Task.Run(ListenForActivationAsync);

        if (AutomaticStorageMigration.TryStartAsync(CancellationToken.None).GetAwaiter().GetResult())
        {
            var waiting = Stopwatch.StartNew();
            while (!IsSetupRunning() && waiting.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(50);
            return;
        }

        Activations.Resume();

        try
        {
            var exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            Logger.Log($"Kiriha を終了しました（終了コード {exitCode}）");
        }
        catch (Exception ex)
        {
            Logger.LogException("アプリケーション起動エラー", ex);
            throw;
        }
    }

    private static void WaitForSetup()
    {
        using var setup = new Mutex(initiallyOwned: false, "Local\\Kiriha.Setup");
        bool acquired;
        try { acquired = setup.WaitOne(TimeSpan.FromMinutes(3)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
            throw StartupErrorReporter.Tag(new TimeoutException("実行中の Kiriha Setup の完了を確認できませんでした。"), "Text.Startup.Detail.Busy");
        setup.ReleaseMutex();
    }

    internal static bool TryAcquireInstanceMutex(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    internal static void MoveCurrentDirectoryOutsideInstallTree()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var temporaryDirectory = Path.GetTempPath();

        try
        {
            Environment.CurrentDirectory = SelectSafeCurrentDirectory(
                AppContext.BaseDirectory,
                userProfile,
                temporaryDirectory);
        }
        catch (Exception ex)
        {
            Logger.LogException("カレントディレクトリをインストール先の外へ移動できませんでした", ex);
        }
    }

    internal static string SelectSafeCurrentDirectory(
        string appBaseDirectory,
        params string[] candidates)
    {
        var appBase = Path.GetFullPath(appBaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(candidate)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!fullPath.Equals(appBase, StringComparison.OrdinalIgnoreCase)
                && !fullPath.StartsWith(appBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return fullPath;
            }
        }

        throw new DirectoryNotFoundException("インストール先の外に利用可能なカレントディレクトリがありません");
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = SystemUiFontService.FamilyName,
            });

    internal static void RegisterActivationHandler(Action<ActivationRequest> handler) => Activations.Register(handler);

    internal static void StopAcceptingActivation() => Activations.Close();

    private static SecurityIdentifier CurrentUserSid
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User
                ?? throw new InvalidOperationException("現在のユーザーの SID を取得できません");
        }
    }

    private static NamedPipeServerStream CreateActivationServer() => CreateActivationServer(ActivationPipeName);

    internal static NamedPipeServerStream CreateActivationServer(string pipeName)
    {
        var user = CurrentUserSid;
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));

        var server = NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            inBufferSize: 0, outBufferSize: 16, security);
        TryAllowMediumIntegrityClients(server.SafePipeHandle);
        return server;
    }

    private static void TryAllowMediumIntegrityClients(SafePipeHandle handle)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                return;
            }

            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                    MediumIntegritySddl, SddlRevision1, out var descriptor, out _))
            {
                return;
            }

            try
            {
                if (GetSecurityDescriptorSacl(descriptor, out var present, out var sacl, out _) && present != 0)
                {
                    _ = SetSecurityInfo(
                        handle.DangerousGetHandle(), SeKernelObject, LabelSecurityInformation,
                        owner: 0, group: 0, dacl: 0, sacl);
                }
            }
            finally
            {
                _ = LocalFree(descriptor);
            }
        }
        catch (Exception ex)
        {
            Logger.LogException("起動通知パイプの整合性レベルを調整できませんでした", ex);
        }
    }

    internal static void EnsureActivationServerOwnedByCurrentUser(NamedPipeClientStream client)
    {
        var owner = client.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        if (owner is not SecurityIdentifier sid || sid != CurrentUserSid)
        {
            throw new UnauthorizedAccessException("起動通知パイプの所有者が現在のユーザーと一致しません");
        }
    }

    private static async Task ListenForActivationAsync()
    {
        var closing = Activations.Closing;
        while (!closing.IsCancellationRequested)
        {
            try
            {
                await using var server = CreateActivationServer();
                await server.WaitForConnectionAsync(closing);
                await ServeActivationAsync(server, Activations, ActivationUiWait);
            }
            catch (OperationCanceledException) when (closing.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Logger.LogException("既存ウィンドウの起動通知を受信できませんでした", ex);
                await Task.Delay(500);
            }
        }
    }

    internal static async Task ServeActivationAsync(
        NamedPipeServerStream server, ActivationInbox inbox, TimeSpan uiWait)
    {
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(inbox.Closing);
        readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(server, leaveOpen: true);
        var args = await ReadActivationArgumentsAsync(reader, readTimeout.Token);

        Logger.Log($"起動通知を受信しました: {(args.Length == 0 ? "(引数なし)" : string.Join(" | ", args))}");

        if (!await inbox.DeliverAsync(args, uiWait)) return;
        try
        {
            server.WriteByte(1);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
        }
    }

    internal static async Task<string[]> ReadActivationArgumentsAsync(
        StreamReader reader, CancellationToken cancellationToken)
    {
        var count = int.TryParse(await ReadActivationLineAsync(reader, 2, cancellationToken), out var parsed)
            ? Math.Clamp(parsed, 0, 32)
            : 0;
        var args = new string[count];
        for (var i = 0; i < count; i++)
        {
            args[i] = await ReadActivationLineAsync(
                reader, MaxActivationArgumentLength, cancellationToken) ?? string.Empty;
        }

        return args;
    }

    internal static async Task<string?> ReadActivationLineAsync(
        StreamReader reader, int maxLength, CancellationToken cancellationToken)
    {
        var result = new System.Text.StringBuilder(Math.Min(maxLength, 256));
        var buffer = new char[1];
        var pendingCarriageReturn = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                return result.Length == 0 && !pendingCarriageReturn ? null : result.ToString();
            }

            if (buffer[0] == '\n')
            {
                return result.ToString();
            }

            if (pendingCarriageReturn)
            {
                if (result.Length >= maxLength)
                {
                    throw new InvalidDataException($"起動引数が上限 {maxLength} 文字を超えています");
                }

                result.Append('\r');
                pendingCarriageReturn = false;
            }

            if (buffer[0] == '\r')
            {
                pendingCarriageReturn = true;
                continue;
            }

            if (result.Length >= maxLength)
            {
                throw new InvalidDataException($"起動引数が上限 {maxLength} 文字を超えています");
            }

            result.Append(buffer[0]);
        }
    }

    private static bool ForwardToExistingInstance(string[] args, Mutex instanceMutex)
    {
        Exception? failure = null;
        try
        {
            var elapsed = Stopwatch.StartNew();
            var result = ForwardActivation(
                IsSetupRunning,
                () => TryAcquireInstanceMutex(instanceMutex),
                instanceMutex.ReleaseMutex,
                () =>
                {
                    try
                    {
                        return TrySendActivation(ActivationPipeName, args, ActivationAckWait);
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException)
                    {
                        failure = ex;
                        return false;
                    }
                },
                () => elapsed.Elapsed >= ActivationForwardDeadline,
                () => Thread.Sleep(200));

            if (result is ActivationForwardResult.BecomeFirst) return true;
            if (result is ActivationForwardResult.Delivered) return false;
            failure ??= new IOException(result is ActivationForwardResult.SetupRunning
                ? "セットアップの実行中のため、起動通知を渡し直しません"
                : "起動通知の受領を期限内に確認できませんでした");
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        if (Directory.Exists(AppStoragePaths.LogsDirectory)) Logger.Initialize("KirihaForward");
        Logger.LogException("既存のKirihaへ起動通知を送信できませんでした", failure!);
        return false;
    }

    internal static ActivationForwardResult ForwardActivation(
        Func<bool> isSetupRunning,
        Func<bool> tryBecomeFirst,
        Action releaseFirst,
        Func<bool> trySend,
        Func<bool> isExpired,
        Action wait)
    {
        while (true)
        {
            if (isSetupRunning())
            {
                return trySend() ? ActivationForwardResult.Delivered : ActivationForwardResult.SetupRunning;
            }

            if (tryBecomeFirst())
            {
                if (!isSetupRunning()) return ActivationForwardResult.BecomeFirst;
                releaseFirst();
                return ActivationForwardResult.SetupRunning;
            }

            if (trySend()) return ActivationForwardResult.Delivered;
            if (isExpired()) return ActivationForwardResult.Expired;
            wait();
        }
    }

    private static bool IsSetupRunning() => IsMutexHeld("Local\\Kiriha.Setup");

    internal static bool IsMutexHeld(string name, int waitMilliseconds = 250)
    {
        using var setup = new Mutex(initiallyOwned: false, name);
        try
        {
            if (!setup.WaitOne(waitMilliseconds)) return true;
        }
        catch (AbandonedMutexException)
        {
        }

        setup.ReleaseMutex();
        return false;
    }

    internal static bool TrySendActivation(string pipeName, string[] args, TimeSpan ackWait)
    {
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var expectsAck = true;
        try
        {
            try
            {
                client.Connect(500);
            }
            catch (UnauthorizedAccessException)
            {
                client.Dispose();
                client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous);
                expectsAck = false;
                client.Connect(500);
            }

            EnsureActivationServerOwnedByCurrentUser(client);
            AllowExistingInstanceForeground(client.SafePipeHandle);
            var safeArgs = args.Take(32)
                .Where(arg => !arg.Contains('\n') && !arg.Contains('\r'))
                .ToArray();
            var message = string.Concat(safeArgs.Prepend(safeArgs.Length.ToString()).Select(line => line + Environment.NewLine));
            using (var writeTimeout = new CancellationTokenSource(ackWait))
            {
                try
                {
                    client.WriteAsync(System.Text.Encoding.UTF8.GetBytes(message), writeTimeout.Token).AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("起動通知を期限内に書き込めませんでした");
                }
            }

            if (!expectsAck) return true;

            using var timeout = new CancellationTokenSource(ackWait);
            try
            {
                return client.ReadAsync(new byte[1], timeout.Token).AsTask().GetAwaiter().GetResult() == 1;
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }
        finally
        {
            client.Dispose();
        }
    }

    private static string ToAbsoluteDirectoryArgument(string arg)
    {
        try
        {
            return WindowsPathIdentity.TryNormalizeShellPath(arg, out var full) ? full : arg;
        }
        catch
        {
            return arg;
        }
    }

    private static void AllowExistingInstanceForeground(SafePipeHandle pipe)
    {
        if (GetNamedPipeServerProcessId(pipe, out var serverProcessId))
        {
            _ = AllowSetForegroundWindow((int)serverProcessId);
            return;
        }

        var current = Environment.ProcessId;
        var session = GetCurrentSessionId();
        var processes = Process.GetProcessesByName("Kiriha");
        try
        {
            var existing = processes.FirstOrDefault(p => p.Id != current && p.SessionId == session);
            if (existing is not null) _ = AllowSetForegroundWindow(existing.Id);
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static void TrySetCurrentProcessAppUserModelId()
    {
        try { _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId); }
        catch { }
    }

    private static void MigrateLegacyStartMenuShortcut()
    {
        try
        {
            var programsDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                "Programs");
            var legacyDirectory = Path.Combine(programsDirectory, LegacyStartMenuFolderName);
            var legacyShortcut = Path.Combine(legacyDirectory, "Kiriha.lnk");
            if (!File.Exists(legacyShortcut)) return;

            var rootShortcut = Path.Combine(programsDirectory, "Kiriha.lnk");
            if (File.Exists(rootShortcut))
            {
                File.Delete(legacyShortcut);
            }
            else
            {
                File.Move(legacyShortcut, rootShortcut);
            }

            if (!Directory.EnumerateFileSystemEntries(legacyDirectory).Any())
            {
                Directory.Delete(legacyDirectory);
            }
        }
        catch
        {
        }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
        StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor, uint stringSdRevision, out nint securityDescriptor, out uint securityDescriptorSize);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSecurityDescriptorSacl(
        nint securityDescriptor, out int saclPresent, out nint sacl, out int saclDefaulted);

    [LibraryImport("advapi32.dll")]
    private static partial uint SetSecurityInfo(
        nint handle, int objectType, uint securityInfo, nint owner, nint group, nint dacl, nint sacl);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}

internal enum ActivationForwardResult
{
    Delivered,
    BecomeFirst,
    SetupRunning,
    Expired,
}

internal sealed class ActivationRequest(string[] args, CancellationToken closing)
{
    private const int Waiting = 0;
    private const int Running = 1;
    private const int Abandoned = 2;

    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _state;

    public string[] Args => args;

    public Task Started => _started.Task;

    public bool TryStart()
    {
        if (closing.IsCancellationRequested
            || Interlocked.CompareExchange(ref _state, Running, Waiting) != Waiting) return false;
        _started.TrySetResult();
        return true;
    }

    public bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Waiting) == Waiting;
}

internal sealed class ActivationInbox
{
    internal const int MaxPending = 64;

    private readonly Lock _gate = new();
    private readonly List<string[]> _pending = [];
    private readonly CancellationTokenSource _closing = new();
    private Action<ActivationRequest>? _handler;
    private bool _paused;

    public CancellationToken Closing => _closing.Token;

    public void Register(Action<ActivationRequest> handler)
    {
        string[][] pending;
        lock (_gate)
        {
            _handler = handler;
            pending = [.. _pending];
            _pending.Clear();
        }

        foreach (var args in pending)
        {
            handler(new ActivationRequest(args, Closing));
        }
    }

    public string[] PauseAndGetPending()
    {
        lock (_gate)
        {
            _paused = true;
            return [.. _pending.SelectMany(args => args)];
        }
    }

    public void Resume()
    {
        lock (_gate) _paused = false;
    }

    public async Task<bool> DeliverAsync(string[] args, TimeSpan uiWait)
    {
        Action<ActivationRequest>? handler;
        lock (_gate)
        {
            if (_paused || Closing.IsCancellationRequested) return false;
            handler = _handler;
            if (handler is null)
            {
                if (_pending.Count >= MaxPending)
                {
                    Logger.Log($"起動要求の保留が上限 {MaxPending} 件に達したため受け付けません", LogLevel.Warning);
                    return false;
                }

                _pending.Add(args);
                return true;
            }
        }

        var request = new ActivationRequest(args, Closing);
        handler(request);
        try
        {
            await request.Started.WaitAsync(uiWait, Closing);
            return true;
        }
        catch (TimeoutException)
        {
            return true;
        }
        catch (OperationCanceledException)
        {
            return !request.TryAbandon();
        }
    }

    public void Close() => _closing.Cancel();
}
