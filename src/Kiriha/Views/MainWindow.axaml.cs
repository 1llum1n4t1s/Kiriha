using System.Collections.Specialized;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kiriha.Controls;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

public partial class MainWindow : Window
{
    private const string MaximizeGlyph = "\uE922";
    private const string RestoreGlyph = "\uE923";

    private PointerPressedEventArgs? _dragPressArgs;
    private ListBox? _dragListBox;
    private SidebarLink? _dragSidebarLink;
    private IReadOnlyList<FileSystemEntry>? _dragSelectionSnapshot;
    private IReadOnlyList<(string Path, bool IsDirectory)>? _activeDragEntries;

    /// <summary>右クリック押下時に確定したファイル一覧と対象。リリース時の e.Source は
    /// ポインターキャプチャ等で押下要素と一致しないため、コンテキストメニューはこちらを使う。</summary>
    private ListBox? _fileContextPressList;
    private IReadOnlyList<FileSystemEntry>? _fileContextPressSelection;

    private DragPreviewWindow? _fileDragPreview;
    private Control? _fileDropTargetControl;
    private int _fileDropVisualRevision;
    private Point _dragStartPoint;

    /// <summary>クイックアクセスへピン留め / 並べ替え中に表示している挿入位置。</summary>
    private SidebarLink? _quickAccessDropLink;
    private SidebarHeader? _quickAccessDropHeader;
    private int _quickAccessDropIndex = -1;

    /// <summary>ドラッグを開始したボタン。右ボタンならドロップ時に操作選択メニューを出す（エクスプローラー仕様）。</summary>
    private MouseButton _dragButton = MouseButton.Left;

    /// <summary>このドラッグセッション中に右ボタンの押下を観測したか。ドロップ時のメニュー要否の判定に使う。
    /// アプリ内・アプリ外どちらが開始したドラッグでも同じ判定になるよう、押下状態は Win32 から取る。</summary>
    private bool _rightButtonDragObserved;

    /// <summary>右ボタンドラッグ直後のリリースでコンテキストメニューを出さないための抑止フラグ。</summary>
    private bool _suppressContextMenuAfterDrag;

    /// <summary>動画コントロールをマウス停止後に引っ込めるまでの時間。</summary>
    private static readonly TimeSpan VideoBarHideDelay = TimeSpan.FromSeconds(2);

    private DispatcherTimer? _videoBarTimer;

    /// <summary>ギャラリーのプレビュー領域（DataTemplate 内なので x:Name のフィールドが生えない）。</summary>
    private Panel? _galleryImageArea;

    /// <summary>拡大中のドラッグ移動の基準点。null ならドラッグしていない。</summary>
    private Point? _galleryPanOrigin;

    /// <summary>動画のクリック判定（押した位置）。ここからほとんど動かずに離したら再生 / 一時停止。</summary>
    private Point? _galleryVideoClickOrigin;
    private bool _dragInProgress;
    private readonly HashSet<ListBox> _bulkSelectionLists = [];
    private readonly Dictionary<Control, (TabViewModel Tab, bool Visible)> _thumbnailViewportControls = [];

    /// <summary><see cref="_thumbnailViewportControls"/> にある行のタブごとの数。0 と 1 の境目だけで購読と解除をする。</summary>
    private readonly Dictionary<TabViewModel, int> _thumbnailViewportCounts = [];
    private ListBox? _marqueeListBox;
    private Visual? _marqueeSurface;
    private IPointer? _marqueePointer;
    private HashSet<FileSystemEntry> _marqueeSelectionBaseline = [];

    /// <summary>直前の PointerMoved で適用したマーキー選択集合。同一なら全件走査と選択適用を省略する。</summary>
    private HashSet<FileSystemEntry>? _lastMarqueeSelected;
    private Dictionary<FileSystemEntry, int>? _marqueeDisplayOrder;
    private int _marqueeEntriesVersion;
    private readonly Dictionary<FileSystemEntry, Rect> _marqueeKnownItemBounds = [];
    private Point _marqueeStartPoint;
    private Point _marqueeStartContentPoint;
    private Point _marqueeCurrentPoint;
    private KeyModifiers _marqueeModifiers;
    private bool _marqueeActive;
    private ScrollViewer? _marqueeScrollViewer;
    private DispatcherTimer? _marqueeScrollTimer;
    private int _marqueeScrollX;
    private int _marqueeScrollY;
    private const double MarqueeAutoScrollZone = 32;
    private const double MarqueeAutoScrollStep = 16;

    private TabViewModel? _tabDragTab;
    private Point _tabDragStart;
    private bool _tabDragActive;
    private ListBox? _tabDragListBox;
    private ListBoxItem? _tabDragContainer;
    private DetailColumnViewModel? _columnDrag;
    private DetailColumnViewModel? _columnDropTarget;
    private Point _columnDragStart;
    private bool _columnDragActive;
    private Thumb? _columnResizeThumb;
    private Point _columnResizeStartPoint;
    private double _columnResizeLastPointerX;

    /// <summary>サイドバーを右クリックで選択したときにフォルダー遷移を抑止するフラグ。</summary>
    private bool _suppressSidebarNav;

    /// <summary>最小化される直前の最大化状態（最小化中は Position がセンチネル値になるため、
    /// 閉じたときにこの値で最大化フラグを復元する）。</summary>
    private bool _lastKnownMaximized;

    /// <summary>ギャラリーの全画面表示に入る直前のウィンドウ状態（解除時にここへ戻す）。</summary>
    private WindowState _preGalleryFullScreenState = WindowState.Normal;

    /// <summary>全画面表示をギャラリー側で始めたか（F11 等で元から全画面だった場合は解除時に戻さない）。</summary>
    private bool _galleryOwnsFullScreen;

    public MainWindow()
    {
        InitializeComponent();
        UpdateMaximizeRestoreGlyph(WindowState);

        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);

        AddHandler(PointerPressedEvent, DragSource_PointerPressed,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, DismissPathEditing_PointerPressed,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, DragSource_PointerMoved,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, DragSource_PointerReleased,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, MarqueeSelection_PointerCaptureLost, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, ReorderDrag_PointerCaptureLost, handledEventsToo: true);

        AddHandler(PointerPressedEvent, FileListOpen_PointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);

        AddHandler(PointerPressedEvent, FileListDeselect_Input, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, FileListDeselect_Input, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, FileListDeselect_Input, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyUpEvent, FileListDeselect_Input, RoutingStrategies.Bubble, handledEventsToo: true);

        TabViewModel.SelectionRestoreRequested += OnTabSelectionRestoreRequested;

        TabViewModel.RevealEntryRequested += OnTabRevealEntryRequested;

        TabViewModel.ToastRequested += OnTabToastRequested;

        DeleteWorkflow.DeleteLockedByProcessRequested += OnTabDeleteLockedByProcessRequested;

        DeleteWorkflow.DeleteFailureReported += OnTabDeleteFailureReported;

        DeleteWorkflow.PermanentDeleteRequested += OnTabPermanentDeleteRequested;

        TabViewModel.FolderAccessRequested += OnTabFolderAccessRequested;

        TabViewModel.NavigationCompleted += OnTabNavigationCompleted;
        TabViewModel.DisplayRefreshStarting += OnDisplayRefreshStarting;
        TabViewModel.DisplayRefreshCompleted += OnDisplayRefreshCompleted;

        TabViewModel.GalleryTransitioned += OnTabGalleryTransitioned;

        AddHandler(KeyDownEvent, GalleryEscape_KeyDown, RoutingStrategies.Tunnel);

        AddHandler(KeyDownEvent, GalleryArrows_KeyDown, RoutingStrategies.Tunnel);

        AddHandler(KeyDownEvent, ListAltNavigation_KeyDown, RoutingStrategies.Tunnel);

        VerticalTabsListBox.AddHandler(PointerPressedEvent, Tabs_PointerPressed, handledEventsToo: true);
        AddHandler(PointerPressedEvent, DetailColumn_PointerPressed, handledEventsToo: true);
        AddHandler(PointerMovedEvent, DetailColumn_PointerMoved, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, DetailColumn_PointerReleased, handledEventsToo: true);

