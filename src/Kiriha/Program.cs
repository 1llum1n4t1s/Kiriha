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

    /// <summary>受信側が UI の処理開始を待つ上限。超えたら UI が忙しいだけとみなして受領を返す。</summary>
    private static readonly TimeSpan ActivationUiWait = TimeSpan.FromSeconds(2);

    /// <summary>送信側が受領を待つ上限。受信側の <see cref="ActivationUiWait"/> より長くする。</summary>
    private static readonly TimeSpan ActivationAckWait = TimeSpan.FromSeconds(5);

    /// <summary>終了中の Kiriha がいるときなどに、送信側が起動要求を渡し直し続ける期限。</summary>
    private static readonly TimeSpan ActivationForwardDeadline = TimeSpan.FromSeconds(30);

    /// <summary>移行時の再起動へ渡す引数の長さの上限。Windows のコマンドライン上限（32767 文字）から
    /// 実行ファイルのパスと専用オプションの分を引いた値。</summary>
    internal const int MaxRestartArgumentsLength = 32767 - 2048;

    /// <summary>Windows の拡張パス上限を超える入力を起動通知へ保持しない。</summary>
    private const int MaxActivationArgumentLength = 32767;

    private const string MediumIntegritySddl = "S:(ML;;NW;;;ME)";
    private const uint SddlRevision1 = 1;
    private const int SeKernelObject = 6;
    private const uint LabelSecurityInformation = 0x00000010;

    /// <summary>起動引数（フォルダーパスを渡すとそのフォルダーをタブで開く）。</summary>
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

    /// <summary>引用符を付けて 1 本のコマンドラインにしても <paramref name="maxLength"/> に収まる先頭からの引数を返す。</summary>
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

    /// <summary>
    /// Local\ の Mutex と同じく、起動通知も Windows セッション単位に隔離する。
    /// 名前付きパイプ自体には Local\ 名前空間がないため、セッション ID を名前へ含める。
    /// </summary>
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

    /// <summary>
    /// 関連付けアプリなど、Kiriha が起動した子プロセスへ Velopack の <c>current</c> を
    /// カレントディレクトリとして継承させない。
    ///
    /// Windows では子プロセスがこのディレクトリを保持したまま生存すると、Kiriha 自身が終了しても
    /// Velopack が <c>current</c> を退避できず、更新後に旧版が再起動して更新通知を繰り返す。
    /// Velopack のフック処理中は既定の配置を維持し、通常起動へ戻った直後にだけ移動する。
    /// </summary>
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

    /// <summary>
    /// 既定フォントは OS の UI フォント（日本語環境なら游ゴシック UI）にする。
    /// <c>WithInterFont</c> だけだと欧文フォントの Inter が全体の既定になり、日本語だけが
    /// フォールバックで別フォントになるうえ、区切りの U+005C が `\` の字形で描かれて
    /// エクスプローラー（`¥`）と食い違う。Inter は埋め込みのまま最後のフォールバックに残す。
    /// </summary>
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = SystemUiFontService.FamilyName,
            });

    /// <summary>起動要求のハンドラを登録する。ハンドラは UI へ Post し、UI 側は
    /// <see cref="ActivationRequest.TryStart"/> が true のときだけ処理する。</summary>
    internal static void RegisterActivationHandler(Action<ActivationRequest> handler) => Activations.Register(handler);

    /// <summary>終了処理の最初で呼ぶ。以後の要求と未実行の要求には受領を返さず、送信側に渡し直させる。</summary>
    internal static void StopAcceptingActivation() => Activations.Close();

    /// <summary>
    /// 起動通知パイプの所有者・アクセス許可に使う SID。
    ///
    /// <see cref="WindowsIdentity.User"/> を使う（<see cref="WindowsIdentity.Owner"/> ではない）。
    /// 昇格したプロセスのトークンは Owner が <c>BUILTIN\Administrators</c>（S-1-5-32-544）になり、
    /// 同じユーザーでも非昇格プロセスと値が食い違う（実測: Windows 11 / .NET 10）。
    /// <see cref="PipeOptions.CurrentUserOnly"/> はこの Owner で照合するため、
    /// タスクマネージャー（マニフェストに <c>autoElevate=true</c> があり管理者では昇格して動く）や
    /// 管理者権限の Visual Studio から「このフォルダを開く」で起動された Kiriha は、
    /// 常駐中の Kiriha へパスを渡せず「フォルダーが開かない」まま終了していた。
    /// User SID は昇格の有無で変わらないので、こちらを唯一の判定材料にする。
    /// </summary>
    private static SecurityIdentifier CurrentUserSid
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User
                ?? throw new InvalidOperationException("現在のユーザーの SID を取得できません");
        }
    }

    /// <summary>
    /// 起動通知の待受パイプを作る。<see cref="PipeOptions.CurrentUserOnly"/> は使わず、
    /// 同じ保護（同一ユーザー以外は読み書きできない）を User SID の ACL で自前に用意する
    /// （理由は <see cref="CurrentUserSid"/> 参照）。
    /// </summary>
    private static NamedPipeServerStream CreateActivationServer() => CreateActivationServer(ActivationPipeName);

    /// <summary>本体。テストが実行中の Kiriha と衝突しないパイプ名で同じ設定を検証できるよう名前を受け取る。</summary>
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

    /// <summary>
    /// Kiriha 自身が昇格して常駐しているときに、非昇格プロセスからの起動通知も受け取れるようにする。
    ///
    /// 昇格プロセスが作ったカーネルオブジェクトには「高」の整合性ラベルが付き、Windows の
    /// no-write-up により中程度のプロセス（＝通常のエクスプローラーやアプリ）は書き込めない。
    /// ACL を User SID にしても、このラベルが残る限り逆向き（昇格 Kiriha ← 非昇格の呼び出し元）は塞がる。
    /// パイプで受け取るのは開くフォルダーのパスだけなので、ラベルを「中」まで下げて通す。
    /// 低整合性（ブラウザーのサンドボックス等）からは引き続き書き込めない。
    /// 非昇格時は既定のラベルのままでよいので何もしない。
    /// </summary>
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

    /// <summary>
    /// 接続先が本当に同じユーザーの Kiriha か確かめる（<see cref="PipeOptions.CurrentUserOnly"/> の代替）。
    /// 別ユーザーが同名パイプを先に作って起動引数を横取りするのを防ぐ。
    /// </summary>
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

    /// <summary>接続済みの 1 件を読み、受け付けられたら受領の 1 バイトを返す。</summary>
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

    /// <summary>引数の件数（1 行目、0〜32 件へ丸める）と、その件数ぶんの引数行を読む。件数が数値でなければ 0 件とする。</summary>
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

    /// <summary>改行までを上限付きで読む。同一ユーザーの異常なクライアントが巨大な1行で
    /// <see cref="StreamReader"/> のバッファを際限なく増やさないため、超過時は接続を破棄する。</summary>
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

    /// <summary>既存の Kiriha へ起動要求を渡す。相手が終了して単一起動を引き継いだときは true。</summary>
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

    /// <summary>
    /// 受領されるか、単一起動を引き継げるまで繰り返す。Setup の実行中は、Setup がこのプロセスの終了と
    /// 単一起動 mutex を待つので、1 回だけ送って終える（mutex は取らない）。
    /// </summary>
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

    /// <summary>
    /// 起動要求を 1 回送る。受領が返るか、返事を待つ時間が切れたら（届いたが相手が忙しい）true。
    /// 受領なしで切断されたら false。
    /// </summary>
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

    /// <summary>
    /// 相対パスの引数を、送信側の作業ディレクトリを基準に絶対パスへ直す。
    ///
    /// 受け取った側は自分の作業ディレクトリで <c>Path.GetFullPath</c> を掛けるため、そのまま送ると
    /// 「<c>kiriha .</c>」のような相対指定が既存インスタンスの
    /// 作業ディレクトリとして解決され、別のフォルダーが開くか何も開かない。
    /// ファイルシステムへの実在確認は切断中のネットワークでブロックするため、文字列として
    /// 正規化できるものだけを変換し、実在確認は受信側タブの非同期列挙へ任せる。
    /// </summary>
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

    /// <summary>
    /// 接続先のプロセスへ前面化を許可する。接続先の PID を取れないときだけ、
    /// 同じ Windows セッションの Kiriha をプロセス名で探す。
    /// </summary>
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

