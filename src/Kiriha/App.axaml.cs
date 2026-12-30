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

        Resources["AppFontFamily"] = new Avalonia.Media.FontFamily(Services.SystemUiFontService.FamilyName);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Services.Logger.LogException("UI スレッドの未処理例外", e.Exception);
            e.Handled = true;
        };

        Services.MaterialIconService.AttachThemeWatch();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = new MainWindowViewModel();
            Services.ThemeService.Initialize(this, viewModel.OptUseAcrylicBackground);
            var mainWindow = new MainWindow { DataContext = viewModel };
            mainWindow.ApplySavedWindowPlacementBeforeShow();
            desktop.MainWindow = mainWindow;
            Services.ShellContextMenuService.ReportProblem = mainWindow.ReportShellProblem;
            desktop.Exit += (_, _) => Program.StopAcceptingActivation();
            var mainWindowClosed = false;
            mainWindow.Closed += (_, _) =>
            {
                mainWindowClosed = true;
                Program.StopAcceptingActivation();
                foreach (var dialog in desktop.Windows.OfType<VelopackUpdateDialog.UpdateDialogWindow>().ToArray())
                {
                    dialog.Close();
                }
            };
            Program.RegisterActivationHandler(request => Dispatcher.UIThread.Post(() =>
            {
                if (!request.TryStart()) return;
                viewModel.OpenShellPaths(request.Args);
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

            desktop.Exit += (_, _) =>
            {
                viewModel.PropertyChanged -= onViewModelPropertyChanged;
                _steamScreenshotExplorerBridge?.Dispose();
                _steamScreenshotExplorerBridge = null;
                viewModel.Shutdown();
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                SaveSessionBeforeForcedExit(mainWindow, () => mainWindowClosed);
                Services.VideoEnhanceService.Shutdown();
            };

            EventHandler? onFirstOpened = null;
            onFirstOpened = (_, _) =>
            {
                mainWindow.Opened -= onFirstOpened;

                Services.ShellMenuSession.WarmUp();

                viewModel.NewFileCatalog.StartRefresh();

                Services.WindowsIntegrationService.RepairShellRegistration();

                var startingMinimizedToTray = viewModel.OptStartMinimizedToTray && Program.StartupArgs.Length == 0;
                if (startingMinimizedToTray)
                {
                    mainWindow.Hide();
                }

                if (viewModel.Settings.CheckUpdatesOnStartup)
                {
                    Services.UpdateService.Check4Update(
                        startingMinimizedToTray ? null : mainWindow, viewModel.Settings, manually: false);
                }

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

    /// <summary>
    /// 更新の再起動は、ウィンドウを閉じずに別スレッドからプロセスを終わらせる。その場合だけ、開いているタブと
    /// ウィンドウの位置を UI スレッドで保存する。UI スレッドが応じなければ待つのをやめて終了を優先する。
    /// </summary>
    private static void SaveSessionBeforeForcedExit(MainWindow mainWindow, Func<bool> isClosed)
    {
        if (Dispatcher.UIThread.CheckAccess()) return;

        try
        {
            var saving = Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!isClosed()) mainWindow.SaveSession();
            }).GetTask();
            if (!saving.Wait(TimeSpan.FromSeconds(5)))
            {
                Services.Logger.Log("終了までに開いているタブを保存できませんでした", Services.LogLevel.Warning);
            }
        }
        catch (Exception ex)
        {
            Services.Logger.LogException("終了時に開いているタブを保存できませんでした", ex);
        }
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
            var busy = Services.GalleryMlService.IsProcessing || Services.FileOperationService.IsRunning;
            if (busy && !mainWindow.IsVisible) mainWindow.RestoreFromTray();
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
