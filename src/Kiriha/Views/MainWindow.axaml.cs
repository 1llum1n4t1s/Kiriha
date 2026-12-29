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
    private ListBox? _marqueeListBox;
    private Visual? _marqueeSurface;
    private IPointer? _marqueePointer;
    private HashSet<FileSystemEntry> _marqueeSelectionBaseline = [];

    /// <summary>直前の PointerMoved で適用したマーキー選択集合。同一なら全件走査と選択適用を省略する。</summary>
    private HashSet<FileSystemEntry>? _lastMarqueeSelected;
    private Dictionary<FileSystemEntry, int>? _marqueeDisplayOrder;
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

        // DnD 受け入れ（DragDrop.AllowDrop を立てた要素からバブルしてくる）
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);

        // ListBoxItem は選択処理で PointerPressed を Handled 済みにするため、ファイル一覧と
        // サイドバーのドラッグ開始は Window のトンネル経路で先に記録する。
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

        // ファイル一覧のダブルクリック（FileListOpen_PointerPressed の説明を参照。
        // DoubleTapped ジェスチャは行内要素の差し替えで不発になるため使わない）
        AddHandler(PointerPressedEvent, FileListOpen_PointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);

        // 一覧の項目を押し直して選択を外した場合の通知。ListBox の処理が終わった後に見る。
        AddHandler(PointerPressedEvent, FileListDeselect_Input, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, FileListDeselect_Input, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, FileListDeselect_Input, RoutingStrategies.Bubble, handledEventsToo: true);
        // チェックボックスはスペースキーを離したときに切り替わる。
        AddHandler(KeyUpEvent, FileListDeselect_Input, RoutingStrategies.Bubble, handledEventsToo: true);

        // 再読み込み・表示モード切替・タブ再選択後の複数選択復元
        TabViewModel.SelectionRestoreRequested += OnTabSelectionRestoreRequested;

        // 上の階層へ戻ったとき・先頭一致ジャンプのスクロール（スクロールは ListBox 側の機能）
        TabViewModel.RevealEntryRequested += OnTabRevealEntryRequested;

        // 切り取り / コピーの結果トースト
        TabViewModel.ToastRequested += OnTabToastRequested;

        // 削除が使用中エラーで失敗したとき、ロック中プロセスを閉じて続行するかの確認
        DeleteWorkflow.DeleteLockedByProcessRequested += OnTabDeleteLockedByProcessRequested;

        // 削除が最終的に失敗し、シェルも理由を出していないときの通知ダイアログ
        DeleteWorkflow.DeleteFailureReported += OnTabDeleteFailureReported;

        // Shell で削除できない名前が NUL の項目を、Shell へ渡す前に確認して完全削除へ進めるか
        DeleteWorkflow.PermanentDeleteRequested += OnTabPermanentDeleteRequested;

        // アクセス拒否のフォルダーを、Explorer と同じく確認のうえ権限を取得して開く
        TabViewModel.FolderAccessRequested += OnTabFolderAccessRequested;

        // 移動で一覧を作り直したあとのキーボードフォーカス復帰
        TabViewModel.NavigationCompleted += OnTabNavigationCompleted;
        TabViewModel.DisplayRefreshStarting += OnDisplayRefreshStarting;
        TabViewModel.DisplayRefreshCompleted += OnDisplayRefreshCompleted;

        // ギャラリー表示の出入りに伴うキーボードフォーカスの当て直し
        TabViewModel.GalleryTransitioned += OnTabGalleryTransitioned;

        // ギャラリー表示からの Esc 復帰。ListBox が Escape を内部処理（選択解除）で消費するため、
        // トンネル段階で先に拾う。テキスト入力中（検索・パス編集）は各自の Esc 処理を優先する。
        AddHandler(KeyDownEvent, GalleryEscape_KeyDown, RoutingStrategies.Tunnel);

        // ギャラリー中の矢印キーもトンネル段階で拾い、スライダー操作後も画像送りを使えるようにする。
        // コントロールバーの倍率・ガンマ・シーク・音量スライダーにフォーカスがあると、
        // Slider が矢印キーを値の増減として消費してしまい、
        // バブル段階の GalleryImage_KeyDown / FileList_KeyDown まで届かないため。
        AddHandler(KeyDownEvent, GalleryArrows_KeyDown, RoutingStrategies.Tunnel);

        // 一覧とツリーは Alt 付きでも方向キーと Home を標準の移動・開閉として消費するため、
        // 履歴の戻る / 進む、上へ、ホームへはトンネル段階で先に拾う。
        AddHandler(KeyDownEvent, ListAltNavigation_KeyDown, RoutingStrategies.Tunnel);

        // ListBoxItem が選択処理で PointerPressed を Handled 済みにするため、
        // 通常のバブル購読（XAML の PointerPressed="..."）ではタブの並べ替え開始を検知できない。
        // handledEventsToo: true で Handled 後も確実に拾う。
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
                VideoEnhanceViewModel.Shared.NoticeRequested = (title, message) => ConfirmAsync(title, message, showCancel: false);
                vm.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.OptUseAcrylicBackground))
                    {
                        ApplyAcrylicTransparency(vm.OptUseAcrylicBackground);
                    }
                    else if (args.PropertyName == nameof(MainWindowViewModel.IsGalleryFullScreen))
                    {
                        // 解除経路（Esc・✕・タブ切り替え）が複数あるため、ウィンドウ状態の反映は
                        // プロパティ側へ一本化する。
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
                        // 設定タブでアイコンセットを切り替えた後にタブへ戻った場合など、
                        // 表示済みの行へ Windows アイコンを確実に読み込む（レイアウト確定後に実行）
                        Dispatcher.UIThread.Post(() => LoadRealizedWindowsIcons(vm), DispatcherPriority.Background);
                        if (vm.SelectedTab is { Selection.Count: > 1 } selectedTab)
                        {
                            QueueSelectionRestore(selectedTab, selectedTab.Selection);
                        }

                        // 前のタブの一覧ごとフォーカスが消えるため、新しいタブの一覧へ当て直す。
                        // 判定はここで同期的に行う（切替後はフォーカスの出所が分からなくなる）。
                        // タブ一覧やサイドバーをクリックして切り替えた場合はそちらに残るので奪わない。
                        if (vm.SelectedTab is { IsGalleryView: false } && IsKeyboardFocusLostOrInFileList())
                        {
                            FocusFileList();
                        }
                    }
                };
            }
        };
        // Opened はトレイ格納からの Show() 復元でも再発火するため、初回起動時の
        // サイドバー更新は最初の1回だけに限定する（購読解除して多重実行を防ぐ）。
        EventHandler? onFirstOpened = null;
        onFirstOpened = (_, _) =>
        {
            Opened -= onFirstOpened;
            // 最大化状態で復元した場合、ウィンドウを作る前に書いた WindowDecorations は
            // プラットフォーム側へ届かない（実測: 枠ぶん 7px はみ出した 2062x1118 のまま）。
            // ハンドルができたここでもう一度そろえる。
            ApplyWindowDecorations(WindowState);
            if (TryGetPlatformHandle() is { } handle)
            {
                FileOperationService.SetOwnerWindow(handle.Handle);
            }
            if (ViewModel is { } vm) _ = vm.RefreshSidebarAsync();
        };
        Opened += onFirstOpened;

        // 非アクティブのまま一定時間たったら、ヒープを圧縮して作業セットを OS へ返す。
        // 動画・スライドショーの再生中とギャラリー超解像の処理中は見送る（述語は UI スレッドで評価される）。
        var memoryTrimmer = _memoryTrimmer = new Services.BackgroundMemoryTrimmer(() =>
            Services.GalleryMlService.IsProcessing
            || (_mediaViewer?.ViewModel is { } viewer && (viewer.IsSlideshow || viewer.Video.IsVideoPlaying))
            || (ViewModel?.Tabs.Any(t => t.Video.IsVideoPlaying) ?? false));
        Deactivated += (_, _) => memoryTrimmer.OnDeactivated();
        Closed += (_, _) => memoryTrimmer.Dispose();
        ScalingChanged += OnGalleryScalingChanged;

        // ウィンドウ復帰時: 貼り付け活性の再評価 + 切り取り表示の再同期 + PC ビューのドライブ情報更新。
        // エクスプローラー側で別の切り取り/コピーが行われても、Kiriha に戻った時点で半透明表示が
        // 実際のクリップボード状態に追従する（古い「切り取り中」表示が残らない）。
        Activated += (_, _) =>
        {
            UseAsFileOperationOwner(this);
            memoryTrimmer.OnActivated();
            Services.ClipboardFileService.SyncFromClipboard();
            ViewModel?.NotifyClipboardChanged();
            if (ViewModel?.SelectedTab is { IsSettingsTab: false } tab
                && tab.CurrentPath == FileSystemService.ComputerPath)
            {
                // 利用者が頼んだ読み直しではないので、確定したばかりの移動を打ち消さない。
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

    // ===== ウィンドウサイズの復元 / 保存 =====

    /// <summary>初回表示より前に保存済みのサイズ・位置・最大化状態を適用する。</summary>
    public void ApplySavedWindowPlacementBeforeShow()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        // 「ウィンドウのサイズと位置を保存する」が OFF なら復元せず、XAML 既定のサイズ・位置で起動する。
        if (!vm.OptRememberWindowBounds)
        {
            return;
        }

        if (vm.SavedWindowSize is { } size)
        {
            Width = size.Width;
            Height = size.Height;
        }

        // 最大化で終了した場合は、通常時の復元座標とは別に保存したモニターを優先する。
        // 最大化ウィンドウだけを別モニターへ移動しても通常座標は変わらないため、通常座標だけを
        // 基準にすると再起動後に元のモニターで最大化されてしまう。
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

        // 外部モニターを外した等でモニター構成が変わっていた場合、保存位置をそのまま復元すると
        // ウィンドウが画面外に開いて見失うことがあるため、現在接続中のどれかの画面に
        // タイトルバー付近が収まる場合のみ復元する（収まらなければ既定の起動位置に任せる）。
        PixelPoint? initialPosition = null;
        if (maximizedWorkingArea is { } wa)
        {
            // 最大化先を OS に確実に認識させるため、最大化前の通常ウィンドウを対象モニター内へ置く。
            // 端から少し内側なら解像度や DPI が異なるモニターでも確実にその画面へ所属する。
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

        // OnPropertyChanged 経由の反映は ViewModel がまだ載っていない時点でも起こりうるので、
        // 復元直後にここでも一度そろえておく。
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
            // 最小化中は Win32 が Position をセンチネル値 (-32000,-32000) で返すため、
            // 最小化に入る直前の最大化状態を覚えておき、閉じるときの保存に使う。
            if (state != WindowState.Minimized)
            {
                _stateBeforeHide = state;
                // 全画面は、入る前が最大化だったかを引き継ぐ。
                _lastKnownMaximized = state == WindowState.Maximized
                    || (state == WindowState.FullScreen && _stateBeforeFullScreen == WindowState.Maximized);
            }
            else if (ViewModel is { OptMinimizeToTray: true })
            {
                // 「最小化時にタスクトレイに格納する」ON: タスクバーからも消し、トレイアイコンのみにする（Discord 相当）。
                Hide();
            }

            ApplyWindowDecorations(state);
            UpdateMaximizeRestoreGlyph(state);
            if (ViewModel is { } vm)
            {
                // 最大化中はギャラリーの余白・角丸・輪郭を落として画面の端まで使う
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
        // 生成フィールドを直接使う（名前検索は不要）。InitializeComponent 前の呼び出しに備えて null 判定は残す。
        if (VerticalTabStrip is { } strip)
        {
            // 幅の設定は保ち、ギャラリー中だけ再生操作に必要な領域を確保する。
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

    private bool _confirmingMlExit;
    private bool _mlExitConfirmed;

    private Services.BackgroundMemoryTrimmer? _memoryTrimmer;

    /// <summary>画像・動画のダブルクリックで開く別ウィンドウのビューアー（1 枚を使い回す）。</summary>
    private MediaViewerWindow? _mediaViewer;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_mlExitConfirmed && GalleryMlService.IsProcessing)
        {
            e.Cancel = true;
            if (!_confirmingMlExit) _ = ConfirmMlExitAsync();
            base.OnClosing(e);
            return;
        }

        // ビューアーが残るとプロセスが終わらない（ShutdownMode が既定のため）ので、
        // 終了が確定したここで閉じる。ビューアー自身の保存は Closing で走る。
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
            // 全画面の寸法は通常サイズにしない。通常表示から入ったときは、入る直前の寸法を保存する。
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

    private async Task ConfirmMlExitAsync()
    {
        _confirmingMlExit = true;
        try
        {
            if (await ConfirmAsync(LocalizationService.Text("Text.Tray.Exit"),
                LocalizationService.Text("Text.Gallery.MlExitConfirmation"),
                LocalizationService.Text("Text.Tray.Exit"), cancelByDefault: true))
            {
                _mlExitConfirmed = true;
                try { Close(); }
                finally { _mlExitConfirmed = false; }
            }
        }
        finally { _confirmingMlExit = false; }
    }

    protected override void OnClosed(EventArgs e)
    {
        StopFileDragAutoScroll();
        ScalingChanged -= OnGalleryScalingChanged;
        FileOperationService.SetOwnerWindow(0);
        base.OnClosed(e);
    }

    // ===== タスクトレイ =====

    /// <summary>タスクトレイに格納された状態から、最小化前の状態（通常 / 最大化 / 全画面）に復元して最前面に出す。</summary>
    public void RestoreFromTray()
    {
        Show();
        WindowState = _stateBeforeHide == WindowState.FullScreen ? WindowState.FullScreen
            : _lastKnownMaximized ? WindowState.Maximized : WindowState.Normal;
        Activate();
    }

    // ===== キーボードショートカット / マウスの戻る・進むボタン =====

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // 開いたドロップダウンが使わなかったキー（Delete など）も、背後のファイル操作へ回さない
        if (ViewModel is not { } vm
            || MediaViewerWindow.IsForOpenDropDown(e.Source, FocusManager?.GetFocusedElement()))
        {
            base.OnKeyDown(e);
            return;
        }

        var tab = vm.SelectedTab;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        // ファイル一覧にフォーカスがある時は FileList_KeyDown が先に処理して消費するため、ここは
        // アドレスバーやサイドバー等フォーカスが別の場所にある時のフォールバック（エクスプローラーは
        // どこにフォーカスがあってもウィンドウ内であれば効く）。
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
                // ファイル一覧の外（背景クリック後やツールバー操作後など）にフォーカスがあっても
                // 全選択できるようにするフォールバック。テキストボックス内は各自の Ctrl+A が先に消費する。
                if (tab is { IsSettingsTab: false })
                {
                    FindActiveFileList()?.SelectAll();
                }

                break;
            case Key.F11:
                // ギャラリー表示中はギャラリーの全画面（コントロールをオーバーレイに畳む）を切り替える。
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
                // Ctrl+0 で表示ズームをリセット（詳細表示）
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
                // Ctrl+1..8 で n 番目のタブ（Chrome 互換）
                var index = e.Key - Key.D1;
                if (index < vm.Tabs.Count)
                {
                    vm.SelectedTab = vm.Tabs[index];
                }

                break;
            case Key.D9 when ctrl:
                // Ctrl+9 は最後のタブ（Chrome 互換）
                if (vm.Tabs.Count > 0)
                {
                    vm.SelectedTab = vm.Tabs[^1];
                }

                break;
            case Key.D when ctrl:
                // Ctrl+D で現在の場所をお気に入りに追加（Chrome 互換）。
                // 「PC」（ドライブ一覧）も登録できる。設定タブは CurrentPath が「PC」と同じ空文字なので、
                // ここで弾かないと設定画面から「PC」が登録されてしまう。
                if (tab is { IsSettingsTab: false })
                {
                    vm.AddBookmark(tab.CurrentPath);
                    vm.ShowBookmarksPane();
                }

                break;
            case Key.N when ctrl && shift:
                tab?.CreateNewFolder();
                break;
            case Key.P when alt:
                vm.TogglePreviewPaneCommand.Execute(null);
                break;
            case Key.F4 when !alt:
            case Key.F3:
                FocusPathBox(tab);
                break;
            case Key.F1:
                // F1 でヘルプ（設定タブのショートカット一覧）
                vm.OpenSettingsCommand.Execute(null);
                break;
            case Key.L when ctrl:
            case Key.D when alt:
            case Key.F when ctrl:
            case Key.E when ctrl:
                // 検索もアドレスバーへ入力する（パスの形でない語は検索になる）。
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
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Alt))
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
    private static bool TryHandleFileOperationKey(TabViewModel? tab, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var target = tab is { IsSettingsTab: false } ? tab : null;

        // RelayCommand.Execute は CanExecute を見ないので、破壊的な操作はここで活性を確かめる。
        // ドライブ選択中（PC ビュー）の切り取り / 削除 / 名前変更を素通りさせないため。
        switch (e.Key)
        {
            case Key.X when ctrl:
                ExecuteIfEnabled(target?.CutCommand);
                return true;
            // Ctrl+Shift+C は「パスのコピー」。ここで消費すると Window.OnKeyDown の CopySelectedPaths まで
            // 届かず、一覧にフォーカスがある間だけ通常のコピーになってしまうため Shift 付きは通す。
            case Key.C when ctrl && !shift:
                ExecuteIfEnabled(target?.CopyCommand);
                return true;
            case Key.Z when ctrl:
                _ = target?.UndoLastOperationAsync();
                return true;
            case Key.Y when ctrl:
                _ = target?.RedoLastOperationAsync();
                return true;
            // Shift+Delete で完全削除（エクスプローラー互換）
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
        // マウスの「戻る / 進む」ボタン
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
        // ギャラリー表示中の非 Ctrl ホイール:
        //   下部サムネイルストリップ上 → 縦ホイールを横スクロールに変換
        //   メイン画像上             → 前後の画像へ切り替え
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && e.Source is Visual gallerySource
            && ViewModel?.SelectedTab is { IsSettingsTab: false, IsGalleryView: true } galleryTab)
        {
            // 画像やサムネイルの「外側」（レターボックス等の余白）にカーソルがあるときは
            // e.Source がその入れ物自身になるため、祖先だけでなく自分自身も判定に含める。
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
                // ホイール上で前の画像、下で次の画像へ（横ホイールは Delta.Y が 0）
                if (e.Delta.Y != 0)
                {
                    galleryTab.MoveGallerySelection(e.Delta.Y > 0 ? -1 : 1);
                }

                e.Handled = true;
                return;
            }
        }

        // ギャラリーのプレビュー領域（レターボックスの余白を含む）での Ctrl+ホイールは、
        // 表示モードの切り替えではなく表示中の画像そのものの拡大縮小に割り当てる。
        // ギャラリーを抜けたいときは Esc / ✕ / フィルムストリップ上の Ctrl+ホイールを使う。
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && ViewModel?.SelectedTab is { IsSettingsTab: false, IsGalleryView: true } zoomTab
            && e.Source is Visual zoomSource
            && zoomSource.GetSelfAndVisualAncestors().OfType<Panel>().Any(p => p.Name == "GalleryImageArea"))
        {
            zoomTab.ZoomGalleryBy(e.Delta.Y * 0.15);
            e.Handled = true;
            return;
        }

        // Ctrl+ホイールで表示ズーム（アイコン表示中は Finder 同様の無段階、他は表示モードを段階切替）
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && ViewModel?.SelectedTab is { IsSettingsTab: false } tab
            && (e.Source as Visual)?.FindAncestorOfType<ListBox>() is { } list
            && (list.Classes.Contains("files") || list.Classes.Contains("icons")))
        {
            // 「PC」は並べて表示に固定（TabViewModel.CanChangeViewMode）。ホイールでも動かさない。
            if (!tab.CanChangeViewMode)
            {
                e.Handled = true;
                return;
            }

            if (tab.IsGalleryView)
            {
                // ギャラリー中にここへ来るのはフィルムストリップ上だけ（画像領域は上の分岐で拡大縮小）。
                // 縮小方向はギャラリーを抜ける操作に割り当て、拡大方向は行き先が無いので何もしない。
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
                // 並べて表示はエクスプローラーの Ctrl+ホイールでも詳細のひとつ下に来る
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
            // 切り取り / コピーと同じくステータスバーで結果を返す（ツールバーのボタンからだと
            // 見た目が変わらず、コピーできたのか分からないため）。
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
        // アドレス行が表示されない状態では編集モードにしない。行の可視性は MainWindow.axaml の
        // IsNormalTab（設定タブでは畳む）と IsGalleryChromeVisible（ギャラリー全画面で畳む）が決めるので、同じ条件にそろえる。
        // 入力欄の IsVisible は IsEditingPath 自身にバインドされていて循環するため判定に使わない。
        // ここで止めないと、フォーカスできない IsEditingPath が残ってギャラリーの Esc / 矢印処理が素通りしたり、
        // 下の検索が設定画面の TextBox にフォーカスと全選択を当てたりする。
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
            // プレビューは右側なので左ドラッグで拡大
            vm.PreviewWidth = Math.Clamp(vm.PreviewWidth - e.Vector.X, 180, 600);
        }
    }

    private void GalleryStripThumb_DragDelta(object? sender, VectorEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            // ストリップは下側なので上ドラッグ（Y マイナス）で拡大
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
        // 画面と同じフォントで測らないと、字幅の違う言語環境で列が狭すぎ・広すぎになる
        var typeface = new Typeface(SystemUiFontService.FamilyName);

        double Measure(string text, double fontSize) => string.IsNullOrEmpty(text)
            ? 0
            : new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, fontSize, Brushes.Black).Width;

        var headerWidth = Measure(column.Title, 12) + 27; // ヘッダーの左右パディング + ソート矢印分の余白

        var entries = tab.Entries;
        double contentWidth = 0;
        if (entries.Count > 0)
        {
            var isName = column.Key == SortKeys.Name;
            var fontSize = isName ? 13.0 : 12.5;
            var padding = isName ? 46.0 : 16.0; // Name: アイコン+余白+チェックボックス分 / その他: 左右パディング
            Func<FileSystemEntry, string> selector = column.Key switch
            {
                SortKeys.Name => entry => entry.DisplayName,
                SortKeys.Modified => entry => entry.ModifiedText,
                SortKeys.Created => entry => entry.CreatedText,
                SortKeys.Type => entry => entry.TypeText,
                SortKeys.Size => entry => entry.SizeText,
                _ => _ => "",
            };

            // 行数が上限を超えたら等間隔サンプリング（stride）で近似し、O(n) の FormattedText 生成を抑える。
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

    // ===== ツリーのヘッダー操作（VSCode のエクスプローラーと同じ 4 ボタン） =====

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

        // 確定・取り消しのどちらでも入力欄は視覚ツリーから消え、フォーカスの行き先が無くなる。
        // 消える前に所属ツリーを控えておき、あとで選択ノードへ戻す（控えないと祖先をたどれない）。
        var tree = (sender as Visual)?.FindAncestorOfType<FolderTreeList>();

        if (e.Key is Key.Enter)
        {
            e.Handled = true;
            // 検証エラー時は false（入力継続）。エラーは入力欄の下に表示済み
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
        // ツリーはタブごとのテンプレート内にあるため、選択タブが変わるたびに作り直される。
        // 生成直後は SelectedItem の双方向バインディングが保存済みノードを新しいツリーへ
        // 流し込み、その初期プッシュでも SelectionChanged が発火する（実測: set_SelectedTab →
        // ContentPresenter.UpdateChild → 論理ツリー接続 → バインディング購読 → SelectSingleItem）。
        // ユーザー操作と取り違えると、切り替え先のタブが前のタブのフォルダーへ飛ばされ、
        // 固定タブなら「移動先を新しいタブで開く」規則でタブが増えてしまう。
        // 実際のクリックは Loaded 後に来るため、読み込み前の通知は無視する。
        if (sender is not FolderTreeList { IsLoaded: true })
        {
            return;
        }

        if (e.AddedItems is not [FolderTreeNode node, ..]
            || ViewModel is not { SelectedTab: { IsSettingsTab: false } tab } vm)
        {
            return;
        }

        // プレースホルダー（読み込み中）ノードや同一パスへの再選択は無視する
        if (node is { Path: "", Kind: FolderTreeNode.NodeKind.Folder }
            || WindowsPathIdentity.Instance.Equals(node.Path, tab.CurrentPath))
        {
            return;
        }

        // SelectionChanged はユーザーのクリック以外でも発火する: 現在地同期がノードを選び直したとき、
        // その選択が双方向バインディング経由で折り返し通知されたとき、展開でコンテナが生成されたとき。
        // これらをユーザー操作と取り違えると、選択中タブが同期先のフォルダーへ勝手に移動し、
        // 固定タブなら「移動先を新しいタブで開く」規則が働いて一番下にタブが増えてしまう。
        // 折り返しは SelectedItem の代入中に同期的に届くので、同期区間の判定だけで足りる。
        // 区間の後まで同じノードを読み捨てると、利用者が次にそのノードを選んでも移動しなくなる。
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

    // ===== タブの RenameRequested 購読 =====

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
        // 解除を先に行う。Move では同じタブが OldItems と NewItems の両方に入るため、
        // 購読を先に付けると直後の解除で外れ、名前変更の入力欄が出なくなる。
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
            // 作成を待つ間に移った別のタブの入力を、名前入力で遮らない。作った項目は既定の名前で残す。
            tab.KeepPendingNewItem(entry);
            return;
        }

        var stem = Path.GetFileNameWithoutExtension(entry.Name);
        var selectionLength = entry.IsDirectory ? entry.Name.Length : stem.Length;
        var newName = await PromptTextAsync(LocalizationService.Text("Text.Command.Rename"), entry.Name, selectionLength);
        if (newName is not null)
        {
            // 改名できたら、お気に入りなど元のパスを持つ表示も付け替える
            if (await tab.CommitRenameAsync(entry, newName) is { } newPath && ViewModel is { } vm)
            {
                vm.FollowRename(entry.FullPath, newPath);
                // 大文字・小文字だけの変更は、ツリーが古い表記のまま残るので読み直す。
                if (RenameWorkflow.IsCaseOnly(entry.FullPath, newPath)) await vm.RefreshSidebarTreeAsync();
            }
        }
        else
        {
            // キャンセル時、新規作成直後なら作ったばかりの空フォルダー・空ファイルはここで消える
            await tab.CancelPendingNewItemAsync(entry);
        }

        // ダイアログを閉じると Avalonia は「開く直前にフォーカスがあった要素」へ戻す。
        // 起点がコマンドバーの「新規フォルダー」「新規ファイル」「名前の変更」ボタンだと、確定直後の Enter が
        // そのボタンを再実行してしまう（新しいダイアログが開く）ため、一覧へ返す。
        // 戻し先は選択行に任せる: 改名成功なら新しい名前の行、失敗なら元の行、
        // 新規作成のキャンセルなら作った行は消えているので残っている選択行が正解になる。
        // 処理を待つ間に始めたアドレスバーの入力は FocusFileList が残す。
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

    // ===== タイトルバー / タブストリップ =====

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // タブやボタンの上はそれぞれの操作に任せる（ここで掴むとタブ操作を阻害する）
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
        // 設定タブと「PC」タブは実体のあるフォルダーを持たないので共通部を出さない
        var target = tab is { IsSettingsTab: false, CurrentPath.Length: > 0 }
            ? new ContextMenuTarget(ContextMenuSource.Tab, [tab.CurrentPath], vm, screen)
            { AllDirectories = true, ContextTab = tab, ExtendedVerbs = extendedVerbs }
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
        string? text = action.Id switch
        {
            "tab.copy-title" => tab.Title,
            "tab.copy-uri" => tab.CurrentPath == FileSystemService.ComputerPath ? "PC" : new Uri(tab.CurrentPath).AbsoluteUri,
            "tab.copy-markdown" => $"[{tab.Title}]({(tab.CurrentPath == FileSystemService.ComputerPath ? "PC" : new Uri(tab.CurrentPath).AbsoluteUri)})",
            "tab.copy-all-paths" => string.Join(Environment.NewLine, vm.Tabs.Where(t => !t.IsSettingsTab).Select(t => t.CurrentPath)),
            _ => null,
        };
        if (text is not null && Clipboard is not null)
        {
            try
            {
                await Clipboard.SetTextAsync(text);
                tab.SetStatus("Text.Clipboard.CopiedToClipboard");
            }
            catch (Exception ex)
            {
                ReportTextCopyFailure(ex);
            }

            return;
        }
        vm.ExecuteTabManagement(action.Id, tab);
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

    // ===== タブのドラッグ並べ替え / 中クリック閉じ / コンテキストメニュー =====

    private static TabViewModel? TabUnderPointer(RoutedEventArgs e)
        => (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>()?.DataContext as TabViewModel;


    // PointerMoved 中はドラッグ元の ListBoxItem がポインターをキャプチャしたままになり、
    // e.Source がドラッグ開始時の要素に固定され続けて動かない（現在地の要素に更新されない）。
    // そのため座標ベースで都度ヒットテストし直す必要がある。
    private TabViewModel? TabUnderPoint(Point point)
    {
        var item = (this.InputHitTest(point) as Visual)?.FindAncestorOfType<ListBoxItem>();
        var listBox = item?.FindAncestorOfType<ListBox>();
        return ReferenceEquals(listBox, _tabDragListBox) ? item?.DataContext as TabViewModel : null;
    }

    /// <summary>離さずにキャプチャを失ったドラッグは、確定せずに状態だけを片付ける。</summary>
    private void ReorderDrag_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // ライブ並べ替えではキャプチャの移り先があるので、ドラッグを続ける。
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

        // お気に入りペインの上へ持っていったら、そこが行き先になる（登録 / リンク先へのコピー・移動）。
        // タブのドラッグは OLE ではないので、ペインの目印は座標のヒットテストから出す。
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

        // フォルダードロップの仮配置と同じ表現: 掴んだタブ自体を半透明のままライブで並べ替え、
        // ドロップ後の並びをそのまま見せる（挿入ラインは使わない）。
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
        // お気に入りペインの上で離したら、並べ替えではなくそちらへのドロップとして扱う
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
                // 既定は Chrome と同じく閉じる。設定でピン留め / 何もしないへ変更できる。
                ExecuteTabClickAction(tab, ViewModel?.OptTabMiddleClickAction);
            }
            else
            {
                // タブバーの空き領域の中クリックで新規タブ（Chrome 互換）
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
                // タブバー背景。対象のフォルダーが無いので共通部は出さない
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

        // 並べ替えはドラッグ中にライブで反映済みのため、ここでは後片付けだけ行う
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

        // 設定タブは場所を持たないので落とせない（CurrentPath は「PC」と同じ空文字）
        if (tab.IsSettingsTab)
        {
            return;
        }

        var path = tab.CurrentPath;

        // 「PC」（ドライブ一覧）は実体を持たないので、フォルダーへのファイル操作にはできない。
        // お気に入りへの登録・並べ替えだけを通す。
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

    // ItemsSource は Tabs（ドロップ仮タブも InsertTransientTab で Tabs に入る）なので、
    // ビジュアルツリーを全走査せず項目からコンテナーを直接引く。未実体化なら従来どおり null。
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

    // ===== 履歴メニュー（戻る / 進むボタンの右クリック、Chrome 互換） =====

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

        // 対象は「今表示しているフォルダー」。「PC」は実体を持たないので共通部を出さない。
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
        // 現在地を除く祖先（近い順）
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

    // ===== アドレスバー（パンくず / 直接入力） =====

    /// <summary>
    /// アドレスバーの余白のクリックで直接入力モードへ切り替える（パンくずのボタンは移動・ドロップダウンに使う）。
    /// クリップボードへは触れない（<see cref="FocusPathBox"/> と同じ理由）。
    /// </summary>
    private void BreadcrumbBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // 左端の取っ手はフォルダーを掴むための場所なので、押しても直接入力へは切り替えない
        // （ドラッグを始めるたびに編集モードへ落ちてしまうため）。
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
            // 確定すると入力欄そのものが視覚ツリーから消え、フォーカスが宙に浮く。
            // 移動が成功すれば NavigationCompleted 側でも拾えるが、無効なパスで移動しなかった
            // 場合は通知が来ないので、ここでも一覧へ返してキーボード操作を続けられるようにする。
            FocusFileList();
        }
        else if (e.Key is Key.Escape)
        {
            // 入力途中のテキストが次の編集や検索結果の表示に残らないよう、現在地の表記へ戻す
            tab.CancelPathEditing();
            e.Handled = true;
            FocusFileList();
        }
    }

    private void PathBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        // Enter 確定後のフォーカス移動では入力を戻さない。
        // 存在確認を待つ移動要求は、PathText が変わると古い入力として破棄される。
        if (sender is TextBox { DataContext: TabViewModel { IsEditingPath: true } tab })
        {
            tab.CancelPathEditing();
        }
    }

    // ===== 左ペイン =====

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
        // 右クリックで立てた抑止は、続くキー操作の移動には効かせない。
        _suppressSidebarNav = false;
        _selectingByNavigationKey = e.Key is Key.Up or Key.Down or Key.Left or Key.Right
            or Key.Home or Key.End or Key.PageUp or Key.PageDown;

        if (e.Key is not (Key.Enter or Key.Space) || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        // 方向キーで選んだ行は選択済みで、押し直しても選択変更が起きないため、ここで開く。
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

    // 端の行では選択が変わらないので、印はキー処理の終わりに必ず下ろす。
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
        // 方向キーで通るだけのファイルとシェル項目は、選択を残して起動しない。
        if (_selectingByNavigationKey && selected is SidebarLink passed && (passed.IsFile || passed.IsShellCommand))
        {
            return;
        }

        listBox.SelectedItem = null;

        // 右クリックでの選択はフォルダー遷移させない（右クリックメニューだけを出す）。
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

    private static void OpenSidebarLink(SidebarLink link, TabViewModel tab)
    {
        // 最近使用したファイルは関連付けアプリで起動
        if (link.IsFile)
        {
            try
            {
                FileLauncher.Open(link.Path);
            }
            catch (Exception ex)
            {
                // 起動失敗はUIには出さないが、原因調査（パス消失/権限/関連付け欠如の切り分け）のためログには残す
                Logger.LogException($"最近使用したファイルを開けませんでした: {link.Path}", ex);
            }

            return;
        }

        // ごみ箱などの shell: 項目はエクスプローラーに委譲して開く
        if (link.IsShellCommand)
        {
            try
            {
                TrustedProcessLauncher.Start("explorer.exe", [link.Path],
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            }
            catch (Exception ex)
            {
                // 開けない場合もUIには出さないが、同上の理由でログには残す
                Logger.LogException($"シェル項目を開けませんでした: {link.Path}", ex);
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

        // 中クリックでバックグラウンドの新しいタブに開く（Chrome 互換）。最近使ったファイルは
        // TabViewModel が親フォルダーを開き、そのファイルを選択する（左クリックの関連付け起動とは別契約）。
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

        // 右ボタンドラッグを終えた直後のリリースではメニューを出さない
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
        var screen = this.PointToScreen(e.GetPosition(this));

        // ごみ箱（シェルコマンド）と「PC」は実パスを持たないので共通部を出さない。
        // それ以外はファイル一覧と同じ共通部を出す。最近使ったファイルだけはファイル扱いにし、
        // タブ固定・貼り付け・ターミナルなどのフォルダー専用項目を混ぜない。
        var target = link is { IsShellCommand: false, Path.Length: > 0 }
            ? new ContextMenuTarget(ContextMenuSource.QuickAccess, [link.Path], vm, screen)
            {
                AllDirectories = AreSidebarContextPathsDirectories(link),
                SidebarLink = link,
                // 既にピン留めされている行にシェルの「クイック アクセスにピン留めする」が並ぶと、
                // すぐ下の自前の「ピン留めを外す」と噛み合わない（実測で並んだ）
                ExcludedShellVerbs = link.IsQuickAccess ? ["pintohome"] : [],
                ExtendedVerbs = e.KeyModifiers.HasFlag(KeyModifiers.Shift),
            }
            : null;

        ShowUnifiedContextMenu(listBox, target, BuildQuickAccessOwnEntries(link, vm), screen);
    }

    internal static bool AreSidebarContextPathsDirectories(SidebarLink link)
        => !link.IsFile;

    /// <summary>クイックアクセス固有の項目（ごみ箱の操作 / ピン留めの解除）。</summary>
    private List<ExplorerMenuEntry> BuildQuickAccessOwnEntries(SidebarLink link, MainWindowViewModel vm)
    {
        var entries = new List<ExplorerMenuEntry>();
        if (link.IsShellCommand)
        {
            // ごみ箱: 開く / 空にする。実パスではないので共通部は出ておらず、開くもここが唯一の入口。
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Common.Open"),
                Glyph = GlyphOpen,
                IsDefault = true,
                Invoke = () => TrustedProcessLauncher.Start("explorer.exe", [link.Path],
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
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
            // 「PC」はドライブ一覧の仮想パス。開く以外に意味のある操作が無い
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
                // グリフ無し。「ピン留めを外す」に当たる字が Segoe MDL2 Assets 側にあるか未確認のため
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

        // Quick Access の Shell 列挙は停止しうるため、UI スレッドでは待たない。
        var invoked = await Task.Run(() =>
            QuickAccessService.InvokeItemVerb(handle.Handle, link.Path, "unpinfromhome"));
        vm.RemoveQuickAccessPath(link.Path);
        if (invoked)
        {
            await vm.RefreshSidebarAfterQuickAccessChangeAsync(link.Path, expectedPresent: false);
        }
        else
        {
            // Shell 未反映の仮行や表記差のある行は外すが、本物のピンを解除済みとは決めつけない。
            // 期待状態を強制しない再列挙なら、Shell 側に残っている項目だけが自然に戻る。
            await vm.RefreshSidebarAsync();
        }
    }

    // ===== 左ペインのお気に入り表示 =====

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

    /// <summary>お気に入りツリーのキー操作。Delete で選択中の項目をまとめて削除する。</summary>
    private void BookmarkTree_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete)
        {
            return;
        }

        // フォーカスはお気に入りにあるので、何もしない場合もファイル一覧側の削除（Window.OnKeyDown）へ流さない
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
        if (e.Key == Key.Delete)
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

        // 「PC」（ドライブ一覧）は実体を持たない特別なパスなので存在確認をしない
        if (path == FileSystemService.ComputerPath)
        {
            tab?.NavigateTo(path);
            return;
        }

        var destination = tab?.DestinationGeneration;
        var plan = await Task.Run(() => PlanBookmarkOpen(path, launch));

        // 確認を待つ間のタブ切替・別のお気に入り・別の場所への移動を、古い要求で上書きしない。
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
                // 移動すると同じ共有を試し直すので、控えた拒否の内容だけを知らせる。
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
        // 拒否を控えた共有は確かめず、利用者が開いたときの移動 1 回だけに任せる。
        if (NetworkAuthenticationError.HasRecentDenial(path))
        {
            return (launch ? BookmarkOpenAction.Navigate : BookmarkOpenAction.Ignore, null);
        }

        var kind = BookmarkTargetKind.Directory;
        Exception? denial;
        try
        {
            // 同じ共有への確認を 1 回に合流させ、方向キーの通過では参照先の拒否の控えも使う。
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
        // ビューアーから始めた操作の確認は、そちらへ出す（こちらが最小化・トレイ格納中だと見えない・出せない）
        Window owner = _mediaViewer is { IsActive: true } viewer ? viewer : this;
        if (ReferenceEquals(owner, this))
        {
            EnsureVisibleForDialog();
        }

        await parts.Dialog.ShowDialog(owner);
        return parts.Confirmed;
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
    private static void OpenBookmarkFile(string path)
    {
        try
        {
            FileLauncher.Open(path);
        }
        catch (Exception ex)
        {
            // 起動失敗は UI に出さないが、原因調査（パス消失 / 権限 / 関連付け欠如の切り分け）のためログには残す
            Logger.LogException($"お気に入りのファイルを開けませんでした: {path}", ex);
        }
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

        // 通常クリックで開いたリンクの選択表示を残さず、同じ項目も再びクリックで開けるようにする。
        // 修飾キーによる複数選択と、グループの開閉に使う選択は維持する。
        if (e.InitialPressMouseButton == MouseButton.Left
            && e.KeyModifiers == KeyModifiers.None
            && !node.IsFolder
            && SelectedBookmarkNodes(tree) is [var selected]
            && ReferenceEquals(selected, node))
        {
            tree.UnselectAll();
            return;
        }

        // 中クリックでバックグラウンドの新しいタブに開く（Chrome 互換）。
        // 対象がファイルのお気に入りではタブに開けないので何もしない。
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
        var screen = this.PointToScreen(e.GetPosition(this));

        // 複数選択した中の 1 つを右クリックしたときは、選択全体に効くメニューを出す
        // （選択外の項目を右クリックした場合は、その押下で選択がその項目だけに戻っている）。
        var selection = SelectedBookmarkNodes(tree);
        var nodes = selection.Count > 1 && selection.Contains(node) ? selection : [node];

        // 共通部が効くのは実体を指す行だけ。グループ分けフォルダーと「PC」（Path が空文字）は
        // ファイル操作の対象にならないので、お気に入り固有の項目だけを出す。
        var paths = nodes.Where(n => n is { IsFolder: false, Path.Length: > 0 }).Select(n => n.Path!).ToList();
        var target = paths.Count > 0
            ? new ContextMenuTarget(ContextMenuSource.Bookmarks, paths, vm, screen)
            {
                // IsDirectoryTarget は最後のアイコン解決時点の値。ここで Directory.Exists を
                // 呼び直すと切断されたネットワークパスでメニューが固まるので、そのまま信じる
                // （外れていても「共有」の活性が変わる程度で、実行時はシェル側が正しく弾く）。
                AllDirectories = nodes.All(n => n.IsDirectoryTarget),
                BookmarkNodes = nodes,
                ExtendedVerbs = e.KeyModifiers.HasFlag(KeyModifiers.Shift),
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

        // 項目行の上は BookmarkTree_PointerReleased が処理済み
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

        // 昇順 / 降順はヘッダーの並べ替えボタンと同じ入れ子構成にそろえる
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

    // ===== 詳細表示のカラム幅変更 =====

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

        // 同じ大きさのままタブだけ切り替えると ScrollChanged は発火しない。
        // DataContext の伝播中にテンプレートのビジュアルツリーを読まず、レイアウト後へ送る。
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

        // Thumb の Vector は押下開始点からの累積値で、しかも Thumb 自身がレイアウトで動くと
        // その移動量まで混ざる。現在のローカル座標を Window 座標へ戻し、実カーソル差分だけを使う。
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
            // 最後の移動通知のあとに位置が変わることがあるので、離した位置で決め直す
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

    // ===== ファイル一覧 =====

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

        // 対象はファイル一覧の 5 つの ListBox（details/list/tiles は files、アイコン表示は icons、
        // フィルムストリップは files gallerystrip）。同じタブテンプレート内のサイドバー（sidebar）や
        // タブ一覧（verticaltabs）はクラスで外れる。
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

        // 行内・背景の操作コントロールの連打では開かない（チェックボックス、スクロールバー等）
        if (IsEmbeddedFileListControl(source, list))
        {
            return;
        }

        if (!IsDetailsBackgroundColumnHit(list, e.Source)
            && source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is FileSystemEntry entry)
        {
            // フィルムストリップ上は既にギャラリーの中なので、ウィンドウを重ねず従来どおり全画面にする
            var inStrip = list.Classes.Contains("gallerystrip");
            if (inStrip ? !TryOpenInGalleryFullScreen(tab, entry) : !TryOpenInViewer(tab, entry))
            {
                tab.Open(entry);
            }

            return;
        }

        // 背景のダブルクリック（設定で動作を選択）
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

        // 送り先は開いた時点のタブの一覧（フォルダーを除く画像・動画を表示順のまま）
        var (items, index) = MediaViewerViewModel.BuildItems(tab.Entries, entry);

        // 回転・削除のあとは、開いた元のタブの一覧を読み直してもらう（フォルダー監視が使えないタブの保険）
        void AfterFileChange() => RefreshAfterShellOperation(tab);

        async void FollowRename(string oldPath, string newPath)
        {
            vm.FollowRename(oldPath, newPath);
            // 大文字・小文字だけの変更は、ツリーが古い表記のまま残るので読み直す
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
        // シェルの確認（完全な削除など）は、操作を始めたウィンドウの上へ出す。メインのままだと、
        // 最小化・トレイ格納中に確認が見えず、操作が止まったままになる
        viewer.Activated += (_, _) =>
        {
            UseAsFileOperationOwner(viewer);
            _memoryTrimmer?.OnActivated();
        };
        // ビューアーから他のアプリへ移ったときも、裏に回ったものとして整理を予約する
        viewer.Deactivated += (_, _) => _memoryTrimmer?.OnDeactivated();

        // 表示前にサイズ・位置・最大化を復元する（メインウィンドウのある画面の作業領域を基準にする）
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
                // Chrome と同じく固定タブは閉じない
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
            // 全画面中の Esc は全画面の解除だけ（ギャラリー自体は続ける）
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
        // タイトルバーは IsVisible だけでは行の高さ（32px）が残るので、行ごと畳む
        RootGrid.RowDefinitions[0].Height = new GridLength(fullScreen ? 0 : 32);

        if (fullScreen)
        {
            if (WindowState == WindowState.FullScreen)
            {
                // F11 で既に全画面だった場合は、解除時に勝手にウィンドウ表示へ戻さない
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

        // オーバーレイ（コントロールバー・閉じるボタン）の上での押下は、そのコントロールの操作。
        // ここでフォーカスを奪ったり手のひらドラッグを始めたりすると、拡大中にスライダーを
        // 掴んだだけで画像が動いてしまう。
        if (IsGalleryOverlaySource(e.Source))
        {
            return;
        }

        // メイン画像へフォーカスを移す。以降のキー操作は GalleryImage_KeyDown が直接処理するため、
        // フォーカスさえこのパネルに乗れば、ファイル一覧の外でも Del / F2 などが確実に効く。
        (sender as Control)?.Focus();

        var isVideo = ViewModel?.SelectedTab is { IsSettingsTab: false, Video.IsVideoPreview: true };

        // 動画は「画面をクリックで再生 / 一時停止」を優先する。手のひらドラッグは始めない。
        // 実際の切り替えは PointerReleased 側（押しっぱなしの誤爆を避けるため）。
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

        // 手のひらカーソルは領域へ入った時点で出す（ドラッグを始めなくても操作方法が分かるように）
        UpdateGalleryCursor(sender as Control);

        // 閉じるボタンは「近づいたら」ではなく「この領域でマウスを動かしている間」出す。
        ShowGalleryOverlay(tab);
    }

    private void GalleryImage_DataContextChanged(object? sender, EventArgs e)
    {
        if (sender is not Control imageArea)
        {
            return;
        }

        _galleryImageArea = imageArea as Panel;

        // ギャラリー同士のタブ切替では領域サイズが変わらず SizeChanged が発火しないため、
        // 新しいタブへ現在の領域をレイアウト後に明示的に渡す。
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
            // 画面の拡大率（125% なら 1.25）も渡す。表示サイズちょうどでデコードするのに要る。
            ApplyGalleryViewportMetrics(tab, size, RenderScaling);
        }
    }

    internal static void ApplyGalleryViewportMetrics(TabViewModel tab, Size size, double scaling)
        => tab.SetGalleryViewport(size, scaling);

    /// <summary>領域から出たらオーバーレイを畳む（別の場所を操作しているときに残さない）。</summary>
    private void GalleryImage_PointerExited(object? sender, PointerEventArgs e)
    {
        // PointerExited はバブルするため、内側のボタンやコントロールバーから出ただけでも
        // ここへ届く。領域そのものから出たとき（Source が領域自身）だけ畳む。
        if (!ReferenceEquals(e.Source, sender))
        {
            return;
        }

        if ((sender as Control)?.DataContext is TabViewModel tab)
        {
            tab.IsGalleryOverlayVisible = false;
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

            // オーバーレイを操作している最中（その上でカーソルが止まった、スライダーを掴んだまま
            // 動かしていない、前後送りボタンを連打している）なら消さない。
            var overlays = _galleryImageArea?.GetVisualDescendants().OfType<Control>()
                .Where(IsGalleryOverlayControl);
            if (overlays?.Any(c => c.IsPointerOver) == true)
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

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (TryHandleFileOperationKey(tab, e))
        {
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            // 左右キーでの画像送り。フォーカスがストリップにあるときは ListBox 標準のキーナビが
            // 担うが、メイン画像をクリックしてこちらにフォーカスが来ると届かなくなるため補う。
            // Alt+← / Alt+→ は履歴の戻る / 進むなので、ここでは消費せず Window.OnKeyDown へ通す。
            // 動画再生中は Space で再生 / 一時停止、Shift+← / → はビューアーと同じ幅でシーク。
            // 素の ← / → はファイル送りのままにしたいので、シークには Shift を要求する。
            case Key.Space when tab.Video.IsVideoPreview:
                if (tab.Video.ToggleVideoPlaybackCommand.CanExecute(null)) tab.Video.ToggleVideoPlaybackCommand.Execute(null);
                break;
            case Key.Left when tab.Video.IsVideoPreview && e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                tab.Video.SeekVideoBy(-VideoPlayerViewModel.SeekStepSeconds);
                break;
            case Key.Right when tab.Video.IsVideoPreview && e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                tab.Video.SeekVideoBy(VideoPlayerViewModel.SeekStepSeconds);
                break;
            // ギャラリー中の通常の矢印キーと Ctrl+← / Ctrl+→（ファイル送り）は
            // GalleryArrows_KeyDown がトンネル段階で確定させるので、ここには置かない。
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
        // 手のひらを開いた状態へ戻す（ドラッグ終了）
        _galleryPanOrigin = null;
        UpdateGalleryCursor(sender as Control);

        // 動画は画面クリックで再生 / 一時停止（プレイヤーの一般的な操作）。
        // 押した位置からほとんど動いていないときだけ「クリック」と見なす。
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

        // 表示中の画像の右クリックは、通常のファイル右クリックと同じ Windows シェルメニューを出す。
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

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (TryHandleFileOperationKey(tab, e))
        {
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            // ギャラリー中の通常の矢印キーと Ctrl+← / Ctrl+→（ファイル送り）は
            // GalleryArrows_KeyDown がトンネル段階で確定させるので、ここには置かない。
            // フィルムストリップにフォーカスがあると ListBox 標準のキーナビが選択を動かしてしまう。
            // 動画を大きく見ている間の ← / → はシーク・コマ送りなので、ここで先に消費する。
            case Key.Left or Key.Right when !ctrl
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
            case Key.Enter when e.KeyModifiers.HasFlag(KeyModifiers.Alt):
                // Alt+Enter でプロパティ（エクスプローラー互換）
                tab.ShowPropertiesCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape:
                if (listBox.Classes.Contains("gallerystrip"))
                {
                    // ギャラリー表示からの復帰（入る前の表示モードへ戻す）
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
                    // フィルムストリップの Enter は何もしない（表示中の画像を外部アプリで開かない）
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
        // ギャラリーのフィルムストリップは 1 枚ずつ見る場所なので、名前での飛び先変更はしない。
        if (sender is not ListBox { DataContext: TabViewModel tab } listBox
            || listBox.Classes.Contains("gallerystrip")
            || e.Text is not { Length: > 0 } text)
        {
            return;
        }

        if (tab.TypeAheadSelect(text))
        {
            // ListBox 既定の Space（選択トグル）などに二重処理させない。
            e.Handled = true;
        }
    }

    // ===== DnD（ドラッグ開始） =====

    private void DragSource_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // 前回のリリースが OLE ドラッグ等で届かなかった場合も、次の押下へ対象を持ち越さない。
        _fileContextPressList = null;
        _fileContextPressSelection = null;

        // 前回の右ボタンドラッグの抑止フラグは、次の押下までに必ず落とす
        // （OLE のドラッグループを抜けたあと PointerReleased が届かない環境があるため）。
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
            // チェックボックス等の固有操作をドラッグ候補・クリック確定へ持ち込まない。
            // 特にチェックボックスは IsSelected の TwoWay バインディングによるトグルへ任せる。
            ResetDragSource();
            return;
        }

        // 詳細表示の「名前」列より右は行として扱わず、背景と同じく範囲選択を開始する
        if (listBox is not null && isFileList && item is not null
            && IsDetailsBackgroundColumnHit(listBox, e.Source))
        {
            // 範囲選択は左ドラッグだけ。右ドラッグは背景メニュー（リリース時）に任せる。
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
            // 複数選択済みの項目を押すとListBox既定処理が選択を1件へ縮めるため、
            // トンネル段階の選択状態を保持してExplorer同様にまとめてドラッグする。
            // Ctrl/Shift 併用時はトグル・範囲選択の既定動作を尊重して保持しない。
            var noSelectionModifiers = !e.KeyModifiers.HasFlag(KeyModifiers.Control)
                                       && !e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var currentSelection = GetSelectedEntries(listBox);
            if (isRightPress)
            {
                // 右押下は Kiriha 側で対象を同期的に確定し、ListBoxItem の既定選択処理へ渡さない。
                // 既定処理後に Dispatcher で戻す方式では、選択外の項目にフォーカス枠が残って
                // 選択表示と食い違う。選択済みなら集合を維持し、未選択ならその1件へ替える。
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
                // Explorer と同じく、押下では複数選択を崩さない（クリック確定＝リリース時に1件へ縮める）。
                // 右押下と同様、既定の選択処理をここで止める（SelectingItemsControl の
                // UpdateSelectionFromEvent は先頭で e.Handled を見て何もしない）。
                // 既定処理に一度1件へ縮めさせてから Dispatcher で復元する方式では、押下のたびに
                // 選択表示が「1件へ縮む → 元に戻る」とちらつき、ドラッグ開始時の乱れとして見えていた。
                _dragPressCollapseEntry = pressedEntry;
                // 既定処理が担っていた分（フォーカスと、次の Shift+クリックの起点）を引き継ぐ
                listBox.Selection.AnchorIndex = listBox.IndexFromContainer(item);
                item.Focus();
                e.Handled = true;
            }

            return;
        }

        if (listBox is not null && isFileList)
        {
            // 空白部分の左ドラッグは、エクスプローラーと同じ範囲選択へ切り替える。
            // スクロールバー上では開始せず、通常のスクロール操作を維持する。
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

        // フォルダーツリーのノード（実パスを持つものだけ）。設定で禁止できる。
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

        // アドレスバー左端の取っ手。今開いているフォルダーそのものを掴む（エクスプローラーと同じ）。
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
            // 複数選択中の項目を（ドラッグせず）単にクリックした場合、Explorer と同じく
            // リリース時点でその1件だけの選択へ縮める。対象は押下時に確定済み
            // （ポインタキャプチャにより e.Source が押下要素と一致しない環境があるため再判定しない）。
            if (_dragPressCollapseEntry is { } collapseTo
                && _dragListBox is { } pressList
                && e.InitialPressMouseButton == MouseButton.Left)
            {
                // SelectedItem への同値代入は no-op になり複数選択が残るため、選択集合ごと差し替える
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
        // 読み上げは文字が変わったときに通知されるので、同じ文言が続いても読まれるよう一度空にする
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
            // 同じパスを 2 回渡すと、受け取り側では同じファイルを 2 つドロップされたことになる
            // （WinMerge なら 3 つ目のペインが開く）。選択の作り方は押下時のスナップショット・
            // ListBox の SelectedItems・一括選択の復元と経路が複数あるため、渡す直前で一意にする。
            var transfer = new DataTransfer();
            var previewEntries = new List<(string Path, bool IsDirectory)>();
            foreach (var entry in DistinctByPath(entries))
            {
                // ドライブ直下（PC 階層や左ペインの C: など）は掴ませない。掴めてしまうと
                // フォルダーへのドロップがドライブ中身の移動・コピーになり得るため。
                // ドラッグ元は「ファイル一覧 / 左ペイン / ツリー」の 3 経路あるが、
                // どれもここを通るので塞ぐのはこの 1 か所でよい。
                // 全部が除外されたら previewEntries が空になり、下でドラッグごと中止される。
                if (IsDriveRoot(entry.Path))
                {
                    continue;
                }

                IStorageItem? item = entry.IsDirectory
                    ? await StorageProvider.TryGetFolderFromPathAsync(new Uri(entry.Path))
                    : await StorageProvider.TryGetFileFromPathAsync(new Uri(entry.Path));
                if (item is not null)
                {
                    transfer.Add(DataTransferItem.CreateFile(item));
                    previewEntries.Add(entry);
                }
            }

            if (previewEntries.Count == 0)
            {
                // 掴める項目が 1 つも解決できなかった（ドライブ直下だけの選択は意図した中止なので記録しない）。
                if (entries.Any(entry => !IsDriveRoot(entry.Path)))
                {
                    Logger.Log(
                        $"ドラッグを開始できませんでした: 項目をシェルから取得できません（{resolveWatch.ElapsedMilliseconds}ms）",
                        LogLevel.Warning);
                }

                return;
            }

            var resolveMs = resolveWatch.ElapsedMilliseconds;

            // 右ドラッグのメニューと左ドラッグの Ctrl+Shift / Alt の両方でリンク作成を許可する。
            var allowed = FileDropPolicy.AllEffects;
            if (rightDrag)
            {
                _rightButtonDragObserved = true;
                _suppressContextMenuAfterDrag = true;
            }

            _activeDragEntries = previewEntries;

            // 追従カードは見た目だけの補助。透過ウィンドウの生成や表示が環境（GPU・ドライバー・
            // 常駐ソフト）で失敗しても、ドラッグ本体は続ける。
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

            // OLE は開始直後にボタンが 0 個または 2 個以上に見えると、即座にドロップ / 中止として戻る。
            // Avalonia はさらに、プライマリでないポインター（複数接点のタッチなど）を即座に拒否する。
            // どれに当たったかを切り分けるため、開始前の状態を控える。
            var beforeButtons = MouseButtonState.Describe();
            var pointerType = pressArgs.Pointer.Type;
            var pointerPrimary = pressArgs.Pointer.IsPrimary;
            var dragWatch = System.Diagnostics.Stopwatch.StartNew();
            var effect = await DragDrop.DoDragDropAsync(pressArgs, transfer, allowed);
            if (dragWatch.ElapsedMilliseconds < 200 && effect == DragDropEffects.None)
            {
                // 押下から OLE ドラッグ開始までにボタンが離れていると、即座に中止として戻る。
                // 項目の解決が遅い環境（シェル拡張の不調など）の切り分けに使う。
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
                // 移動元フォルダーの反映はフォルダー監視が正本。監視が使えないタブだけ保険の時限再読み込み
                RefreshAfterShellOperation(refreshTab);
            }
        }
        catch (Exception ex)
        {
            // 呼び出し側は結果を待たずに捨てるため、ここで記録しないと失敗が誰にも見えない。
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

    // ===== 背景ドラッグによる範囲選択 =====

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
        // ギャラリー表示中はメイン画像やストリップの余白クリックで選択が外れ、
        // プレビューが消えて「閉じた」ように見えてしまう。ギャラリーの終了は
        // 右上の閉じるボタン / Esc / スライダーに任せ、ここでは矩形選択を始めない。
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
        // 表示順の索引は、ドラッグが実際に始まった最初の選択適用まで作らない（単なるクリックで全件走査しない）。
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

        // 実体化された行を ItemsPanel 座標で記録する。自動スクロールで仮想化された行が
        // 入れ替わっても、通過済みの行は同じコンテンツ座標の矩形として判定し続けられる。
        if (listBox.ItemsPanelRoot is not { } itemsPanel)
        {
            return;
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

        // 選択集合が前回と同一なら、順序復元の全件走査と選択の再適用を省略する
        // （PointerMoved は高頻度で、大量ファイルのフォルダーでは毎回の全走査が応答性に響く）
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

    // ===== DnD（ドロップ受け入れ） =====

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

    // ===== お気に入りペインのドラッグ自動スクロール =====
    // 登録数がペインの高さを超えると、ドラッグ中は見えている行にしか落とせない
    // （OLE ドラッグ中はホイールも効かない）。エクスプローラーと同じく、ペインの
    // 上下端へ寄せている間だけリストを送る。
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

        // ScrollViewer の解決はペインが差し替わったときだけ（タブ切り替えでツリーごと作り直される）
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

                // Offset は ScrollViewer 側で [0, extent - viewport] に丸められる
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
            // 余白へのドロップは末尾へ。最後の項目の下に線を出して「ここに入る」ことを見せる。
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

        // タブ行以外（下の空き領域や新しいタブボタン周辺）は末尾に追加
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

        // 既に居る自分を除いた並びでの目標位置へ移動する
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
            // 待機中に対象が変わった / タブが閉じられた場合は何もしない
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

        // フォルダーツリーのノードへのドロップ = そのフォルダーへ（設定で禁止できる）。
        // ツリーは ListBox で DataContext はタブなので、余白を含めここで確定させる
        // （下のファイル一覧の分岐へ流すと、表示中のフォルダーが宛先になる）。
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

        // アドレスバーのパンくずへのドロップ = その階層のフォルダーへ（エクスプローラーと同じ）
        if (FindBreadcrumbButton(source) is { DataContext: BreadcrumbSegment crumb } crumbButton)
        {
            if (crumb.Path == FileSystemService.ComputerPath)
            {
                return null;
            }

            refreshTab = crumbButton.FindAncestorOfType<ItemsControl>()?.DataContext as TabViewModel;
            return crumb.Path;
        }

        // タブバーへのドロップ = そのタブのフォルダーへ
        // サイドバーのフォルダー項目へのドロップ。
        // ここで Directory.Exists を呼ばない: DragOver はポインタ移動のたびに発火するため、切断中の
        // ネットワークパスに対する存在確認が毎回 UI スレッドをブロックしうる。実際のドロップは
        // DropFilesAsync（バックグラウンド）が担い、存在しない宛先はそちらでエラー処理される。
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

        // ファイル一覧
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
        // アプリ内ドラッグは開始時点で種類を確定済みなので、バックグラウンドの
        // Directory.Exists を待たずにクイックアクセスの挿入判定へ入れる。
        // 短いドラッグでは非同期判定の完了前に Drop が来るため、ここを使わないと
        // ピン行そのものへのファイル移動として確定してしまう。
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

        // DragEventArgs の Source は AllowDrop 先の実要素を指す。一方、環境によっては
        // Window まで上がることもあるので、その場合だけ座標ヒットテストで補う。
        // ドラッグプレビューが別ウィンドウとしてポインター付近に出るため、座標側を
        // 先に使うとサイドバーを取り逃がすことがある。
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

        // 実体化済みコンテナーだけを列挙する（ビジュアルツリーの全走査はしない）。
        // 再利用待ちなどで索引を持たないものは下の Index >= 0 で除く。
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
        // DragOver は高頻度で届くため、ドロップされるパスの取得はここで 1 回だけにして両方へ渡す。
        var files = GetDroppedPaths(e);
        UpdateDragOver(e, files);
        // ドロップ不可の行でも、その先へ移動するためのスクロールは必要。
        // 宛先表示のクリアより後で更新し、一覧外へ移った場合もここで停止する。
        UpdateFileDragAutoScroll(e, files);
    }

    private void UpdateDragOver(DragEventArgs e, List<string> files)
    {
        // ドロップ時点では既にボタンが離れているため、ドラッグ中に一度でも右ボタンを観測したら
        // このセッションは右ボタンドラッグとして扱う（アプリ外から来たドラッグもこれで判定できる）。
        if (!_rightButtonDragObserved && MouseButtonState.IsRightButtonDown)
        {
            _rightButtonDragObserved = true;
        }

        if (files.Count == 0)
        {
            HandleShellItemDrop(e, drop: false);
            return;
        }

        // タブに重ね続けたらそのタブへ切り替える。別のタブの中のフォルダーへ落とすための導線。
        UpdateTabHoverSwitch(IsOnVerticalTabStrip(e) ? ResolveHoveredTab(e) : null);

        if (IsOnBookmarkPane(e))
        {
            ClearQuickAccessDropMark();
            // お気に入りを狙っている間はタブバーへ一切反応させない。タブバーはお気に入りペインの
            // すぐ左隣にあり、そこを通ってきたドラッグのプレビュータブが残ったままになると
            // 「お気に入りに入れようとしただけでタブが増える」ように見える。
            RemoveTabDropPreview();
            UpdateBookmarkDropMark(e);
            UpdateBookmarkAutoScroll(e);

            // リンク先フォルダーの中央へ落とすときは登録ではなくファイル操作
            // （行の強調は DropMark.Into のバインドが出す。バッジは移動 / コピーに切り替える）。
            if (_bookmarkDropMark == BookmarkDropMark.Into
                && _bookmarkDropNode is { } intoTarget && IsFileDropTargetBookmark(intoTarget))
            {
                if (IsSelfDrop(files, intoTarget.Path!))
                {
                    // 自分自身のお気に入り行へは落とせない（エクスプローラーと同じ）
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
        // お気に入りペインの縁から直接ほかの領域へ移ったときも、ペインの自動スクロールを止める。
        StopBookmarkAutoScroll();

        // タブバー全域は「新しいタブで開く」（タブ行の上下どちら寄りかで挿入位置を決める）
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

        // pendingLink は「ショートカット行だがリンク先がまだ分からない」状態。ここで現在のフォルダーを
        // 宛先として案内すると、直後に解決してドロップ先が変わり、見せた宛先と実際の宛先が食い違う。
        // 解決が終わるまでは落とせないものとして扱う（DragOver は繰り返し来るので、済み次第切り替わる）。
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
        // 子要素間の移動でも DragLeave は発火する。直後に別要素の DragOver が来なかった場合だけ消す。
        var revision = _fileDropVisualRevision;
        DispatcherTimer.RunOnce(() =>
        {
            if (revision == _fileDropVisualRevision)
            {
                UpdateTabHoverSwitch(null);
                ClearFileDropVisual();
                ResetDropResolutionCaches();
                // 取り消した右ドラッグの印を次の左ドラッグへ持ち越さない（戻ってきた場合は DragOver で取り直す）
                _rightButtonDragObserved = false;
            }
        }, TimeSpan.FromMilliseconds(45));
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        // 他のアプリからのドロップではこのウィンドウがアクティブにならず、所有者がビューアーのまま残っている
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

        // ドロップ先の領域判定は ClearFileDropVisual より先に確定させる。プレビュータブの上で
        // 離した場合、ClearFileDropVisual がそのタブを取り除くと e.Source が視覚ツリーから外れ、
        // 祖先をたどる IsOnVerticalTabStrip / IsOnBookmarkPane が後から false に変わってしまう。
        var isOnBookmarkPane = IsOnBookmarkPane(e);
        var isOnTabStrip = IsOnVerticalTabStrip(e);
        var tabStripDropZone = isOnTabStrip ? ResolveTabStripDropZone(e) : 0;

        // プレビュータブが仮配置済みなら、ユーザーが見ているその位置をそのまま挿入位置にする
        // （ClearFileDropVisual でプレビューが取り除かれる前に確定させる）
        var previewIndex = _tabDropPreviewTab is { } preview ? ViewModel?.Tabs.IndexOf(preview) : null;
        var bookmarkDropNode = _bookmarkDropNode;
        var bookmarkDropMark = _bookmarkDropMark;
        // 短いドラッグや一部の外部 DnD では、目的地上の DragOver を経ずに Drop が来る。
        // 見た目の更新時だけでなく確定時にも同じ境界判定を行い、ピン行へのファイル操作へ
        // 誤ってフォールスルーしないようにする。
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

        // クイックアクセスへのフォルダードロップは、その行へファイルを移す操作ではなく
        // ドラッグ中に示した境界へのピン留め / 並べ替えとして確定する。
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

        // お気に入りペインへのドロップは登録（アプリ内 / アプリ外どちらの DnD も可）
        if (isOnBookmarkPane)
        {
            e.Handled = true;

            // リンク先フォルダーの中央へ落としたときは、そのフォルダーへのファイル操作
            // （エクスプローラーのサイドバーと同じ。右ボタンドラッグなら操作メニューを出す）。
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

            // ドラッグ中に見せていた挿入位置へそのまま入れる
            // （複数まとめて落としたときは登録済みを飛ばして不足分だけ足す。順序も含めて VM 側の規則）。
            ViewModel?.InsertBookmarks(files, bookmarkDropNode, bookmarkDropMark);
            return;
        }

        // タブバー全域はフォルダーを新しいタブで開く（ファイルは対象外）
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

        // DragEventArgs は await をまたいで触らない（視覚ツリーが動く）。必要な値はここで取り出す。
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
            // リンク先がフォルダーとしてたどれないショートカット（ファイルへのリンク・リンク切れ）は
            // 他のファイル行と同じ扱いのまま、現在のフォルダーへ落とす（エクスプローラーと同じ）。
            if (await pendingLink is { Length: > 0 } linked)
            {
                destDir = linked;
            }

            if (IsSelfDrop(files, destDir))
            {
                return;
            }
        }

        // 右ボタンドラッグはドロップ時に操作を選ばせる（エクスプローラーと同じ）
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
        // キャンセルは閉じるだけ（何もしない項目を置くのがエクスプローラーと同じ形）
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
        // タブ・お気に入りへの登録はパス付き項目の既存契約のままにする。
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
            // Directory.Exists は切断中のネットワーク先で数秒ブロックしうるため UI スレッドでは呼ばない。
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

    // ===== 右クリックメニュー =====

    private void FileList_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not ListBox { DataContext: TabViewModel tab } listBox)
        {
            return;
        }

        // 中クリックでフォルダーを新しいタブで開く（Chrome のリンク中クリック相当）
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
                // 背景のホイールクリック（設定で動作を選択）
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

        // 右ボタンドラッグを終えた直後のリリースではメニューを出さない（ドロップ側のメニューが出ている）
        if (_suppressContextMenuAfterDrag)
        {
            _suppressContextMenuAfterDrag = false;
            e.Handled = true;
            return;
        }

        if (pressedSelection is { Count: > 0 })
        {
            // 右押下時に対象は確定済み。リリース時の e.Source が ListBox へ変わっても
            // フォルダー背景のメニューへ誤分類せず、押した項目のメニューを出す。
            ShowShellContextMenu(tab, pressedSelection.Select(entry => entry.FullPath).ToList(), e);
            e.Handled = true;
            return;
        }

        var item = IsDetailsBackgroundColumnHit(listBox, e.Source)
            ? null
            : (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>();
        if (item?.DataContext is FileSystemEntry entry)
        {
            // Explorer と同じく、複数選択中の項目を右クリックした場合は選択を維持し、
            // メニューの verb（削除・コピー・送る等）を選択全体に対して実行する。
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
            // 選択が残っていても背景のメニュー。現在のフォルダー自身を項目として扱わない。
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

        if (!_thumbnailViewportControls.Values.Any(value => ReferenceEquals(value.Tab, tab)))
        {
            tab.ThumbnailViewportResetRequested += ThumbnailViewport_ResetRequested;
        }

        visible &= control.IsVisible && list.IsVisible;
        _thumbnailViewportControls[control] = (tab, visible);
        tab.SetThumbnailViewport(control, entry, visible);
        // レイアウト中の非同期継続を積まず、画像メソッド内で重複読込を抑える。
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
        if (!_thumbnailViewportControls.Values.Any(value => ReferenceEquals(value.Tab, previous.Tab)))
        {
            previous.Tab.ThumbnailViewportResetRequested -= ThumbnailViewport_ResetRequested;
        }
    }

    private void ThumbnailViewport_ResetRequested(object? sender, EventArgs e)
    {
        if (sender is not TabViewModel tab)
        {
            return;
        }

        // 一覧の差し替え後に、再利用された行の新しい DataContext を登録し直す。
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

        var materialized = entries.ToList();
        var indices = new List<int>(materialized.Count);
        if (materialized.Count > 0)
        {
            // 表示順の索引を 1 回だけ作る（項目ごとの IndexOf は O(n^2) 相当になるため）
            var indexOf = new Dictionary<FileSystemEntry, int>(source.Count);
            for (var i = 0; i < source.Count; i++)
            {
                indexOf.TryAdd(source[i], i);
            }

            foreach (var entry in materialized)
            {
                if (indexOf.TryGetValue(entry, out var index))
                {
                    indices.Add(index);
                }
            }

            indices.Sort();
        }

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
            tab.SetSelection(materialized);
            // 空の集合を渡すのは利用者の操作だけで、復元は 2 件以上のときしか呼ばない。
            if (materialized.Count == 0)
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
        // 入力より低い優先度へ遅らせると、先に処理された利用者の選び直しを元の複数選択で上書きし、
        // 続く削除などが選んでいない項目へ向く。
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ViewModel?.SelectedTab, tab)
                && tab.Selection.Count > 0
                && (tab.SelectedEntry is not { } anchor || snapshot.Contains(anchor)))
            {
                // タブや表示モードを切り替えた直後は、新しい一覧がまだ組み上がっていない。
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

        // 通常タブが固定タブと同じ場所へ移動し終えた場合は、一覧構築の途中ではなくここで統合する。
        // バックグラウンドタブの統合では現在の選択を奪わず、選択中タブだけ固定タブへ切り替わる。
        var wasSelected = ReferenceEquals(vm.SelectedTab, tab);
        if (vm.MergeDuplicateTabIntoPinned(tab) is { } pinnedTab)
        {
            if (!wasSelected)
            {
                return;
            }

            tab = pinnedTab;
        }

        // 判定はここで同期的に行う（IsKeyboardFocusLost の説明を参照）。
        // 一覧を作り直さない再読み込み（フォルダー監視の自動更新など）ではフォーカスが行に
        // 残ったままなので false になり、ユーザーが見ている行からフォーカスを動かさない。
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
                    // GalleryImageArea はタブごとの DataTemplate 内なので x:Name のフィールドは無い。
                    // 表示中のものを名前で 1 つだけ拾う。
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

        // 一覧の差し替え直後は行がまだ実体化しておらず ScrollIntoView が効かないため、
        // レイアウトが一巡してから実行する。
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

        // スクロールで行のコンテナが作り直されるとフォーカスがウィンドウへ落ち、続けて打った文字が
        // 一覧へ届かなくなる（先頭一致ジャンプが 1 文字目しか効かない）。移動先の行へ必ず戻す。
        // 中央寄せはさらにスクロールするため、寄せ終えてからフォーカスを当てる。
        Dispatcher.UIThread.Post(
            () =>
            {
                if (request.Center)
                {
                    CenterListItem(listBox, request.Entry);
                }

                // アドレスバーの入力中にフォーカスを移すと、入力が消え、続きの文字が一覧へ流れる。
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

    // ===== 操作後のキーボードフォーカス復帰 =====
    //
    // 一覧の行コンテナは移動・再読み込み・表示切替で作り直され、そのたびにフォーカスを持っていた
    // 行ごと消える。またダイアログを閉じると Avalonia（FocusManager.SetFocusScope）は
    // 「開く直前にフォーカスがあった要素」＝押したボタンへフォーカスを戻す。どちらも放置すると
    // 続けて押した Enter / 矢印キーが一覧へ届かず、ボタンの再実行などの誤爆になる。
    //
    // 方針は「奪う」ではなく「落ちたものを拾う」。戻してよいかの判断は
    // IsKeyboardFocusLost / IsKeyboardFocusLostOrInFileList の 2 つに集約する。ユーザーが
    // サイドバーやアドレスバーで操作を続けている最中に一覧へ奪い返さないための線引きがここにある。
    // 操作の対象が明らかに一覧の項目である場合（改名ダイアログの確定など）だけ無条件に戻す。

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

                // 待つ間に始まったものも含め、アドレスバーの入力はフォーカスを移すと消えるので残す。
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

        // マウス位置ではなくフォーカスのある領域を基準にする。
        // Shift+F10 の Shift は開く操作の一部であり、拡張 verb の要求ではない。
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
        if (style != ContextMenuStyle.System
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
        // フォルダー向けの 4 項目は同じ「全件が実在フォルダーか」を条件にする。Directory.Exists は
        // UNC / クラウド先で同期的に待つことがあるため、対象のコピーと判定をメニューごとに
        // 繰り返さず、この表示につき 1 回だけ行う。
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

        // ごみ箱・ライブラリなど実パスを持たない Shell 名前空間は、この層で完了項目を安全に
        // 追跡できない。従来どおり Windows 側へ委譲する。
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
                // ドライブは Kiriha 側の全削除防止を優先する。空なら Shell へも渡さない。
                _ = DeletePathsAsync(vm, modifiable);
                return true;
            case "rename":
                // Kiriha の名前変更は 1 件だけを安全に扱う。複数やドライブへの Shell 直行は
                // 履歴・保護規則をすり抜けるので実行しない。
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
        // 設定タブではステータスが見えないので、ダイアログで知らせる。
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
                    // 監視の代わりの保険なので外部変更として読み直し、直前の操作エラー表示を消さない。
                    tab.ReloadForExternalChange();
                }
            }, TimeSpan.FromMilliseconds(delay));
        }
    }

    // ===== コマンドバー =====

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