/// <summary>受け付けた起動要求 1 件。受領を返すかと UI が実行するかを、先に決まった側にそろえる。</summary>
internal sealed class ActivationRequest(string[] args, CancellationToken closing)
{
    private const int Waiting = 0;
    private const int Running = 1;
    private const int Abandoned = 2;

    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _state;

    public string[] Args => args;

    public Task Started => _started.Task;

    /// <summary>UI が処理を始めるときに呼ぶ。終了中か取り下げ済みなら false。</summary>
    public bool TryStart()
    {
        if (closing.IsCancellationRequested
            || Interlocked.CompareExchange(ref _state, Running, Waiting) != Waiting) return false;
        _started.TrySetResult();
        return true;
    }

    /// <summary>未実行のまま取り下げる。UI が先に始めていたら false。</summary>
    public bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Waiting) == Waiting;
}

/// <summary>
/// 起動要求の受け渡し。UI がハンドラを登録する前の要求は到着順に貯め、登録時にまとめて配送する。
/// ハンドラ登録と受信の check-then-act は同じロックに入れ、起動直後の競合で要求が消えないようにする。
/// </summary>
internal sealed class ActivationInbox
{
    /// <summary>ハンドラが登録されないまま貯まり続けないようにする上限。</summary>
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

    /// <summary>保留分を再起動の引数として返す。以後の要求は引き継げないので、<see cref="Resume"/> まで受領を返さない。</summary>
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

    /// <summary>
    /// 要求を UI へ渡すか保留に積む。受領を返してよければ true。終了中と、保留が上限のときは false
    /// （送信側が渡し直す）。
    /// </summary>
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

    /// <summary>受付を止める。待受と、UI の実行を待っている要求の両方を打ち切る。</summary>
    public void Close() => _closing.Cancel();
}
