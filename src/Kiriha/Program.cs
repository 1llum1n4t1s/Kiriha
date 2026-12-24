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
    // 起動通知の受け渡しを保護するロック。ハンドラ登録とパイプ受信の check-then-act を同一
    // クリティカルセクションに入れ、起動直後の競合で通知が消失する（lost-wakeup）のを防ぐ。
    private static readonly Lock ActivationGate = new();
    private static Action<string[]>? _activationHandler;
    /// <summary>
    /// UI がハンドラを登録する前に届いた起動要求。単一のフィールドへ上書きしていたときは、
    /// 登録前に 2 つ目以降の起動が来ると先着の引数が捨てられ、そのフォルダーが開かなかった。
    /// 到着順に貯めて、登録時にまとめて配送する。
    /// </summary>
    private static readonly List<string[]> PendingActivationArgs = [];

    /// <summary>ハンドラが登録されないまま貯まり続けないよう上限を設ける（受信側の引数上限と同じ考え方）。</summary>
    private const int MaxPendingActivations = 8;

    /// <summary>Windows の拡張パス上限を超える入力を起動通知へ保持しない。</summary>
    private const int MaxActivationArgumentLength = 32767;

    // 起動通知パイプの整合性ラベルを「中」へ下げるための定数（TryAllowMediumIntegrityClients 参照）。
    // ML = mandatory label / NW = no-write-up / ME = medium mandatory level。
    private const string MediumIntegritySddl = "S:(ML;;NW;;;ME)";
    private const uint SddlRevision1 = 1;
    private const int SeKernelObject = 6;
    private const uint LabelSecurityInformation = 0x00000010;

    /// <summary>起動引数（フォルダーパスを渡すとそのフォルダーをタブで開く）。</summary>
    public static string[] StartupArgs { get; private set; } = [];

    internal static string[] MigrationRestartArguments()
    {
        lock (ActivationGate) return [.. StartupArgs, .. PendingActivationArgs.SelectMany(args => args)];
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

        // グローバルな未処理例外をログに残す（多重防御）。async void ハンドラや fire-and-forget な
        // Task で発生した例外は Main の try/catch には届かないため、ここで捕捉しないとユーザーの手元での
        // クラッシュがログに残らず原因追跡が不能になる（Lhamiel と同方針）。
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) Logger.LogException("致命的なエラー（AppDomain）", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Logger.LogException("未観測のタスク例外", e.Exception);
            e.SetObserved();
        };

        // Velopack のブートストラップ（インストール / 更新 / アンインストール時のフック処理）。
        // 更新適用直後の再起動などはここで処理され、通常起動時はそのまま通過する。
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
                // アンインストール後に削除済み EXE への参照を残さないよう、
                // Kiriha が HKCU に追加した Windows 統合を同期的に解除する。
                WindowsIntegrationService.SetStartupEnabled(false);
                WindowsIntegrationService.DisableShellIntegration();
            })
            .Run();

        // Velopack のフック引数には触れず、通常起動のパスだけを起動元の作業ディレクトリで確定する。
        // 初回起動と既存プロセスへの転送で、同じ絶対パスを使う。
        args = args.Select(ToAbsoluteDirectoryArgument).ToArray();
        StartupArgs = args;
        MoveCurrentDirectoryOutsideInstallTree();

        try
        {
            WaitForSetup();
        }
        catch (Exception ex)
        {
            StartupErrorReporter.Show("Text.Setup.Failed", ex);
            Environment.ExitCode = 1;
            return;
        }

        // v1.0.10以前のStartMenu指定で作られたショートカットを、現在のStartMenuRootへ移す。
        // 通常起動時にも補正し、旧版からの更新経路や既に更新済みの環境を取りこぼさない。
        MigrateLegacyStartMenuShortcut();

        using var instanceMutex = new Mutex(initiallyOwned: false, InstanceMutexName);
        var isFirstInstance = TryAcquireInstanceMutex(instanceMutex);
        if (!isFirstInstance)
        {
            AllowExistingInstanceForeground();
            SignalExistingInstance(args);
            return;
        }

        // 旧版が生存している間に不完全な状態を移さない。失敗時は設定読込みやログ作成へ進まない。
        try
        {
            AppStoragePaths.Initialize();
        }
        catch (Exception ex)
        {
            StartupErrorReporter.Show("Text.StorageMigration.Failed", ex);
            Environment.ExitCode = 1;
            return;
        }
        Logger.Initialize();
        // 自動更新で複数の版の記録が同じファイルに並ぶため、どの版と環境の記録かを残す。
        Logger.Log($"Kiriha {typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "?"} を起動しました（{RuntimeInformation.OSDescription}、{RuntimeInformation.ProcessArchitecture}、UI言語 {System.Globalization.CultureInfo.CurrentUICulture.Name}）");

        _ = Task.Run(ListenForActivationAsync);

        // ファイル操作やML処理を開始できる画面を作る前に引き継ぎ、移行中の強制終了を避ける。
        // Setupはこのプロセスの終了と単一起動mutexの解放を待ってから移動する。
        if (AutomaticStorageMigration.TryStartAsync(CancellationToken.None).GetAwaiter().GetResult()) return;

        try
        {
            var exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            // この行が無いまま次の起動が記録されていれば、強制終了かクラッシュと分かる。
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
        if (!acquired) throw new TimeoutException("実行中の Kiriha Setup の完了を確認できませんでした。");
        setup.ReleaseMutex();
    }

    internal static bool TryAcquireInstanceMutex(Mutex mutex)
    {
        // Setup 終了後にも転送中の旧プロセスがハンドルを持ち得るため、作成有無ではなく所有権で判定する。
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
            // 起動自体は継続する。失敗時は更新を妨げる可能性が残るため、原因をログへ残す。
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
                // FontFallbacks は使わない。公式ドキュメントいわく「コードポイントの照合時に何より先に
                // 適用される」ため、ここに欧文フォントを並べると ASCII が全部そちらへ取られ、
                // 既定フォントを指定した意味が消える（実測: 先頭に Segoe UI を置くと `\` の字形に戻った）。
                // OS のフォントに無い字は、プラットフォームのフォントフォールバックが拾う。
            });

    public static void RegisterActivationHandler(Action<string[]> handler)
    {
        string[][] pending;
        lock (ActivationGate)
        {
            _activationHandler = handler;
            pending = [.. PendingActivationArgs];
            PendingActivationArgs.Clear();
        }

        // 保留中の起動要求があればロック外で処理する（ハンドラは UI へ Post するだけなので短時間）。
        foreach (var args in pending)
        {
            handler(args);
        }
    }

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
            pipeName, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            inBufferSize: 0, outBufferSize: 0, security);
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
            // ラベル調整に失敗しても、同じ整合性レベルからの起動通知は従来どおり受け取れる。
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
        while (true)
        {
            try
            {
                await using var server = CreateActivationServer();
                await server.WaitForConnectionAsync();
                // 接続後に書き込まないクライアントが待受を占有しないよう、読み取り全体に上限時間を設ける
                // （正規クライアントは接続直後に AutoFlush で一括送信するため通常は瞬時に完了する）
                using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var reader = new StreamReader(server, leaveOpen: true);
                var args = await ReadActivationArgumentsAsync(reader, readTimeout.Token);

                Logger.Log($"起動通知を受信しました: {(args.Length == 0 ? "(引数なし)" : string.Join(" | ", args))}");

                DispatchActivation(args);
            }
            catch (Exception ex)
            {
                Logger.LogException("既存ウィンドウの起動通知を受信できませんでした", ex);
                await Task.Delay(500);
            }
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

    /// <summary>登録済みのハンドラへ渡す。未登録なら保留に積む（登録側が同じロック下で拾う）。</summary>
    internal static void DispatchActivation(string[] args)
    {
        Action<string[]>? handler;
        lock (ActivationGate)
        {
            handler = _activationHandler;
            if (handler is null && PendingActivationArgs.Count < MaxPendingActivations)
            {
                PendingActivationArgs.Add(args);
            }
        }

        handler?.Invoke(args);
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

            // CRLF の CR は内容長に数えない。後続が改行以外なら行内文字として上限を適用する。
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

    private static void SignalExistingInstance(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".", ActivationPipeName, PipeDirection.Out, PipeOptions.None);
            client.Connect(1500);
            EnsureActivationServerOwnedByCurrentUser(client);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            var safeArgs = args.Take(32)
                .Where(arg => !arg.Contains('\n') && !arg.Contains('\r'))
                .ToArray();
            writer.WriteLine(safeArgs.Length);
            foreach (var arg in safeArgs) writer.WriteLine(arg);
            Logger.Log($"既存の Kiriha へ起動通知を送信しました: {safeArgs.Length} 件");
        }
        catch (Exception ex)
        {
            // 転送だけの起動はログの初期化より前に終わる。成功は受信側が記録するので、失敗のときだけ用意する。
            // 旧版からのデータ移行を妨げないよう、保存先がまだ無ければ作らない。
            if (Directory.Exists(AppStoragePaths.LogsDirectory)) Logger.Initialize("KirihaForward");
            Logger.LogException("既存のKirihaへ起動通知を送信できませんでした", ex);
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
            // "C:" のようなドライブ相対表記はここで直しておく。GetFullPath だけだと送信側プロセスの
            // カレントディレクトリになり、受け取った側はエクスプローラーと違う場所を開いてしまう。
            return WindowsPathIdentity.TryNormalizeShellPath(arg, out var full) ? full : arg;
        }
        catch
        {
            // パスとして不正な引数（将来のオプション等）はそのまま渡す
            return arg;
        }
    }

    private static void AllowExistingInstanceForeground()
    {
        var current = Environment.ProcessId;
        var processes = Process.GetProcessesByName("Kiriha");
        try
        {
            var existing = processes.FirstOrDefault(p => p.Id != current);
            if (existing is not null) AllowSetForegroundWindow(existing.Id);
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static void TrySetCurrentProcessAppUserModelId()
    {
        try { _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId); }
        catch { /* シェル連携の失敗だけで起動を止めない */ }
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

            // 同じ発行者フォルダーに別アプリが残っている場合は、そのフォルダーを維持する。
            if (!Directory.EnumerateFileSystemEntries(legacyDirectory).Any())
            {
                Directory.Delete(legacyDirectory);
            }
        }
        catch
        {
            // スタートメニューの補正失敗だけでインストール・更新・通常起動を止めない。
        }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);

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
