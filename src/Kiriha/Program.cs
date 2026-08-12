using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Kiriha.Services;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Velopack;

namespace Kiriha;

internal static partial class Program
{
    private const string InstanceMutexName = "Local\\Kiriha.SingleInstance";
    private const string ActivationPipeName = "Kiriha.Activate";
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

    /// <summary>起動引数（フォルダーパスを渡すとそのフォルダーをタブで開く）。</summary>
    public static string[] StartupArgs { get; private set; } = [];

    [STAThread]
    public static void Main(string[] args)
    {
        TrySetCurrentProcessAppUserModelId();

        StartupArgs = args;
        Logger.Initialize();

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
            .OnAfterInstallFastCallback(_ => MigrateLegacyStartMenuShortcut())
            .OnAfterUpdateFastCallback(_ => MigrateLegacyStartMenuShortcut())
            .OnBeforeUninstallFastCallback(_ =>
            {
                // アンインストール後に削除済み EXE への参照を残さないよう、
                // Kiriha が HKCU に追加した Windows 統合を同期的に解除する。
                WindowsIntegrationService.SetStartupEnabled(false);
                WindowsIntegrationService.SetExplorerMenuEnabled(false);
                WindowsIntegrationService.SetDefaultFolderAppEnabled(false);
            })
            .Run();

        // v1.0.10以前のStartMenu指定で作られたショートカットを、現在のStartMenuRootへ移す。
        // 通常起動時にも補正し、旧版からの更新経路や既に更新済みの環境を取りこぼさない。
        MigrateLegacyStartMenuShortcut();

        using var instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            AllowExistingInstanceForeground();
            SignalExistingInstance(args);
            return;
        }

        _ = Task.Run(ListenForActivationAsync);

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Logger.LogException("アプリケーション起動エラー", ex);
            throw;
        }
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

    private static async Task ListenForActivationAsync()
    {
        while (true)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    ActivationPipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync();
                // 接続後に書き込まないクライアントが待受を占有しないよう、読み取り全体に上限時間を設ける
                // （正規クライアントは接続直後に AutoFlush で一括送信するため通常は瞬時に完了する）
                using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var reader = new StreamReader(server, leaveOpen: true);
                var count = int.TryParse(await ReadActivationLineAsync(reader, 2, readTimeout.Token), out var parsed)
                    ? Math.Clamp(parsed, 0, 32)
                    : 0;
                var args = new string[count];
                for (var i = 0; i < count; i++)
                {
                    args[i] = await ReadActivationLineAsync(
                        reader, MaxActivationArgumentLength, readTimeout.Token) ?? string.Empty;
                }

                Action<string[]>? handler;
                lock (ActivationGate)
                {
                    handler = _activationHandler;
                    // ハンドラ未登録なら保留に積む（登録側が同じロック下で拾う）。
                    if (handler is null && PendingActivationArgs.Count < MaxPendingActivations)
                    {
                        PendingActivationArgs.Add(args);
                    }
                }

                handler?.Invoke(args);
            }
            catch (Exception ex)
            {
                Logger.LogException("既存ウィンドウの起動通知を受信できませんでした", ex);
                await Task.Delay(500);
            }
        }
    }

    /// <summary>改行までを上限付きで読む。同一ユーザーの異常なクライアントが巨大な1行で
    /// <see cref="StreamReader"/> のバッファを際限なく増やさないため、超過時は接続を破棄する。</summary>
    internal static async Task<string?> ReadActivationLineAsync(
        StreamReader reader, int maxLength, CancellationToken cancellationToken)
    {
        var result = new System.Text.StringBuilder(Math.Min(maxLength, 256));
        var buffer = new char[1];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                return result.Length == 0 ? null : result.ToString().TrimEnd('\r');
            }

            if (buffer[0] == '\n')
            {
                return result.ToString().TrimEnd('\r');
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
                ".", ActivationPipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(1500);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            var safeArgs = args.Take(32)
                .Where(arg => !arg.Contains('\n') && !arg.Contains('\r'))
                .Select(ToAbsoluteDirectoryArgument)
                .ToArray();
            writer.WriteLine(safeArgs.Length);
            foreach (var arg in safeArgs) writer.WriteLine(arg);
        }
        catch (Exception ex)
        {
            Logger.LogException("既存のKirihaへ起動通知を送信できませんでした", ex);
        }
    }

    /// <summary>
    /// 相対パスの引数を、送信側の作業ディレクトリを基準に絶対パスへ直す。
    ///
    /// 受け取った側は自分の作業ディレクトリで <c>Path.GetFullPath</c> を掛けるため、そのまま送ると
    /// 「<c>kiriha .</c>」のような相対指定が既存インスタンスの
    /// 作業ディレクトリ（通常はインストール先）として解決され、別のフォルダーが開くか何も開かない。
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
}
