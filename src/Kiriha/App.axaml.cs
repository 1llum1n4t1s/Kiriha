using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Kiriha.ViewModels;
using Kiriha.Views;

namespace Kiriha;

public partial class App : Application
{
    /// <summary>起動時チェックに加えて定期的に更新を確認する間隔（スリープ運用等で
    /// アプリを何日も再起動しないユーザーが更新を取りこぼさないようにする）。</summary>
    private static readonly TimeSpan PeriodicUpdateCheckInterval = TimeSpan.FromHours(6);

    /// <summary>フィールドで保持して GC されないようにする（ローカル変数のままだと理論上回収されうる）。</summary>
    private DispatcherTimer? _periodicUpdateCheckTimer;

    /// <summary>Steam が既定フォルダーアプリを迂回して開くスクリーンショットフォルダーを監視する。</summary>
    private Services.SteamScreenshotExplorerBridge? _steamScreenshotExplorerBridge;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // App.axaml の TopLevel スタイルが参照する既定フォント。OS の UI フォント名は実行時にしか
        // 分からないので、XAML 側は DynamicResource で受け、ここで実際の値を入れる。
        Resources["AppFontFamily"] = new Avalonia.Media.FontFamily(Services.SystemUiFontService.FamilyName);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // UI スレッドの async void ハンドラで漏れた例外は既定ではプロセスを落とす。ログに残した上で
        // 続行扱いにし、単発の操作失敗でアプリ全体が落ちないようにする（AppDomain 側と合わせて多重防御）。
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Services.Logger.LogException("UI スレッドの未処理例外", e.Exception);
            e.Handled = true;
        };

        // アイコン解決のテーマ判定を UI スレッドで取り込む。ファイル列挙はバックグラウンドで走るため、
        // ここで拾っておかないと列挙側が Avalonia のプロパティを別スレッドから読んで例外になる。
        Services.MaterialIconService.AttachThemeWatch();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = new MainWindowViewModel();
            Services.ThemeService.Initialize(this, viewModel.OptUseAcrylicBackground);
            var mainWindow = new MainWindow { DataContext = viewModel };
            mainWindow.ApplySavedWindowPlacementBeforeShow();
            desktop.MainWindow = mainWindow;
            Program.RegisterActivationHandler(args => Dispatcher.UIThread.Post(() =>
            {
                viewModel.OpenShellPaths(args);
                mainWindow.RestoreFromTray();
            }));

            SetupTrayIcon(mainWindow, viewModel, desktop);

            void UpdateSteamScreenshotExplorerBridge()
            {
                if (viewModel.OptDefaultFolderApp)
                {
                    _steamScreenshotExplorerBridge ??= new Services.SteamScreenshotExplorerBridge(path =>
                        Dispatcher.UIThread.Post(() =>
                        {
                            viewModel.OpenShellPaths([path]);
                            mainWindow.RestoreFromTray();
                        }));
                    return;
                }

                _steamScreenshotExplorerBridge?.Dispose();
                _steamScreenshotExplorerBridge = null;
            }

            UpdateSteamScreenshotExplorerBridge();
            PropertyChangedEventHandler onViewModelPropertyChanged = (_, e) =>
            {
                if (e.PropertyName == nameof(MainWindowViewModel.OptDefaultFolderApp))
                {
                    UpdateSteamScreenshotExplorerBridge();
                }
            };
            viewModel.PropertyChanged += onViewModelPropertyChanged;

            // プロセス終了時にフォルダー別表示設定の遅延保存タイマーを止め、保留分を書き切る。
            // 終了確認でキャンセルされた場合には破棄しない。実際のプロセス終了時に保存する。
            desktop.Exit += (_, _) =>
            {
                viewModel.PropertyChanged -= onViewModelPropertyChanged;
                _steamScreenshotExplorerBridge?.Dispose();
                _steamScreenshotExplorerBridge = null;
                viewModel.Shutdown();
            };

            // Opened はトレイ格納からの Show() 復元でも再発火するため、起動時1回だけ行うべき
            // 更新チェック・トレイ格納開始は購読解除して多重実行を防ぐ（Lhamiel と同方式）。
            EventHandler? onFirstOpened = null;
            onFirstOpened = (_, _) =>
            {
                mainWindow.Opened -= onFirstOpened;

                // 右クリックメニューの先読み。プロセス内で最初の QueryContextMenu だけ
                // 「ターミナルで開く」等の Windows 11 系ハンドラーが抜けるため、ユーザーが
                // 実際に右クリックする前に捨て呼び出しを済ませておく（詳細は WarmUp のコメント）。
                Services.ShellMenuSession.WarmUp();

                // 「新規ファイル作成」の一覧に出す、この PC の ShellNew 登録の走査。レジストリを大量に読むため
                // UI スレッドでは行わず背景で始める（メニューは手元の結果で即表示し、古ければ開くたびに再走査する）。
                viewModel.NewFileCatalog.StartRefresh();

                // 右クリックメニューと既定フォルダーアプリの登録が崩れていれば直す。
                // メニュー名の解決に Application.Resources を使うため、言語が確定するこの時点で行う
                // （崩れていなければレジストリを読むだけで何も書かない）。
                Services.WindowsIntegrationService.RepairShellRegistration();

                // 「起動時にタスクトレイに格納する」ON: 開いた直後に隠す（Discord 相当）。
                // 引数の実在確認は切断中ネットワークで UI を止めるため行わない。
                // 引数が1つでもあれば、利用者がウィンドウを開く意図で起動したものとして扱う。
                var startingMinimizedToTray = viewModel.OptStartMinimizedToTray && Program.StartupArgs.Length == 0;
                if (startingMinimizedToTray)
                {
                    mainWindow.Hide();
                }

                // 更新ダイアログは非表示ウィンドウをオーナーにすると ShowDialog が例外になるため、
                // トレイ格納起動時は owner を渡さず（ライブラリ側が独立ウィンドウとして表示する）。
                // 「Windows スタートアップ + 起動時トレイ格納」の組み合わせは実質“常駐専用”の使い方であり、
                // ここで自動チェック自体を丸ごとスキップすると、ユーザーが手動でアプリを再起動しない限り
                // 永久に更新が来なくなる（実際に報告された不具合）。owner なしでも更新が見つかった時だけ
                // ダイアログが独立して表示されるので、チェック自体は常に行う。
                if (viewModel.Settings.CheckUpdatesOnStartup)
                {
                    Services.UpdateService.Check4Update(
                        startingMinimizedToTray ? null : mainWindow, viewModel.Settings, manually: false);
                }

                // 起動時チェックだけだと、スリープ運用等でアプリを何日も再起動しないユーザーは
                // それ以降ずっと更新を取りこぼす。長時間起動しっぱなしのセッションでも定期的に
                // 再チェックする（mainWindow がトレイ格納で非表示中なら、同じ理由で owner を渡さない）。
                // 設定は起動後にも切り替えられるので、タイマーは常に動かして実行のたびに見る。
                _periodicUpdateCheckTimer = new DispatcherTimer { Interval = PeriodicUpdateCheckInterval };
                _periodicUpdateCheckTimer.Tick += (_, _) =>
                {
                    if (!viewModel.Settings.CheckUpdatesOnStartup) return;
                    Services.UpdateService.Check4Update(
                        mainWindow.IsVisible ? mainWindow : null, viewModel.Settings, manually: false);
                };
                _periodicUpdateCheckTimer.Start();
            };
            mainWindow.Opened += onFirstOpened;
        }
        else
        {
            Services.ThemeService.Initialize(this, acrylicEnabled: false);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>タスクトレイアイコンを構築する。表示条件は「最小化時にトレイへ格納」「起動時にトレイへ格納」の
    /// いずれかが ON（アプリ起動中は常時表示、Discord 相当）。</summary>
    private void SetupTrayIcon(MainWindow mainWindow, MainWindowViewModel viewModel, IClassicDesktopStyleApplicationLifetime desktop)
    {
        using var iconStream = AssetLoader.Open(new Uri("avares://Kiriha/icon/app_icon.png"));
        var trayIcon = new TrayIcon
        {
            Icon = new WindowIcon(iconStream),
            ToolTipText = "Kiriha",
            IsVisible = false,
        };

        var openItem = new NativeMenuItem(Services.LocalizationService.Text("Text.Tray.Open"));
        openItem.Click += (_, _) => mainWindow.RestoreFromTray();
        var exitItem = new NativeMenuItem(Services.LocalizationService.Text("Text.Tray.Exit"));
        exitItem.Click += (_, _) =>
        {
            if (Services.GalleryMlService.IsProcessing && !mainWindow.IsVisible) mainWindow.RestoreFromTray();
            mainWindow.Close();
        };

        var menu = new NativeMenu();
        menu.Items.Add(openItem);
        menu.Items.Add(exitItem);
        trayIcon.Menu = menu;
        trayIcon.Clicked += (_, _) => mainWindow.RestoreFromTray();

        var icons = new TrayIcons { trayIcon };
        TrayIcon.SetIcons(this, icons);

        void UpdateVisibility() => trayIcon.IsVisible = viewModel.OptMinimizeToTray || viewModel.OptStartMinimizedToTray;
        void UpdateLocale(object? sender, EventArgs args)
        {
            openItem.Header = Services.LocalizationService.Text("Text.Tray.Open");
            exitItem.Header = Services.LocalizationService.Text("Text.Tray.Exit");
        }

        UpdateVisibility();
        Services.LocalizationService.Changed += UpdateLocale;
        desktop.Exit += (_, _) => Services.LocalizationService.Changed -= UpdateLocale;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(MainWindowViewModel.OptMinimizeToTray)
                or nameof(MainWindowViewModel.OptStartMinimizedToTray))
            {
                UpdateVisibility();
            }
        };
    }
}