        DataContextChanged += (_, _) =>
        {
            WireTabs();
            UpdateGallerySidebarWidth();
            if (ViewModel is { } vm)
            {
                ApplyAcrylicTransparency(vm.OptUseAcrylicBackground);
                vm.ApproveMlPairing = ApproveMlPairingAsync;
                VideoEnhanceViewModel.Shared.ConfirmRequested = (title, message) => ConfirmAsync(
                    title, message, LocalizationService.Text("Text.VideoEnhance.Start"));
                VideoEnhanceViewModel.Shared.ShrinkRequested = ChooseVideoShrinkAsync;
                VideoEnhanceViewModel.Shared.NoticeRequested = (title, message) => ConfirmAsync(title, message, showCancel: false);
                vm.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.OptUseAcrylicBackground))
                    {
                        ApplyAcrylicTransparency(vm.OptUseAcrylicBackground);
                    }
                    else if (args.PropertyName == nameof(MainWindowViewModel.IsGalleryFullScreen))
                    {
                        ApplyGalleryFullScreen(vm.IsGalleryFullScreen);
                    }
                    else if (args.PropertyName is nameof(MainWindowViewModel.OptSharpenGallery)
                             or nameof(MainWindowViewModel.OptSharpenStrength))
                    {
                        _mediaViewer?.ViewModel.RefreshRendering();
                    }
                    else if (args.PropertyName == nameof(MainWindowViewModel.IsGalleryMlReady))
                    {
                        _mediaViewer?.ViewModel.NotifyMlState();
                    }
                    else if (args.PropertyName == nameof(MainWindowViewModel.SelectedTab))
                    {
                        UpdateGallerySidebarWidth();
                        Dispatcher.UIThread.Post(() => LoadRealizedWindowsIcons(vm), DispatcherPriority.Background);
                        if (vm.SelectedTab is { Selection.Count: > 1 } selectedTab)
                        {
                            QueueSelectionRestore(selectedTab, selectedTab.Selection);
                        }

                        if (vm.SelectedTab is { IsGalleryView: false } && IsKeyboardFocusLostOrInFileList())
                        {
                            FocusFileList();
                        }
                    }
                };
            }
        };
        EventHandler? onFirstOpened = null;
        onFirstOpened = (_, _) =>
        {
            Opened -= onFirstOpened;
            ApplyWindowDecorations(WindowState);
            if (TryGetPlatformHandle() is { } handle)
            {
                FileOperationService.SetOwnerWindow(handle.Handle);
            }
            if (ViewModel is { } vm) _ = vm.RefreshSidebarAsync();
        };
        Opened += onFirstOpened;

        var memoryTrimmer = _memoryTrimmer = new Services.BackgroundMemoryTrimmer(() =>
            Services.GalleryMlService.IsProcessing
            || (_mediaViewer?.ViewModel is { } viewer && (viewer.IsSlideshow || viewer.Video.IsVideoPlaying))
            || (ViewModel?.Tabs.Any(t => t.Video.IsVideoPlaying) ?? false));
        Deactivated += (_, _) => memoryTrimmer.OnDeactivated();
        Closed += (_, _) => memoryTrimmer.Dispose();
        ScalingChanged += OnGalleryScalingChanged;

        Activated += (_, _) =>
        {
            UseAsFileOperationOwner(this);
            memoryTrimmer.OnActivated();
            Services.ClipboardFileService.SyncFromClipboard();
            ViewModel?.NotifyClipboardChanged();
            if (ViewModel?.SelectedTab is { IsSettingsTab: false } tab
                && tab.CurrentPath == FileSystemService.ComputerPath)
            {
                tab.ReloadForExternalChange();
            }
        };
    }

    /// <summary>ウィンドウのアクリル（半透明ぼかし）効果の ON/OFF。実際の色差し替えは
    /// ThemeService（TabStripBg 等の DynamicResource）が担い、ここでは OS レベルの
    /// 透明合成モードだけを切り替える。</summary>
    private void ApplyAcrylicTransparency(bool enabled)
    {
        TransparencyLevelHint = enabled
            ? new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None }
            : new[] { WindowTransparencyLevel.None };
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    /// <summary>初回表示より前に保存済みのサイズ・位置・最大化状態を適用する。</summary>
    public void ApplySavedWindowPlacementBeforeShow()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        if (!vm.OptRememberWindowBounds)
        {
            return;
        }

        if (vm.SavedWindowSize is { } size)
        {
            Width = size.Width;
            Height = size.Height;
        }

        MonitorWorkingArea? maximizedWorkingArea = null;
        if (vm.SavedWindowMaximized
            && vm.SavedWindowMonitorWorkingArea is { } savedMonitor
            && WindowPlacementService.TryResolveSavedMonitor(
                savedMonitor.X,
                savedMonitor.Y,
                savedMonitor.Width,
                savedMonitor.Height,
                out var resolvedMonitor))
        {
            maximizedWorkingArea = resolvedMonitor;
        }

        PixelPoint? initialPosition = null;
        if (maximizedWorkingArea is { } wa)
        {
            initialPosition = new PixelPoint(wa.X + Math.Min(80, wa.Width / 4),
                wa.Y + Math.Min(80, wa.Height / 4));
        }
        else if (vm.SavedWindowPosition is { } pos
                 && WindowPlacementService.IsPositionOnAnyMonitor(pos.X, pos.Y))
        {
            initialPosition = new PixelPoint(pos.X, pos.Y);
        }

        if (initialPosition is { } position)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = position;
        }

        if (vm.SavedWindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }

        ApplyWindowDecorations(WindowState);
        vm.IsWindowMaximized = WindowState is WindowState.Maximized or WindowState.FullScreen;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == BoundsProperty)
        {
            UpdateGallerySidebarWidth();
        }

        if (change.Property == WindowStateProperty && change.NewValue is WindowState state)
        {
            if (state != WindowState.Minimized)
            {
                _stateBeforeHide = state;
                _lastKnownMaximized = state == WindowState.Maximized
                    || (state == WindowState.FullScreen && _stateBeforeFullScreen == WindowState.Maximized);
            }
            else if (ViewModel is { OptMinimizeToTray: true })
            {
                Hide();
            }

            ApplyWindowDecorations(state);
            UpdateMaximizeRestoreGlyph(state);
            if (ViewModel is { } vm)
            {
                vm.IsWindowMaximized = state is WindowState.Maximized or WindowState.FullScreen;
            }
        }
    }

    private WindowState _stateBeforeFullScreen = WindowState.Normal;
    private WindowState _stateBeforeHide = WindowState.Normal;
    private (double Width, double Height, PixelPoint Position)? _boundsBeforeFullScreen;

    /// <summary>全画面を抜けた先と、全画面のまま終了したときの保存内容を控えてから全画面にする。</summary>
    private void EnterFullScreen()
    {
        _stateBeforeFullScreen = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        _boundsBeforeFullScreen = WindowState == WindowState.Normal ? (Width, Height, Position) : null;
        WindowState = WindowState.FullScreen;
    }

    private void UpdateGallerySidebarWidth()
    {
        if (VerticalTabStrip is { } strip)
        {
            strip.MaxWidth = ViewModel?.SelectedTab?.IsGalleryView == true
                ? Math.Max(MainWindowViewModel.MinVerticalTabWidth, Bounds.Width - 360)
                : double.PositiveInfinity;
        }
    }

    /// <summary>
    /// 最大化・全画面のときはウィンドウ枠を消す。
    ///
    /// 通常時の BorderOnly は、キャプションを自前で描いているぶん OS 側の枠（＝リサイズ用の
    /// 掴みしろ）を残すためのもの。最大化・全画面ではリサイズできないので枠に用は無く、
    /// 画面の端に線が 1 本残って動画が端まで使えなくなるだけなので落とす。
    /// </summary>
    private void ApplyWindowDecorations(WindowState state)
        => WindowDecorations = state is WindowState.Maximized or WindowState.FullScreen
            ? WindowDecorations.None
            : WindowDecorations.BorderOnly;

    /// <summary>最大化状態では、同じボタンが「元に戻す」操作になることをグリフでも示す。</summary>
    private void UpdateMaximizeRestoreGlyph(WindowState state)
        => MaximizeRestoreButton.Content = GetMaximizeRestoreGlyph(state);

    internal static string GetMaximizeRestoreGlyph(WindowState state)
        => state == WindowState.Maximized ? RestoreGlyph : MaximizeGlyph;

    private bool _confirmingExit;
    private bool _exitConfirmed;

    private Services.BackgroundMemoryTrimmer? _memoryTrimmer;

    /// <summary>画像・動画のダブルクリックで開く別ウィンドウのビューアー（1 枚を使い回す）。</summary>
    private MediaViewerWindow? _mediaViewer;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_exitConfirmed
            && ExitConfirmationKey(GalleryMlService.IsProcessing, FileOperationService.IsRunning) is { } key)
        {
            e.Cancel = true;
            if (!_confirmingExit) _ = ConfirmExitAsync(key);
            base.OnClosing(e);
            return;
        }

        _mediaViewer?.CloseNow();
        SaveSession();
        base.OnClosing(e);
    }

    /// <summary>
    /// ウィンドウの位置と開いているタブを保存する。更新の再起動は <see cref="OnClosing"/> を通らないので、終了処理からも呼ぶ。
    /// そのときは描画のスレッドが止まっていて、閉じると描画を待ち続けるため、ここではどのウィンドウも閉じない。
    /// </summary>
    internal void SaveSession()
    {
        _mediaViewer?.SavePlacement();

        var monitor = Screens.ScreenFromWindow(this)?.WorkingArea;
        var monitorWorkingArea = monitor is { } wa
            ? (wa.X, wa.Y, wa.Width, wa.Height)
            : ((int X, int Y, int Width, int Height)?)null;

        if (WindowState == WindowState.Minimized)
        {
            ViewModel?.SaveWindowMaximizedFlag(_lastKnownMaximized, monitorWorkingArea);
        }
        else if (WindowState == WindowState.FullScreen)
        {
            if (_stateBeforeFullScreen == WindowState.Normal && _boundsBeforeFullScreen is { } normal)
            {
                ViewModel?.SaveWindowBounds(normal.Width, normal.Height, normal.Position.X, normal.Position.Y,
                    false, monitorWorkingArea);
            }
            else
            {
                ViewModel?.SaveWindowMaximizedFlag(_lastKnownMaximized, monitorWorkingArea);
            }
        }
        else
        {
            ViewModel?.SaveWindowBounds(Width, Height, Position.X, Position.Y,
                WindowState == WindowState.Maximized, monitorWorkingArea);
        }
    }

    /// <summary>別の PC がこの PC の GPU を使ってよいか、番号を見せて尋ねる。相手がやめたら閉じる。</summary>
    private async Task<bool> ApproveMlPairingAsync(string computer, string code, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        var parts = ConfirmDialog.Build(
            LocalizationService.Text("Text.MlPair.RequestTitle"),
            LocalizationService.Text("Text.MlPair.RequestMessage", computer, code),
            ViewModel?.OptUseAcrylicBackground ?? false,
            LocalizationService.Text("Text.MlPair.Allow"), cancelByDefault: true);
        EnsureVisibleForDialog();
        using var registration = cancellationToken.Register(() => Dispatcher.UIThread.Post(parts.Dialog.Close));
        await parts.Dialog.ShowDialog(this);
        return parts.Confirmed && !cancellationToken.IsCancellationRequested;
    }

    /// <summary>終了の前に尋ねる文言のキー。尋ねる理由が無ければ null。両方のときは AI の文面で 1 回だけ尋ねる。</summary>
    internal static string? ExitConfirmationKey(bool mlProcessing, bool fileOperationRunning)
        => mlProcessing ? "Text.Gallery.MlExitConfirmation"
            : fileOperationRunning ? "Text.FileOperation.ExitConfirmation"
            : null;

    private async Task ConfirmExitAsync(string key)
    {
        _confirmingExit = true;
        try
        {
            if (await ConfirmAsync(LocalizationService.Text("Text.Tray.Exit"),
                LocalizationService.Text(key),
                LocalizationService.Text("Text.Tray.Exit"), cancelByDefault: true))
            {
                _exitConfirmed = true;
                try { Close(); }
                finally { _exitConfirmed = false; }
            }
        }
        finally { _confirmingExit = false; }
    }

    protected override void OnClosed(EventArgs e)
    {
        StopFileDragAutoScroll();
        ScalingChanged -= OnGalleryScalingChanged;
        FileOperationService.SetOwnerWindow(0);
        base.OnClosed(e);
    }

    /// <summary>タスクトレイに格納された状態から、最小化前の状態（通常 / 最大化 / 全画面）に復元して最前面に出す。</summary>
    public void RestoreFromTray()
    {
        Show();
        WindowState = _stateBeforeHide == WindowState.FullScreen ? WindowState.FullScreen
            : _lastKnownMaximized ? WindowState.Maximized : WindowState.Normal;
        Activate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (ViewModel is not { } vm
            || MediaViewerWindow.IsForOpenDropDown(e.Source, FocusManager?.GetFocusedElement()))
        {
            base.OnKeyDown(e);
            return;
        }

        var tab = vm.SelectedTab;
        var ctrl = ShortcutKeys.IsControl(e.KeyModifiers);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        var altOnly = ShortcutKeys.IsAlt(e.KeyModifiers);

        if (TryHandleFileOperationKey(tab, e))
        {
            e.Handled = true;
            return;
        }

        if (TryHandleAltNavigationKey(tab, e))
        {
            e.Handled = true;
            return;
        }

        var handled = true;
        switch (e.Key)
        {
            case Key.B when ctrl && shift:
                vm.ToggleBookmarksPaneCommand.Execute(null);
                break;
            case Key.T when ctrl && shift:
                vm.ReopenClosedTabCommand.Execute(null);
                break;
            case Key.T when ctrl:
                vm.NewTabCommand.Execute(null);
                break;
            case Key.C when ctrl && shift:
                CopySelectedPaths(tab);
                break;
            case Key.V when ctrl:
                if (tab is { IsSettingsTab: false } && tab.PasteCommand.CanExecute(null)) tab.PasteCommand.Execute(null);
                break;
            case Key.A when ctrl:
                if (tab is { IsSettingsTab: false })
                {
                    FindActiveFileList()?.SelectAll();
                }

                break;
            case Key.F11:
                if (tab is { IsGalleryView: true } || vm.IsGalleryFullScreen)
                {
                    vm.IsGalleryFullScreen = !vm.IsGalleryFullScreen;
                }
                else
                {
                    if (WindowState == WindowState.FullScreen)
                    {
                        WindowState = _stateBeforeFullScreen;
                    }
                    else
                    {
                        EnterFullScreen();
                    }
                }

                break;
            case Key.D0 when ctrl:
                if (tab is { CanChangeViewMode: true })
                {
                    tab.ViewMode = ViewMode.Details;
                }

                break;
            case Key.Add when ctrl:
            case Key.OemPlus when ctrl:
                if (tab is { IsIconsView: true })
                {
                    tab.IconSize = Math.Clamp(tab.IconSize + 8, 24, 160);
                }

                break;
            case Key.Subtract when ctrl:
            case Key.OemMinus when ctrl:
                if (tab is { IsIconsView: true })
                {
                    tab.IconSize = Math.Clamp(tab.IconSize - 8, 24, 160);
                }

                break;
            case Key.W when ctrl:
                if (tab is not null) vm.CloseTabCommand.Execute(tab);
                break;
            case Key.Tab when ctrl:
                vm.SelectAdjacentTab(shift ? -1 : 1);
                break;
            case Key.PageDown when ctrl && shift:
                vm.MoveSelectedTab(1);
                break;
            case Key.PageUp when ctrl && shift:
                vm.MoveSelectedTab(-1);
                break;
            case Key.PageDown when ctrl:
                vm.SelectAdjacentTab(1);
                break;
            case Key.PageUp when ctrl:
                vm.SelectAdjacentTab(-1);
                break;
            case >= Key.D1 and <= Key.D8 when ctrl:
                var index = e.Key - Key.D1;
                if (index < vm.Tabs.Count)
                {
                    vm.SelectedTab = vm.Tabs[index];
                }

                break;
            case Key.D9 when ctrl:
                if (vm.Tabs.Count > 0)
                {
                    vm.SelectedTab = vm.Tabs[^1];
                }

                break;
            case Key.D when ctrl:
                if (tab is { IsSettingsTab: false })
                {
                    vm.AddBookmark(tab.CurrentPath);
                    vm.ShowBookmarksPane();
                }

                break;
            case Key.N when ctrl && shift:
                tab?.CreateNewFolder();
                break;
            case Key.P when altOnly:
                vm.TogglePreviewPaneCommand.Execute(null);
                break;
            case Key.F4 when !alt:
            case Key.F3:
                FocusPathBox(tab);
                break;
            case Key.F1:
                vm.OpenSettingsCommand.Execute(null);
                break;
            case Key.L when ctrl:
            case Key.D when altOnly:
            case Key.F when ctrl:
            case Key.E when ctrl:
                FocusPathBox(tab);
                break;
            case Key.F5:
                tab?.RefreshCommand.Execute(null);
                break;
            default:
                handled = false;
                break;
        }

        if (handled)
        {
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    /// <summary>
    /// 一覧・ツリー（サイドバー、お気に入り、縦タブ）にフォーカスがあるときの Alt+← / → / ↑ / Home。
    /// TreeViewItem と ListBox は修飾キーを見ずに ← / → などを消費し得るので、派生クラスではなくここで
    /// 先に確定させる。ツリー内の入力欄（インライン新規作成）は対象外。
    /// </summary>
    private void ListAltNavigation_KeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm
            || e.Source is not Visual source
            || source is TextBox
            || (source.FindAncestorOfType<ListBox>(true) is null
                && source.FindAncestorOfType<TreeView>(true) is null))
        {
            return;
        }

        if (TryHandleAltNavigationKey(vm.SelectedTab, e))
        {
            e.Handled = true;
        }
    }

    /// <summary>場所を移動する Alt ショートカット。該当するキーなら true を返し、呼び出し側で消費する。</summary>
    private static bool TryHandleAltNavigationKey(TabViewModel? tab, KeyEventArgs e)
    {
        if (!ShortcutKeys.IsAlt(e.KeyModifiers))
        {
            return false;
        }

        switch (e.Key)
        {
            case Key.Home:
                tab?.NavigateTo(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                return true;
            case Key.Left:
                tab?.GoBackCommand.Execute(null);
                return true;
            case Key.Right:
                tab?.GoForwardCommand.Execute(null);
                return true;
            case Key.Up:
                tab?.GoUpCommand.Execute(null);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// ファイル操作キー（切り取り / コピー / 元に戻す / やり直し / 削除 / 完全削除 / 名前変更）の共通処理。
    /// 該当するキーなら実行できなくても true を返し、呼び出し側で消費する。貼り付けは呼び出し側ごとに扱う。
    /// </summary>
    internal static bool TryHandleFileOperationKey(TabViewModel? tab, KeyEventArgs e)
    {
        var ctrl = ShortcutKeys.IsControl(e.KeyModifiers);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var target = tab is { IsSettingsTab: false } ? tab : null;

        switch (e.Key)
        {
            case Key.X when ctrl:
                ExecuteIfEnabled(target?.CutCommand);
                return true;
            case Key.C when ctrl && !shift:
                ExecuteIfEnabled(target?.CopyCommand);
                return true;
            case Key.Z when ctrl:
                _ = target?.UndoLastOperationAsync();
                return true;
            case Key.Y when ctrl:
                _ = target?.RedoLastOperationAsync();
                return true;
            case Key.Delete when shift:
                ExecuteIfEnabled(target?.DeletePermanentCommand);
                return true;
            case Key.Delete:
                ExecuteIfEnabled(target?.DeleteCommand);
                return true;
            case Key.F2:
                ExecuteIfEnabled(target?.RenameCommand);
                return true;
            default:
                return false;
        }
    }

    private static void ExecuteIfEnabled(ICommand? command)
    {
        if (command?.CanExecute(null) == true) command.Execute(null);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (ViewModel?.SelectedTab is { } tab)
        {
            if (e.InitialPressMouseButton == MouseButton.XButton1)
            {
                tab.GoBackCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.InitialPressMouseButton == MouseButton.XButton2)
            {
                tab.GoForwardCommand.Execute(null);
                e.Handled = true;
            }
        }

        base.OnPointerReleased(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && e.Source is Visual gallerySource
            && ViewModel?.SelectedTab is { IsSettingsTab: false, IsGalleryView: true } galleryTab)
        {
            var strip = gallerySource.GetSelfAndVisualAncestors().OfType<ListBox>()
                .FirstOrDefault(l => l.Classes.Contains("gallerystrip"));
            if (strip is not null)
            {
                var scroller = strip.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                if (scroller is not null)
                {
                    scroller.Offset = scroller.Offset.WithX(scroller.Offset.X - e.Delta.Y * 80);
                    e.Handled = true;
                    return;
                }
            }
            else if (gallerySource.GetSelfAndVisualAncestors().OfType<Panel>()
                     .Any(p => p.Name == "GalleryImageArea"))
            {
                if (e.Delta.Y != 0)
                {
                    galleryTab.MoveGallerySelection(e.Delta.Y > 0 ? -1 : 1);
                }

                e.Handled = true;
                return;
            }
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && ViewModel?.SelectedTab is { IsSettingsTab: false, IsGalleryView: true } zoomTab
            && e.Source is Visual zoomSource
            && zoomSource.GetSelfAndVisualAncestors().OfType<Panel>().Any(p => p.Name == "GalleryImageArea"))
        {
            zoomTab.ZoomGalleryBy(e.Delta.Y * 0.15);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && ViewModel?.SelectedTab is { IsSettingsTab: false } tab
            && (e.Source as Visual)?.FindAncestorOfType<ListBox>() is { } list
            && (list.Classes.Contains("files") || list.Classes.Contains("icons")))
        {
            if (!tab.CanChangeViewMode)
            {
                e.Handled = true;
                return;
            }

            if (tab.IsGalleryView)
            {
                if (e.Delta.Y < 0)
                {
                    tab.LeaveGallery();
                }
            }
            else if (tab.IsIconsView)
            {
                tab.IconSize = Math.Clamp(tab.IconSize + e.Delta.Y * 8, 24, 160);
            }
            else if (e.Delta.Y != 0)
            {
                var order = new[]
                {
                    ViewMode.Tiles, ViewMode.Details, ViewMode.List, ViewMode.SmallIcons,
                    ViewMode.MediumIcons, ViewMode.LargeIcons, ViewMode.ExtraLargeIcons,
                };
                var index = Array.IndexOf(order, tab.ViewMode);
                var next = Math.Clamp(index + (e.Delta.Y > 0 ? 1 : -1), 0, order.Length - 1);
                tab.ViewMode = order[next];
            }

            e.Handled = true;
            return;
        }

        base.OnPointerWheelChanged(e);
    }

    /// <summary>
    /// 選択項目のフルパスをテキストとしてコピー（エクスプローラーの「パスのコピー」）。
    /// 選択が無いときは現在のフォルダーのパスをコピーする（エクスプローラーで何も選ばずに
    /// Ctrl+Shift+C を押したときと同じ）。「PC」（ドライブ一覧）は実体のパスが無いので何もしない。
    /// </summary>
    private async void CopySelectedPaths(TabViewModel? tab)
    {
        if (tab is null || Clipboard is null || tab.IsSettingsTab)
        {
            return;
        }

        string text;
        if (tab.Selection.Count > 0)
        {
            text = string.Join(Environment.NewLine, tab.Selection.Select(s => $"\"{s.FullPath}\""));
        }
        else if (!tab.IsComputerRoot && tab.CurrentPath.Length > 0)
        {
            text = $"\"{tab.CurrentPath}\"";
        }
        else
        {
            return;
        }

        await CopyPathTextAsync(tab, text);
    }

    /// <summary>
    /// 現在開いているフォルダーのパスだけをコピーする（アドレスバー隣の「リンクをコピー」）。
    /// 選択項目のパスをコピーするコマンドバーのボタンと役割を分けるため、選択は見ない。
    /// </summary>
    private async void CopyFolderPath(TabViewModel? tab)
    {
        if (tab is null || Clipboard is null || !tab.CanCopyFolderPath)
        {
            return;
        }

        await CopyPathTextAsync(tab, $"\"{tab.CurrentPath}\"", "Text.Command.CopyFolderPath");
    }

    /// <summary>パス文字列をクリップボードへ載せ、結果をステータスバーとトーストへ返す。
    /// labelKey は操作名のチップに出すロケールキー（「パスのコピー」「リンクをコピー」）。</summary>
    private async Task CopyPathTextAsync(TabViewModel tab, string text, string labelKey = "Text.Common.CopyPath")
    {
        if (Clipboard is null)
        {
            return;
        }

        try
        {
            await Clipboard.SetTextAsync(text);
            var message = LocalizationService.Text("Text.Clipboard.CopiedToClipboard");
            tab.SetStatus("Text.Clipboard.CopiedToClipboard");
            ShowActionToast(LocalizationService.Text(labelKey), message);
        }
        catch (Exception ex)
        {
            ReportTextCopyFailure(ex);
        }
    }

    /// <summary>他プロセスがクリップボードを掴んでいる場合などの失敗を知らせる。</summary>
    private void ReportTextCopyFailure(Exception exception)
    {
        Logger.LogException("パスのコピーに失敗しました", exception);
        if (ViewModel is { } vm)
        {
            ReportPathFailure(vm, "Text.Common.CopyPath", "Text.Clipboard.CopyFailed");
        }
    }

    /// <summary>
    /// アドレスバーを直接入力モードにしてフォーカスする。
    /// ここでクリップボードへは触れない（触ると、貼り付けたいパスを自分で上書きしてしまう）。
    /// 現在パスのコピーは右クリックメニューの「アドレスのコピー」で明示的に行う。
    /// </summary>
    private void FocusPathBox(TabViewModel? tab)
    {
        if (tab is null || !tab.IsNormalTab || ViewModel?.IsGalleryFullScreen == true)
        {
            return;
        }

        tab.IsEditingPath = true;
        Dispatcher.UIThread.Post(() =>
        {
            var box = this.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(t => t.IsEffectivelyVisible);
            box?.Focus();
            box?.SelectAll();
        });
    }

    private void SelectMatching(ListBox? list, Func<FileSystemEntry, bool> predicate)
        => ApplyBulkSelection(list, list?.Items.OfType<FileSystemEntry>().Where(predicate) ?? []);

    private void SelectFolders_Click(object? sender, RoutedEventArgs e)
        => SelectMatching(FindActiveFileList(), entry => entry.IsDirectory);

    private void SelectFiles_Click(object? sender, RoutedEventArgs e)
        => SelectMatching(FindActiveFileList(), entry => !entry.IsDirectory);

    private void PreviewThumb_DragDelta(object? sender, VectorEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            vm.PreviewWidth = Math.Clamp(vm.PreviewWidth - e.Vector.X, 180, 600);
        }
    }

    private void GalleryStripThumb_DragDelta(object? sender, VectorEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            vm.GalleryStripHeight = Math.Round(Math.Clamp(vm.GalleryStripHeight - e.Vector.Y, 54, 460));
        }
    }

    /// <summary>詳細表示ヘッダーの右クリック（幅の自動調整 / 列の表示 / 非表示、エクスプローラー互換）。
    /// PointerReleased は ItemsControl 自体に付けているため、sender は ItemsControl になる
    /// （中の StackPanel ではない。以前は StackPanel を期待していたため常に早期 return していた）。</summary>
    private static void ColumnHeader_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right
            || sender is not ItemsControl { DataContext: TabViewModel tab } control)
        {
            return;
        }

        e.Handled = true;
        var targetColumn = (e.Source as Visual)?.FindAncestorOfType<Border>()?.DataContext as DetailColumnViewModel;

        var flyout = new MenuFlyout();

        if (targetColumn is not null)
        {
            var autoFitThis = new MenuItem { Header = LocalizationService.Text("Text.Column.AutoFitThis") };
            autoFitThis.Click += (_, _) => AutoFitColumn(tab, targetColumn);
            flyout.Items.Add(autoFitThis);
        }

        var autoFitAll = new MenuItem { Header = LocalizationService.Text("Text.Column.AutoFitAll") };
        autoFitAll.Click += (_, _) =>
        {
            foreach (var column in tab.DetailColumns.Where(c => c.IsVisible)) AutoFitColumn(tab, column);
        };
        flyout.Items.Add(autoFitAll);
        flyout.Items.Add(new Separator());

        (string Header, string Key, bool Checked)[] columns =
        [
            (LocalizationService.Text("Text.Column.Modified"), SortKeys.Modified, tab.ShowColModified),
            (LocalizationService.Text("Text.Column.Created"), SortKeys.Created, tab.ShowColCreated),
            (LocalizationService.Text("Text.Column.Type"), SortKeys.Type, tab.ShowColType),
            (LocalizationService.Text("Text.Column.Size"), SortKeys.Size, tab.ShowColSize),
        ];
        foreach (var (header, key, isChecked) in columns)
        {
            var item = new MenuItem { Header = header, ToggleType = MenuItemToggleType.CheckBox, IsChecked = isChecked };
            var captured = key;
            item.Click += (_, _) => tab.ToggleColumnCommand.Execute(captured);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(control, showAtPointer: true);
    }

    /// <summary>自動調整で実測する最大行数。数万件のフォルダでも FormattedText 生成が UI スレッドを
    /// 長時間ブロックしないよう、これを超える場合は全体へストライドを掛けて等間隔サンプリングする。</summary>
    private const int AutoFitSampleLimit = 2000;

    /// <summary>列の内容（現在読み込み済みの行 + ヘッダー文字列）の実測幅に合わせて列幅を調整する
    /// （エクスプローラーの「列の幅を自動調整」相当）。大量ファイル時はサンプリングで近似する。</summary>
    private static void AutoFitColumn(TabViewModel tab, DetailColumnViewModel column)
    {
        var typeface = new Typeface(SystemUiFontService.FamilyName);

        double Measure(string text, double fontSize) => string.IsNullOrEmpty(text)
            ? 0
            : new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, fontSize, Brushes.Black).Width;

        var headerWidth = Measure(column.Title, 12) + 27;

        var entries = tab.Entries;
        double contentWidth = 0;
        if (entries.Count > 0)
        {
            var isName = column.Key == SortKeys.Name;
            var fontSize = isName ? 13.0 : 12.5;
            var padding = isName ? 46.0 : 16.0;
            Func<FileSystemEntry, string> selector = column.Key switch
            {
                SortKeys.Name => entry => entry.DisplayName,
                SortKeys.Modified => entry => entry.ModifiedText,
                SortKeys.Created => entry => entry.CreatedText,
                SortKeys.Type => entry => entry.TypeText,
                SortKeys.Size => entry => entry.SizeText,
                _ => _ => "",
            };

            var stride = entries.Count > AutoFitSampleLimit ? entries.Count / AutoFitSampleLimit : 1;
            var maxText = 0.0;
            for (var i = 0; i < entries.Count; i += stride)
            {
                var w = Measure(selector(entries[i]), fontSize);
                if (w > maxText) maxText = w;
            }

            contentWidth = maxText + padding;
        }

        column.Width = Math.Min(600, Math.Max(headerWidth, contentWidth));
    }

    private void TreeNewFile_Click(object? sender, RoutedEventArgs e)
        => _ = ViewModel?.BeginNewTreeItemAsync(isFile: true);

    private void TreeNewFolder_Click(object? sender, RoutedEventArgs e)
        => _ = ViewModel?.BeginNewTreeItemAsync(isFile: false);

    private void TreeRefresh_Click(object? sender, RoutedEventArgs e)
        => _ = ViewModel?.RefreshSidebarTreeAsync();

    private void TreeCollapse_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.CollapseSidebarTree();

    /// <summary>インライン新規作成の入力欄が現れたらフォーカスして見える位置へスクロールする。</summary>
    private void NewTreeItemBox_Loaded(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            box.Focus();
            (box.FindAncestorOfType<FolderTreeRow>() ?? (Control)box).BringIntoView();
        }
    }

    private async void NewTreeItemBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var tree = (sender as Visual)?.FindAncestorOfType<FolderTreeList>();

        if (e.Key is Key.Enter)
        {
            e.Handled = true;
            if (await vm.CommitNewTreeItemAsync())
            {
                FocusTreeSelection(tree);
            }
        }
        else if (e.Key is Key.Escape)
        {
            e.Handled = true;
            vm.CancelNewTreeItem();
            FocusTreeSelection(tree);
        }
    }

    /// <summary>フォルダーツリーの選択ノードへキーボードフォーカスを戻す
    /// （ノードが行に無ければツリー自体へ）。行の増減を待つため 1 巡遅らせる。</summary>
    private void FocusTreeSelection(FolderTreeList? tree)
    {
        if (tree is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                if (ViewModel is { SidebarTreeSelectedItem: { } selected } vm
                    && vm.SidebarTreeRows.Contains(selected))
                {
                    tree.FocusNode(selected);
                }
                else
                {
                    tree.Focus();
                }
            },
            DispatcherPriority.Background);
    }

    /// <summary>VSCode と同じく、フォーカスが外れたら有効な入力は確定し、それ以外は取り消す。</summary>
    private async void NewTreeItemBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        if (!await vm.CommitNewTreeItemAsync())
        {
            vm.CancelNewTreeItem();
        }
    }

    /// <summary>実体化した行のアイコンを要求する。</summary>
    private void SidebarTree_IconRequested(object? sender, FolderTreeNodeEventArgs e)
        => ViewModel?.RequestTreeIcon(e.Node);

    /// <summary>行が戻ったときと一覧を作り直したときに、保持している選択を表示へ戻す。</summary>
    private void SidebarTree_SelectionRestoreRequested(object? sender, EventArgs e)
    {
        if (sender is FolderTreeList tree)
        {
            ViewModel?.RestoreSidebarTreeSelection(tree.RestoreSelection);
        }
    }

    /// <summary>ツリービューの選択で選択中タブを該当フォルダーへ移動する（XP のツリーと同じ操作感）。</summary>
    private void SidebarTree_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not FolderTreeList { IsLoaded: true })
        {
            return;
        }

        if (e.AddedItems is not [FolderTreeNode node, ..]
            || ViewModel is not { SelectedTab: { IsSettingsTab: false } tab } vm)
        {
            return;
        }

        if (node is { Path: "", Kind: FolderTreeNode.NodeKind.Folder }
            || WindowsPathIdentity.Instance.Equals(node.Path, tab.CurrentPath))
        {
            return;
        }

        if (vm.IsSyncingSidebarTree)
        {
            return;
        }

        tab.NavigateTo(node.Path);
    }

    private void SearchClear_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is TabViewModel tab)
        {
            tab.ClearSearch();
        }
    }

    private void WireTabs()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        foreach (var tab in vm.Tabs)
        {
            tab.RenameRequested -= Tab_RenameRequested;
            tab.RenameRequested += Tab_RenameRequested;
        }

        vm.Tabs.CollectionChanged += Tabs_CollectionChanged;
    }

    private void Tabs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (var item in e.OldItems.OfType<TabViewModel>())
            {
                item.RenameRequested -= Tab_RenameRequested;
            }
        }

        if (e.NewItems is not null)
        {
            foreach (var item in e.NewItems.OfType<TabViewModel>())
            {
                item.RenameRequested -= Tab_RenameRequested;
                item.RenameRequested += Tab_RenameRequested;
            }
        }
    }

    private async void Tab_RenameRequested(object? sender, FileSystemEntry entry)
    {
        if (sender is not TabViewModel tab)
        {
            return;
        }

        if (!ReferenceEquals(ViewModel?.SelectedTab, tab) && IsTypingAddress())
        {
            tab.KeepPendingNewItem(entry);
            return;
        }

        var stem = Path.GetFileNameWithoutExtension(entry.Name);
        var selectionLength = entry.IsDirectory ? entry.Name.Length : stem.Length;
        var newName = await PromptTextAsync(LocalizationService.Text("Text.Command.Rename"), entry.Name, selectionLength);
        if (newName is not null)
        {
            if (await tab.CommitRenameAsync(entry, newName) is { } newPath && ViewModel is { } vm)
            {
                vm.FollowRename(entry.FullPath, newPath);
                if (RenameWorkflow.IsCaseOnly(entry.FullPath, newPath)) await vm.RefreshSidebarTreeAsync();
            }
        }
        else
        {
            await tab.CancelPendingNewItemAsync(entry);
        }

        FocusFileList();
    }

    /// <summary>テキスト入力ダイアログ（名前の変更 / お気に入りフォルダー名など）。確定時のみ文字列を返す。</summary>
    private async Task<string?> PromptTextAsync(string title, string initial, int? selectionLength = null)
    {
        var dialog = new TextInputDialog(
            title,
            initial,
            selectionLength ?? initial.Length,
            ViewModel?.OptUseAcrylicBackground ?? false);
        EnsureVisibleForDialog();
        return await dialog.ShowDialog<string?>(this);
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual visual
            && (visual.FindAncestorOfType<ListBoxItem>() is not null
                || visual.FindAncestorOfType<Button>() is not null))
        {
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void TitleBar_DoubleTapped(object? sender, TappedEventArgs e)
    {
        ToggleMaximize();
    }

    /// <summary>タブの右クリックメニュー。他の 5 か所と同じ組み立てを通す（並びだけ「固有 → 共通」）。</summary>
    /// <remarks>
    /// タブのメニューは閉じる・固定といったタブ操作が主目的なので、共通部を先頭に置くと
    /// 日常操作が遠くなる。<c>ownEntriesFirst</c> を使うのはここだけ。
    /// </remarks>
    private void ShowTabContextMenu(
        Control anchor,
        TabViewModel tab,
        MainWindowViewModel vm,
        PixelPoint screen,
        bool extendedVerbs)
    {
        var target = tab is { IsSettingsTab: false, CurrentPath.Length: > 0 }
            ? new ContextMenuTarget(ContextMenuSource.Tab, [tab.CurrentPath], vm, screen)
            { AllDirectories = true, ExtendedVerbs = extendedVerbs }
            : null;

        ShowUnifiedContextMenu(anchor, target, BuildTabOwnEntries(tab, vm), screen, ownEntriesFirst: true);
    }

    /// <summary>タブ固有の項目。パスのコピーとエクスプローラーで開くは共通部が持つのでここには無い。</summary>
    private List<ExplorerMenuEntry> BuildTabOwnEntries(TabViewModel tab, MainWindowViewModel vm)
    {
        var entries = new List<ExplorerMenuEntry>
        {
            new()
            {
                Text = LocalizationService.Text("Text.Tab.NewBelow"),
                Glyph = GlyphNewTab,
                Invoke = () => vm.NewTabToRight(tab),
            },
        };

        if (tab.IsNormalTab)
        {
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Tab.Duplicate"),
                Glyph = GlyphCopy,
                Invoke = () => vm.DuplicateTab(tab),
            });
        }

        entries.Add(ExplorerMenuEntry.Separator);
        entries.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text(tab.IsPinned ? "Text.Tab.Unpin" : "Text.Tab.Pin"),
            Glyph = GlyphPin,
            Invoke = () => tab.TogglePinCommand.Execute(null),
        });

        entries.Add(ExplorerMenuEntry.Separator);
        entries.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Tab.Close"),
            Glyph = GlyphClose,
            Invoke = () => tab.CloseSelfCommand.Execute(null),
        });
        entries.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Tab.CloseBelow"),
            Invoke = () => vm.CloseTabsToRight(tab),
        });
        entries.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Tab.CloseOthers"),
            Invoke = () => vm.CloseOtherTabs(tab),
        });
        entries.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Tab.MoreActions"),
            Children = ContextActionCatalog.For(ActionScope.Tab)
                .Select(action => new ExplorerMenuEntry
                {
                    Text = action.Title,
                    Invoke = () => _ = ExecuteTabContextActionAsync(action, tab),
                })
                .ToList(),
        });

        entries.Add(ExplorerMenuEntry.Separator);
        entries.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Tab.Reopen"),
            Shortcut = "Ctrl+Shift+T",
            Invoke = () => vm.ReopenClosedTabCommand.Execute(null),
        });
        entries.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Tab.RecentlyClosed"),
            Children = BuildRecentlyClosedEntries(vm),
        });
        return entries;
    }

    /// <summary>「最近閉じたタブ」サブメニュー。空のときは無効の 1 行を出す（サブメニューごと消すと理由が分からない）。</summary>
    private static List<ExplorerMenuEntry> BuildRecentlyClosedEntries(MainWindowViewModel vm)
    {
        var paths = vm.ClosedTabPaths;
        if (paths.Count == 0)
        {
            return [new ExplorerMenuEntry { Text = LocalizationService.Text("Text.Menu.NoneItem"), IsEnabled = false }];
        }

        return paths.Select(path => new ExplorerMenuEntry
        {
            Text = path == FileSystemService.ComputerPath
                ? "PC"
                : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } n ? n : path,
            Glyph = GlyphFolderOpen,
            Invoke = () => vm.ReopenClosedPath(path),
        }).ToList();
    }

    private async Task ExecuteTabContextActionAsync(ContextAction action, TabViewModel tab)
    {
        if (ViewModel is not { } vm) return;
        Func<string>? text = action.Id switch
        {
            "tab.copy-title" => () => tab.Title,
            "tab.copy-uri" => () => TabUriText(tab.CurrentPath),
            "tab.copy-markdown" => () => $"[{tab.Title}]({TabUriText(tab.CurrentPath)})",
            "tab.copy-all-paths" => () => string.Join(Environment.NewLine, vm.Tabs.Where(t => !t.IsSettingsTab).Select(t => t.CurrentPath)),
            _ => null,
        };
        if (text is not null && Clipboard is { } clipboard)
        {
            await CopyGeneratedTextAsync(text, value => clipboard.SetTextAsync(value),
                () => tab.SetStatus("Text.Clipboard.CopiedToClipboard"), ReportTextCopyFailure);
            return;
        }
        vm.ExecuteTabManagement(action.Id, tab);
    }

    internal static string TabUriText(string path)
        => path == FileSystemService.ComputerPath ? "PC" : new Uri(path).AbsoluteUri;

    /// <summary>文字列を作るところも失敗に含める（<c>\\wsl$</c> などは Uri にできず例外になる）。</summary>
    internal static async Task CopyGeneratedTextAsync(
        Func<string> build, Func<string, Task> copy, Action succeeded, Action<Exception> failed)
    {
        try
        {
            await copy(build());
            succeeded();
        }
        catch (Exception ex)
        {
            failed(ex);
        }
    }

    private void Minimize_Click(object? sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaximizeRestore_Click(object? sender, RoutedEventArgs e)
        => ToggleMaximize();

    private void Close_Click(object? sender, RoutedEventArgs e)
        => Close();

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private static TabViewModel? TabUnderPointer(RoutedEventArgs e)
        => (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>()?.DataContext as TabViewModel;


    private TabViewModel? TabUnderPoint(Point point)
    {
        var item = (this.InputHitTest(point) as Visual)?.FindAncestorOfType<ListBoxItem>();
        var listBox = item?.FindAncestorOfType<ListBox>();
        return ReferenceEquals(listBox, _tabDragListBox) ? item?.DataContext as TabViewModel : null;
    }

    /// <summary>離さずにキャプチャを失ったドラッグは、確定せずに状態だけを片付ける。</summary>
    private void ReorderDrag_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer.Captured is null)
        {
            EndTabDrag();
            EndColumnDrag();
        }
    }

    private void Tabs_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        EndTabDrag();
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _tabDragListBox = sender as ListBox;
            _tabDragTab = TabUnderPointer(e);
            _tabDragStart = e.GetPosition(this);
        }
    }

    private void Tabs_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_tabDragTab is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var position = e.GetPosition(this);
        if (!_tabDragActive && Math.Abs(position.X - _tabDragStart.X) < 8
            && Math.Abs(position.Y - _tabDragStart.Y) < 8)
        {
            return;
        }

        if (!_tabDragActive)
        {
            _tabDragActive = true;
            _tabDragContainer = TabContainer(_tabDragTab);
            _tabDragContainer?.Classes.Add("dragging");
            ShowTabDragGhost(_tabDragTab);
        }

        MoveTabDragGhost(position);

        var hit = this.InputHitTest(position) as Visual;
        if (IsOnBookmarkPane(hit))
        {
            _tabDragOverBookmark = true;
            UpdateBookmarkDropMark(hit, position);
            return;
        }

        if (_tabDragOverBookmark)
        {
            _tabDragOverBookmark = false;
            ClearBookmarkDropMark();
        }

        if (TabUnderPoint(position) is { } target && target != _tabDragTab && ViewModel is { } vm)
        {
            var targetContainer = TabContainer(target);
            var targetOrigin = targetContainer?.TranslatePoint(default, this);
            var dropAfter = targetContainer is not null && targetOrigin is { } origin
                && position.Y >= origin.Y + targetContainer.Bounds.Height / 2;

            var sourceIndex = vm.Tabs.IndexOf(_tabDragTab);
            var insertionIndex = vm.Tabs.IndexOf(target) + (dropAfter ? 1 : 0);
            if (sourceIndex < insertionIndex)
            {
                insertionIndex--;
            }

            vm.MoveTab(_tabDragTab, Math.Clamp(insertionIndex, 0, vm.Tabs.Count - 1));
            e.Handled = true;
        }
    }

    private void Tabs_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_tabDragActive && _tabDragOverBookmark && _tabDragTab is { } droppedTab)
        {
            DropTabOnBookmarkPane(droppedTab, e.KeyModifiers);
            e.Handled = true;
            EndTabDrag();
            return;
        }

        if (e.InitialPressMouseButton == MouseButton.Middle)
        {
            if (TabUnderPointer(e) is { } tab)
            {
                ExecuteTabClickAction(tab, ViewModel?.OptTabMiddleClickAction);
            }
            else
            {
                ViewModel?.NewTabCommand.Execute(null);
            }

            e.Handled = true;
        }
        else if (e.InitialPressMouseButton == MouseButton.Right && ViewModel is { } vm)
        {
            var screen = this.PointToScreen(e.GetPosition(this));
            if (TabUnderPointer(e) is { } contextTab)
            {
                ShowTabContextMenu(
                    (Control)sender!, contextTab, vm, screen,
                    e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            }
            else
            {
                var flyout = new MenuFlyout();
                var newTab = new MenuItem { Header = LocalizationService.Text("Text.Tab.New"), InputGesture = new KeyGesture(Key.T, KeyModifiers.Control) };
                newTab.Click += (_, _) => vm.NewTabCommand.Execute(null);
                flyout.Items.Add(newTab);
                var reopen = new MenuItem { Header = LocalizationService.Text("Text.Tab.Reopen"), InputGesture = new KeyGesture(Key.T, KeyModifiers.Control | KeyModifiers.Shift) };
                reopen.Click += (_, _) => vm.ReopenClosedTabCommand.Execute(null);
                flyout.Items.Add(reopen);
                flyout.ShowAt((Control)sender!, showAtPointer: true);
            }

            e.Handled = true;
        }

        EndTabDrag();
    }

    /// <summary>ドラッグ中のタブが今お気に入りペインの上にあるか（離した場所の判定に使う）。</summary>
    private bool _tabDragOverBookmark;

    /// <summary>
    /// タブをお気に入りペインへ落としたときの処理。ファイルのドロップと同じ規則にそろえてある:
    /// 実フォルダーを指すリンク行の中央なら、そのフォルダーへのコピー / 移動。
    /// それ以外（行の上下端・グループフォルダーの中・余白）はお気に入りへの登録。
    /// </summary>
    private void DropTabOnBookmarkPane(TabViewModel tab, KeyModifiers modifiers)
    {
        var node = _bookmarkDropNode;
        var mark = _bookmarkDropMark;
        ClearBookmarkDropMark();

        if (tab.IsSettingsTab)
        {
            return;
        }

        var path = tab.CurrentPath;

        List<string> files = [path];
        if (path != FileSystemService.ComputerPath
            && mark == BookmarkDropMark.Into && node is { } into && IsFileDropTargetBookmark(into)
            && !IsSelfDrop(files, into.Path!)
            && ViewModel?.SelectedTab is { } dropTab)
        {
            _ = ExecuteFileDropAsync(dropTab, files, into.Path!, ResolveDropEffect(modifiers, files, into.Path!));
            return;
        }

        ViewModel?.InsertBookmarks(files, node, mark);
    }

    private ListBoxItem? TabContainer(TabViewModel tab)
        => (_tabDragListBox ?? VerticalTabsListBox).ContainerFromItem(tab) as ListBoxItem;

    private void EndTabDrag()
    {
        if (_tabDragOverBookmark)
        {
            _tabDragOverBookmark = false;
            ClearBookmarkDropMark();
        }

        _tabDragContainer?.Classes.Remove("dragging");
        TabDragGhost.IsVisible = false;
        _tabDragContainer = null;
        _tabDragTab = null;
        _tabDragListBox = null;
        _tabDragActive = false;
    }

    /// <summary>ドラッグ中のタブを表す浮遊ゴーストを表示する（内容を掴んだタブに合わせる）。</summary>
    private void ShowTabDragGhost(TabViewModel tab)
    {
        TabDragGhostIcon.Text = tab.IsSettingsTab ? "⚙" : "📁";
        TabDragGhostText.Text = tab.Title;
        TabDragGhost.IsVisible = true;
    }

    /// <summary>浮遊ゴーストをカーソルへ追従させる（掴んだ位置感を出すため少し左上にオフセット）。</summary>
    private void MoveTabDragGhost(Point position)
    {
        Canvas.SetLeft(TabDragGhost, position.X - 24);
        Canvas.SetTop(TabDragGhost, position.Y - 14);
    }

    private void NavBack_PointerReleased(object? sender, PointerReleasedEventArgs e)
        => ShowHistoryMenu(sender, e, back: true);

    private void NavForward_PointerReleased(object? sender, PointerReleasedEventArgs e)
        => ShowHistoryMenu(sender, e, back: false);

    private static void ShowHistoryMenu(object? sender, PointerReleasedEventArgs e, bool back)
    {
        if (e.InitialPressMouseButton != MouseButton.Right
            || sender is not Button { DataContext: TabViewModel tab } button)
        {
            return;
        }

        var history = back ? tab.BackHistory : tab.ForwardHistory;
        if (history.Count == 0)
        {
            return;
        }

        e.Handled = true;
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        for (var i = 0; i < history.Count && i < 15; i++)
        {
            var path = history[i];
            var name = path == FileSystemService.ComputerPath
                ? "PC"
                : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } n ? n : path;
            var steps = i + 1;
            var item = new MenuItem { Header = EscapeAccessKey(name) };
            item.Click += (_, _) => tab.GoHistorySteps(steps, back);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(button);
    }

    /// <summary>パンくずセグメントの中クリックでバックグラウンドの新しいタブに開く。</summary>
    private void Crumb_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Middle
            && sender is Button { DataContext: BreadcrumbSegment segment })
        {
            ViewModel?.OpenInNewTabBackground(segment.Path);
            e.Handled = true;
        }
    }

    /// <summary>アドレスバーの右クリック（アドレスのコピー / 編集）。</summary>
    private void BreadcrumbBar_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right
            || sender is not Border { DataContext: TabViewModel tab } border)
        {
            return;
        }

        if (ViewModel is not { } vm)
        {
            return;
        }

        e.Handled = true;
        var screen = this.PointToScreen(e.GetPosition(this));

        var target = tab is { IsSettingsTab: false, CurrentPath.Length: > 0 }
            ? new ContextMenuTarget(ContextMenuSource.AddressBar, [tab.CurrentPath], vm, screen)
            {
                AllDirectories = true,
                ExtendedVerbs = e.KeyModifiers.HasFlag(KeyModifiers.Shift),
            }
            : null;

        ShowUnifiedContextMenu(border, target, BuildAddressBarOwnEntries(tab), screen);
    }

    /// <summary>アドレスバー固有の項目（アドレスのコピー / 編集）。</summary>
    /// <remarks>
    /// 「アドレスのコピー」は共通部の「パスのコピー」と似ているが同じではない ——
    /// 共通部は複数選択に備えてエクスプローラー式の引用符付きで書き出すのに対し、
    /// こちらは現在パスをそのまま入れる（アドレスバーのクリックで自動コピーしなくなって以来、
    /// ここが「今いる場所を素のまま取る」正規の入口）。
    /// </remarks>
    private List<ExplorerMenuEntry> BuildAddressBarOwnEntries(TabViewModel tab)
        =>
        [
            new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Address.Copy"),
                Glyph = GlyphCopyPath,
                Invoke = () => _ = CopyCurrentPathSafeAsync(tab),
            },
            new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Address.Edit"),
                Shortcut = "Ctrl+L",
                Glyph = GlyphRename,
                Invoke = () => FocusPathBox(tab),
            },
        ];

    /// <summary>現在パスのコピー。他プロセスがクリップボードを掴んでいる場合に落とさないよう包んである。</summary>
    private async Task CopyCurrentPathSafeAsync(TabViewModel tab)
    {
        try
        {
            await CopyCurrentPathToClipboardAsync(tab);
        }
        catch (Exception ex)
        {
            Logger.LogException("現在パスのクリップボードコピーに失敗しました", ex);
            tab.SetStatus("Text.Clipboard.CopyFailed");
        }
    }

    /// <summary>「上へ」ボタンの右クリックで祖先フォルダー一覧を表示する。</summary>
    private static void NavUp_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right
            || sender is not Button { DataContext: TabViewModel tab } button
            || tab.Breadcrumbs.Count <= 1)
        {
            return;
        }

        e.Handled = true;
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var segment in tab.Breadcrumbs.Reverse().Skip(1))
        {
            flyout.Items.Add(CreateFolderNavigationItem(
                segment.Name, () => _ = tab.NavigateToBreadcrumbAsync(segment.Path)));
        }

        flyout.ShowAt(button);
    }

    private void SidebarThumb_DragDelta(object? sender, VectorEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            vm.SidebarWidth = Math.Round(Math.Clamp(vm.SidebarWidth + e.Vector.X, 140, 500));
        }
    }

    private void VerticalTabsThumb_DragDelta(object? sender, VectorEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            vm.VerticalTabWidth = Math.Round(Math.Clamp(vm.VerticalTabWidth + e.Vector.X, MainWindowViewModel.MinVerticalTabWidth, MainWindowViewModel.MaxVerticalTabWidth));
        }
    }

    private void SelectInvert_Click(object? sender, RoutedEventArgs e)
    {
        if (FindActiveFileList() is not { DataContext: TabViewModel tab } listBox)
        {
            return;
        }

        var current = GetSelectedEntries(listBox).ToHashSet();
        ApplyBulkSelection(listBox, tab.Entries.Where(entry => !current.Contains(entry)));
    }

    private async void PinToQuickAccess_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { SelectedTab: { } tab } vm
            || tab.CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        var newPaths = vm.GetNewQuickAccessPaths([tab.CurrentPath]);
        if (newPaths.Count == 0)
        {
            return;
        }

        var handle = TryGetPlatformHandle();
        if (handle is not null
            && ShellContextMenuService.InvokeVerb(handle.Handle, tab.CurrentPath, "pintohome"))
        {
            var insertionIndex = vm.SidebarItems.OfType<SidebarLink>().Count(link => link.IsQuickAccess);
            vm.PlaceQuickAccessPath(tab.CurrentPath, insertionIndex);
            await vm.RefreshSidebarAfterQuickAccessChangeAsync(tab.CurrentPath, expectedPresent: true);
        }
    }

    /// <summary>「…」メニューの「お気に入りに追加」。「PC」（ドライブ一覧）も登録できる。</summary>
    private void AddBookmark_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { SelectedTab: { IsSettingsTab: false } tab } vm)
        {
            vm.AddBookmark(tab.CurrentPath);
            vm.ShowBookmarksPane();
        }
    }

    private void CopyPath_Click(object? sender, RoutedEventArgs e)
        => CopySelectedPaths(ViewModel?.SelectedTab);

    private void CopyFolderPath_Click(object? sender, RoutedEventArgs e)
        => CopyFolderPath(ViewModel?.SelectedTab);

    /// <summary>
    /// アドレスバーの余白のクリックで直接入力モードへ切り替える（パンくずのボタンは移動・ドロップダウンに使う）。
    /// クリップボードへは触れない（<see cref="FocusPathBox"/> と同じ理由）。
    /// </summary>
    private void BreadcrumbBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual visual
            && (visual.FindAncestorOfType<Button>() is not null || FindAddressDragHandle(visual) is not null))
        {
            return;
        }

        if (sender is Border { DataContext: TabViewModel tab } border)
        {
            tab.IsEditingPath = true;
            e.Handled = true;
            Dispatcher.UIThread.Post(() =>
            {
                var box = border.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
                if (box is not null)
                {
                    box.Focus();
                    box.SelectAll();
                }
            });
        }
    }

    private void PathBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: TabViewModel tab })
        {
            return;
        }

        if (e.Key is Key.Enter)
        {
            tab.NavigateToPathText();
            tab.IsEditingPath = false;
            e.Handled = true;
            FocusFileList();
        }
        else if (e.Key is Key.Escape)
        {
            tab.CancelPathEditing();
            e.Handled = true;
            FocusFileList();
        }
    }

    private void PathBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: TabViewModel { IsEditingPath: true } tab })
        {
            tab.CancelPathEditing();
        }
    }

    /// <summary>サイドバーの右クリックで選択（＝フォルダー遷移）が起きないようにする。選択は ListBoxItem の
    /// PointerPressed で起こるため、それより先に走るトンネルフェーズのハンドラを各インスタンスに登録する
    /// （サイドバーはタブ内容の DataTemplate 内にあり、タブごとに生成されるため Loaded で毎回登録する）。</summary>
    private void Sidebar_Loaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Control control)
        {
            control.RemoveHandler(PointerPressedEvent, Sidebar_PointerPressedTunnel);
            control.AddHandler(PointerPressedEvent, Sidebar_PointerPressedTunnel, RoutingStrategies.Tunnel);
            control.RemoveHandler(PointerPressedEvent, SideRows_PointerPressedTunnel);
            control.AddHandler(PointerPressedEvent, SideRows_PointerPressedTunnel, RoutingStrategies.Tunnel);
            control.RemoveHandler(KeyDownEvent, SideRows_KeyDownTunnel);
            control.AddHandler(KeyDownEvent, SideRows_KeyDownTunnel, RoutingStrategies.Tunnel);
            control.RemoveHandler(KeyDownEvent, SideRows_KeyDownBubble);
            control.AddHandler(KeyDownEvent, SideRows_KeyDownBubble, RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    /// <summary>方向キーで選択が動いている間だけ立つ。通り過ぎた行のファイルは起動しない。</summary>
    private bool _selectingByNavigationKey;

    private void SideRows_KeyDownTunnel(object? sender, KeyEventArgs e)
    {
        _suppressSidebarNav = false;
        _selectingByNavigationKey = e.Key is Key.Up or Key.Down or Key.Left or Key.Right
            or Key.Home or Key.End or Key.PageUp or Key.PageDown;

        if (e.Key is not (Key.Enter or Key.Space) || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        if (e.Source is ListBoxItem { DataContext: SidebarLink link }
            && sender is ListBox { DataContext: TabViewModel tab })
        {
            e.Handled = true;
            OpenSidebarLink(link, tab);
        }
        else if (e.Source is TreeViewItem { DataContext: BookmarkNode { IsFolder: false, Path: { } path } node }
                 && ViewModel is { } vm)
        {
            e.Handled = true;
            _ = ActivateBookmarkAsync(node, path, vm, launch: true);
        }
    }

    private void SideRows_KeyDownBubble(object? sender, KeyEventArgs e)
        => _selectingByNavigationKey = false;

    /// <summary>選択済みの行のクリックは選択変更にならないので、押下の前に選択を外す。</summary>
    private void SideRows_PointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var source = e.Source as Visual;
        if (sender is ListBox list)
        {
            if (source?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { IsSelected: true })
            {
                list.SelectedItem = null;
            }
        }
        else if (sender is TreeView tree
                 && source?.FindAncestorOfType<TreeViewItem>(includeSelf: true) is { DataContext: BookmarkNode { IsFolder: false } node }
                 && SelectedBookmarkNodes(tree) is [var selected]
                 && ReferenceEquals(selected, node))
        {
            tree.UnselectAll();
        }
    }

    /// <summary>選択（＝ListBoxItem の PointerPressed）より前に走らせ、右クリックのときだけ
    /// 遷移抑止フラグを立てる。左クリックでは通常どおり選択→遷移する。</summary>
    private void Sidebar_PointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        _suppressSidebarNav = e.GetCurrentPoint(this).Properties.IsRightButtonPressed;
    }

    private void Sidebar_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox listBox || listBox.SelectedItem is null)
        {
            return;
        }

        var selected = listBox.SelectedItem;
        if (_selectingByNavigationKey && selected is SidebarLink passed && (passed.IsFile || passed.IsShellCommand))
        {
            return;
        }

        listBox.SelectedItem = null;

        if (_suppressSidebarNav)
        {
            _suppressSidebarNav = false;
            return;
        }

        if (selected is not SidebarLink link || listBox.DataContext is not TabViewModel tab)
        {
            return;
        }

        OpenSidebarLink(link, tab);
    }

    private void OpenSidebarLink(SidebarLink link, TabViewModel tab)
    {
        if (link.IsFile)
        {
            try
            {
                FileLauncher.Open(link.Path);
            }
            catch (Exception ex)
            {
                Logger.LogException($"最近使用したファイルを開けませんでした: {link.Path}", ex);
                ReportOpenFailure(ex);
            }

            return;
        }

        if (link.IsShellCommand)
        {
            try
            {
                TrustedProcessLauncher.Start("explorer.exe", [link.Path],
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            }
            catch (Exception ex)
            {
                Logger.LogException($"シェル項目を開けませんでした: {link.Path}", ex);
                ReportOpenFailure(ex);
            }

            return;
        }

        tab.NavigateTo(link.Path);
    }

    /// <summary>左ペインの右クリック（新しいタブで開く / ピン留め解除 / プロパティ）と中クリック。</summary>
    private void Sidebar_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not ListBox listBox
            || (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>()?.DataContext is not SidebarLink link)
        {
            return;
        }

        if (e.InitialPressMouseButton == MouseButton.Middle && !link.IsShellCommand)
        {
            ViewModel?.OpenInNewTabBackground(link.Path);
            e.Handled = true;
            return;
        }

        if (e.InitialPressMouseButton != MouseButton.Right)
        {
            return;
        }

        if (_suppressContextMenuAfterDrag)
        {
            _suppressContextMenuAfterDrag = false;
            e.Handled = true;
            return;
        }

        if (ViewModel is not { } vm)
        {
            return;
        }

        e.Handled = true;
        ShowQuickAccessMenu(listBox, link, vm, this.PointToScreen(e.GetPosition(this)),
            e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    private void ShowQuickAccessMenu(
        Control anchor, SidebarLink link, MainWindowViewModel vm, PixelPoint screen, bool extendedVerbs)
    {
        var target = link is { IsShellCommand: false, Path.Length: > 0 }
            ? new ContextMenuTarget(ContextMenuSource.QuickAccess, [link.Path], vm, screen)
            {
                AllDirectories = AreSidebarContextPathsDirectories(link),
                SidebarLink = link,
                ExcludedShellVerbs = link.IsQuickAccess ? ["pintohome"] : [],
                ExtendedVerbs = extendedVerbs,
            }
            : null;

        ShowUnifiedContextMenu(anchor, target, BuildQuickAccessOwnEntries(link, vm), screen);
    }

    internal static bool AreSidebarContextPathsDirectories(SidebarLink link)
        => !link.IsFile;

    /// <summary>クイックアクセス固有の項目（ごみ箱の操作 / ピン留めの解除）。</summary>
    private List<ExplorerMenuEntry> BuildQuickAccessOwnEntries(SidebarLink link, MainWindowViewModel vm)
    {
        var entries = new List<ExplorerMenuEntry>();
        if (link.IsShellCommand)
        {
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Common.Open"),
                Glyph = GlyphOpen,
                IsDefault = true,
                Invoke = () =>
                {
                    if (vm.SelectedTab is { } tab) OpenSidebarLink(link, tab);
                },
            });
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.RecycleBin.Empty"),
                Glyph = GlyphDelete,
                Invoke = () =>
                {
                    if (TryGetPlatformHandle() is { } h)
                    {
                        FileOperationService.EmptyRecycleBin(h.Handle);
                    }
                },
            });
            return entries;
        }

        if (link.Path == FileSystemService.ComputerPath)
        {
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Common.OpenInNewTab"),
                Glyph = GlyphNewTab,
                IsDefault = true,
                Invoke = () => vm.OpenInNewTab(link.Path),
            });
            return entries;
        }

        if (link.IsQuickAccess)
        {
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Common.UnpinFromQuickAccess"),
                Invoke = () => _ = UnpinQuickAccessAsync(link, vm),
            });
        }

        return entries;
    }

    private async Task UnpinQuickAccessAsync(SidebarLink link, MainWindowViewModel vm)
    {
        if (TryGetPlatformHandle() is not { } handle)
        {
            return;
        }

        var invoked = await Task.Run(() =>
            QuickAccessService.InvokeItemVerb(handle.Handle, link.Path, "unpinfromhome"));
        vm.RemoveQuickAccessPath(link.Path);
        if (invoked)
        {
            await vm.RefreshSidebarAfterQuickAccessChangeAsync(link.Path, expectedPresent: false);
        }
        else
        {
            await vm.RefreshSidebarAsync();
        }
    }

    /// <summary>お気に入りの項目を選んだときの動作。フォルダーはそのまま移動、ファイルは関連付けアプリで
    /// 起動する（お気に入りにはファイルも登録できるため）。グループ分けのフォルダーノードは開閉のみ。
    /// 通常クリック後の選択解除は追加項目を持たないので、ツリー表示側のような同期ガードは要らない。
    /// ただしこのツリーは複数選択できるので、「1 項目だけを選び直した」ときに限って開く。Ctrl / Shift
    /// クリックでの選択追加や、右クリックでメニューを出すための選択では開かない
    /// （<see cref="DragEventArgs"/> と同じく <see cref="SelectionChangedEventArgs"/> にもボタン種別は
    /// 載らないため、右ボタンは <see cref="MouseButtonState"/> で見る）。</summary>
    private void BookmarkTree_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not TreeView tree
            || ViewModel is not { } vm
            || MouseButtonState.IsRightButtonDown
            || e.AddedItems.Count != 1
            || SelectedBookmarkNodes(tree) is not [BookmarkNode { IsFolder: false, Path: { } path } node])
        {
            return;
        }

        _ = ActivateBookmarkAsync(node, path, vm, launch: !_selectingByNavigationKey);
    }

    /// <summary>お気に入りツリーで今選ばれている項目（複数選択対応）。</summary>
    private static List<BookmarkNode> SelectedBookmarkNodes(TreeView tree)
        => tree.SelectedItems?.OfType<BookmarkNode>().ToList() ?? [];

    /// <summary>メニューキー / Shift+F10 で、フォーカスのある行の右クリックメニューをその行の位置に出す。</summary>
    private bool TryShowSideMenu(object? sender, KeyEventArgs e)
    {
        if (!ShortcutKeys.IsContextMenu(e.Key, e.KeyModifiers)
            || e.Source is not Visual source
            || source is TextBox
            || ViewModel is not { } vm)
        {
            return false;
        }

        if (sender is FolderTreeList tree)
        {
            if (source.FindAncestorOfType<FolderTreeRow>(true) is not { Node: { } node } row || node is NewTreeItemNode)
            {
                return false;
            }

            ShowAtRow(row, tree, screen =>
            {
                var target = node.Path is { Length: > 0 } path
                    ? new ContextMenuTarget(ContextMenuSource.Tree, [path], vm, screen) { AllDirectories = true }
                    : null;
                ShowUnifiedContextMenu(tree, target, BuildTreeOwnEntries(vm, node), screen);
            });
            return true;
        }

        if (sender is TreeView bookmarks)
        {
            if (source.FindAncestorOfType<TreeViewItem>(true) is not { DataContext: BookmarkNode node } item)
            {
                return false;
            }

            ShowAtRow(item, item, screen => ShowBookmarkMenu(bookmarks, item, node, vm, screen, false));
            return true;
        }

        if (sender is not Control list || source.FindAncestorOfType<ListBoxItem>(true) is not { } listItem)
        {
            return false;
        }

        switch (listItem.DataContext)
        {
            case SidebarLink link:
                ShowAtRow(listItem, list, screen => ShowQuickAccessMenu(list, link, vm, screen, false));
                return true;
            case TabViewModel tab:
                vm.SelectedTab = tab;
                ShowAtRow(listItem, list, screen => ShowTabContextMenu(list, tab, vm, screen, false));
                return true;
            default:
                return false;
        }
    }

    private static void ShowAtRow(Control row, Control anchor, Action<PixelPoint> show)
    {
        var bounds = new Rect(
            row.TranslatePoint(default, anchor) ?? default,
            new Size(row.Bounds.Width, Math.Min(row.Bounds.Height, 32)));
        var screen = row.PointToScreen(new Point(0, bounds.Height));
        ExplorerContextMenu.ShowAnchored(bounds, () => show(screen));
    }

    /// <summary>お気に入りツリーのキー操作。Delete で選択中の項目をまとめて削除する。</summary>
    private void BookmarkTree_KeyDown(object? sender, KeyEventArgs e)
    {
        if (TryShowSideMenu(sender, e))
        {
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Delete)
        {
            return;
        }

        e.Handled = true;
        if (e.KeyModifiers == KeyModifiers.None
            && sender is TreeView tree
            && ViewModel is { } vm
            && SelectedBookmarkNodes(tree) is { Count: > 0 } nodes)
        {
            _ = DeleteBookmarksAsync(nodes, vm);
        }
    }

    /// <summary>サイドバーと縦タブの一覧にフォーカスがある間の Delete / Shift+Delete は、
    /// フォーカスの無いファイル一覧の選択を消さないようここで止める。</summary>
    private void SideList_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete || TryShowSideMenu(sender, e))
        {
            e.Handled = true;
        }
    }

    /// <summary>選択中のお気に入りを削除する。複数まとめての削除は取り消せないので確認を挟む
    /// （1 件だけのときは従来どおり確認なしで消す）。</summary>
    private async Task DeleteBookmarksAsync(List<BookmarkNode> nodes, MainWindowViewModel vm)
    {
        if (nodes.Count > 1
            && !await ConfirmAsync(
                LocalizationService.Text("Text.Common.Delete"),
                LocalizationService.Text("Text.Bookmarks.DeleteSelectedMessage", nodes.Count)))
        {
            return;
        }

        vm.RemoveBookmarks(nodes);
    }

    /// <summary>
    /// お気に入りの項目を開く。実体の有無はここで取り直す（<see cref="BookmarkNode.IsDirectoryTarget"/> は
    /// アイコン解決時の値で、開いたまま実体が消えた場合は古いため）。実体が無ければ、リンク切れの
    /// ショートカットを実行したときの Windows と同じく、削除するかを確認する。
    /// 存在確認はネットワークやクラウドのパスで数秒ブロックしうるのでスレッドプールで行う。
    /// </summary>
    /// <param name="launch">false（方向キーでの通過）なら、フォルダーへの移動だけを行う。</param>
    private async Task ActivateBookmarkAsync(BookmarkNode node, string path, MainWindowViewModel vm, bool launch = true)
    {
        var request = ++_bookmarkRequest;
        var tab = vm.SelectedTab;

        if (path == FileSystemService.ComputerPath)
        {
            tab?.NavigateTo(path);
            return;
        }

        var destination = tab?.DestinationGeneration;
        var plan = await Task.Run(() => PlanBookmarkOpen(path, launch));

        if (request != _bookmarkRequest
            || !ReferenceEquals(vm.SelectedTab, tab)
            || tab?.DestinationGeneration != destination)
        {
            return;
        }

        switch (plan.Action)
        {
            case BookmarkOpenAction.Navigate:
                tab?.NavigateTo(path);
                break;
            case BookmarkOpenAction.OpenFile:
                OpenBookmarkFile(path);
                break;
            case BookmarkOpenAction.ConfirmRemove:
                await ConfirmRemoveMissingBookmarkAsync(node, path, vm);
                break;
            case BookmarkOpenAction.ReportDenied:
                ReportPathFailure(vm, "Text.Sidebar.Bookmarks", "Text.Nav.OpenFailed", plan.Denial!.Message);
                break;
        }
    }

    internal enum BookmarkOpenAction
    {
        Ignore,
        Navigate,
        OpenFile,
        ConfirmRemove,
        ReportDenied,
    }

    /// <summary>お気に入りを開く操作で行うこと。認証を拒否した共有は、1 回の操作で 1 回しか試さない。</summary>
    /// <param name="launch">false（方向キーでの通過）なら、フォルダーへの移動だけを行う。</param>
    internal static (BookmarkOpenAction Action, Exception? Denial) PlanBookmarkOpen(string path, bool launch)
    {
        if (NetworkAuthenticationError.HasRecentDenial(path))
        {
            return (launch ? BookmarkOpenAction.Navigate : BookmarkOpenAction.Ignore, null);
        }

        var kind = BookmarkTargetKind.Directory;
        Exception? denial;
        try
        {
            NetworkAuthenticationError.ThrowIfDenied(path, automatic: !launch);
            kind = ResolveBookmarkTargetKind(path, out denial);
        }
        catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
        {
            denial = ex;
        }

        if (denial is not null)
        {
            return launch ? (BookmarkOpenAction.ReportDenied, denial) : (BookmarkOpenAction.Ignore, null);
        }

        var action = kind switch
        {
            BookmarkTargetKind.Directory => BookmarkOpenAction.Navigate,
            _ when !launch => BookmarkOpenAction.Ignore,
            BookmarkTargetKind.File => BookmarkOpenAction.OpenFile,
            _ => BookmarkOpenAction.ConfirmRemove,
        };
        return (action, null);
    }

    internal enum BookmarkTargetKind
    {
        Directory,
        File,
        Missing,
    }

    /// <summary>お気に入りを開く要求の番号。存在確認を待つ間に次の要求が来たかを見分ける。</summary>
    private int _bookmarkRequest;

    /// <summary>お気に入りのリンク先が今どうなっているかを調べる（呼び出し側がスレッドプールで実行する）。
    /// 圏外や認証の拒否など、不在と確かめられないものは削除を勧めず、開く側の失敗表示に任せる。</summary>
    internal static BookmarkTargetKind ResolveBookmarkTargetKind(string path)
        => ResolveBookmarkTargetKind(path, out _);

    private static BookmarkTargetKind ResolveBookmarkTargetKind(string path, out Exception? denial)
    {
        denial = null;
        try
        {
            if (NetworkAuthenticationError.DirectoryExists(path)) { return BookmarkTargetKind.Directory; }
            if (File.Exists(path)) { return BookmarkTargetKind.File; }
            return FileHistoryExecutor.IsConfirmedAbsent(path) ? BookmarkTargetKind.Missing : BookmarkTargetKind.Directory;
        }
        catch (Exception ex)
        {
            if (NetworkAuthenticationError.RecordDenial(path, ex)) { denial = ex; }
            Logger.LogException($"お気に入りの実体を判定できませんでした: {path}", ex);
            return BookmarkTargetKind.Directory;
        }
    }

    /// <summary>実在するフォルダーか。認証を拒否した共有は、同じ共有の残りの項目で試し直さない。</summary>
    internal static bool IsExistingDirectory(string path)
    {
        if (NetworkAuthenticationError.HasRecentDenial(path))
        {
            return false;
        }

        try
        {
            return NetworkAuthenticationError.DirectoryExists(path);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordDenial(path, ex))
        {
            return false;
        }
    }

    /// <summary>実パスを持たない項目か。認証を拒否した共有の項目は、確かめ直さず実パスとして扱う。</summary>
    internal static bool IsMissingPath(string path)
    {
        if (NetworkAuthenticationError.HasRecentDenial(path))
        {
            return false;
        }

        try
        {
            return !NetworkAuthenticationError.DirectoryExists(path) && !File.Exists(path);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordDenial(path, ex))
        {
            return false;
        }
    }

    /// <summary>リンク切れのお気に入りを削除するか確認し、OK なら削除する。</summary>
    private async Task ConfirmRemoveMissingBookmarkAsync(BookmarkNode node, string path, MainWindowViewModel vm)
    {
        var remove = await ConfirmAsync(
            LocalizationService.Text("Text.Bookmarks.MissingTitle"),
            LocalizationService.Text("Text.Bookmarks.MissingMessage", path));
        if (remove)
        {
            vm.RemoveBookmark(node);
        }
    }

    /// <summary>OK / キャンセルの確認ダイアログ。OK を押したときだけ true。
    /// <paramref name="showCancel"/> が false なら OK だけの通知ダイアログになり（Esc でも閉じる）、
    /// 戻り値は意味を持たない。</summary>
    private async Task<bool> ConfirmAsync(string title, string message, string? confirmText = null, bool cancelByDefault = false, bool showCancel = true)
    {
        var parts = ConfirmDialog.Build(
            title, message, ViewModel?.OptUseAcrylicBackground ?? false, confirmText, cancelByDefault, showCancel);
        await ShowConfirmDialogAsync(parts);
        return parts.Confirmed;
    }

    /// <summary>高画質化の前に縮小する大きさを選んでもらう。取りやめたら 0。</summary>
    private async Task<int> ChooseVideoShrinkAsync(string title, string message)
    {
        int[] sizes = VideoEnhanceService.ShrinkSizes;
        var parts = ConfirmDialog.Build(
            title, message, ViewModel?.OptUseAcrylicBackground ?? false, $"{sizes[0]}p", alternativeText: $"{sizes[1]}p");
        await ShowConfirmDialogAsync(parts);
        return parts.Confirmed ? sizes[0] : parts.AlternativeChosen ? sizes[1] : 0;
    }

    private async Task ShowConfirmDialogAsync(ConfirmDialogParts parts)
    {
        Window owner = _mediaViewer is { IsActive: true } viewer ? viewer : this;
        if (ReferenceEquals(owner, this))
        {
            EnsureVisibleForDialog();
        }

        await parts.Dialog.ShowDialog(owner);
    }

    /// <summary>トレイ格納中の所有者には出せず（例外）、最小化中は画面の外に出るため、先に戻す。</summary>
    private void EnsureVisibleForDialog()
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            RestoreFromTray();
        }
    }

    /// <summary>お気に入りに登録されたファイルを関連付けアプリで開く（サイドバーの最近使用したファイルと同じ扱い）。</summary>
    private void OpenBookmarkFile(string path)
    {
        try
        {
            FileLauncher.Open(path);
        }
        catch (Exception ex)
        {
            Logger.LogException($"お気に入りのファイルを開けませんでした: {path}", ex);
            ReportOpenFailure(ex);
        }
    }

    private void ReportOpenFailure(Exception ex)
    {
        if (ViewModel is { } vm) ReportPathFailure(vm, "Text.Common.Open", "Text.Launch.Failed", ex.Message);
    }

    /// <summary>お気に入り項目のクリック後の選択解除と、中クリック / 右クリック。</summary>
    private void BookmarkTree_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not TreeView tree
            || ViewModel is not { } vm
            || (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>() is not { DataContext: BookmarkNode node } item)
        {
            return;
        }

        if (e.InitialPressMouseButton == MouseButton.Left
            && e.KeyModifiers == KeyModifiers.None
            && !node.IsFolder
            && SelectedBookmarkNodes(tree) is [var selected]
            && ReferenceEquals(selected, node))
        {
            tree.UnselectAll();
            return;
        }

        if (e.InitialPressMouseButton == MouseButton.Middle
            && node is { IsFolder: false, IsDirectoryTarget: true, Path: { } midPath })
        {
            vm.OpenInNewTabBackground(midPath);
            e.Handled = true;
            return;
        }

        if (e.InitialPressMouseButton != MouseButton.Right)
        {
            return;
        }

        e.Handled = true;
        ShowBookmarkMenu(tree, item, node, vm, this.PointToScreen(e.GetPosition(this)),
            e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    private void ShowBookmarkMenu(
        TreeView tree, TreeViewItem item, BookmarkNode node, MainWindowViewModel vm,
        PixelPoint screen, bool extendedVerbs)
    {
        var selection = SelectedBookmarkNodes(tree);
        var nodes = selection.Count > 1 && selection.Contains(node) ? selection : [node];

        var paths = nodes.Where(n => n is { IsFolder: false, Path.Length: > 0 }).Select(n => n.Path!).ToList();
        var target = paths.Count > 0
            ? new ContextMenuTarget(ContextMenuSource.Bookmarks, paths, vm, screen)
            {
                AllDirectories = nodes.All(n => n.IsDirectoryTarget),
                BookmarkNodes = nodes,
                ExtendedVerbs = extendedVerbs,
            }
            : null;

        ShowUnifiedContextMenu(item, target, BuildBookmarkOwnEntries(nodes, vm), screen);
    }

    /// <summary>お気に入り固有の項目（登録の解除）。実体の削除は共通部のアイコン行が持つ。</summary>
    /// <remarks>
    /// 共通部の「削除」は実体をごみ箱へ送るので、表示名は「お気に入りから削除」と明確に分ける。
    /// グリフは付けない —— 「登録解除」に当たる字が Segoe MDL2 Assets 側にあるか未確認で、
    /// 外すと Windows 10 で豆腐になるため（ツリー固有項目と同じ判断）。
    /// </remarks>
    private List<ExplorerMenuEntry> BuildBookmarkOwnEntries(List<BookmarkNode> nodes, MainWindowViewModel vm)
        => [new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Bookmarks.Remove"),
            Invoke = () => _ = DeleteBookmarksAsync(nodes, vm),
        }];

    /// <summary>お気に入りペイン背景の右クリック（Chrome 互換: フォルダ追加 / ソート）。</summary>
    private void BookmarkPane_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right
            || sender is not Border bar
            || ViewModel is not { } vm)
        {
            return;
        }

        if ((e.Source as Visual)?.FindAncestorOfType<TreeViewItem>() is not null)
        {
            return;
        }

        e.Handled = true;
        var flyout = new MenuFlyout();

        var addCurrent = new MenuItem { Header = LocalizationService.Text("Text.Bookmarks.AddCurrent") };
        addCurrent.Click += (_, _) => AddCurrentBookmark();
        flyout.Items.Add(addCurrent);

        flyout.Items.Add(new Separator());

        flyout.Items.Add(BuildBookmarkSortMenu(vm, "Text.Bookmarks.SortByName", byPath: false));
        flyout.Items.Add(BuildBookmarkSortMenu(vm, "Text.Bookmarks.SortByPath", byPath: true));

        flyout.ShowAt(bar, showAtPointer: true);
    }

    /// <summary>「名前順で並べ替え ▸ 昇順 / 降順」1 基準ぶんのメニューを作る。</summary>
    private static MenuItem BuildBookmarkSortMenu(MainWindowViewModel vm, string headerKey, bool byPath)
    {
        var parent = new MenuItem { Header = LocalizationService.Text(headerKey) };
        var ascending = new MenuItem { Header = LocalizationService.Text("Text.Sort.Ascending") };
        ascending.Click += (_, _) => vm.SortBookmarks(byPath, ascending: true);
        var descending = new MenuItem { Header = LocalizationService.Text("Text.Sort.Descending") };
        descending.Click += (_, _) => vm.SortBookmarks(byPath, ascending: false);
        parent.Items.Add(ascending);
        parent.Items.Add(descending);
        return parent;
    }

    /// <summary>現在のタブの場所をお気に入りへ追加する（背景メニューとヘッダーボタンで共用）。
    /// 「PC」（ドライブ一覧）も対象。設定タブの CurrentPath は「PC」と同じ空文字なので明示的に除く。</summary>
    private void AddCurrentBookmark()
    {
        if (ViewModel is { SelectedTab: { IsSettingsTab: false } tab } vm)
        {
            vm.AddBookmark(tab.CurrentPath);
        }
    }

    private void BookmarkAddSelectionOrCurrent_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { SelectedTab: { IsSettingsTab: false } tab } vm)
        {
            vm.AddBookmarks(MainWindowViewModel.ResolveBookmarkAddPaths(tab.CurrentPath, tab.Selection));
        }
    }

    /// <summary>右クリックメニューから実行された Quick Access の Shell verb を、左ペインへ即時反映する。</summary>
    private void ReflectQuickAccessShellVerb(string? verb, IReadOnlyList<string> paths)
    {
        if (ViewModel is not { } vm || paths.Count == 0)
        {
            return;
        }

        if (string.Equals(verb, "pintohome", StringComparison.OrdinalIgnoreCase))
        {
            var newPaths = vm.GetNewQuickAccessPaths(paths);
            if (newPaths.Count == 0)
            {
                return;
            }

            var insertionIndex = vm.SidebarItems.OfType<SidebarLink>().Count(link => link.IsQuickAccess);
            foreach (var path in newPaths)
            {
                vm.PlaceQuickAccessPath(path, insertionIndex++);
            }
            _ = vm.RefreshSidebarAfterQuickAccessChangeAsync(newPaths, expectedPresent: true);
        }
        else if (string.Equals(verb, "unpinfromhome", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var path in paths)
            {
                vm.RemoveQuickAccessPath(path);
            }
            _ = vm.RefreshSidebarAfterQuickAccessChangeAsync(paths, expectedPresent: false);
        }
    }

    private void BookmarkSortByName_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.SortBookmarks(byPath: false, ascending: true);

    private void BookmarkSortByNameDesc_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.SortBookmarks(byPath: false, ascending: false);

    private void BookmarkSortByPath_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.SortBookmarks(byPath: true, ascending: true);

    private void BookmarkSortByPathDesc_Click(object? sender, RoutedEventArgs e)
        => ViewModel?.SortBookmarks(byPath: true, ascending: false);

    /// <summary>
    /// 詳細表示を横スクロールしたとき、列ヘッダーを同じ量だけずらして行と揃える。
    ///
    /// ヘッダーは一覧の外（別の Grid 行）に置いてあるので、一覧のスクロールには乗らない。
    /// ヘッダーごと一つの ScrollViewer へ入れる手もあるが、そうすると一覧の縦方向の
    /// 仮想化スクロールと入れ子になってしまうため、位置合わせだけをここで行う。
    ///
    /// ヘッダーは DataTemplate の中にあり x:Name では引けない（NameScope に登録されない）ので、
    /// ずらす量はタブの ViewModel が持つ Transform へ書き込み、XAML 側がそれをまるごと束縛する。
    /// </summary>
    private void DetailsList_DataContextChanged(object? sender, EventArgs e)
    {
        if (sender is not Control list)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => UpdateDetailsListMetrics(list), DispatcherPriority.Background);
    }

    private void DetailsList_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is Control list)
        {
            UpdateDetailsListMetrics(list);
        }
    }

    private static void UpdateDetailsListMetrics(Control list)
    {
        if (list.DataContext is TabViewModel tab
            && list.FindDescendantOfType<ScrollViewer>() is { } scroll)
        {
            ApplyDetailViewportMetrics(tab, scroll.Offset.X, scroll.Viewport.Width);
            ReserveHorizontalScrollBarSpace(list, scroll);
        }
    }

    /// <summary>
    /// 詳細行の左右余白。ListBoxItem の左右 4px と、内容の左 8px を除くと、
    /// ヘッダーの左 12px と列の開始位置が一致し、右端にも 4px だけ残る。
    /// </summary>
    private const double DetailsHorizontalInsets = 16;

    internal static void ApplyDetailViewportMetrics(TabViewModel tab, double offsetX, double viewportWidth)
    {
        tab.SetDetailHeaderOffset(offsetX);
        tab.SetDetailContentWidth(Math.Max(0, viewportWidth - DetailsHorizontalInsets));
    }

    /// <summary>水平スクロールバーの高さ（Fluent の ScrollBar 太さ + 余白）。</summary>
    private const double HorizontalScrollBarReserve = 14;

    /// <summary>
    /// Avalonia の Auto 表示が等幅や小数丸めでもバーを残さないよう、実用上の超過だけを判定する。
    /// </summary>
    internal static bool HasMeaningfulHorizontalOverflow(double extentWidth, double viewportWidth)
        => double.IsFinite(extentWidth)
           && double.IsFinite(viewportWidth)
           && extentWidth - viewportWidth > 0.5;

    /// <summary>
    /// 水平スクロールバーが出ている間だけ、一覧の下端に同じ高さの余白を確保する。
    /// Avalonia のスクロールバーは内容の上に重なって描かれる（レイアウト上の場所を取らない）ため、
    /// 最下部までスクロールしても最後の 1 行がスクロールバーに隠れたままになる（実測: 詳細表示で
    /// 最終行の下半分が欠ける）。余白は ScrollViewer の内側に入るのでスクロール量に加算され、
    /// 最終行を最後まで送り出せるようになる。
    /// </summary>
    private static void ReserveHorizontalScrollBarSpace(Control list, ScrollViewer scroll)
    {
        if (list is not TemplatedControl target)
        {
            return;
        }

        var needed = HasMeaningfulHorizontalOverflow(scroll.Extent.Width, scroll.Viewport.Width)
            ? HorizontalScrollBarReserve
            : 0;
        var padding = target.Padding;
        if (Math.Abs(padding.Bottom - needed) > 0.1)
        {
            target.Padding = new Thickness(padding.Left, padding.Top, padding.Right, needed);
        }
    }

    private void FileListScroll_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is Control list && list.FindDescendantOfType<ScrollViewer>() is { } scroll)
        {
            ReserveHorizontalScrollBarSpace(list, scroll);
        }
    }

    private void ColumnThumb_DragStarted(object? sender, VectorEventArgs e)
    {
        ClearColumnResizeState();
        if (sender is not Thumb { DataContext: DetailColumnViewModel } thumb)
        {
            return;
        }

        _columnResizeStartPoint = new Point(e.Vector.X, e.Vector.Y);
        if (thumb.TranslatePoint(_columnResizeStartPoint, this) is not { } pointer)
        {
            return;
        }

        _columnResizeThumb = thumb;
        _columnResizeLastPointerX = pointer.X;
    }

    private void ColumnThumb_DragDelta(object? sender, VectorEventArgs e)
    {
        if (sender is not Thumb { DataContext: DetailColumnViewModel column } thumb
            || !ReferenceEquals(thumb, _columnResizeThumb))
        {
            return;
        }

        var currentLocalPoint = new Point(
            _columnResizeStartPoint.X + e.Vector.X,
            _columnResizeStartPoint.Y + e.Vector.Y);
        if (thumb.TranslatePoint(currentLocalPoint, this) is not { } pointer)
        {
            return;
        }

        var delta = pointer.X - _columnResizeLastPointerX;
        _columnResizeLastPointerX = pointer.X;
        column.Owner.ResizeDetailColumn(column, delta);
    }

    private void ColumnThumb_DragCompleted(object? sender, VectorEventArgs e)
    {
        if (sender is Thumb { DataContext: DetailColumnViewModel column }
            && ReferenceEquals(sender, _columnResizeThumb))
        {
            column.Owner.CompleteDetailColumnResize();
        }

        ClearColumnResizeState();
    }

    private void ClearColumnResizeState()
    {
        _columnResizeThumb = null;
        _columnResizeStartPoint = default;
        _columnResizeLastPointerX = 0;
    }

    private void DetailColumn_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        EndColumnDrag();
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || (e.Source as Visual)?.FindAncestorOfType<Button>()?.DataContext is not DetailColumnViewModel column)
            return;

        _columnDrag = column;
        _columnDragStart = e.GetPosition(this);
    }

    private void DetailColumn_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_columnDrag is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(this);
        if (!_columnDragActive && Math.Abs(point.X - _columnDragStart.X) < 8) return;
        _columnDragActive = true;
        _columnDrag.IsDragging = true;

        var target = ColumnDropTargetAt(point);
        SetColumnDropTarget(target);
        if (target is not null) e.Handled = true;
    }

    /// <summary>指定位置へ離したときの移動先。見出し（右端の幅つまみを含む）の上だけで、自分の列、
    /// 見出し行の外、別の一覧の見出しは移動先にしない。</summary>
    private DetailColumnViewModel? ColumnDropTargetAt(Point point)
    {
        var target = (this.InputHitTest(point) as Visual)?.GetSelfAndVisualAncestors()
            .OfType<Border>()
            .FirstOrDefault(border => border.Classes.Contains("detailcolumn"))
            ?.DataContext as DetailColumnViewModel;
        return target is not null && target != _columnDrag && target.Owner == _columnDrag?.Owner ? target : null;
    }

    private void SetColumnDropTarget(DetailColumnViewModel? target)
    {
        if (_columnDropTarget is not null) _columnDropTarget.IsDropTarget = false;
        _columnDropTarget = target;
        if (target is not null) target.IsDropTarget = true;
    }

    private void DetailColumn_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_columnDragActive)
        {
            e.Handled = true;
            SetColumnDropTarget(ColumnDropTargetAt(e.GetPosition(this)));
        }

        if (_columnDrag is not null && _columnDropTarget is not null)
            _columnDrag.Owner.MoveDetailColumn(_columnDrag, _columnDropTarget);
        EndColumnDrag();
    }

    private void EndColumnDrag()
    {
        if (_columnDrag is not null) _columnDrag.IsDragging = false;
        if (_columnDropTarget is not null) _columnDropTarget.IsDropTarget = false;
        _columnDrag = null;
        _columnDropTarget = null;
        _columnDragActive = false;
    }

    /// <summary>
    /// ファイル一覧のダブルクリックは DoubleTapped ジェスチャではなく ClickCount で判定して開く。
    ///
    /// Avalonia の Gestures は「1 回目と 2 回目のプレスの e.Source が同一インスタンス」のときだけ
    /// DoubleTapped を発火する（Gestures.cs の target == source 比較。12.1.1 で確認）。ファイル一覧の
    /// 行では、絵文字 → サムネイル / シェルアイコンの非同期差し替えと、移動直後の行の実体化が
    /// クリックの合間に挟まるため、ヒット要素が入れ替わって本物のダブルクリックが不発になっていた。
    /// 実測（フォルダーを開いた直後の連打 7 回）: 7 回全てが ScrollContentPresenter / StackPanel →
    /// Image の不一致で DoubleTapped 不発、一方 ClickCount は全て正しく 2 を数えていた。
    /// ClickCount は MouseDevice が時間とダブルクリック矩形だけで数える（エクスプローラーの
    /// WM_LBUTTONDBLCLK と同じ原理）ので、要素の入れ替わりに影響されない。
    ///
    /// ListBoxItem は選択処理でプレスを Handled にするため、Window の handledEventsToo で受ける
    /// （DragSource_PointerPressed と同じ理由）。偶数プレスで発火させるのも Win32 の
    /// DOWN → DBLCLK → DOWN → DBLCLK の交互パターンに合わせたもの。
    /// </summary>
    private void FileListOpen_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount % 2 != 0 || e.Source is not Visual source)
        {
            return;
        }

        var list = source.FindAncestorOfType<ListBox>(includeSelf: true);
        if (list is null
            || !(list.Classes.Contains("files") || list.Classes.Contains("icons"))
            || list.DataContext is not TabViewModel tab)
        {
            return;
        }

        if (!e.GetCurrentPoint(list).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (IsEmbeddedFileListControl(source, list))
        {
            return;
        }

        if (!IsDetailsBackgroundColumnHit(list, e.Source)
            && source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is FileSystemEntry entry)
        {
            var inStrip = list.Classes.Contains("gallerystrip");
            if (inStrip ? !TryOpenInGalleryFullScreen(tab, entry) : !TryOpenInViewer(tab, entry))
            {
                tab.Open(entry);
            }

            return;
        }

        ExecuteBackgroundClickAction(tab, ViewModel?.OptBackgroundDoubleClickAction);
    }

    private static bool IsEmbeddedFileListControl(Visual source, ListBox list)
    {
        for (var visual = source; visual is not null && !ReferenceEquals(visual, list);
             visual = visual.GetVisualParent() as Visual)
        {
            if (visual is CheckBox or ScrollBar or Button or TextBox or Thumb)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 設定が ON なら、画像・動画のダブルクリックを別ウィンドウのビューアーで受ける。
    /// 開いたら true（呼び出し側は関連付けでの起動をしない）。表示モードは切り替えない。
    ///
    /// これは Kiriha の中だけの動作で、Windows の関連付け（エクスプローラーからのダブルクリック）
    /// には触らない。関連付けを取ると、他のアプリで開きたいファイルまで奪ってしまうため。
    /// </summary>
    internal bool TryOpenInViewer(TabViewModel tab, FileSystemEntry entry)
    {
        if (ViewModel is not { } vm || !vm.ShouldOpenInViewer(entry))
        {
            return false;
        }

        var (items, index) = MediaViewerViewModel.BuildItems(tab.Entries, entry);

        void AfterFileChange() => RefreshAfterShellOperation(tab);

        async void FollowRename(string oldPath, string newPath)
        {
            vm.FollowRename(oldPath, newPath);
            if (RenameWorkflow.IsCaseOnly(oldPath, newPath))
            {
                await vm.RefreshSidebarTreeAsync();
            }
        }

        if (_mediaViewer is { } viewer)
        {
            viewer.Open(items, index, AfterFileChange, FollowRename);
            return true;
        }

        viewer = new MediaViewerWindow(vm.SaveMediaViewerBounds);
        _mediaViewer = viewer;
        viewer.ViewModel.RenamedByHistory += FollowRename;
        viewer.Closed += (_, _) =>
        {
            if (ReferenceEquals(_mediaViewer, viewer))
            {
                _mediaViewer = null;
            }

            UseAsFileOperationOwner(this);
        };
        viewer.Activated += (_, _) =>
        {
            UseAsFileOperationOwner(viewer);
            _memoryTrimmer?.OnActivated();
        };
        viewer.Deactivated += (_, _) => _memoryTrimmer?.OnDeactivated();

        var workArea = Screens.ScreenFromWindow(this)?.WorkingArea;
        var frame = MediaViewerPlacement.Resolve(
            vm.MediaViewerPlacement,
            workArea is { } wa ? (wa.X, wa.Y, wa.Width, wa.Height) : null,
            RenderScaling,
            WindowPlacementService.IsPositionOnAnyMonitor);
        viewer.ApplyFrame(frame);
        viewer.Open(items, index, AfterFileChange, FollowRename);
        viewer.Show();
        return true;
    }

    private static void UseAsFileOperationOwner(Window window)
    {
        if (window.TryGetPlatformHandle() is { } handle)
        {
            FileOperationService.SetOwnerWindow(handle.Handle);
        }
    }

    /// <summary>
    /// フィルムストリップ上のダブルクリック専用。既にギャラリーの中なので、従来どおり
    /// ギャラリーの全画面で開く（ビューアーのウィンドウは重ねない）。
    /// </summary>
    private bool TryOpenInGalleryFullScreen(TabViewModel tab, FileSystemEntry entry)
    {
        if (ViewModel is not { } vm || !vm.ShouldOpenInViewer(entry))
        {
            return false;
        }

        tab.OpenInGallery(entry);
        vm.IsGalleryFullScreen = true;
        return true;
    }

    /// <summary>フォルダー背景のダブル / ホイールクリックに割り当てられた動作を実行する。</summary>
    private static void ExecuteBackgroundClickAction(TabViewModel tab, string? action)
    {
        switch (action)
        {
            case "Up":
                tab.GoUpCommand.Execute(null);
                break;
            case "Refresh":
                tab.RefreshCommand.Execute(null);
                break;
        }
    }

    /// <summary>タブのダブル / ホイールクリックに割り当てられた動作を実行する。</summary>
    private void ExecuteTabClickAction(TabViewModel tab, string? action)
    {
        switch (action)
        {
            case "Pin":
                tab.TogglePinCommand.Execute(null);
                break;
            case "Close":
                if (!tab.IsPinned)
                {
                    ViewModel?.CloseTabCommand.Execute(tab);
                }

                break;
        }
    }

    /// <summary>タブ行のダブルクリック（設定で動作を選択）。閉じるボタン等の連打では発火させない。</summary>
    private void TabRow_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Grid { DataContext: TabViewModel tab }
            && (e.Source as Visual)?.FindAncestorOfType<Button>() is null)
        {
            ExecuteTabClickAction(tab, ViewModel?.OptTabDoubleClickAction);
            e.Handled = true;
        }
    }

    private void FileList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { DataContext: TabViewModel tab } listBox
            && listBox.IsEffectivelyVisible
            && ReferenceEquals(ViewModel?.SelectedTab, tab)
            && !_bulkSelectionLists.Contains(listBox))
        {
            tab.SetSelection(GetSelectedEntries(listBox));
        }
    }

    /// <summary>ギャラリー表示中の Esc をトンネル段階で拾い、全画面表示 → ギャラリーの順に 1 段ずつ抜ける。</summary>
    private void GalleryEscape_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape
            || ViewModel is not { SelectedTab: { IsGalleryView: true, IsEditingPath: false } tab } vm
            || FocusManager?.GetFocusedElement() is TextBox
            || MediaViewerWindow.IsForOpenDropDown(e.Source, FocusManager?.GetFocusedElement()))
        {
            return;
        }

        if (vm.IsGalleryFullScreen)
        {
            vm.IsGalleryFullScreen = false;
        }
        else
        {
            tab.LeaveGallery();
        }

        e.Handled = true;
    }

    /// <summary>
    /// ギャラリー中の矢印キーを、スライダーなどにフォーカスがあっても同じ動作にする。
    ///
    /// バブル段階（GalleryImage_KeyDown / FileList_KeyDown）だけでは、コントロールバーの
    /// スライダーやボタンにフォーカスがあるときに Slider の既定動作（値の増減＝シーク）が先に
    /// 消費してしまう。ここで先に確定させる。
    /// </summary>
    private void GalleryArrows_KeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { SelectedTab: { IsGalleryView: true, IsEditingPath: false } tab }
            || FocusManager?.GetFocusedElement() is TextBox
            || e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            || MediaViewerWindow.IsForOpenDropDown(e.Source, FocusManager?.GetFocusedElement()))
        {
            return;
        }

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.Up when !ctrl && !e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                tab.AdjustGalleryGamma(1);
                break;
            case Key.Down when !ctrl && !e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                tab.AdjustGalleryGamma(-1);
                break;
            case Key.Left when ctrl:
                tab.MoveGallerySelection(-1);
                break;
            case Key.Right when ctrl:
                tab.MoveGallerySelection(1);
                break;
            case Key.Left or Key.Right when !e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                var direction = e.Key == Key.Left ? -1 : 1;
                if (!TryHandleGalleryVideoArrow(tab, direction)) tab.MoveGallerySelection(direction);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>画像の左端に重なる「前の画像へ」ボタン。</summary>
    private void GalleryPrev_Click(object? sender, RoutedEventArgs e)
        => MoveGallerySelectionFromOverlay(-1);

    /// <summary>画像の右端に重なる「次の画像へ」ボタン。</summary>
    private void GalleryNext_Click(object? sender, RoutedEventArgs e)
        => MoveGallerySelectionFromOverlay(1);

    /// <summary>オーバーレイのボタンからの画像送り。押した直後もオーバーレイを出したままにする
    /// （連続で押せるように、自動で引っ込むまでの時間も測り直す）。</summary>
    private void MoveGallerySelectionFromOverlay(int delta)
    {
        if (ViewModel?.SelectedTab is not { IsSettingsTab: false } tab)
        {
            return;
        }

        tab.MoveGallerySelection(delta);
        ShowGalleryOverlay(tab);
    }

    /// <summary>ギャラリーのサイドパネルの全画面表示ボタン。</summary>
    private void GalleryFullScreen_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            vm.IsGalleryFullScreen = !vm.IsGalleryFullScreen;
        }
    }

    /// <summary>ギャラリーの全画面表示をウィンドウへ反映する（タイトルバーとタブバーの畳みは XAML 側）。</summary>
    private void ApplyGalleryFullScreen(bool fullScreen)
    {
        RootGrid.RowDefinitions[0].Height = new GridLength(fullScreen ? 0 : 32);

        if (fullScreen)
        {
            if (WindowState == WindowState.FullScreen)
            {
                _galleryOwnsFullScreen = false;
                return;
            }

            _preGalleryFullScreenState = WindowState;
            _galleryOwnsFullScreen = true;
            EnterFullScreen();
        }
        else if (_galleryOwnsFullScreen)
        {
            _galleryOwnsFullScreen = false;
            WindowState = _preGalleryFullScreenState;
        }
    }

    /// <summary>サイドパネルの終了ボタンでギャラリー表示を終了する。</summary>
    private void GalleryClose_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is TabViewModel tab)
        {
            tab.LeaveGallery();
        }
    }

    private void GalleryImage_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _galleryImageArea = sender as Panel;

        if (IsGalleryOverlaySource(e.Source))
        {
            return;
        }

        (sender as Control)?.Focus();

        var isVideo = ViewModel?.SelectedTab is { IsSettingsTab: false, Video.IsVideoPreview: true };

        _galleryPanOrigin = !isVideo
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            && ViewModel?.SelectedTab is { IsSettingsTab: false, IsGalleryZoomed: true }
            ? e.GetPosition(this)
            : null;
        _galleryVideoClickOrigin = isVideo && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            ? e.GetPosition(this)
            : null;
        UpdateGalleryCursor(sender as Control);
    }

    /// <summary>プレビュー領域でのマウス移動。拡大中の画像移動と、オーバーレイの表示起こしを行う。</summary>
    private void GalleryImage_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (ViewModel?.SelectedTab is not { IsSettingsTab: false } tab)
        {
            return;
        }

        _galleryImageArea = sender as Panel;

        if (_galleryPanOrigin is { } origin)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                var current = e.GetPosition(this);
                tab.PanGalleryBy(current.X - origin.X, current.Y - origin.Y);
                _galleryPanOrigin = current;
            }
            else
            {
                _galleryPanOrigin = null;
            }
        }

        UpdateGalleryCursor(sender as Control);

        ShowGalleryOverlay(tab);
    }

    private void GalleryImage_DataContextChanged(object? sender, EventArgs e)
    {
        if (sender is not Control imageArea)
        {
            return;
        }

        _galleryImageArea = imageArea as Panel;

        Dispatcher.UIThread.Post(
            () => ApplyGalleryViewportMetrics(imageArea, imageArea.Bounds.Size),
            DispatcherPriority.Background);
    }

    /// <summary>メイン画像領域の大きさを ViewModel へ伝える（拡大の基準点を領域中心にするため）。</summary>
    private void GalleryImage_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (sender is Control imageArea)
        {
            _galleryImageArea = imageArea as Panel;
            ApplyGalleryViewportMetrics(imageArea, e.NewSize);
        }
    }

    /// <summary>拡大率の違うモニターへ移ると、論理寸法が同じでも物理寸法は変わる。</summary>
    private void OnGalleryScalingChanged(object? sender, EventArgs e)
    {
        if (_galleryImageArea is { } imageArea)
        {
            ApplyGalleryViewportMetrics(imageArea, imageArea.Bounds.Size);
        }
    }

    private void ApplyGalleryViewportMetrics(Control imageArea, Size size)
    {
        if (imageArea.DataContext is TabViewModel tab)
        {
            ApplyGalleryViewportMetrics(tab, size, RenderScaling);
        }
    }

    internal static void ApplyGalleryViewportMetrics(TabViewModel tab, Size size, double scaling)
        => tab.SetGalleryViewport(size, scaling);

    /// <summary>領域から出たらオーバーレイを畳む（別の場所を操作しているときに残さない）。</summary>
    private void GalleryImage_PointerExited(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Source, sender))
        {
            return;
        }

        if ((sender as Control)?.DataContext is TabViewModel tab && !IsGalleryOverlayHeldByKeyboard)
        {
            tab.IsGalleryOverlayVisible = false;
        }
    }

    private bool _galleryOverlayKeyboardFocus;

    /// <summary>キーボードでオーバーレイを操作している間は、時間やポインターの退出で隠さない。</summary>
    private bool IsGalleryOverlayHeldByKeyboard
        => _galleryOverlayKeyboardFocus && _galleryImageArea?.IsKeyboardFocusWithin == true;

    private void GalleryImage_GotFocus(object? sender, FocusChangedEventArgs e)
    {
        _galleryImageArea = sender as Panel;
        _galleryOverlayKeyboardFocus = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional
            && IsGalleryOverlaySource(e.Source);
        if (_galleryOverlayKeyboardFocus && ViewModel?.SelectedTab is { IsSettingsTab: false } tab)
        {
            ShowGalleryOverlay(tab);
        }
    }

    /// <summary>イベントの発生元がギャラリーのオーバーレイ（コントロールバー・前後送りボタン）の中か。</summary>
    private static bool IsGalleryOverlaySource(object? source)
        => source is Visual visual
           && visual.GetSelfAndVisualAncestors().OfType<Control>().Any(IsGalleryOverlayControl);

    /// <summary>ギャラリーのオーバーレイ本体（コントロールバー・前後送りボタン）か。</summary>
    private static bool IsGalleryOverlayControl(Control control)
        => control.Classes.Contains("gallerybar") || control.Classes.Contains("gallerynav");

    /// <summary>手のひらツールのカーソル。ドラッグ中は握った手にする。
    /// 動画はクリックで再生 / 一時停止を切り替える操作なので、手のひらではなく通常の矢印にする。</summary>
    private void UpdateGalleryCursor(Control? area)
    {
        if (area is null)
        {
            return;
        }

        if (ViewModel?.SelectedTab is { IsSettingsTab: false, Video.IsVideoPreview: true })
        {
            area.Cursor = Cursor.Default;
            return;
        }

        area.Cursor = _galleryPanOrigin is null ? HandCursors.Open : HandCursors.Grabbing;
    }

    /// <summary>ギャラリーのオーバーレイ（閉じるボタン）を出し、一定時間マウスが止まったら自動で引っ込める。</summary>
    private void ShowGalleryOverlay(TabViewModel tab)
    {
        tab.IsGalleryOverlayVisible = true;
        _videoBarTimer ??= CreateVideoBarTimer();
        _videoBarTimer.Stop();
        _videoBarTimer.Start();
    }

    private DispatcherTimer CreateVideoBarTimer()
    {
        var timer = new DispatcherTimer { Interval = VideoBarHideDelay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ViewModel?.SelectedTab is not { IsSettingsTab: false } tab)
            {
                return;
            }

            var overlays = _galleryImageArea?.GetVisualDescendants().OfType<Control>()
                .Where(IsGalleryOverlayControl);
            if (IsGalleryOverlayHeldByKeyboard || overlays?.Any(c => c.IsPointerOver) == true)
            {
                timer.Start();
                return;
            }

            tab.IsGalleryOverlayVisible = false;
        };
        return timer;
    }

    /// <summary>
    /// ギャラリーで動画を大きく見ているときの ← / → 。再生中は早送り・巻き戻し、
    /// 一時停止中はコマ送りへ割り当てる。扱ったら true（呼び出し側は画像送りをしない）。
    ///
    /// 再生中の早送り・巻き戻しは、大きく見ているとき（全画面表示、またはウィンドウが最大化）に限る。
    /// 小さい窓では従来どおり ← / → で画像を送れるほうが扱いやすいため。
    /// 一時停止中のコマ送りは、一時停止という明示的な操作の結果なので窓の大きさによらず有効にする
    /// （動画は選択すると自動再生されるので、一時停止中に画像送りが塞がれることはない）。
    /// </summary>
    private bool TryHandleGalleryVideoArrow(TabViewModel tab, int direction)
    {
        if (ViewModel is not { } vm)
        {
            return false;
        }

        var paused = tab.Video is { IsVideoPreview: true, IsVideoPlaying: false };
        if (!paused && !vm.IsGalleryFullScreen && WindowState != WindowState.Maximized)
        {
            return false;
        }

        return tab.TryHandleVideoArrow(direction);
    }

    /// <summary>ギャラリーのメイン画像にフォーカスがあるときの一覧向けキー操作（Del / F2 / 切り取り等）。</summary>
    private void GalleryImage_KeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel?.SelectedTab is not { IsSettingsTab: false } tab)
        {
            return;
        }

        var ctrl = ShortcutKeys.IsControl(e.KeyModifiers);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (TryHandleFileOperationKey(tab, e))
        {
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Space when tab.Video.IsVideoPreview:
                if (tab.Video.ToggleVideoPlaybackCommand.CanExecute(null)) tab.Video.ToggleVideoPlaybackCommand.Execute(null);
                break;
            case Key.Left when tab.Video.IsVideoPreview && e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                tab.Video.SeekVideoBy(-VideoPlayerViewModel.SeekStepSeconds);
                break;
            case Key.Right when tab.Video.IsVideoPreview && e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                tab.Video.SeekVideoBy(VideoPlayerViewModel.SeekStepSeconds);
                break;
            case Key.Left when !alt && TryHandleGalleryVideoArrow(tab, -1):
                break;
            case Key.Right when !alt && TryHandleGalleryVideoArrow(tab, 1):
                break;
            case Key.Left when !alt:
                tab.MoveGallerySelection(-1);
                break;
            case Key.Right when !alt:
                tab.MoveGallerySelection(1);
                break;
            case Key.V when ctrl:
                if (tab.PasteCommand.CanExecute(null)) tab.PasteCommand.Execute(null);
                break;
            case Key.Apps:
            case Key.F10 when e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                e.Handled = ShowKeyboardContextMenu(tab,
                    tab.SelectedEntry is { } entry
                        ? ResolveContextSelection(tab.Selection, entry).Select(item => item.FullPath).ToList()
                        : [], sender as Control ?? this);
                return;
            default:
                return;
        }

        e.Handled = true;
    }

    private void GalleryImage_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _galleryPanOrigin = null;
        UpdateGalleryCursor(sender as Control);

        var clickOrigin = _galleryVideoClickOrigin;
        _galleryVideoClickOrigin = null;
        if (clickOrigin is { } origin
            && e.InitialPressMouseButton == MouseButton.Left
            && !IsGalleryOverlaySource(e.Source)
            && ViewModel?.SelectedTab is { IsSettingsTab: false, Video.IsVideoPreview: true } videoTab)
        {
            var moved = e.GetPosition(this) - origin;
            if (Math.Abs(moved.X) <= 4 && Math.Abs(moved.Y) <= 4
                && videoTab.Video.ToggleVideoPlaybackCommand.CanExecute(null))
            {
                videoTab.Video.ToggleVideoPlaybackCommand.Execute(null);
            }
        }

        if (e.InitialPressMouseButton != MouseButton.Right
            || ViewModel?.SelectedTab is not { IsSettingsTab: false } tab
            || tab.SelectedEntry is not { } entry)
        {
            return;
        }

        ShowShellContextMenu(tab,
            ResolveContextSelection(tab.Selection, entry).Select(item => item.FullPath).ToList(), e);
        e.Handled = true;
    }

    private void FileList_KeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not ListBox { DataContext: TabViewModel tab } listBox)
        {
            return;
        }

        var ctrl = ShortcutKeys.IsControl(e.KeyModifiers);
        if (TryHandleFileOperationKey(tab, e))
        {
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Left or Key.Right when !e.KeyModifiers.HasFlag(KeyModifiers.Control)
                                            && !e.KeyModifiers.HasFlag(KeyModifiers.Alt)
                                            && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                                            && listBox.Classes.Contains("gallerystrip")
                                            && TryHandleGalleryVideoArrow(tab, e.Key == Key.Left ? -1 : 1):
                e.Handled = true;
                break;
            case Key.V when ctrl:
                tab.PasteCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.A when ctrl:
                listBox.SelectAll();
                e.Handled = true;
                break;
            case Key.Enter when ShortcutKeys.IsAlt(e.KeyModifiers):
                tab.ShowPropertiesCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape:
                if (listBox.Classes.Contains("gallerystrip"))
                {
                    tab.LeaveGallery();
                }
                else
                {
                    listBox.UnselectAll();
                    tab.NoteUserClearedSelection();
                }

                e.Handled = true;
                break;
            case Key.Apps:
            case Key.F10 when e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                e.Handled = ShowKeyboardContextMenu(tab,
                    listBox.SelectedItem is FileSystemEntry sel
                        ? ResolveContextSelection(listBox, sel).Select(entry => entry.FullPath).ToList()
                        : [], listBox);
                break;
            case Key.Enter:
                if (listBox.Classes.Contains("gallerystrip"))
                {
                    e.Handled = true;
                }
                else if (GetListSelection(listBox).Count > 0)
                {
                    OpenFileListSelection(tab, listBox);
                    e.Handled = true;
                }

                break;
            case Key.Back:
                tab.GoUpCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private static List<FileSystemEntry> GetListSelection(ListBox listBox)
    {
        var selected = GetSelectedEntries(listBox);
        if (selected.Count == 0 && listBox.SelectedItem is FileSystemEntry anchor)
        {
            selected.Add(anchor);
        }

        return selected;
    }

    private static List<FileSystemEntry> ResolveContextSelection(ListBox listBox, FileSystemEntry anchor)
        => ResolveContextSelection(GetListSelection(listBox), anchor);

    /// <summary>押した項目が選択内なら選択全体、それ以外は押した項目だけを対象にする。</summary>
    internal static List<FileSystemEntry> ResolveContextSelection(
        IReadOnlyList<FileSystemEntry> selected, FileSystemEntry anchor)
        => selected.Count > 1 && selected.Contains(anchor) ? selected.ToList() : [anchor];

    private void OpenFileListSelection(TabViewModel tab, ListBox listBox)
    {
        var selected = GetListSelection(listBox);
        if (selected.Count == 1)
        {
            tab.Open(selected[0]);
            return;
        }

        foreach (var entry in selected)
        {
            if (entry.IsDirectory)
            {
                ViewModel?.OpenInNewTab(entry.FullPath);
            }
            else
            {
                tab.Open(entry);
            }
        }
    }

    /// <summary>
    /// 一覧で文字を打ったときの先頭一致ジャンプ（エクスプローラーと同じ。「S」「O」と続けて打つと
    /// SoftwareDistribution へ移る）。KeyDown ではなく TextInput で受けるのは、キーボード配列や
    /// IME を通した「実際に入力された文字」がここへ来るため。
    /// </summary>
    private void FileList_TextInput(object? sender, TextInputEventArgs e)
    {
        if (sender is not ListBox { DataContext: TabViewModel tab } listBox
            || listBox.Classes.Contains("gallerystrip")
            || e.Text is not { Length: > 0 } text)
        {
            return;
        }

        if (tab.TypeAheadSelect(text))
        {
            e.Handled = true;
        }
    }

    private void DragSource_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _fileContextPressList = null;
        _fileContextPressSelection = null;

        _suppressContextMenuAfterDrag = false;

        var properties = e.GetCurrentPoint(this).Properties;
        var isRightPress = properties.IsRightButtonPressed;
        if (!properties.IsLeftButtonPressed && !isRightPress)
        {
            ResetDragSource();
            return;
        }

        var source = e.Source as Visual;
        var listBox = source?.FindAncestorOfType<ListBox>();
        var item = source?.FindAncestorOfType<ListBoxItem>();
        var isFileList = listBox?.Classes.Contains("files") == true
                         || listBox?.Classes.Contains("icons") == true;

        if (listBox is not null && isFileList && source is not null
            && IsEmbeddedFileListControl(source, listBox))
        {
            ResetDragSource();
            return;
        }

        if (listBox is not null && isFileList && item is not null
            && IsDetailsBackgroundColumnHit(listBox, e.Source))
        {
            if (isRightPress || !TryStartMarqueeSelection(listBox, e))
            {
                ResetDragSource();
            }

            return;
        }

        if (listBox is not null && isFileList && item?.DataContext is FileSystemEntry pressedEntry)
        {
            (listBox.DataContext as TabViewModel)?.NoteUserPicked(pressedEntry);
            _dragPressArgs = e;
            _dragListBox = listBox;
            _dragSidebarLink = null;
            _dragButton = isRightPress ? MouseButton.Right : MouseButton.Left;
            var noSelectionModifiers = !e.KeyModifiers.HasFlag(KeyModifiers.Control)
                                       && !e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var currentSelection = GetSelectedEntries(listBox);
            if (isRightPress)
            {
                _dragSelectionSnapshot = item.IsSelected && currentSelection is { Count: > 0 } rightSelection
                    ? rightSelection
                    : [pressedEntry];
                _fileContextPressList = listBox;
                _fileContextPressSelection = _dragSelectionSnapshot;
                if (!item.IsSelected)
                {
                    ApplyBulkSelection(listBox, _dragSelectionSnapshot);
                }

                item.Focus();
                e.Handled = true;
            }
            else
            {
                _dragSelectionSnapshot = noSelectionModifiers
                                         && item.IsSelected
                                         && currentSelection is { Count: > 1 } selected
                    ? selected
                    : null;
            }
            _dragStartPoint = e.GetPosition(this);
            _dragInProgress = false;

            if (!isRightPress && _dragSelectionSnapshot is not null)
            {
                _dragPressCollapseEntry = pressedEntry;
                listBox.Selection.AnchorIndex = listBox.IndexFromContainer(item);
                item.Focus();
                e.Handled = true;
            }

            return;
        }

        if (listBox is not null && isFileList)
        {
            if (isRightPress || !TryStartMarqueeSelection(listBox, e))
            {
                ResetDragSource();
            }

            return;
        }

        if (listBox?.Classes.Contains("sidebar") == true
            && item?.DataContext is SidebarLink
            {
                IsShellCommand: false,
                Path: var path
            } link
            && path != FileSystemService.ComputerPath)
        {
            _dragPressArgs = e;
            _dragListBox = listBox;
            _dragSidebarLink = link;
            _dragButton = isRightPress ? MouseButton.Right : MouseButton.Left;
            _dragSelectionSnapshot = null;
            _dragStartPoint = e.GetPosition(this);
            _dragInProgress = false;
            return;
        }

        if (ViewModel?.OptSidebarTreeDragDisabled != true
            && source?.FindAncestorOfType<FolderTreeRow>(true)?.Node is { Path.Length: > 0 } treeNode
            && treeNode.Path != FileSystemService.ComputerPath)
        {
            _dragPressArgs = e;
            _dragListBox = null;
            _dragSidebarLink = null;
            _dragButton = isRightPress ? MouseButton.Right : MouseButton.Left;
            _dragFolderPath = treeNode.Path;
            _dragSelectionSnapshot = null;
            _dragStartPoint = e.GetPosition(this);
            _dragInProgress = false;
            return;
        }

        if (FindAddressDragHandle(source) is { DataContext: TabViewModel { CurrentPath.Length: > 0 } addressTab }
            && addressTab.CurrentPath != FileSystemService.ComputerPath)
        {
            _dragPressArgs = e;
            _dragListBox = null;
            _dragSidebarLink = null;
            _dragButton = isRightPress ? MouseButton.Right : MouseButton.Left;
            _dragFolderPath = addressTab.CurrentPath;
            _dragSelectionSnapshot = null;
            _dragStartPoint = e.GetPosition(this);
            _dragInProgress = false;
            return;
        }

        ResetDragSource();
    }

    /// <summary>アドレスバー左端のドラッグ取っ手（<c>addressdrag</c> クラス）を祖先からたどる。
    /// タブごとの DataTemplate の中にあるため x:Name では届かず、クラスで拾う。</summary>
    private static Control? FindAddressDragHandle(Visual? source)
        => source?.GetSelfAndVisualAncestors()
            .OfType<Control>()
            .FirstOrDefault(control => control.Classes.Contains("addressdrag"));

    /// <summary>フォルダー 1 つを掴むドラッグの対象パス（押下時に記録、閾値超過で発火）。
    /// フォルダーツリーのノードと、アドレスバー左端の取っ手が使う。</summary>
    private string? _dragFolderPath;

    private void DragSource_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_marqueeListBox is not null && ReferenceEquals(e.Pointer, _marqueePointer))
        {
            UpdateMarqueeSelection(e);
            return;
        }

        if (_dragPressArgs is null || _dragInProgress || (_dragListBox is null && _dragFolderPath is null))
        {
            return;
        }

        var properties = e.GetCurrentPoint(this).Properties;
        var buttonStillDown = _dragButton == MouseButton.Right
            ? properties.IsRightButtonPressed
            : properties.IsLeftButtonPressed;
        if (!buttonStillDown)
        {
            ResetDragSource();
            return;
        }

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStartPoint.X) < 6 && Math.Abs(pos.Y - _dragStartPoint.Y) < 6)
        {
            return;
        }

        var rightDrag = _dragButton == MouseButton.Right;

        if (_dragSidebarLink is { } sidebarLink)
        {
            _dragInProgress = true;
            _ = StartDragAsync(
                refreshTab: null,
                [(sidebarLink.Path, !sidebarLink.IsFile)],
                _dragPressArgs,
                rightDrag);
            return;
        }

        if (_dragFolderPath is { } folderPath)
        {
            _dragInProgress = true;
            _ = StartDragAsync(refreshTab: null, [(folderPath, true)], _dragPressArgs, rightDrag);
            return;
        }

        if (_dragListBox!.DataContext is not TabViewModel tab)
        {
            ResetDragSource();
            return;
        }

        var selection = _dragSelectionSnapshot
                        ?? GetSelectedEntries(_dragListBox);
        if (selection is not { Count: > 0 })
        {
            ResetDragSource();
            return;
        }

        _dragInProgress = true;
        _ = StartDragAsync(
            tab,
            selection.Select(entry => (entry.FullPath, entry.IsDirectory)).ToList(),
            _dragPressArgs,
            rightDrag);
    }

    private void DragSource_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_marqueeListBox is not null && ReferenceEquals(e.Pointer, _marqueePointer))
        {
            var wasActive = _marqueeActive;
            ResetMarqueeSelection(releasePointer: true);
            if (wasActive)
            {
                e.Handled = true;
            }

            return;
        }

        if (!_dragInProgress)
        {
            if (_dragPressCollapseEntry is { } collapseTo
                && _dragListBox is { } pressList
                && e.InitialPressMouseButton == MouseButton.Left)
            {
                ApplyBulkSelection(pressList, [collapseTo]);
            }

            ResetDragSource();
        }
    }

    /// <summary>複数選択中の項目を押下したとき、クリック確定（リリース）で選択をこの1件へ縮める対象。</summary>
    private FileSystemEntry? _dragPressCollapseEntry;

    private void DismissPathEditing_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel?.SelectedTab is not { IsEditingPath: true } tab)
        {
            return;
        }

        if (e.Source is Visual visual
            && (visual is TextBox || visual.FindAncestorOfType<TextBox>() is not null))
        {
            return;
        }

        tab.CancelPathEditing();
    }

    private async Task CopyCurrentPathToClipboardAsync(TabViewModel tab)
    {
        if (Clipboard is not null)
        {
            var text = tab.CurrentPath == FileSystemService.ComputerPath ? "PC" : tab.CurrentPath;
            try
            {
                await Clipboard.SetTextAsync(text);
            }
            catch (Exception ex)
            {
                ReportTextCopyFailure(ex);
                return;
            }

            ShowActionToast(
                LocalizationService.Text("Text.Common.CopyPath"),
                LocalizationService.Text("Text.Toast.PathCopied", text));
        }
    }

    /// <summary>連続表示時に古い非表示タイマーが新しいトーストを消さないための世代番号。</summary>
    private int _actionToastRevision;

    /// <summary>
    /// アドレスバー直下に一時通知トーストを表示する（約1.8秒でフェードアウト）。
    /// label は操作名のチップ（「コピー」「切り取り」など）、message は結果の説明。
    /// </summary>
    private void ShowActionToast(string label, string message)
    {
        var revision = ++_actionToastRevision;
        ActionToastLabel.Text = label;
        ActionToastAnnouncement.Text = null;
        ActionToastAnnouncement.Text = message;
        ActionToastText.Text = message;
        ActionToast.IsVisible = true;
        ActionToast.Opacity = 1;
        DispatcherTimer.RunOnce(() =>
        {
            if (revision != _actionToastRevision)
            {
                return;
            }

            ActionToast.Opacity = 0;
            DispatcherTimer.RunOnce(() =>
            {
                if (revision == _actionToastRevision)
                {
                    ActionToastAnnouncement.Text = null;
                    ActionToast.IsVisible = false;
                }
            }, TimeSpan.FromMilliseconds(200));
        }, TimeSpan.FromMilliseconds(1800));
    }

    private async Task StartDragAsync(
        TabViewModel? refreshTab,
        IReadOnlyList<(string Path, bool IsDirectory)> entries,
        PointerPressedEventArgs pressArgs,
        bool rightDrag)
    {
        var resolveWatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var transfer = new DataTransfer();
            var previewEntries = new List<(string Path, bool IsDirectory)>();

            var paths = entries.Select(entry => entry.Path).Where(path => !IsDriveRoot(path)).ToList();
            if (paths.Any(path => NetworkAuthenticationError.GetAccessRoot(path) is not null)
                && await Task.Run(() => FileOperationService.CheckShareAuthentication(paths)) is { } denied)
            {
                ShellContextMenuService.ReportProblem?.Invoke(paths, denied.NativeErrorCode);
                return;
            }

            var (candidates, skipped) = SelectDragEntries(entries);
            if (skipped.Count > 0)
            {
                Logger.Log($"名前が別の項目として解釈されるためドラッグから外しました: {skipped.Count} 件", LogLevel.Warning);
                ShellContextMenuService.ReportProblem?.Invoke(skipped, 0);
            }

            foreach (var entry in candidates)
            {
                IStorageItem? item = entry.IsDirectory
                    ? await StorageProvider.TryGetFolderFromPathAsync(entry.Path)
                    : await StorageProvider.TryGetFileFromPathAsync(entry.Path);
                if (item is not null)
                {
                    transfer.Add(DataTransferItem.CreateFile(item));
                    previewEntries.Add(entry);
                }
            }

            if (previewEntries.Count == 0)
            {
                if (candidates.Count > 0)
                {
                    Logger.Log(
                        $"ドラッグを開始できませんでした: 項目をシェルから取得できません（{resolveWatch.ElapsedMilliseconds}ms）",
                        LogLevel.Warning);
                }

                return;
            }

            var resolveMs = resolveWatch.ElapsedMilliseconds;

            var allowed = FileDropPolicy.AllEffects;
            if (rightDrag)
            {
                _rightButtonDragObserved = true;
                _suppressContextMenuAfterDrag = true;
            }

            _activeDragEntries = previewEntries;

            try
            {
                _fileDragPreview = new DragPreviewWindow(previewEntries);
                _fileDragPreview.Show(this);
            }
            catch (Exception ex)
            {
                Logger.LogException("ドラッグ追従カードを表示できませんでした", ex);
                CloseFileDragPreview();
            }

            var beforeButtons = MouseButtonState.Describe();
            var pointerType = pressArgs.Pointer.Type;
            var pointerPrimary = pressArgs.Pointer.IsPrimary;
            var dragWatch = System.Diagnostics.Stopwatch.StartNew();
            var effect = await DragDrop.DoDragDropAsync(pressArgs, transfer, allowed);
            if (dragWatch.ElapsedMilliseconds < 200 && effect == DragDropEffects.None)
            {
                Logger.Log(
                    $"ドラッグが即座に終了しました: 項目の取得 {resolveMs}ms, ドラッグ {dragWatch.ElapsedMilliseconds}ms,"
                    + $" ポインター={pointerType}, プライマリ={pointerPrimary}, 開始前={beforeButtons}, 終了後={MouseButtonState.Describe()}",
                    LogLevel.Warning);
            }
            else if (resolveMs >= 500)
            {
                Logger.Log($"ドラッグ開始前の項目の取得が遅延: {resolveMs}ms", LogLevel.Warning);
            }

            if (refreshTab is not null && effect.HasFlag(DragDropEffects.Move))
            {
                RefreshAfterShellOperation(refreshTab);
            }
        }
        catch (Exception ex)
        {
            Logger.LogException("ファイルのドラッグに失敗しました", ex);
        }
        finally
        {
            _activeDragEntries = null;
            CloseFileDragPreview();
            ClearFileDropVisual();
            ResetDragSource();
        }
    }

    /// <summary>ドラッグで渡す項目を選ぶ。ドライブ直下（PC 階層や左ペインの C: など）は、フォルダーへのドロップが
    /// ドライブ中身の移動・コピーになり得るので外す。名前が別の項目になるものは別に返す。
    /// ドラッグ元の 3 経路（ファイル一覧 / 左ペイン / ツリー）はすべてここを通る。</summary>
    internal static (List<(string Path, bool IsDirectory)> Entries, List<string> Skipped) SelectDragEntries(
        IReadOnlyList<(string Path, bool IsDirectory)> entries)
    {
        var selected = new List<(string Path, bool IsDirectory)>();
        var skipped = new List<string>();
        foreach (var entry in DistinctByPath(entries).Where(entry => !IsDriveRoot(entry.Path)))
        {
            if (ShellContextMenuService.IsExactTarget(entry.Path)) selected.Add(entry);
            else skipped.Add(entry.Path);
        }

        return (selected, skipped);
    }

    /// <summary>同じパスの重複を取り除く（Windows のパスは大文字小文字を区別しない）。</summary>
    private static List<(string Path, bool IsDirectory)> DistinctByPath(
        IReadOnlyList<(string Path, bool IsDirectory)> entries)
    {
        if (entries.Count < 2)
        {
            return [.. entries];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string Path, bool IsDirectory)>(entries.Count);
        foreach (var entry in entries)
        {
            if (seen.Add(entry.Path))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private void CloseFileDragPreview()
    {
        var preview = _fileDragPreview;
        _fileDragPreview = null;
        if (preview?.IsVisible == true)
        {
            preview.Close();
        }
    }

    private void ResetDragSource()
    {
        _dragPressArgs = null;
        _dragListBox = null;
        _dragSidebarLink = null;
        _dragFolderPath = null;
        _dragSelectionSnapshot = null;
        _dragPressCollapseEntry = null;
        _dragInProgress = false;
        _dragButton = MouseButton.Left;
        _rightButtonDragObserved = false;
    }

    /// <summary>
    /// 詳細表示で「名前」列より右（更新日時〜サイズ）のセルを指しているか。
    /// この領域は行の選択判定に含めず、背景と同じ扱い（範囲選択の開始・背景メニュー等）にする。
    /// </summary>
    private static bool IsDetailsBackgroundColumnHit(ListBox listBox, object? eventSource)
    {
        if (!listBox.Classes.Contains("details")
            || eventSource is not Visual source
            || source.FindAncestorOfType<ListBoxItem>() is null)
        {
            return false;
        }

        var columnHost = source.GetSelfAndVisualAncestors().OfType<Control>()
            .FirstOrDefault(c => c.DataContext is DetailColumnViewModel);
        return columnHost?.DataContext is not DetailColumnViewModel { IsName: true };
    }

    private bool TryStartMarqueeSelection(ListBox? listBox, PointerPressedEventArgs e)
    {
        if (ViewModel?.SelectedTab is { IsGalleryView: true })
        {
            return false;
        }

        if (listBox is null
            || !listBox.IsEffectivelyVisible
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || e.Source is Visual source
            && (source.FindAncestorOfType<ListBoxItem>() is not null
                    && !IsDetailsBackgroundColumnHit(listBox, e.Source)
                || source.FindAncestorOfType<ScrollBar>() is not null))
        {
            return false;
        }

        ResetDragSource();
        ResetMarqueeSelection(releasePointer: true);

        _marqueeListBox = listBox;
        _marqueeSurface = listBox.GetVisualParent();
        _marqueePointer = e.Pointer;
        _marqueeModifiers = e.KeyModifiers;
        _marqueeSelectionBaseline = [.. GetSelectedEntries(listBox)];
        _marqueeEntriesVersion = (listBox.DataContext as TabViewModel)?.EntriesVersion ?? 0;
        _marqueeDisplayOrder = null;

        if (GetMarqueeSurfaceBounds() is not { } surfaceBounds)
        {
            ResetMarqueeSelection(releasePointer: false);
            return false;
        }

        _marqueeStartPoint = ClampToRect(e.GetPosition(FileSelectionOverlay), surfaceBounds);
        _marqueeCurrentPoint = _marqueeStartPoint;
        _marqueeStartContentPoint = listBox.ItemsPanelRoot is { } itemsPanel
            ? e.GetPosition(itemsPanel)
            : _marqueeStartPoint;
        _marqueeKnownItemBounds.Clear();
        _marqueeScrollViewer = listBox.FindDescendantOfType<ScrollViewer>();
        if (!_marqueeModifiers.HasFlag(KeyModifiers.Control))
        {
            ApplyBulkSelection(listBox, []);
        }

        listBox.Focus();
        e.Pointer.Capture(listBox);
        e.Handled = true;
        return true;
    }

    private void UpdateMarqueeSelection(PointerEventArgs e)
    {
        if (_marqueeListBox is not { } listBox
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            || GetMarqueeSurfaceBounds() is not { } surfaceBounds)
        {
            ResetMarqueeSelection(releasePointer: true);
            return;
        }

        var current = ClampToRect(e.GetPosition(FileSelectionOverlay), surfaceBounds);
        _marqueeCurrentPoint = current;
        if (!_marqueeActive
            && Math.Abs(current.X - _marqueeStartPoint.X) < 4
            && Math.Abs(current.Y - _marqueeStartPoint.Y) < 4)
        {
            return;
        }

        _marqueeActive = true;
        UpdateMarqueeAutoScroll(current);
        ApplyMarqueeSelection(current);
        e.Handled = true;
    }

    private void ApplyMarqueeSelection(Point current)
    {
        if (_marqueeListBox is not { } listBox)
        {
            return;
        }

        if (listBox.ItemsPanelRoot is not { } itemsPanel)
        {
            return;
        }

        if (listBox.DataContext is TabViewModel marqueeTab && marqueeTab.EntriesVersion != _marqueeEntriesVersion)
        {
            _marqueeEntriesVersion = marqueeTab.EntriesVersion;
            ForgetMissingMarqueeEntries(marqueeTab.Entries);
        }

        var visualStart = itemsPanel.TranslatePoint(_marqueeStartContentPoint, FileSelectionOverlay)
                          ?? _marqueeStartPoint;
        var selectionBounds = RectFromPoints(visualStart, current);
        Canvas.SetLeft(FileSelectionRectangle, selectionBounds.X);
        Canvas.SetTop(FileSelectionRectangle, selectionBounds.Y);
        FileSelectionRectangle.Width = selectionBounds.Width;
        FileSelectionRectangle.Height = selectionBounds.Height;
        FileSelectionRectangle.IsVisible = true;

        var containers = itemsPanel.Children;
        foreach (var container in containers.OfType<ListBoxItem>())
        {
            if (container.IsEffectivelyVisible
                && container.DataContext is FileSystemEntry entry
                && container.TranslatePoint(default, itemsPanel) is { } origin)
            {
                _marqueeKnownItemBounds[entry] = new Rect(origin, container.Bounds.Size);
            }
        }

        var currentContent = FileSelectionOverlay.TranslatePoint(current, itemsPanel) ?? current;
        var contentSelectionBounds = RectFromPoints(_marqueeStartContentPoint, currentContent);
        var intersecting = new HashSet<FileSystemEntry>();
        foreach (var (entry, itemBounds) in _marqueeKnownItemBounds)
        {
            if (contentSelectionBounds.Intersects(itemBounds))
            {
                intersecting.Add(entry);
            }
        }

        HashSet<FileSystemEntry> selected;
        if (_marqueeModifiers.HasFlag(KeyModifiers.Control))
        {
            selected = [.. _marqueeSelectionBaseline];
            foreach (var entry in intersecting)
            {
                if (!selected.Add(entry))
                {
                    selected.Remove(entry);
                }
            }
        }
        else
        {
            selected = intersecting;
        }

        if (_lastMarqueeSelected is not null && _lastMarqueeSelected.SetEquals(selected))
        {
            return;
        }
        _lastMarqueeSelected = selected;

        if (_marqueeDisplayOrder is null && listBox.DataContext is TabViewModel orderTab)
        {
            _marqueeDisplayOrder = orderTab.Entries
                .Select((entry, index) => (entry, index))
                .ToDictionary(pair => pair.entry, pair => pair.index);
        }

        IEnumerable<FileSystemEntry> ordered = _marqueeDisplayOrder is { } displayOrder
            ? selected.OrderBy(entry => displayOrder.GetValueOrDefault(entry, int.MaxValue))
            : selected;
        ApplyBulkSelection(listBox, ordered);
    }

    /// <summary>範囲選択の途中で一覧が変わったとき、無くなった行を控えから外す。画面の外の行の位置は残す。</summary>
    private void ForgetMissingMarqueeEntries(IEnumerable<FileSystemEntry> entries)
    {
        var present = new HashSet<FileSystemEntry>(entries);
        _marqueeSelectionBaseline.IntersectWith(present);
        foreach (var entry in _marqueeKnownItemBounds.Keys.Where(entry => !present.Contains(entry)).ToList())
        {
            _marqueeKnownItemBounds.Remove(entry);
        }

        _marqueeDisplayOrder = null;
        _lastMarqueeSelected = null;
    }

    private void UpdateMarqueeAutoScroll(Point current)
    {
        if (_marqueeListBox is not { } listBox
            || _marqueeScrollViewer is not { } viewer
            || FileSelectionOverlay.TranslatePoint(current, listBox) is not { } local)
        {
            StopMarqueeAutoScroll();
            return;
        }

        _marqueeScrollX = viewer.Extent.Width > viewer.Viewport.Width + 0.5
            ? local.X < MarqueeAutoScrollZone ? -1
            : local.X > listBox.Bounds.Width - MarqueeAutoScrollZone ? 1
            : 0
            : 0;
        _marqueeScrollY = viewer.Extent.Height > viewer.Viewport.Height + 0.5
            ? local.Y < MarqueeAutoScrollZone ? -1
            : local.Y > listBox.Bounds.Height - MarqueeAutoScrollZone ? 1
            : 0
            : 0;

        if (_marqueeScrollX == 0 && _marqueeScrollY == 0)
        {
            _marqueeScrollTimer?.Stop();
            return;
        }

        if (_marqueeScrollTimer is null)
        {
            _marqueeScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _marqueeScrollTimer.Tick += (_, _) =>
            {
                if (_marqueeListBox is null || _marqueeScrollViewer is not { } activeViewer)
                {
                    StopMarqueeAutoScroll();
                    return;
                }

                var previous = activeViewer.Offset;
                activeViewer.Offset = new Vector(
                    previous.X + MarqueeAutoScrollStep * _marqueeScrollX,
                    previous.Y + MarqueeAutoScrollStep * _marqueeScrollY);
                if (activeViewer.Offset == previous)
                {
                    _marqueeScrollTimer.Stop();
                    return;
                }

                Dispatcher.UIThread.Post(
                    () => ApplyMarqueeSelection(_marqueeCurrentPoint),
                    DispatcherPriority.Background);
            };
        }

        _marqueeScrollTimer.Start();
    }

    private void StopMarqueeAutoScroll()
    {
        _marqueeScrollX = 0;
        _marqueeScrollY = 0;
        _marqueeScrollTimer?.Stop();
    }

    private Rect? GetMarqueeSurfaceBounds()
    {
        if (_marqueeSurface is null
            || _marqueeSurface.TranslatePoint(default, FileSelectionOverlay) is not { } origin
            || _marqueeSurface.Bounds.Width <= 0
            || _marqueeSurface.Bounds.Height <= 0)
        {
            return null;
        }

        return new Rect(origin, _marqueeSurface.Bounds.Size);
    }

    private static Point ClampToRect(Point point, Rect bounds)
        => new(
            Math.Clamp(point.X, bounds.Left, bounds.Right),
            Math.Clamp(point.Y, bounds.Top, bounds.Bottom));

    private static Rect RectFromPoints(Point first, Point second)
        => new(
            Math.Min(first.X, second.X),
            Math.Min(first.Y, second.Y),
            Math.Abs(second.X - first.X),
            Math.Abs(second.Y - first.Y));

    private void MarqueeSelection_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (ReferenceEquals(e.Pointer, _marqueePointer))
        {
            ResetMarqueeSelection(releasePointer: false);
        }
    }

    private void ResetMarqueeSelection(bool releasePointer)
    {
        var pointer = _marqueePointer;
        var listBox = _marqueeListBox;

        _marqueeListBox = null;
        _marqueeSurface = null;
        _marqueePointer = null;
        _marqueeSelectionBaseline = [];
        _lastMarqueeSelected = null;
        _marqueeDisplayOrder = null;
        _marqueeKnownItemBounds.Clear();
        _marqueeModifiers = KeyModifiers.None;
        _marqueeActive = false;
        StopMarqueeAutoScroll();
        _marqueeScrollViewer = null;
        FileSelectionRectangle.IsVisible = false;
        FileSelectionRectangle.Width = 0;
        FileSelectionRectangle.Height = 0;

        if (releasePointer && pointer is not null && ReferenceEquals(pointer.Captured, listBox))
        {
            pointer.Capture(null);
        }
    }

    /// <summary>左ペインの「お気に入り」表示の上のドラッグかどうか（落とすとお気に入りに登録される）。</summary>
    private static bool IsOnBookmarkPane(RoutedEventArgs e) => IsOnBookmarkPane(e.Source as Visual);

    /// <summary>この要素がお気に入りペインの中にあるか。タブのドラッグは OLE ではなくポインター追跡で
    /// 動くため、イベント引数ではなくヒットテストで得た要素から判定できる形も要る。</summary>
    private static bool IsOnBookmarkPane(Visual? source)
        => source is Border border && border.Classes.Contains("bookmarkpane")
           || source?.GetVisualAncestors()
               .OfType<Border>()
               .Any(ancestor => ancestor.Classes.Contains("bookmarkpane")) == true;

    /// <summary>ドラッグ中に狙っているお気に入りの挿入位置（ドロップ時にそのまま使う）。</summary>
    private BookmarkNode? _bookmarkDropNode;
    private BookmarkDropMark _bookmarkDropMark;

    private const double BookmarkAutoScrollZone = 32;
    private const double BookmarkAutoScrollStep = 12;
    private Control? _bookmarkAutoScrollPane;
    private ScrollViewer? _bookmarkAutoScrollViewer;
    private int _bookmarkAutoScrollDirection;
    private DispatcherTimer? _bookmarkAutoScrollTimer;

    /// <summary>ペイン内のポインター位置から自動スクロールの向きを決め、端に居る間だけタイマーで送る。
    /// ポインターが静止していると DragOver は来なくなるため、送り続ける役はタイマーが持つ。</summary>
    private void UpdateBookmarkAutoScroll(DragEventArgs e)
    {
        var pane = ResolveFileDropVisualControl(e, isBookmark: true);
        if (pane is null)
        {
            StopBookmarkAutoScroll();
            return;
        }

        if (!ReferenceEquals(pane, _bookmarkAutoScrollPane))
        {
            _bookmarkAutoScrollPane = pane;
            _bookmarkAutoScrollViewer = pane.FindDescendantOfType<ScrollViewer>();
        }

        if (_bookmarkAutoScrollViewer is null)
        {
            return;
        }

        var y = e.GetPosition(pane).Y;
        _bookmarkAutoScrollDirection = y < BookmarkAutoScrollZone ? -1
            : y > pane.Bounds.Height - BookmarkAutoScrollZone ? 1
            : 0;

        if (_bookmarkAutoScrollDirection == 0)
        {
            _bookmarkAutoScrollTimer?.Stop();
            return;
        }

        if (_bookmarkAutoScrollTimer is null)
        {
            _bookmarkAutoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _bookmarkAutoScrollTimer.Tick += (_, _) =>
            {
                if (_bookmarkAutoScrollViewer is not { } viewer || _bookmarkAutoScrollDirection == 0)
                {
                    _bookmarkAutoScrollTimer!.Stop();
                    return;
                }

                viewer.Offset = new Vector(
                    viewer.Offset.X,
                    viewer.Offset.Y + BookmarkAutoScrollStep * _bookmarkAutoScrollDirection);
            };
        }

        _bookmarkAutoScrollTimer.Start();
    }

    private void StopBookmarkAutoScroll()
    {
        _bookmarkAutoScrollDirection = 0;
        _bookmarkAutoScrollTimer?.Stop();
        _bookmarkAutoScrollPane = null;
        _bookmarkAutoScrollViewer = null;
    }

    /// <summary>
    /// お気に入りペイン上のポインター位置から挿入位置を決め、その目印を出す。
    /// 行の上端 / 下端寄りなら「その前 / その後ろ」、フォルダー項目の中央なら「その中へ」。
    /// 実フォルダーを指すリンク項目の中央も「その中へ」で、こちらは登録ではなく
    /// リンク先へのファイル移動 / コピーになる（エクスプローラーのサイドバーと同じ）。
    /// 項目の無い余白なら末尾（最後の項目の下に線を出す）。
    /// </summary>
    private void UpdateBookmarkDropMark(DragEventArgs e)
        => UpdateBookmarkDropMark(e.Source as Visual, e.GetPosition(this));

    /// <summary><see cref="UpdateBookmarkDropMark(DragEventArgs)"/> の本体。
    /// タブのドラッグはポインター追跡で動くため、ヒットテストした要素とウィンドウ座標でも呼べるようにしてある。</summary>
    private void UpdateBookmarkDropMark(Visual? source, Point windowPoint)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var row = source?
            .GetSelfAndVisualAncestors()
            .OfType<Border>()
            .FirstOrDefault(border => border.Classes.Contains("bookmarkrow"));

        if (row?.DataContext is not BookmarkNode node || row.Bounds.Height <= 0)
        {
            var last = vm.BookmarkItems.LastOrDefault();
            _bookmarkDropNode = last;
            _bookmarkDropMark = last is null ? BookmarkDropMark.None : BookmarkDropMark.After;
            vm.SetBookmarkDropMark(_bookmarkDropNode, _bookmarkDropMark);
            return;
        }

        var ratio = (this.TranslatePoint(windowPoint, row)?.Y ?? 0) / row.Bounds.Height;
        _bookmarkDropNode = node;
        _bookmarkDropMark = node.IsFolder || IsFileDropTargetBookmark(node)
            ? ratio switch
            {
                < 0.3 => BookmarkDropMark.Before,
                > 0.7 => BookmarkDropMark.After,
                _ => BookmarkDropMark.Into,
            }
            : ratio < 0.5 ? BookmarkDropMark.Before : BookmarkDropMark.After;
        vm.SetBookmarkDropMark(node, _bookmarkDropMark);
    }

    /// <summary>この項目の中央へのドロップが「リンク先フォルダーへのファイル操作」になるか。
    /// 実フォルダーを指すリンクだけが対象（グループフォルダーは登録先、ファイルへのリンクと
    /// 「PC」はドロップ先の実体を持たない）。IsDirectoryTarget はアイコン解決時の値だが、
    /// 古くても実害は薄い: 消えたフォルダーへ落とすとシェルのエラーダイアログが出るだけで、
    /// ここで同期の Directory.Exists を呼ぶと切断中のネットワークパスでドラッグが固まる。</summary>
    private static bool IsFileDropTargetBookmark(BookmarkNode node)
        => node is { IsFolder: false, IsDirectoryTarget: true, Path.Length: > 0 }
           && node.Path != FileSystemService.ComputerPath;

    private void ClearBookmarkDropMark()
    {
        if (_bookmarkDropNode is null && _bookmarkDropMark == BookmarkDropMark.None)
        {
            return;
        }

        _bookmarkDropNode = null;
        _bookmarkDropMark = BookmarkDropMark.None;
        ViewModel?.ClearBookmarkDropMarks();
    }

    /// <summary>垂直タブバー（タブ行・背景・新しいタブボタンを含む領域）上のドラッグかどうか。</summary>
    private bool IsOnVerticalTabStrip(RoutedEventArgs e)
        => e.Source is Visual source
           && (ReferenceEquals(source, VerticalTabStrip)
               || source.GetVisualAncestors().Any(ancestor => ReferenceEquals(ancestor, VerticalTabStrip)));

    /// <summary>タブバー上のファイルドラッグ位置から新しいタブの挿入位置を求める。
    /// タブ行の上半分はそのタブの前、下半分は後ろ、空き領域は末尾。</summary>
    private int ResolveTabStripDropZone(DragEventArgs e)
    {
        var tabs = ViewModel?.Tabs;
        if (tabs is null || tabs.Count == 0)
        {
            return 0;
        }

        var container = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>();
        if (container?.DataContext is TabViewModel tab && tabs.Contains(tab))
        {
            var after = e.GetPosition(container).Y > container.Bounds.Height / 2;
            return tabs.IndexOf(tab) + (after ? 1 : 0);
        }

        return tabs.Count;
    }

    /// <summary>ドロップ位置に仮配置している半透明のプレビュータブ。</summary>
    private TabViewModel? _tabDropPreviewTab;

    /// <summary>挿入位置へプレビュータブを仮配置（既にあれば移動）する。実タブが押し下げられ、
    /// ドロップ後のタブ並びがそのまま見える。</summary>
    private void UpdateTabDropPreview(string folderPath, int insertIndex)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var tabs = vm.Tabs;
        var pinnedCount = tabs.Count(t => t.IsPinned);
        _tabDropPreviewTab ??= TabViewModel.CreateDropPreview(folderPath, vm.Options);

        var current = tabs.IndexOf(_tabDropPreviewTab);
        if (current < 0)
        {
            vm.InsertTransientTab(_tabDropPreviewTab, Math.Clamp(insertIndex, pinnedCount, tabs.Count));
            return;
        }

        var target = current < insertIndex ? insertIndex - 1 : insertIndex;
        target = Math.Clamp(target, pinnedCount, tabs.Count - 1);
        if (target != current)
        {
            vm.MoveTab(_tabDropPreviewTab, target);
        }
    }

    /// <summary>ドラッグ中にタブへ重ねてから、そのタブへ切り替えるまでの待ち時間
    /// （Chrome やエクスプローラーのタブと同じ「重ねて待つと開く」挙動）。</summary>
    private static readonly TimeSpan TabHoverSwitchDelay = TimeSpan.FromSeconds(1);

    /// <summary>ドラッグ中に重ねているタブ（切り替え待ち）。</summary>
    private TabViewModel? _tabHoverSwitchTab;

    /// <summary>切り替え待ちの世代番号。対象が変わったら古い待機を無効にする。</summary>
    private int _tabHoverSwitchRevision;

    /// <summary>
    /// タブバー上のポインター直下にある実タブを返す。プレビュータブの上では直前の対象を保つ:
    /// タブ行の上半分に重ねるとプレビューがその上へ挿入されて行がずれ、ポインターの真下が
    /// プレビューに変わるため、ここで null に落とすと切り替えが永久に発火しない。
    /// </summary>
    private TabViewModel? ResolveHoveredTab(DragEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>()?.DataContext is not TabViewModel tab)
        {
            return null;
        }

        return ReferenceEquals(tab, _tabDropPreviewTab) ? _tabHoverSwitchTab : tab;
    }

    /// <summary>ドラッグ中に同じタブへ一定時間留まったら、そのタブへ切り替える。
    /// 切り替え後もドラッグは続いているので、そのままタブ内のフォルダーへドロップできる。</summary>
    private void UpdateTabHoverSwitch(TabViewModel? hovered)
    {
        if (ReferenceEquals(hovered, _tabHoverSwitchTab))
        {
            return;
        }

        _tabHoverSwitchRevision++;
        _tabHoverSwitchTab = hovered;
        if (hovered is null)
        {
            return;
        }

        var revision = _tabHoverSwitchRevision;
        DispatcherTimer.RunOnce(() =>
        {
            if (revision != _tabHoverSwitchRevision
                || ViewModel is not { } vm
                || !vm.Tabs.Contains(hovered)
                || ReferenceEquals(vm.SelectedTab, hovered))
            {
                return;
            }

            vm.SelectedTab = hovered;
        }, TabHoverSwitchDelay);
    }

    private void RemoveTabDropPreview()
    {
        if (_tabDropPreviewTab is { } preview)
        {
            ViewModel?.RemoveTransientTab(preview);
            preview.Detach();
            _tabDropPreviewTab = null;
        }
    }

    /// <summary>ドロップ先ディレクトリの解決（タブバー / サイドバー / ファイル一覧の共通処理）。null = 対象外。
    /// <paramref name="pendingLink"/> が非 null のときは、宛先がショートカットのリンク先待ちで確定していない。</summary>
    private string? ResolveAnyDropTarget(DragEventArgs e, out TabViewModel? refreshTab, out Task<string?>? pendingLink)
    {
        refreshTab = null;
        pendingLink = null;
        var source = e.Source as Visual;

        if (source?.FindAncestorOfType<FolderTreeList>(true) is not null)
        {
            if (source.FindAncestorOfType<FolderTreeRow>(true)?.Node is not { Path.Length: > 0 } treeNode
                || treeNode.Path == FileSystemService.ComputerPath
                || ViewModel?.OptSidebarTreeDropDisabled == true)
            {
                return null;
            }

            refreshTab = ViewModel?.SelectedTab;
            return treeNode.Path;
        }

        var listBox = source?.FindAncestorOfType<ListBox>();

        if (FindBreadcrumbButton(source) is { DataContext: BreadcrumbSegment crumb } crumbButton)
        {
            if (crumb.Path == FileSystemService.ComputerPath)
            {
                return null;
            }

            refreshTab = crumbButton.FindAncestorOfType<ItemsControl>()?.DataContext as TabViewModel;
            return crumb.Path;
        }

        if (listBox?.Classes.Contains("sidebar") == true)
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>()?.DataContext
                is SidebarLink link && IsSidebarFileDropTarget(link))
            {
                refreshTab = ViewModel?.SelectedTab;
                return link.Path;
            }

            return null;
        }

        if (listBox?.DataContext is TabViewModel tab)
        {
            var target = ResolveDropTarget(e, tab, out pendingLink);
            if (string.IsNullOrEmpty(target))
            {
                return null;
            }

            refreshTab = tab;
            return target;
        }

        return null;
    }

    internal static bool IsSidebarFileDropTarget(SidebarLink link)
        => !link.IsShellCommand
           && !link.IsFile
           && !string.IsNullOrWhiteSpace(link.Path)
           && link.Path != FileSystemService.ComputerPath;

    /// <summary>フォルダー 1 件をクイックアクセス区間へドラッグしているとき、
    /// 行の上半分 / 下半分をそれぞれ直前 / 直後の挿入境界として解決する。</summary>
    private bool TryUpdateQuickAccessDropMark(
        DragEventArgs e,
        IReadOnlyList<string> files,
        out bool isExistingPin)
    {
        isExistingPin = false;
        if (files.Count != 1 || ViewModel is not { } vm)
        {
            ClearQuickAccessDropMark();
            return false;
        }

        var path = files[0];
        var storageItems = e.DataTransfer.TryGetFiles();
        var isKnownFolder = storageItems is { Length: 1 } && storageItems[0] is IStorageFolder
                            || _dragSidebarLink is { IsFile: false } sourceLink
                                && WindowsPathIdentity.Instance.Equals(sourceLink.Path, path)
                            || _dragFolderPath is { } sourceFolderPath
                                && WindowsPathIdentity.Instance.Equals(sourceFolderPath, path)
                            || _dragSelectionSnapshot?.Any(entry =>
                                entry.IsDirectory
                                && WindowsPathIdentity.Instance.Equals(entry.FullPath, path)) == true
                            || _activeDragEntries?.Any(entry =>
                                entry.IsDirectory
                                && WindowsPathIdentity.Instance.Equals(entry.Path, path)) == true;
        if (!isKnownFolder
            && (!TryGetDraggedFolders(files, out var folders) || folders.Count != files.Count))
        {
            ClearQuickAccessDropMark();
            return false;
        }

        var listBox = (e.Source as Visual)?.GetSelfAndVisualAncestors()
            .OfType<ListBox>()
            .FirstOrDefault(list => list.Classes.Contains("sidebar"));
        if (listBox is null)
        {
            var hit = this.InputHitTest(e.GetPosition(this)) as Visual;
            listBox = hit?.GetSelfAndVisualAncestors()
                .OfType<ListBox>()
                .FirstOrDefault(list => list.Classes.Contains("sidebar"));
        }
        if (listBox is null)
        {
            ClearQuickAccessDropMark();
            return false;
        }

        var containers = listBox.GetRealizedContainers().OfType<ListBoxItem>()
            .Select(item => new
            {
                Item = item,
                Index = listBox.IndexFromContainer(item),
                Origin = item.TranslatePoint(default, listBox),
            })
            .Where(value => value.Index >= 0 && value.Origin is not null)
            .OrderBy(value => value.Index)
            .ToList();
        var quickItems = containers
            .Where(value => value.Item.DataContext is SidebarLink { IsQuickAccess: true })
            .ToList();
        var allQuickLinks = vm.SidebarItems.OfType<SidebarLink>()
            .Where(link => link.IsQuickAccess)
            .ToList();
        if (quickItems.Count == 0)
        {
            var quickHeader = vm.SidebarItems.OfType<SidebarHeader>().FirstOrDefault();
            var headerContainer = containers.FirstOrDefault(value =>
                ReferenceEquals(value.Item.DataContext, quickHeader));
            var emptyPointerY = e.GetPosition(listBox).Y;
            if (allQuickLinks.Count == 0
                && quickHeader is not null
                && headerContainer is { Origin: { } headerOrigin }
                && IsWithinEmptyQuickAccessDropZone(
                    emptyPointerY, headerOrigin.Y, headerContainer.Item.Bounds.Height))
            {
                SetEmptyQuickAccessDropMark(quickHeader);
                return true;
            }

            ClearQuickAccessDropMark();
            return false;
        }

        var firstIndex = quickItems[0].Index;
        var lastIndex = quickItems[^1].Index;
        var headerBefore = containers.LastOrDefault(value =>
            value.Index < firstIndex && value.Item.DataContext is SidebarHeader);
        var headerAfter = containers.FirstOrDefault(value =>
            value.Index > lastIndex && value.Item.DataContext is SidebarHeader);
        var zoneTop = headerBefore is { Origin: { } beforeOrigin }
            ? beforeOrigin.Y + headerBefore.Item.Bounds.Height
            : quickItems[0].Origin!.Value.Y;
        var zoneBottom = headerAfter is { Origin: { } afterOrigin }
            ? afterOrigin.Y
            : quickItems[^1].Origin!.Value.Y + quickItems[^1].Item.Bounds.Height;
        var pointerY = e.GetPosition(listBox).Y;
        if (pointerY < zoneTop || pointerY > zoneBottom)
        {
            ClearQuickAccessDropMark();
            return false;
        }

        SidebarLink target;
        BookmarkDropMark mark;
        for (var i = 0; i < quickItems.Count; i++)
        {
            var item = quickItems[i];
            var midpoint = item.Origin!.Value.Y + item.Item.Bounds.Height / 2;
            if (pointerY >= midpoint)
            {
                continue;
            }

            target = (SidebarLink)item.Item.DataContext!;
            mark = BookmarkDropMark.Before;
            var beforeIndex = allQuickLinks.IndexOf(target);
            SetQuickAccessDropMark(target, mark, beforeIndex);
            isExistingPin = vm.SidebarItems.OfType<SidebarLink>().Any(link =>
                link.IsQuickAccess && WindowsPathIdentity.Instance.Equals(link.Path, path));
            return true;
        }

        target = (SidebarLink)quickItems[^1].Item.DataContext!;
        mark = BookmarkDropMark.After;
        var afterIndex = allQuickLinks.IndexOf(target) + 1;
        SetQuickAccessDropMark(target, mark, afterIndex);
        isExistingPin = vm.SidebarItems.OfType<SidebarLink>().Any(link =>
            link.IsQuickAccess && WindowsPathIdentity.Instance.Equals(link.Path, path));
        return true;
    }

    internal static bool IsWithinEmptyQuickAccessDropZone(
        double pointerY,
        double headerTop,
        double headerHeight)
        => headerHeight > 0
           && pointerY >= headerTop
           && pointerY <= headerTop + headerHeight;

    private void SetEmptyQuickAccessDropMark(SidebarHeader header)
    {
        if (_quickAccessDropLink is not null)
        {
            _quickAccessDropLink.DropMark = BookmarkDropMark.None;
            _quickAccessDropLink = null;
        }

        if (!ReferenceEquals(_quickAccessDropHeader, header))
        {
            if (_quickAccessDropHeader is not null)
            {
                _quickAccessDropHeader.IsDropAfter = false;
            }
            _quickAccessDropHeader = header;
        }

        _quickAccessDropIndex = 0;
        header.IsDropAfter = true;
    }

    private void SetQuickAccessDropMark(SidebarLink target, BookmarkDropMark mark, int insertionIndex)
    {
        if (_quickAccessDropHeader is not null)
        {
            _quickAccessDropHeader.IsDropAfter = false;
            _quickAccessDropHeader = null;
        }

        if (!ReferenceEquals(_quickAccessDropLink, target))
        {
            if (_quickAccessDropLink is not null)
            {
                _quickAccessDropLink.DropMark = BookmarkDropMark.None;
            }
            _quickAccessDropLink = target;
        }

        _quickAccessDropIndex = insertionIndex;
        target.DropMark = mark;
    }

    private void ClearQuickAccessDropMark()
    {
        if (_quickAccessDropLink is not null)
        {
            _quickAccessDropLink.DropMark = BookmarkDropMark.None;
        }
        if (_quickAccessDropHeader is not null)
        {
            _quickAccessDropHeader.IsDropAfter = false;
        }
        _quickAccessDropLink = null;
        _quickAccessDropHeader = null;
        _quickAccessDropIndex = -1;
    }

    /// <summary>クイックアクセスは行全体をドロップ先として塗らず、挿入線とドラッグカードだけを更新する。</summary>
    private void UpdateQuickAccessDropVisual(DragDropEffects effect, bool isExistingPin)
    {
        _fileDropVisualRevision++;
        _fileDropTargetControl?.Classes.Remove("filedroptarget");
        _fileDropTargetControl = null;
        _fileDragPreview?.SetDropOperation(effect, isBookmark: !isExistingPin);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var files = GetDroppedPaths(e);
        UpdateDragOver(e, files);
        UpdateFileDragAutoScroll(e, files);
    }

    private void UpdateDragOver(DragEventArgs e, List<string> files)
    {
        if (!_rightButtonDragObserved && MouseButtonState.IsRightButtonDown)
        {
            _rightButtonDragObserved = true;
        }

        if (files.Count == 0)
        {
            HandleShellItemDrop(e, drop: false);
            return;
        }

        UpdateTabHoverSwitch(IsOnVerticalTabStrip(e) ? ResolveHoveredTab(e) : null);

        if (IsOnBookmarkPane(e))
        {
            ClearQuickAccessDropMark();
            RemoveTabDropPreview();
            UpdateBookmarkDropMark(e);
            UpdateBookmarkAutoScroll(e);

            if (_bookmarkDropMark == BookmarkDropMark.Into
                && _bookmarkDropNode is { } intoTarget && IsFileDropTargetBookmark(intoTarget))
            {
                if (IsSelfDrop(files, intoTarget.Path!))
                {
                    ClearBookmarkDropMark();
                    e.DragEffects = DragDropEffects.None;
                    UpdateFileDropVisual(e, DragDropEffects.None, isBookmark: false);
                }
                else
                {
                    e.DragEffects = ResolveDropEffect(e, files, intoTarget.Path!);
                    UpdateFileDropVisual(e, e.DragEffects, isBookmark: false);
                }

                e.Handled = true;
                return;
            }

            e.DragEffects = DragDropEffects.Copy;
            UpdateFileDropVisual(e, DragDropEffects.Copy, isBookmark: true);
            e.Handled = true;
            return;
        }

        if (TryUpdateQuickAccessDropMark(e, files, out var isExistingPin))
        {
            RemoveTabDropPreview();
            ClearBookmarkDropMark();
            StopBookmarkAutoScroll();
            e.DragEffects = isExistingPin ? DragDropEffects.Move : DragDropEffects.Copy;
            UpdateQuickAccessDropVisual(e.DragEffects, isExistingPin);
            e.Handled = true;
            return;
        }

        ClearQuickAccessDropMark();
        ClearBookmarkDropMark();
        StopBookmarkAutoScroll();

        if (IsOnVerticalTabStrip(e))
        {
            if (TryGetDraggedFolders(files, out var folders))
            {
                e.DragEffects = DragDropEffects.Copy;
                UpdateFileDropVisual(e, DragDropEffects.Copy, isBookmark: false, isTabOpen: true);
                UpdateTabDropPreview(folders[0], ResolveTabStripDropZone(e));
            }
            else
            {
                e.DragEffects = DragDropEffects.None;
                ClearFileDropVisual(stopFileAutoScroll: false);
            }

            e.Handled = true;
            return;
        }

        if (ResolveAnyDropTarget(e, out _, out var pendingLink) is not { } dest
            || pendingLink is not null
            || IsSelfDrop(files, dest))
        {
            e.DragEffects = DragDropEffects.None;
            ClearFileDropVisual(stopFileAutoScroll: false);
            e.Handled = true;
            return;
        }

        e.DragEffects = ResolveDropEffect(e, files, dest);
        UpdateFileDropVisual(e, e.DragEffects, isBookmark: false);
        e.Handled = true;
    }

    /// <summary>ドラッグ中の項目自身が宛先になっているか（フォルダーを自分自身の行へ落とす等）。
    /// エクスプローラーと同じく反応させない。</summary>
    private static bool IsSelfDrop(IReadOnlyList<string> files, string destination)
        => files.Any(file => WindowsPathIdentity.IsSelfOrDescendant(file, destination));

    private string? _dragFolderCheckKey;
    private IReadOnlyList<string>? _dragFolderCheckFolders;
    private string? _dropTargetLinkCheckKey;
    private Task<string?>? _dropTargetLinkTask;

    /// <summary>ドラッグ中のパス群に含まれる最初のフォルダーを返す。DragOver はポインタ移動のたびに
    /// 発火するため同期の Directory.Exists は使わず（切断中のネットワークパスで UI がブロックする、
    /// ResolveAnyDropTarget と同じ方針）、ドラッグセッションごとに 1 回だけバックグラウンドで判定して
    /// 以降はキャッシュを返す。判定完了までは「フォルダーなし」として扱う。</summary>
    private bool TryGetDraggedFolders(IReadOnlyList<string> files, out IReadOnlyList<string> folders)
    {
        var key = string.Join("|", files);
        if (!string.Equals(key, _dragFolderCheckKey, StringComparison.OrdinalIgnoreCase))
        {
            _dragFolderCheckKey = key;
            _dragFolderCheckFolders = null;
            var snapshot = files.ToArray();
            _ = Task.Run(() =>
            {
                var existingFolders = snapshot.Where(IsExistingDirectory).ToList();
                Dispatcher.UIThread.Post(() =>
                {
                    if (string.Equals(key, _dragFolderCheckKey, StringComparison.OrdinalIgnoreCase))
                    {
                        _dragFolderCheckFolders = existingFolders;
                    }
                });
            });
        }

        folders = _dragFolderCheckFolders ?? [];
        return folders.Count > 0;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        var revision = _fileDropVisualRevision;
        DispatcherTimer.RunOnce(() =>
        {
            if (revision == _fileDropVisualRevision)
            {
                UpdateTabHoverSwitch(null);
                ClearFileDropVisual();
                ResetDropResolutionCaches();
                _rightButtonDragObserved = false;
            }
        }, TimeSpan.FromMilliseconds(45));
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        UseAsFileOperationOwner(this);
        var rightDrop = _rightButtonDragObserved;
        _rightButtonDragObserved = false;
        UpdateTabHoverSwitch(null);
        var files = GetDroppedPaths(e);
        if (files.Count == 0)
        {
            HandleShellItemDrop(e, drop: true, rightDrop);
            return;
        }

        var isOnBookmarkPane = IsOnBookmarkPane(e);
        var isOnTabStrip = IsOnVerticalTabStrip(e);
        var tabStripDropZone = isOnTabStrip ? ResolveTabStripDropZone(e) : 0;

        var previewIndex = _tabDropPreviewTab is { } preview ? ViewModel?.Tabs.IndexOf(preview) : null;
        var bookmarkDropNode = _bookmarkDropNode;
        var bookmarkDropMark = _bookmarkDropMark;
        if (_quickAccessDropIndex < 0)
        {
            TryUpdateQuickAccessDropMark(e, files, out _);
        }

        var quickAccessDropIndex = _quickAccessDropIndex;
        ClearFileDropVisual();
        Dispatcher.UIThread.Post(ResetDropResolutionCaches, DispatcherPriority.Background);
        if (files.Count == 0)
        {
            return;
        }

        if (quickAccessDropIndex >= 0 && files is [var quickAccessPath] && ViewModel is { } quickAccessVm)
        {
            e.Handled = true;
            var alreadyPinned = quickAccessVm.SidebarItems.OfType<SidebarLink>().Any(link =>
                link.IsQuickAccess && WindowsPathIdentity.Instance.Equals(link.Path, quickAccessPath));
            if (alreadyPinned)
            {
                quickAccessVm.PlaceQuickAccessPath(quickAccessPath, quickAccessDropIndex);
                return;
            }

            if (TryGetPlatformHandle() is { } handle
                && ShellContextMenuService.InvokeVerb(handle.Handle, quickAccessPath, "pintohome"))
            {
                quickAccessVm.PlaceQuickAccessPath(quickAccessPath, quickAccessDropIndex);
                _ = quickAccessVm.RefreshSidebarAfterQuickAccessChangeAsync(
                    quickAccessPath, expectedPresent: true);
            }
            return;
        }

        if (isOnBookmarkPane)
        {
            e.Handled = true;

            if (bookmarkDropMark == BookmarkDropMark.Into
                && bookmarkDropNode is { } intoTarget && IsFileDropTargetBookmark(intoTarget)
                && !IsSelfDrop(files, intoTarget.Path!)
                && ViewModel?.SelectedTab is { } dropTab)
            {
                if (rightDrop)
                {
                    ShowRightDragDropMenu(dropTab, files, intoTarget.Path!, e.GetPosition(this), e.DragEffects);
                    return;
                }

                e.DragEffects = ResolveDropEffect(e, files, intoTarget.Path!);
                _ = ExecuteFileDropAsync(dropTab, files, intoTarget.Path!, e.DragEffects);
                return;
            }

            ViewModel?.InsertBookmarks(files, bookmarkDropNode, bookmarkDropMark);
            return;
        }

        if (isOnTabStrip)
        {
            e.Handled = true;
            _ = ViewModel?.OpenFolderTabsAtAsync(
                files,
                previewIndex is >= 0 ? previewIndex.Value : tabStripDropZone);
            return;
        }

        if (ResolveAnyDropTarget(e, out var refreshTab, out var pendingLink) is not { } destDir
            || refreshTab is null
            || (pendingLink is null && IsSelfDrop(files, destDir)))
        {
            return;
        }

        e.Handled = true;

        var allowedEffects = e.DragEffects;
        var preferredEffect = FileDropPolicy.GetPreferredEffect(e.DataTransfer);
        e.DragEffects = ResolveDropEffect(e.KeyModifiers, files, destDir, allowedEffects, preferredEffect);
        _ = CompleteFileDropAsync(
            refreshTab, files, destDir, pendingLink, e.KeyModifiers, rightDrop, e.GetPosition(this),
            allowedEffects, preferredEffect);
    }

    /// <summary>
    /// ドロップ先を確定して実行する。ショートカット行のリンク先解決が間に合っていなければ、ここで待つ。
    ///
    /// 待たずに DragOver 用の状態をそのまま使うと、解決前に落とされたドラッグの宛先が
    /// リンク先ではなく表示中のフォルダーになる。同一ドライブの既定は移動なので、
    /// 同じ操作をしても落ちる場所が変わる（速く落としたときだけ手元のフォルダーへ移動される）。
    /// </summary>
    private async Task CompleteFileDropAsync(
        TabViewModel tab,
        List<string> files,
        string destDir,
        Task<string?>? pendingLink,
        KeyModifiers modifiers,
        bool rightDrop,
        Point position,
        DragDropEffects allowedEffects,
        DragDropEffects preferredEffect)
    {
        if (pendingLink is not null)
        {
            if (await pendingLink is { Length: > 0 } linked)
            {
                destDir = linked;
            }

            if (IsSelfDrop(files, destDir))
            {
                return;
            }
        }

        if (rightDrop)
        {
            ShowRightDragDropMenu(tab, files, destDir, position, allowedEffects);
            return;
        }

        var effect = ResolveDropEffect(modifiers, files, destDir, allowedEffects, preferredEffect);
        await ExecuteFileDropAsync(tab, files, destDir, effect);
    }

    private static Task ExecuteFileDropAsync(
        TabViewModel tab, List<string> files, string destDir, DragDropEffects effect)
        => effect switch
        {
            DragDropEffects.Link => tab.DropShortcutsAsync(files, destDir),
            DragDropEffects.Copy => tab.DropFilesAsync(files, destDir, move: false),
            DragDropEffects.Move => tab.DropFilesAsync(files, destDir, move: true),
            _ => Task.CompletedTask,
        };

    /// <summary>右ボタンドラッグのドロップ地点に「ここにコピー / ここに移動 / ショートカットをここに作成 /
    /// キャンセル」を出す。既定になる操作（同一ドライブなら移動、別ドライブならコピー）は
    /// エクスプローラーと同じく太字にする。</summary>
    private void ShowRightDragDropMenu(
        TabViewModel tab, List<string> files, string destDir, Point position, DragDropEffects allowedEffects,
        IReadOnlyList<byte[]>? shellItems = null)
    {
        var flyout = new MenuFlyout
        {
            Placement = PlacementMode.AnchorAndGravity,
            PlacementAnchor = Avalonia.Controls.Primitives.PopupPositioning.PopupAnchor.TopLeft,
            PlacementGravity = Avalonia.Controls.Primitives.PopupPositioning.PopupGravity.BottomRight,
            HorizontalOffset = position.X,
            VerticalOffset = position.Y,
        };

        var copy = new MenuItem { Header = LocalizationService.Text("Text.Drop.CopyHere") };
        copy.IsEnabled = allowedEffects.HasFlag(DragDropEffects.Copy);
        copy.Click += (_, _) => _ = tab.DropFilesAsync(files, destDir, move: false);

        var move = new MenuItem { Header = LocalizationService.Text("Text.Drop.MoveHere") };
        move.IsEnabled = allowedEffects.HasFlag(DragDropEffects.Move);
        move.Click += (_, _) => _ = tab.DropFilesAsync(files, destDir, move: true);

        var shortcut = new MenuItem { Header = LocalizationService.Text("Text.Drop.CreateShortcutHere") };
        shortcut.IsEnabled = allowedEffects.HasFlag(DragDropEffects.Link);
        shortcut.Click += (_, _) => _ = shellItems is null
            ? tab.DropShortcutsAsync(files, destDir) : tab.DropShellShortcutsAsync(shellItems, destDir);

        var defaultEffect = shellItems is null
            ? ResolveDropEffect(KeyModifiers.None, files, destDir, allowedEffects) : DragDropEffects.Link;
        if (defaultEffect == DragDropEffects.Move)
        {
            move.FontWeight = FontWeight.Bold;
        }
        else if (defaultEffect == DragDropEffects.Link)
        {
            shortcut.FontWeight = FontWeight.Bold;
        }
        else
        {
            copy.FontWeight = FontWeight.Bold;
        }

        flyout.Items.Add(copy);
        flyout.Items.Add(move);
        flyout.Items.Add(shortcut);
        flyout.Items.Add(new Separator());
        flyout.Items.Add(new MenuItem { Header = LocalizationService.Text("Text.Common.Cancel") });

        flyout.ShowAt(this);
    }

    /// <summary>ドロップ先のフィードバック。エクスプローラー同等の最小構成として、対象の
    /// filedroptarget ハイライトとドラッグプレビュー内の操作バッジだけを更新する
    /// （かつてのバナー・ポインターバッジは冗長だったため廃止）。</summary>
    private void UpdateFileDropVisual(DragEventArgs e, DragDropEffects effect, bool isBookmark, bool isTabOpen = false)
    {
        _fileDropVisualRevision++;
        var targetControl = ResolveFileDropVisualControl(e, isBookmark);
        if (!ReferenceEquals(_fileDropTargetControl, targetControl))
        {
            _fileDropTargetControl?.Classes.Remove("filedroptarget");
            _fileDropTargetControl = targetControl;
            _fileDropTargetControl?.Classes.Add("filedroptarget");
        }

        _fileDragPreview?.SetDropOperation(effect, isBookmark, isTabOpen);
    }

    private static Control? ResolveFileDropVisualControl(DragEventArgs e, bool isBookmark)
    {
        var source = e.Source as Visual;
        if (isBookmark)
        {
            return source as Border is { } sourceBorder && sourceBorder.Classes.Contains("bookmarkpane")
                ? sourceBorder
                : source?.GetVisualAncestors().OfType<Border>()
                    .FirstOrDefault(border => border.Classes.Contains("bookmarkpane"));
        }

        if (FindBreadcrumbButton(source) is { } crumbButton)
        {
            return crumbButton;
        }

        var item = source as ListBoxItem ?? source?.FindAncestorOfType<ListBoxItem>();
        if (item is FolderTreeRow treeRow)
        {
            return treeRow.Node is { Path.Length: > 0 } node && node.Path != FileSystemService.ComputerPath
                ? treeRow
                : null;
        }

        return item?.DataContext switch
        {
            FileSystemEntry { IsDirectory: true } => item,
            SidebarLink link when IsSidebarFileDropTarget(link) => item,
            _ => null,
        };
    }

    private void ClearFileDropVisual(bool stopFileAutoScroll = true)
    {
        if (stopFileAutoScroll) { StopFileDragAutoScroll(); }
        _fileDropVisualRevision++;
        ClearQuickAccessDropMark();
        ClearBookmarkDropMark();
        StopBookmarkAutoScroll();
        RemoveTabDropPreview();
        _fileDropTargetControl?.Classes.Remove("filedroptarget");
        _fileDropTargetControl = null;
        _fileDragPreview?.SetDropOperation(DragDropEffects.None, isBookmark: false);
    }

    private static List<string> GetDroppedPaths(DragEventArgs e)
        => e.DataTransfer.TryGetFiles()?
               .Select(f => f.TryGetLocalPath())
               .Where(p => p is not null)
               .Select(p => p!)
               .ToList()
           ?? [];

    private IDataTransfer? _shellDropTransfer;
    private IReadOnlyList<byte[]> _shellDropIdLists = [];

    /// <summary>通常のファイルパスがない Shell 項目は、移動せずリンクとして受け取る。</summary>
    private void HandleShellItemDrop(DragEventArgs e, bool drop, bool rightDrop = false)
    {
        if (!ReferenceEquals(_shellDropTransfer, e.DataTransfer))
        {
            _shellDropTransfer = e.DataTransfer;
            _shellDropIdLists = ShellDropData.Read(e.DataTransfer);
        }

        var idLists = _shellDropIdLists;
        var allowed = e.DragEffects & DragDropEffects.Link;
        var effect = FileDropPolicy.Resolve(e.KeyModifiers, DragDropEffects.Link, allowed);
        TabViewModel? tab = null;
        Task<string?>? pendingLink = null;
        var target = IsOnVerticalTabStrip(e) || IsOnBookmarkPane(e)
            ? null : ResolveAnyDropTarget(e, out tab, out pendingLink);
        var position = e.GetPosition(this);
        UpdateTabHoverSwitch(!drop && idLists.Count > 0 && IsOnVerticalTabStrip(e)
            ? ResolveHoveredTab(e) : null);
        ClearFileDropVisual();
        e.Handled = true;
        e.DragEffects = idLists.Count > 0 && target is not null ? effect : DragDropEffects.None;
        if (e.DragEffects != DragDropEffects.None)
        {
            if (!drop)
                UpdateFileDropVisual(e, e.DragEffects, isBookmark: false);
            else if (target is not null && tab is not null)
                _ = CompleteShellItemDropAsync(tab, idLists, target, pendingLink, rightDrop, position);
        }
        if (drop)
            ResetDropResolutionCaches();
    }

    private async Task CompleteShellItemDropAsync(
        TabViewModel tab, IReadOnlyList<byte[]> idLists, string destination, Task<string?>? pendingLink,
        bool rightDrop, Point position)
    {
        if (pendingLink is not null && await pendingLink is { Length: > 0 } linked)
            destination = linked;
        if (rightDrop)
            ShowRightDragDropMenu(tab, [], destination, position, DragDropEffects.Link, idLists);
        else
            await tab.DropShellShortcutsAsync(idLists, destination);
    }

    /// <summary>フォルダー行の上ならそのフォルダー、それ以外は現在のフォルダーへドロップ。
    /// ショートカット行のリンク先がまだ解決できていない場合は、その Task を
    /// <paramref name="pendingLink"/> で返す（DragOver は待たず、ドロップだけが待つ）。</summary>
    private string? ResolveDropTarget(DragEventArgs e, TabViewModel tab, out Task<string?>? pendingLink)
    {
        pendingLink = null;
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>();
        if (item?.DataContext is not FileSystemEntry entry)
        {
            return ResolveFileListDropTargetPath(tab.CurrentPath, null, false, null);
        }

        string? linkedFolder = null;
        if (!entry.IsDirectory
            && string.Equals(Path.GetExtension(entry.FullPath), ".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var link = GetLinkedDropTargetAsync(entry.FullPath);
            if (link.IsCompletedSuccessfully)
            {
                linkedFolder = link.Result;
            }
            else
            {
                pendingLink = link;
            }
        }

        return ResolveFileListDropTargetPath(
            tab.CurrentPath, entry.FullPath, entry.IsDirectory, linkedFolder);
    }

    internal static string? ResolveFileListDropTargetPath(
        string currentPath,
        string? entryPath,
        bool entryIsDirectory,
        string? linkedFolder)
    {
        if (entryPath is not null && entryIsDirectory)
        {
            return entryPath;
        }

        if (entryPath is not null
            && string.Equals(Path.GetExtension(entryPath), ".lnk", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(linkedFolder))
        {
            return linkedFolder;
        }

        return string.IsNullOrEmpty(currentPath) ? null : currentPath;
    }

    /// <summary>
    /// ショートカット行のリンク先解決を、ドラッグセッション中 1 回だけ走らせて Task を使い回す。
    ///
    /// 解決結果ではなく Task を持つのがこの実装の要。以前は「解決できたか」の bool を見ていたため、
    /// DragOver（待てない）とドロップ（待たなければ宛先を取り違える）が同じ未解決状態を共有し、
    /// 解決前に落とされたドラッグが表示中のフォルダーへ吸い込まれていた。Task なら
    /// DragOver は <see cref="Task.IsCompletedSuccessfully"/> だけ見て素通りし、ドロップは await できる。
    /// リンク先がフォルダーでない・たどれない場合は null を返す。
    /// </summary>
    private Task<string?> GetLinkedDropTargetAsync(string shortcutPath)
    {
        if (_dropTargetLinkTask is null
            || !WindowsPathIdentity.Instance.Equals(shortcutPath, _dropTargetLinkCheckKey))
        {
            _dropTargetLinkCheckKey = shortcutPath;
            _dropTargetLinkTask = Task.Run(() =>
                !NetworkAuthenticationError.HasRecentDenial(shortcutPath)
                && ShellLinkService.TryResolveTarget(shortcutPath, out var target) && IsExistingDirectory(target)
                    ? target
                    : null);
        }

        return _dropTargetLinkTask;
    }

    private void ResetDropResolutionCaches()
    {
        _shellDropTransfer = null;
        _shellDropIdLists = [];
        _dragFolderCheckKey = null;
        _dragFolderCheckFolders = null;
        _dropTargetLinkCheckKey = null;
        _dropTargetLinkTask = null;
    }

    /// <summary>ドラッグ元の許可・希望を尊重する。Ctrl はコピー、Shift は移動、Ctrl+Shift / Alt はリンク。</summary>
    private static DragDropEffects ResolveDropEffect(DragEventArgs e, List<string> files, string destDir)
        => ResolveDropEffect(e.KeyModifiers, files, destDir, e.DragEffects,
            FileDropPolicy.GetPreferredEffect(e.DataTransfer));

    /// <summary><see cref="ResolveDropEffect(DragEventArgs, List{string}, string)"/> の本体。
    /// タブのドラッグは OLE ではないので、修飾キーだけを渡せる形も要る。</summary>
    private static DragDropEffects ResolveDropEffect(
        KeyModifiers modifiers, List<string> files, string destDir,
        DragDropEffects allowedEffects = FileDropPolicy.AllEffects,
        DragDropEffects preferredEffect = DragDropEffects.None)
        => FileDropPolicy.Resolve(modifiers, ResolveDefaultDropEffect(files, destDir), allowedEffects, preferredEffect);

    /// <summary>修飾キーなしの既定則: 同一ドライブ = 移動 / 別ドライブ = コピー。</summary>
    private static DragDropEffects ResolveDefaultDropEffect(List<string> files, string destDir)
    {
        var sameRoot = string.Equals(
            Path.GetPathRoot(files[0]),
            Path.GetPathRoot(destDir),
            StringComparison.OrdinalIgnoreCase);
        return sameRoot ? DragDropEffects.Move : DragDropEffects.Copy;
    }

    private void FileList_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not ListBox { DataContext: TabViewModel tab } listBox)
        {
            return;
        }

        if (e.InitialPressMouseButton == MouseButton.Middle)
        {
            var middleItem = IsDetailsBackgroundColumnHit(listBox, e.Source)
                ? null
                : (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>();
            if (middleItem?.DataContext is FileSystemEntry { IsDirectory: true } folder)
            {
                ViewModel?.OpenInNewTab(folder.FullPath);
                e.Handled = true;
            }
            else if (middleItem is null
                     && (e.Source as Visual)?.FindAncestorOfType<ScrollBar>() is null)
            {
                ExecuteBackgroundClickAction(tab, ViewModel?.OptBackgroundMiddleClickAction);
                e.Handled = true;
            }

            return;
        }

        if (e.InitialPressMouseButton != MouseButton.Right)
        {
            return;
        }

        var pressedSelection = ReferenceEquals(_fileContextPressList, listBox)
            ? _fileContextPressSelection
            : null;
        _fileContextPressList = null;
        _fileContextPressSelection = null;

        if (_suppressContextMenuAfterDrag)
        {
            _suppressContextMenuAfterDrag = false;
            e.Handled = true;
            return;
        }

        if (pressedSelection is { Count: > 0 })
        {
            ShowShellContextMenu(tab, pressedSelection.Select(entry => entry.FullPath).ToList(), e);
            e.Handled = true;
            return;
        }

        var item = IsDetailsBackgroundColumnHit(listBox, e.Source)
            ? null
            : (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>();
        if (item?.DataContext is FileSystemEntry entry)
        {
            var selected = ResolveContextSelection(listBox, entry);
            if (selected.Count > 1)
            {
                ShowShellContextMenu(tab, selected.Select(s => s.FullPath).ToList(), e);
            }
            else
            {
                listBox.SelectedItem = entry;
                ShowShellContextMenu(tab, entry.FullPath, e);
            }
        }
        else if (tab.CurrentPath != FileSystemService.ComputerPath)
        {
            ShowShellContextMenu(tab, [tab.CurrentPath], this.PointToScreen(e.GetPosition(this)),
                e.KeyModifiers.HasFlag(KeyModifiers.Shift), isBackground: true);
        }

        e.Handled = true;
    }

    private void FileListClearArea_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        TryStartMarqueeSelection(FindActiveFileList(), e);
    }

    private void FileListSurface_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.Handled)
        {
            TryStartMarqueeSelection(FindActiveFileList(), e);
        }
    }

    private void FileItem_EffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (sender is not Control control)
        {
            return;
        }

        var visible = e.EffectiveViewport.Width > 0 && e.EffectiveViewport.Height > 0
            && e.EffectiveViewport.Intersects(new Rect(control.Bounds.Size));
        UpdateThumbnailViewport(control, visible);
    }

    private void FileItem_DataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Control control)
        {
            var visible = _thumbnailViewportControls.TryGetValue(control, out var previous) && previous.Visible;
            UpdateThumbnailViewport(control, visible);
        }
    }

    private void FileItem_DetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control control)
        {
            ClearThumbnailViewport(control);
        }
    }

    private void UpdateThumbnailViewport(Control control, bool visible)
    {
        if (control.DataContext is not FileSystemEntry entry
            || control.FindAncestorOfType<ListBox>() is not { DataContext: TabViewModel tab } list
            || TopLevel.GetTopLevel(control) is null)
        {
            ClearThumbnailViewport(control);
            return;
        }

        if (_thumbnailViewportControls.TryGetValue(control, out var previous) && !ReferenceEquals(previous.Tab, tab))
        {
            ClearThumbnailViewport(control);
        }

        if (!_thumbnailViewportControls.ContainsKey(control))
        {
            var count = _thumbnailViewportCounts.GetValueOrDefault(tab);
            _thumbnailViewportCounts[tab] = count + 1;
            if (count == 0) tab.ThumbnailViewportResetRequested += ThumbnailViewport_ResetRequested;
        }

        visible &= control.IsVisible && list.IsVisible;
        _thumbnailViewportControls[control] = (tab, visible);
        tab.SetThumbnailViewport(control, entry, visible);
        _ = tab.EnsureWindowsIconAsync(entry);
        if (visible)
        {
            _ = tab.EnsureThumbnailAsync(entry);
        }
    }

    private void ClearThumbnailViewport(Control control)
    {
        if (!_thumbnailViewportControls.Remove(control, out var previous))
        {
            return;
        }

        previous.Tab.ClearThumbnailViewport(control);
        if (--_thumbnailViewportCounts[previous.Tab] == 0)
        {
            _thumbnailViewportCounts.Remove(previous.Tab);
            previous.Tab.ThumbnailViewportResetRequested -= ThumbnailViewport_ResetRequested;
        }
    }

    private void ThumbnailViewport_ResetRequested(object? sender, EventArgs e)
    {
        if (sender is not TabViewModel tab)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            foreach (var (control, state) in _thumbnailViewportControls.ToArray())
            {
                if (ReferenceEquals(state.Tab, tab))
                {
                    UpdateThumbnailViewport(control, state.Visible);
                }
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>選ぶ行のうち一覧にあるものだけを元の順で返し、昇順の位置も返す。</summary>
    internal static (List<FileSystemEntry> Present, List<int> Indices) LocateEntries(
        IReadOnlyList<FileSystemEntry> source, List<FileSystemEntry> requested)
    {
        if (requested.Count == 0) return ([], []);
        var indexOf = new Dictionary<FileSystemEntry, int>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            indexOf.TryAdd(source[i], i);
        }

        var present = requested.Where(indexOf.ContainsKey).ToList();
        var indices = present.ConvertAll(entry => indexOf[entry]);
        indices.Sort();
        return (present, indices);
    }

    /// <summary>
    /// ListBox の選択集合をまとめて差し替える。
    ///
    /// 選択の正本は <c>Selection</c>（ISelectionModel）であり、<c>SelectedItems</c> はその写しなので、
    /// ここでは必ず正本をインデックスで操作する。写しの側を Clear/Add してはいけない:
    /// Avalonia 12.1.1 の InternalSelectionModel は、写しへの変更を処理する間だけ
    /// _ignoreModelChanges を上げて自分への逆流を止めるが、外側で BeginBatchUpdate されていると
    /// モデルの SelectionChanged は EndBatchUpdate まで遅延し、そのフラグが 0 に戻ったあとで発火する。
    /// 結果 OnSelectionChanged が「新たに選ばれた項目」を写しへもう一度 Add し、同じ項目が二重に並ぶ。
    /// 二重化した項目は解除時に Remove で 1 つしか消えないため、見た目は非選択なのに SelectedItems には
    /// 残る幽霊になり、次のドラッグ開始でその幽霊まで選択し直されていた。
    ///
    /// 連続するインデックスは SelectRange 1 回にまとめる（1 件ずつの Select を大量に呼ぶと
    /// 内部の区間結合が毎回走るため。全件選択も範囲 1 本になり SelectAll と同じ速さになる）。
    /// </summary>
    private void ApplyBulkSelection(ListBox? list, IEnumerable<FileSystemEntry> entries)
    {
        if (list is null) return;
        var source = list.ItemsSource as IReadOnlyList<FileSystemEntry>
                     ?? (list.DataContext as TabViewModel)?.Entries;
        if (source is null) return;

        var requested = entries.ToList();
        var (present, indices) = LocateEntries(source, requested);

        _bulkSelectionLists.Add(list);
        try
        {
            var selection = list.Selection;
            selection.BeginBatchUpdate();
            try
            {
                selection.Clear();
                for (var i = 0; i < indices.Count;)
                {
                    var start = indices[i];
                    var end = start;
                    while (++i < indices.Count && indices[i] <= end + 1)
                    {
                        end = indices[i];
                    }

                    selection.SelectRange(start, end);
                }
            }
            finally
            {
                selection.EndBatchUpdate();
            }
        }
        finally
        {
            _bulkSelectionLists.Remove(list);
        }

        if (list.IsVisible && list.DataContext is TabViewModel tab)
        {
            tab.SetSelection(present);
            if (requested.Count == 0)
            {
                tab.NoteUserClearedSelection();
            }
        }
    }

    /// <summary>Ctrl + クリック・チェックボックス・スペースキーで最後の選択を外したことをタブへ知らせる。</summary>
    private static void FileListDeselect_Input(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Visual source)
        {
            return;
        }

        var toggles = e switch
        {
            PointerEventArgs pointer => pointer.KeyModifiers.HasFlag(KeyModifiers.Control)
                                        || source.FindAncestorOfType<CheckBox>(includeSelf: true) is not null,
            KeyEventArgs key => key.Key == Key.Space,
            _ => false,
        };
        if (toggles
            && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: FileSystemEntry } item
            && item.FindAncestorOfType<ListBox>() is { DataContext: TabViewModel tab } list
            && list.Selection.Count == 0)
        {
            tab.NoteUserClearedSelection();
        }
    }

    /// <summary>選択の読み出しは常に正本の <c>Selection</c> から行う。
    /// 写しの <c>SelectedItems</c> は Avalonia 側の同期で重複や取り残しが起こり得るため、
    /// 見た目の選択（＝モデル）と食い違った集合を掴んでしまう。</summary>
    private static List<FileSystemEntry> GetSelectedEntries(ListBox? list)
        => list?.Selection.SelectedItems.OfType<FileSystemEntry>().ToList() ?? [];

    /// <summary>再読み込み後の複数選択復元（選択の実体は ListBox が持つため View 側で適用する）。</summary>
    private void OnTabSelectionRestoreRequested(TabViewModel tab, IReadOnlyList<FileSystemEntry> entries)
        => QueueSelectionRestore(tab, entries);

    private void QueueSelectionRestore(TabViewModel tab, IReadOnlyList<FileSystemEntry> entries)
    {
        if (entries.Count <= 1)
        {
            return;
        }

        var snapshot = entries.ToList();
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ViewModel?.SelectedTab, tab)
                && tab.Selection.Count > 0
                && (tab.SelectedEntry is not { } anchor || snapshot.Contains(anchor)))
            {
                UpdateLayout();
                if (FindActiveFileList() is { DataContext: TabViewModel activeTab } listBox
                    && ReferenceEquals(activeTab, tab))
                {
                    ApplyBulkSelection(listBox, snapshot);
                }
            }
        });
    }

    /// <summary>切り取り / コピーの結果トースト（表示中のタブの操作だけ出す）。</summary>
    private void OnTabToastRequested(TabViewModel tab, TabViewModel.ToastRequest request)
    {
        if (ReferenceEquals(ViewModel?.SelectedTab, tab))
        {
            ShowActionToast(request.Label, request.Message);
        }
    }

    /// <summary>削除が使用中エラー（共有違反 / ロック違反）で失敗したとき、ロック中プロセスを閉じて
    /// 削除を続行してよいか確認する。同名プロセスはまとめてカンマ区切りで表示する。</summary>
    private async Task<bool> OnTabDeleteLockedByProcessRequested(IReadOnlyList<LockingProcessInfo> processes)
    {
        var names = string.Join(", ", processes.Select(p => p.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase));
        return await ConfirmAsync(
            LocalizationService.Text("Text.Op.DeleteLockedTitle"),
            LocalizationService.Text("Text.Op.DeleteLockedMessage", names));
    }

    /// <summary>削除が最終的に失敗し、シェルもエラー UI を出していないとき、理由を OK だけのダイアログで知らせる。
    /// 設定タブ選択中などでステータスバーが見えなくても、失敗が黙って終わらないようにする。</summary>
    private async Task OnTabDeleteFailureReported(string message)
        => await ConfirmAsync(
            LocalizationService.Text("Text.Op.DeleteFailedTitle"),
            message,
            showCancel: false);

    /// <summary>Shell で削除できない名前が NUL の項目を、Shell へ渡す前に、元に戻せない完全削除へ進めるかの確認。
    /// 既定ボタンはキャンセル（Enter で誤って消さない）。「完全に削除」を押したときだけ true。</summary>
    private async Task<bool> OnTabPermanentDeleteRequested(string message)
        => await ConfirmAsync(
            LocalizationService.Text("Text.Op.PermanentDeleteTitle"),
            message,
            confirmText: LocalizationService.Text("Text.Op.PermanentDeleteButton"),
            cancelByDefault: true);

    /// <summary>アクセス拒否のフォルダーを開くとき、Explorer と同じ文言で権限の取得を確認する。
    /// 「続行」を押したときだけ true（この後に UAC の昇格が続く）。</summary>
    private async Task<bool> OnTabFolderAccessRequested(string path)
        => await ConfirmAsync(
            LocalizationService.Text("Text.Nav.AccessDeniedTitle"),
            LocalizationService.Text("Text.Nav.AccessDeniedMessage"),
            confirmText: LocalizationService.Text("Text.Nav.AccessDeniedContinue"));

    /// <summary>移動・再読み込みで一覧を作り直したあと、宙に浮いたキーボードフォーカスを一覧へ戻す。
    /// ギャラリー表示中は一覧が出ていないので触らない（ギャラリー側は
    /// <see cref="OnTabGalleryTransitioned"/> が受け持つ）。</summary>
    private (TabViewModel Tab, ListBox List, ScrollViewer Viewer, Vector Offset)? _displayRefreshPosition;

    private void OnDisplayRefreshStarting(TabViewModel tab)
    {
        if (ReferenceEquals(ViewModel?.SelectedTab, tab)
            && FindActiveFileList() is { } list
            && list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } viewer)
        {
            _displayRefreshPosition = (tab, list, viewer, viewer.Offset);
        }
    }

    private void OnDisplayRefreshCompleted(TabViewModel tab)
    {
        if (_displayRefreshPosition is not { } saved || !ReferenceEquals(saved.Tab, tab)) return;
        _displayRefreshPosition = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(ViewModel?.SelectedTab, tab) || !ReferenceEquals(FindActiveFileList(), saved.List)) return;
            saved.Viewer.Offset = saved.Offset;
            saved.List.InvalidateMeasure();
            saved.List.InvalidateArrange();
            saved.List.InvalidateVisual();
            ResetDropResolutionCaches();
        }, DispatcherPriority.Background);
    }

    private void OnTabNavigationCompleted(TabViewModel tab)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var wasSelected = ReferenceEquals(vm.SelectedTab, tab);
        if (vm.MergeDuplicateTabIntoPinned(tab) is { } pinnedTab)
        {
            if (!wasSelected)
            {
                return;
            }

            tab = pinnedTab;
        }

        if (!ReferenceEquals(vm.SelectedTab, tab) || tab.IsGalleryView || !IsKeyboardFocusLost())
        {
            return;
        }

        FocusFileList();
    }

    /// <summary>ギャラリー表示に入る / 出るときのフォーカスの当て直し。
    /// 入る: 画像領域へ当てないと素の ← / → が誰にも届かない。
    /// 出る: 一覧の選択行へ戻さないと矢印キー・Enter が効かないままになる。</summary>
    private void OnTabGalleryTransitioned(TabViewModel tab, bool entered)
    {
        if (!ReferenceEquals(ViewModel?.SelectedTab, tab))
        {
            return;
        }

        UpdateGallerySidebarWidth();

        Dispatcher.UIThread.Post(
            () =>
            {
                if (!ReferenceEquals(ViewModel?.SelectedTab, tab) || tab.IsGalleryView != entered)
                {
                    return;
                }

                if (entered)
                {
                    this.GetVisualDescendants()
                        .OfType<Panel>()
                        .FirstOrDefault(p => p.Name == "GalleryImageArea" && p.IsEffectivelyVisible)
                        ?.Focus();
                }
                else
                {
                    FocusFileList();
                }
            },
            DispatcherPriority.Background);
    }

    /// <summary>指定行までスクロールする要求（上の階層へ戻ったとき・先頭一致ジャンプ）。</summary>
    private void OnTabRevealEntryRequested(TabViewModel tab, TabViewModel.RevealRequest request)
    {
        if (!ReferenceEquals(ViewModel?.SelectedTab, tab))
        {
            return;
        }

        Dispatcher.UIThread.Post(() => RevealEntryInList(tab, request), DispatcherPriority.Background);
    }

    private void RevealEntryInList(TabViewModel tab, TabViewModel.RevealRequest request)
    {
        if (!ReferenceEquals(ViewModel?.SelectedTab, tab)
            || !ReferenceEquals(tab.SelectedEntry, request.Entry)
            || FindActiveFileList() is not { } listBox)
        {
            return;
        }

        listBox.ScrollIntoView(request.Entry);

        Dispatcher.UIThread.Post(
            () =>
            {
                if (request.Center)
                {
                    CenterListItem(listBox, request.Entry);
                }

                if (!IsTypingAddress() && !IsTypingNewTreeItem())
                {
                    FocusListItem(listBox, request.Entry);
                }
            },
            DispatcherPriority.Background);
    }

    /// <summary>一覧の指定行へキーボードフォーカスを移す（行が未実体化ならリスト自体へ）。</summary>
    private static void FocusListItem(ListBox listBox, FileSystemEntry entry)
    {
        if (listBox.ContainerFromItem(entry) is { } container)
        {
            container.Focus();
        }
        else
        {
            listBox.Focus();
        }
    }

    /// <summary>
    /// 表示中のファイル一覧へキーボードフォーカスを戻す。
    /// entry を指定するとその行、無ければ選択行、それも無ければ一覧自体へ当てる。
    ///
    /// 実行はレイアウトが一巡してから（Background）にする。移動直後は行がまだ実体化しておらず、
    /// 先に当てても ContainerFromItem が null で一覧自体へ落ちてしまうため。
    /// 当てる順序がウィンドウの再アクティブ化（＝ダイアログ復帰）の前後どちらでも結果は同じになる:
    /// FocusManager は Focus() のたびにフォーカススコープへ「最後にフォーカスした要素」を保存し、
    /// 再アクティブ化はその保存値を復元するため、ここで当てた行が復帰先として採用される。
    /// </summary>
    private void FocusFileList(FileSystemEntry? entry = null)
        => Dispatcher.UIThread.Post(
            () =>
            {
                if (FindActiveFileList() is not { } listBox)
                {
                    return;
                }

                if (IsTypingAddress() || IsTypingNewTreeItem())
                {
                    return;
                }

                var target = entry
                             ?? (listBox.DataContext as TabViewModel)?.SelectedEntry;
                if (target is not null && listBox.Items.Contains(target))
                {
                    FocusListItem(listBox, target);
                }
                else
                {
                    listBox.Focus();
                }
            },
            DispatcherPriority.Background);

    /// <summary>アドレスバーへ入力している最中か。キーボードでタブを切り替えると、フォーカスを失っても
    /// 編集中の印だけが残るので、印ではなく入力欄のフォーカスも見る。</summary>
    private bool IsTypingAddress()
        => FocusManager?.GetFocusedElement() is TextBox { DataContext: TabViewModel { IsEditingPath: true } };

    /// <summary>ツリーの新規項目の名前を入力している最中か。フォーカスを奪うと打ちかけの名前で作られる。</summary>
    private bool IsTypingNewTreeItem()
        => FocusManager?.GetFocusedElement() is TextBox { DataContext: NewTreeItemNode };

    /// <summary>
    /// キーボードフォーカスが宙に浮いているか（行コンテナが破棄されて行き場を失った状態）。
    ///
    /// 一覧の行が消えると Avalonia はフォーカスを null にする（FocusManager の
    /// ClearFocusOnElementRemoved → Focus(null)）。この判定は**同期的に**、行が破棄された直後で
    /// まだ他の要素がフォーカスを拾っていないうちに行う必要がある。遅らせるとウィンドウ先頭の
    /// ボタンがフォーカスを持ってしまい、「ユーザーがボタンを操作中」と見分けが付かなくなる。
    ///
    /// 逆に、サイドバー・ツリー・アドレスバー・コマンドバーのボタンにフォーカスがある場合は
    /// ユーザーがそこで操作を続けている最中なので奪わない（サイドバーで矢印キーを押しながら
    /// フォルダーを辿る操作が 1 回で止まってしまうため）。
    /// </summary>
    private bool IsKeyboardFocusLost()
        => FocusManager?.GetFocusedElement() is null or Window;

    /// <summary>フォーカスが宙に浮いているか、ファイル一覧の中にあるか。
    /// タブ切替のように「今フォーカスを持っている一覧そのものが無くなる」場面で使う。</summary>
    private bool IsKeyboardFocusLostOrInFileList()
        => IsKeyboardFocusLost()
           || (FocusManager?.GetFocusedElement() is Visual visual
               && visual.FindAncestorOfType<ListBox>(includeSelf: true) is { } list
               && (list.Classes.Contains("files") || list.Classes.Contains("icons")));

    /// <summary>
    /// 行を一覧の中央へ寄せる。動かすのは項目が並んでいる 1 軸だけにする。
    /// 詳細表示は列の合計幅が横にあふれるので、両軸を寄せると名前列が画面外へ流れてしまう
    /// （実測: 上の階層へ戻ると選択行は中央に来るが名前が見えなくなる）。縦にあふれる表示は
    /// 縦だけ、あふれない表示（一覧表示は列を埋めて右へ伸びる）は横だけを動かす。
    /// </summary>
    private static void CenterListItem(ListBox listBox, FileSystemEntry entry)
    {
        if (listBox.ContainerFromItem(entry) is not { } container
            || listBox.FindDescendantOfType<ScrollViewer>() is not { } scroll
            || container.TranslatePoint(default, scroll) is not { } position)
        {
            return;
        }

        var offset = scroll.Offset;
        if (scroll.Extent.Height > scroll.Viewport.Height)
        {
            var y = Math.Clamp(
                offset.Y + position.Y - ((scroll.Viewport.Height - container.Bounds.Height) / 2),
                0, scroll.Extent.Height - scroll.Viewport.Height);
            scroll.Offset = new Vector(offset.X, y);
        }
        else if (scroll.Extent.Width > scroll.Viewport.Width)
        {
            var x = Math.Clamp(
                offset.X + position.X - ((scroll.Viewport.Width - container.Bounds.Width) / 2),
                0, scroll.Extent.Width - scroll.Viewport.Width);
            scroll.Offset = new Vector(x, offset.Y);
        }
    }

    /// <summary>未選択なら背景、選択ありなら項目。実パスの無い PC 背景では何も開かない。</summary>
    internal static (IReadOnlyList<string> Paths, bool IsBackground)? ResolveKeyboardContextMenuTarget(
        string currentPath, IReadOnlyList<string> selection)
        => selection.Count > 0
            ? (selection, false)
            : currentPath != FileSystemService.ComputerPath ? (new[] { currentPath }, true) : null;

    private bool ShowKeyboardContextMenu(TabViewModel tab, IReadOnlyList<string> selection, Control anchor)
    {
        if (ResolveKeyboardContextMenuTarget(tab.CurrentPath, selection) is not { } target)
        {
            return false;
        }

        var origin = anchor.TranslatePoint(new Point(80, 80), this) ?? new Point(200, 200);
        ShowShellContextMenu(tab, target.Paths, this.PointToScreen(origin),
            extendedVerbs: false, anchor: new Rect(origin, new Size(1, 1)), isBackground: target.IsBackground);
        return true;
    }

    /// <summary>指定パスに対するコンテキストメニューを表示する。</summary>
    private void ShowShellContextMenu(TabViewModel tab, string path, PointerReleasedEventArgs e)
        => ShowShellContextMenu(tab, [path], this.PointToScreen(e.GetPosition(this)),
            e.KeyModifiers.HasFlag(KeyModifiers.Shift));

    /// <summary>複数選択に対するコンテキストメニュー（削除・コピー等は選択全体が対象）。</summary>
    private void ShowShellContextMenu(TabViewModel tab, IReadOnlyList<string> paths, PointerReleasedEventArgs e)
        => ShowShellContextMenu(tab, paths, this.PointToScreen(e.GetPosition(this)),
            e.KeyModifiers.HasFlag(KeyModifiers.Shift));

    private void ShowShellContextMenu(TabViewModel tab, string path, PixelPoint screen)
        => ShowShellContextMenu(tab, [path], screen);

    /// <summary>
    /// 設定（<see cref="MainWindowViewModel.ContextMenuStyle"/>）に応じて、Kiriha 独自描画のメニューか
    /// Windows 標準の Win32 メニューを出す。独自描画はシェルメニューを組み立てられなかったときだけ
    /// Win32 へフォールバックするので、シェル拡張が壊れていても右クリックが無反応にはならない。
    /// </summary>
    /// <param name="extendedVerbs">Shift 押下時。エクスプローラーと同じく拡張 verb も含める。</param>
    /// <param name="anchor">キーボードから開くときの基準矩形（このウィンドウ上の座標）。</param>
    private void ShowShellContextMenu(
        TabViewModel tab,
        IReadOnlyList<string> paths,
        PixelPoint screen,
        bool extendedVerbs = false,
        Rect? anchor = null,
        bool isBackground = false)
    {
        var style = ViewModel?.ContextMenuStyle ?? ContextMenuStyle.Modern;
        if ((style != ContextMenuStyle.System || !ShellContextMenuService.HasShellTarget(paths))
            && TryShowCustomContextMenu(tab, paths, style, extendedVerbs, screen, anchor, isBackground))
        {
            return;
        }

        ShowSystemContextMenu(tab, paths, screen, extendedVerbs, isBackground);
    }

    /// <summary>Windows 標準の Win32 メニュー（TrackPopupMenuEx）を表示する。</summary>
    private void ShowSystemContextMenu(
        TabViewModel tab,
        IReadOnlyList<string> paths,
        PixelPoint screen,
        bool extendedVerbs = false,
        bool isBackground = false)
    {
        var handle = TryGetPlatformHandle();
        if (handle is null)
        {
            return;
        }

        string? invokedVerb = null;
        var directoryTargets = CollectDirectoryTargets(paths);
        var invoked = ShellContextMenuService.Show(handle.Handle, paths, screen.X, screen.Y,
            verb => invokedVerb = verb,
            extendedVerbs,
            verb => TryHandleKirihaFileOperationVerb(paths, verb),
            isBackground,
            isBackground ? BuildNewFolderShellItem(tab) : null,
            isBackground ? BuildNewFileShellItem(tab) : null,
            BuildOpenInTabsItem(directoryTargets),
            BuildPinInTabsItem(directoryTargets),
            BuildOpenInTerminalItem(tab, directoryTargets),
            BuildOpenInExplorerItem(tab, directoryTargets),
            isBackground ? null : BuildRunPowerShellAsAdminItem(paths));
        if (invoked)
        {
            RefreshAfterShellOperation(tab);
            ReflectQuickAccessShellVerb(invokedVerb, paths);
        }
    }

    /// <summary>
    /// Windows 標準メニューや「その他のオプション」から選ばれた基本ファイル操作を、実行前に
    /// Kiriha の経路へ戻す。Shell へ直接委譲すると完了項目を履歴化できず、削除の共有違反も
    /// Restart Manager によるプロセス終了確認を通らないため。
    /// </summary>
    private bool TryHandleKirihaFileOperationVerb(IReadOnlyList<string> paths, string? verb)
    {
        if (ViewModel is not { } vm || verb is null)
        {
            return false;
        }

        if (paths.Any(IsMissingPath))
        {
            return false;
        }

        var modifiable = paths.Where(path => !IsDriveRoot(path)).ToList();
        switch (verb.ToLowerInvariant())
        {
            case "cut":
                if (modifiable.Count == 0)
                {
                    return true;
                }

                SetPathClipboard(vm, modifiable, cut: true);
                return true;
            case "copy":
                if (modifiable.Count == 0)
                {
                    return true;
                }

                SetPathClipboard(vm, modifiable, cut: false);
                return true;
            case "copyaspath":
                _ = CopyPathsTextAsync(vm, paths);
                return true;
            case "delete":
                _ = DeletePathsAsync(vm, modifiable);
                return true;
            case "rename":
                if (modifiable.Count == 1 && paths.Count == 1)
                {
                    _ = RenamePathAsync(vm, modifiable[0]);
                }

                return true;
            case "paste" when paths.Count == 1
                && (NetworkAuthenticationError.HasRecentDenial(paths[0]) || IsExistingDirectory(paths[0])):
                _ = PasteIntoFolderAsync(vm, paths[0]);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// フォルダーを右クリックしたときに足す「新しいタブで開く」項目。複数選択していれば
    /// まとめて開く（エクスプローラーの「新しいウィンドウで開く」に相当する導線）。
    /// 最後に開いたタブを選択状態にして、そのまま作業を続けられるようにする。
    /// </summary>
    private ShellMenuExtraItem? BuildOpenInTabsItem(IReadOnlyList<string>? targets)
    {
        if (ViewModel is not { } vm || targets is null)
        {
            return null;
        }

        return new ShellMenuExtraItem(
            LocalizationService.Text("Text.Tab.OpenInTabs", targets.Count),
            () => vm.OpenFolderTabs(targets),
            ShellContextMenuService.StockIconFolder);
    }

    /// <summary>
    /// フォルダーを右クリックしたときに足す「新しいタブでピン留め」項目。
    /// よく使うフォルダーを常駐させる導線で、選択は今のタブに残したまま固定ブロックへ積む。
    /// </summary>
    private ShellMenuExtraItem? BuildPinInTabsItem(IReadOnlyList<string>? targets)
    {
        if (ViewModel is not { } vm || targets is null)
        {
            return null;
        }

        return new ShellMenuExtraItem(
            LocalizationService.Text("Text.Tab.PinInTabs", targets.Count),
            () => vm.PinFolderTabs(targets),
            ShellContextMenuService.StockIconFolder);
    }

    /// <summary>
    /// フォルダーを右クリックしたときだけ足す「ターミナルで開く」項目。
    /// 設定「ターミナルを管理者として開く」を効かせるため Kiriha 側で用意し、同じ機能の
    /// Windows Terminal のシェル拡張は ReplacesShellVerbs で落とす（自前描画のメニューと同じ扱い）。
    /// </summary>
    private static ShellMenuExtraItem? BuildOpenInTerminalItem(
        TabViewModel tab,
        IReadOnlyList<string>? targets)
    {
        if (targets is null)
        {
            return null;
        }

        return new ShellMenuExtraItem(
            tab.OpenTerminalText,
            () =>
            {
                foreach (var path in targets)
                {
                    tab.OpenTerminalAt(path);
                }
            },
            ShellContextMenuService.StockIconFolder)
        {
            ReplacesShellVerbs = WindowsTerminalVerbs,
        };
    }

    /// <summary>
    /// フォルダーを右クリックしたときだけ足す「エクスプローラーで開く」項目。
    /// Windows 11 のシェルメニューには同等の項目が無く、Kiriha を既定のフォルダー表示にしていると
    /// エクスプローラー側で開き直す手段が無くなるため、こちらで補う。
    /// </summary>
    private ShellMenuExtraItem? BuildOpenInExplorerItem(
        TabViewModel tab,
        IReadOnlyList<string>? targets)
    {
        if (targets is null)
        {
            return null;
        }

        return new ShellMenuExtraItem(
            LocalizationService.Text("Text.Common.OpenInExplorer"),
            () =>
            {
                foreach (var path in targets)
                {
                    OpenInExplorerOrReport(tab, path);
                }
            },
            ShellContextMenuService.StockIconFolder);
    }

    private void OpenInExplorerOrReport(TabViewModel tab, string path)
    {
        if (tab.OpenFolderInExplorer(path) is { } error && tab.IsSettingsTab && ViewModel is { } vm)
        {
            ReportPathFailure(vm, "Text.Common.OpenInExplorer", "Text.Launch.ExplorerFailed", error);
        }
    }

    private static IReadOnlyList<string>? CollectDirectoryTargets(IReadOnlyList<string> paths)
        => CollectDirectoryTargets(paths, IsExistingDirectory);

    /// <summary>
    /// 追加のフォルダー操作が共有する対象を 1 回の存在確認でコピーする。
    /// 判定処理を引数に分離し、遅い Shell パスでも各項目につき 1 回だけ呼ぶ契約をテストできるようにする。
    /// </summary>
    internal static IReadOnlyList<string>? CollectDirectoryTargets(
        IReadOnlyList<string> paths,
        Func<string, bool> directoryExists)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(directoryExists);
        if (paths.Count == 0)
        {
            return null;
        }

        var targets = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            if (!directoryExists(path))
            {
                return null;
            }

            targets.Add(path);
        }

        return targets;
    }

    /// <summary>
    /// シェル verb（削除・貼り付け・圧縮など）は InvokeCommand 復帰後に非同期で完了することがある。
    /// 変更の反映はフォルダー監視（DirectoryObservationService）が正本なので、監視が使えている間は
    /// ここでは何もしない（プロパティ・開く等の無変更 verb で不要な再読み込みをしないため）。
    /// 監視を開始できていないタブ（PC ビュー・監視失敗）だけ、時間差の再読み込みを保険として仕掛ける。
    /// 各時限発火は「verb 実行以降にまだ一度も再読み込みされていない場合」だけ動く。
    /// </summary>
    internal static void RefreshAfterShellOperation(TabViewModel tab)
    {
        if (!tab.NeedsShellRefreshBackup)
        {
            return;
        }

        var invokedAtUtc = DateTime.UtcNow;
        foreach (var delay in (int[])[700, 2500])
        {
            DispatcherTimer.RunOnce(() =>
            {
                if (tab.NeedsShellRefreshBackup && tab.LastListLoadStartUtc <= invokedAtUtc)
                {
                    tab.ReloadForExternalChange();
                }
            }, TimeSpan.FromMilliseconds(delay));
        }
    }

    private void CheckUpdate_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            UpdateService.Check4Update(this, vm.Settings, manually: true);
        }
    }

    private void NewFolderButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TabViewModel tab })
        {
            tab.CreateNewFolder();
        }
    }

    /// <summary>新規ファイルのボタン。作れる種類の一覧を開く（作成は項目を選んだときに始まる）。</summary>
    private async void NewFileButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TabViewModel tab } button)
        {
            return;
        }

        try
        {
            await ShowNewFileMenuAsync(button, tab);
        }
        catch (Exception ex)
        {
            Logger.LogException("新規ファイルの一覧を開けませんでした", ex);
        }
    }

    private void SelectAll_Click(object? sender, RoutedEventArgs e)
        => FindActiveFileList()?.SelectAll();

    private void SelectNone_Click(object? sender, RoutedEventArgs e)
    {
        if (FindActiveFileList() is { DataContext: TabViewModel tab } listBox)
        {
            listBox.UnselectAll();
            tab.NoteUserClearedSelection();
        }
    }

    private ListBox? FindActiveFileList()
        => this.GetVisualDescendants()
            .OfType<ListBox>()
            .FirstOrDefault(l => l.IsEffectivelyVisible
                                 && (l.Classes.Contains("files") || l.Classes.Contains("icons")));

    /// <summary>アクティブなファイル一覧の実体化済みの行へ Windows Shell アイコンを読み込む。</summary>
    private void LoadRealizedWindowsIcons(MainWindowViewModel viewModel)
    {
        if (viewModel.Options.IconSet != FileIconSet.Windows
            || viewModel.SelectedTab is not { IsSettingsTab: false } tab
            || FindActiveFileList() is not { } list)
        {
            return;
        }

        foreach (var entry in list.GetRealizedContainers().Select(c => c.DataContext).OfType<FileSystemEntry>())
        {
            _ = tab.EnsureWindowsIconAsync(entry);
        }
    }
}
