using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kiriha.Controls;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

/// <summary>
/// 画像・動画をダブルクリックしたときに開く、別ウィンドウのビューアー。
/// 1 枚を使い回し（2 回目以降は <see cref="Open"/> で中身だけ差し替える）、サイズと位置を記憶する。
/// Owner は付けない（メインウィンドウの背後へ隠れたり、最小化に引きずられたりしないため）。
/// </summary>
internal sealed partial class MediaViewerWindow : Window
{
    /// <summary>マウスが止まってからオーバーレイを引っ込めるまでの時間。</summary>
    private static readonly TimeSpan OverlayHideDelay = TimeSpan.FromSeconds(2);

    /// <summary>この距離（DIP）を超えて動いたら、動画上のクリックではなくドラッグとして扱う。</summary>
    private const double ClickSlop = 4;

    private readonly MediaViewerViewModel _viewModel;
    private readonly Action<double, double, int, int, bool> _saveBounds;
    private readonly DispatcherTimer _overlayTimer;
    private readonly DispatcherTimer _slideshowTimer;

    /// <summary>ファイルを回転・削除したときに、メイン側の一覧を読み直してもらう処理（開くたびに差し替える）。</summary>
    private Action? _afterFileChange;

    /// <summary>名前を変えたときに、お気に入りなど元のパスを持つ表示を付け替える処理（引数は前後のパス）。</summary>
    private Action<string, string>? _followRename;

    private bool _renaming;

    private Point? _panOrigin;
    private Point? _videoClickOrigin;

    // 直近の「通常状態」のサイズ・位置・最大化（最大化・全画面・最小化で閉じても通常サイズを失わないため）
    private double _normalWidth;
    private double _normalHeight;
    private int _normalX = int.MinValue;
    private int _normalY = int.MinValue;
    private bool _wasMaximized;
    private WindowState _preFullScreenState = WindowState.Normal;

    /// <summary>スライドショーを始める前の状態（終えたら戻す）。</summary>
    private WindowState _preSlideshowState = WindowState.Normal;
    private bool _slideshowHadInfo;
    private bool _slideshowHadFilmstrip;

    /// <param name="saveBounds">閉じるときに通常サイズ・位置・最大化を保存する処理
    /// （<see cref="MainWindowViewModel.SaveMediaViewerBounds"/>。OFF の判定はそちらが持つ）。</param>
    public MediaViewerWindow(Action<double, double, int, int, bool> saveBounds)
    {
        _saveBounds = saveBounds;
        InitializeComponent();

        _viewModel = new MediaViewerViewModel(callback => RequestAnimationFrame(callback));
        DataContext = _viewModel;

        _overlayTimer = new DispatcherTimer { Interval = OverlayHideDelay };
        _overlayTimer.Tick += OnOverlayTimerTick;

        _slideshowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(MediaViewerViewModel.SlideshowIntervalSeconds) };
        _slideshowTimer.Tick += OnSlideshowTick;

        _viewModel.Navigated += OnViewModelNavigated;
        _viewModel.VideoEnded += OnViewModelVideoEnded;
        _viewModel.Video.PropertyChanged += OnVideoPropertyChanged;
        _viewModel.FilesChanged += OnViewModelFilesChanged;
        _viewModel.BecameEmpty += OnViewModelBecameEmpty;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        Resized += OnWindowResized;
        PositionChanged += OnWindowPositionChanged;
        ScalingChanged += OnWindowScalingChanged;
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    /// <summary>表示中のファイル（テスト・確認用）。</summary>
    internal MediaViewerViewModel ViewModel => _viewModel;

    /// <summary>初回表示の前に、復元するサイズ・位置・最大化を適用する。</summary>
    public void ApplyFrame(MediaViewerFrame frame)
    {
        Width = frame.Width;
        Height = frame.Height;
        _normalWidth = frame.Width;
        _normalHeight = frame.Height;

        if (frame.Position is { } position)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(position.X, position.Y);
            _normalX = position.X;
            _normalY = position.Y;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (frame.Maximized)
        {
            _wasMaximized = true;
            WindowState = WindowState.Maximized;
        }
    }

    /// <summary>表示する一覧と位置を差し替える。最小化されていたら戻して前面へ出す。</summary>
    /// <param name="afterFileChange">回転・削除のあとに、元の一覧を読み直してもらう処理。</param>
    /// <param name="followRename">名前を変えたあとに、元のパスを持つ表示を付け替える処理。</param>
    public void Open(
        IReadOnlyList<FileSystemEntry> items,
        int index,
        Action? afterFileChange = null,
        Action<string, string>? followRename = null)
    {
        _afterFileChange = afterFileChange;
        _followRename = followRename;
        StopSlideshow();
        _viewModel.Load(items, index);

        // 操作の終わりを待って閉じるところだったら、取りやめて出し直す
        if (_viewModel.IsClosePending)
        {
            _viewModel.CancelPendingClose();
            Show();
        }

        if (IsVisible)
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = _wasMaximized ? WindowState.Maximized : WindowState.Normal;
            }

            Activate();
        }

        ImageArea.Focus();
    }

    // ===== ウィンドウ状態の記憶 =====

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Normal)
        {
            _normalWidth = Width;
            _normalHeight = Height;
            _normalX = Position.X;
            _normalY = Position.Y;
        }

        ImageArea.Focus();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == WindowStateProperty && change.NewValue is WindowState state)
        {
            // 全画面と最小化は状態として保存しない（直前の通常・最大化を覚えておく）
            if (state == WindowState.Normal)
            {
                _wasMaximized = false;
            }
            else if (state == WindowState.Maximized)
            {
                _wasMaximized = true;
            }

            _viewModel.IsFullScreen = state == WindowState.FullScreen;
        }
    }

    private void OnWindowResized(object? sender, WindowResizedEventArgs e)
    {
        // Win32 は WM_SIZE で Resized を先に出し、WindowState の更新はその後になる。
        // この時点で状態を見ると、利用者が最大化した直後の大きさを通常サイズと取り違えるため、
        // 状態が確定してから判定する。
        var size = e.ClientSize;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (WindowState == WindowState.Normal)
            {
                _normalWidth = size.Width;
                _normalHeight = size.Height;
            }
        });
    }

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        // 最小化中は Win32 が位置をセンチネル値 (-32000, -32000) で返すので控えない。
        // 状態の更新は位置通知より後になるため、リサイズと同じく確定を待ってから判定する。
        var point = e.Point;
        if (point.X <= -30000 || point.Y <= -30000)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (WindowState == WindowState.Normal)
            {
                _normalX = point.X;
                _normalY = point.Y;
            }
        });
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        // 通常状態で閉じるときは、控えより今の値のほうが新しい
        if (WindowState == WindowState.Normal && IsVisible && Position.X > -30000)
        {
            _normalWidth = Width;
            _normalHeight = Height;
            _normalX = Position.X;
            _normalY = Position.Y;
        }

        if (_normalWidth > 0 && _normalHeight > 0)
        {
            _saveBounds(_normalWidth, _normalHeight, _normalX, _normalY, _wasMaximized);
        }

        // 操作中に閉じると、このウィンドウを所有者にした進行状況や確認の画面まで消えてしまう。
        // 隠しておき、操作が終わってから閉じる（アプリの終了は待たせない）
        if (_viewModel.IsFileBusy && !_closeNow
            && e.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown))
        {
            e.Cancel = true;
            _viewModel.RequestClose();
            StopSlideshow();
            _viewModel.ReleaseVideoForExternalOperation();
            Hide();
        }
    }

    private bool _closeNow;

    /// <summary>操作中でも待たずに閉じる（アプリの終了用）。</summary>
    public void CloseNow()
    {
        _closeNow = true;
        Close();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MediaViewerViewModel.IsFileBusy) && !_viewModel.IsFileBusy && _viewModel.IsClosePending)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_viewModel is { IsClosePending: true, IsFileBusy: false })
                {
                    Close();
                }
            });
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        ScalingChanged -= OnWindowScalingChanged;
        _overlayTimer.Stop();
        _overlayTimer.Tick -= OnOverlayTimerTick;
        _slideshowTimer.Stop();
        _slideshowTimer.Tick -= OnSlideshowTick;
        _viewModel.Navigated -= OnViewModelNavigated;
        _viewModel.VideoEnded -= OnViewModelVideoEnded;
        _viewModel.Video.PropertyChanged -= OnVideoPropertyChanged;
        _viewModel.FilesChanged -= OnViewModelFilesChanged;
        _viewModel.BecameEmpty -= OnViewModelBecameEmpty;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Dispose();
    }

    // ===== キー操作 =====
    //
    // フォトに合わせる: ←→ / PageUp・PageDown で前後（動画の ←→ は早送り・巻き戻しとコマ送り）、Home・End で先頭・末尾、Ctrl+ホイール以外のホイールは拡大縮小、
    // Ctrl+(+/-/0/1) で拡大縮小・収める・実寸、Ctrl+R で右回転（Shift 付きで左）、Delete で削除（Shift 付きで完全に削除）、
    // Ctrl+C でコピー（Shift 付きでパスのコピー）、Ctrl+X で切り取り、Ctrl+Z / Ctrl+Y で元に戻す・やり直す、F2 で名前の変更、
    // Alt+Enter でプロパティ、メニューキー・Shift+F10 でシェルのメニュー、
    // ↑↓ でガンマ、Ctrl+I で画像情報、F5 でスライドショー、F11 で全画面、Esc でスライドショー・全画面の解除（なければ閉じる）。

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        // 速度ドロップダウンを開いているときのキーは、そのリストへ任せる
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is ComboBox { IsDropDownOpen: true })
        {
            return;
        }

        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.Escape:
                if (_viewModel.IsSlideshow)
                {
                    StopSlideshow();
                }
                else if (WindowState == WindowState.FullScreen)
                {
                    ToggleFullScreen();
                }
                else
                {
                    Close();
                }

                break;
            case Key.F11:
                ToggleFullScreen();
                break;
            case Key.F5:
                ToggleSlideshow();
                break;
            case Key.Space when _viewModel.Video.IsVideoPreview:
                _viewModel.Video.ToggleVideoPlayback();
                break;
            case Key.Left when shift:
                if (!_viewModel.Video.IsVideoPreview) return;
                _viewModel.Video.SeekVideoBy(-VideoPlayerViewModel.SeekStepSeconds);
                break;
            case Key.Right when shift:
                if (!_viewModel.Video.IsVideoPreview) return;
                _viewModel.Video.SeekVideoBy(VideoPlayerViewModel.SeekStepSeconds);
                break;
            // 動画の ← / → は、再生中なら早送り・巻き戻し、止まっていればコマ送り（ファイル送りは Ctrl+← / →、PageUp / PageDown、ナビボタンで行う）
            case Key.Left when !ctrl && _viewModel.TryHandleVideoArrow(-1):
            case Key.Right when !ctrl && _viewModel.TryHandleVideoArrow(1):
                break;
            case Key.Left:
            case Key.PageUp:
                _viewModel.Move(-1);
                break;
            case Key.Right:
            case Key.PageDown:
                _viewModel.Move(1);
                break;
            // ↑ / ↓ はギャラリーと同じくガンマの調整
            case Key.Up when e.KeyModifiers == KeyModifiers.None:
                _viewModel.AdjustGamma(1);
                break;
            case Key.Down when e.KeyModifiers == KeyModifiers.None:
                _viewModel.AdjustGamma(-1);
                break;
            case Key.Home:
                _viewModel.MoveToEdge(last: false);
                break;
            case Key.End:
                _viewModel.MoveToEdge(last: true);
                break;
            case Key.Delete:
                _ = _viewModel.DeleteCurrentAsync(permanent: shift);
                break;
            case Key.F2:
                _ = RenameCurrentAsync();
                break;
            case Key.X when ctrl:
                _viewModel.CutCurrent();
                break;
            case Key.Z when ctrl:
                _ = _viewModel.ExecuteHistoryAsync(undo: true);
                break;
            case Key.Y when ctrl:
                _ = _viewModel.ExecuteHistoryAsync(undo: false);
                break;
            case Key.Enter when e.KeyModifiers.HasFlag(KeyModifiers.Alt):
                if (_viewModel.Current is { } entry)
                {
                    ShellContextMenuService.ShowProperties(0, [entry.FullPath]);
                }

                break;
            case Key.Apps:
            case Key.F10 when shift:
                ShowShellMenu(ImageArea.PointToScreen(new Point(ImageArea.Bounds.Width / 2, ImageArea.Bounds.Height / 2)));
                break;
            case Key.C when ctrl && shift:
                _ = CopyCurrentPathAsync();
                break;
            case Key.OemPlus or Key.Add when ctrl:
                _viewModel.ZoomStep(zoomIn: true);
                break;
            case Key.OemMinus or Key.Subtract when ctrl:
                _viewModel.ZoomStep(zoomIn: false);
                break;
            case Key.D0 or Key.NumPad0 when ctrl:
                _viewModel.ResetZoom();
                break;
            case Key.D1 or Key.NumPad1 when ctrl:
                _viewModel.ZoomToActualSize();
                break;
            case Key.R when ctrl:
                _ = _viewModel.RotateAsync(clockwise: !shift);
                break;
            case Key.C when ctrl:
                _viewModel.CopyCurrent();
                break;
            case Key.I when ctrl:
                _viewModel.IsInfoVisible = !_viewModel.IsInfoVisible;
                break;
            default:
                return;
        }

        e.Handled = true;
        ShowOverlay();
    }

    private void FullScreen_Click(object? sender, RoutedEventArgs e) => ToggleFullScreen();

    private void Info_Click(object? sender, RoutedEventArgs e) => _viewModel.IsInfoVisible = !_viewModel.IsInfoVisible;

    private void Filmstrip_Click(object? sender, RoutedEventArgs e)
    {
        _viewModel.IsFilmstripVisible = !_viewModel.IsFilmstripVisible;
        if (_viewModel.IsFilmstripVisible && _viewModel.Index >= 0)
        {
            // 出した直後はまだ並んでいないので、レイアウト後に選択中のコマへ寄せる
            Dispatcher.UIThread.Post(() => Filmstrip.ScrollIntoView(_viewModel.Index), DispatcherPriority.Loaded);
        }
    }

    private void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _preFullScreenState;
        }
        else
        {
            _preFullScreenState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
            WindowState = WindowState.FullScreen;
        }
    }

    // ===== スライドショー =====

    private void Slideshow_Click(object? sender, RoutedEventArgs e) => ToggleSlideshow();

    private void ToggleSlideshow()
    {
        if (_viewModel.IsSlideshow)
        {
            StopSlideshow();
        }
        else
        {
            StartSlideshow();
        }
    }

    /// <summary>全画面にして、一定間隔で次へ進める（末尾の次は先頭へ戻る）。1 枚しか無いときは始めない。</summary>
    private void StartSlideshow()
    {
        if (_viewModel.IsSlideshow || _viewModel.Count < 2)
        {
            return;
        }

        _viewModel.IsSlideshow = true;
        _preSlideshowState = WindowState;
        if (WindowState != WindowState.FullScreen)
        {
            ToggleFullScreen();
        }

        // 画面いっぱいに作品だけを見せるため、情報パネルとフィルムストリップは終えるまで畳む
        _slideshowHadInfo = _viewModel.IsInfoVisible;
        _slideshowHadFilmstrip = _viewModel.IsFilmstripVisible;
        _viewModel.IsInfoVisible = false;
        _viewModel.IsFilmstripVisible = false;

        // 末尾で止まっている・一時停止中の動画は、頭から再生し直さないと終了通知が来ず先へ進めない
        if (_viewModel.Video is { IsVideoPreview: true, IsVideoUnavailable: false, IsVideoPlaying: false })
        {
            _viewModel.Video.ToggleVideoPlayback();
        }

        _viewModel.IsOverlayVisible = false;
        ArmSlideshow();
    }

    private void StopSlideshow()
    {
        if (!_viewModel.IsSlideshow)
        {
            return;
        }

        _viewModel.IsSlideshow = false;
        _slideshowTimer.Stop();
        _viewModel.IsInfoVisible = _slideshowHadInfo;
        _viewModel.IsFilmstripVisible = _slideshowHadFilmstrip;

        // 始める前が全画面でなかったなら、全画面を解いて元の状態へ戻す
        if (WindowState == WindowState.FullScreen && _preSlideshowState != WindowState.FullScreen)
        {
            ToggleFullScreen();
        }
    }

    /// <summary>いま出ているファイルに合わせて待ち時間を数え直す。画像は一定時間、動画は再生が終わるまで待つ。</summary>
    private void ArmSlideshow()
    {
        _slideshowTimer.Stop();
        if (!_viewModel.IsSlideshow)
        {
            return;
        }

        // 削除などで 1 件だけになったら、進める先が無いので終える
        if (_viewModel.Count < 2)
        {
            StopSlideshow();
            return;
        }

        // ループ再生の動画は終了通知が来ないので、画像と同じ時間で先へ進める
        if (!_viewModel.Video.IsVideoPreview || _viewModel.Video.IsVideoUnavailable || _viewModel.Video.IsVideoLooping)
        {
            _slideshowTimer.Start();
        }
    }

    private void OnVideoPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 開いたあとに再生できないと分かった動画でも、スライドショーが止まらないようにする
        if (e.PropertyName is nameof(VideoPlayerViewModel.IsVideoUnavailable) or nameof(VideoPlayerViewModel.IsVideoLooping))
        {
            ArmSlideshow();
        }
    }

    private void OnSlideshowTick(object? sender, EventArgs e)
    {
        _slideshowTimer.Stop();
        _ = AdvanceSlideshowAsync();
    }

    /// <summary>スライドショーを次へ進める。共有の認証が拒否されていたら終える。</summary>
    private async Task AdvanceSlideshowAsync()
    {
        if (!_viewModel.IsSlideshow)
        {
            return;
        }

        // 削除の確認などを出している間は、確認の対象を画面に残しておく
        if (_viewModel.IsFileBusy)
        {
            _slideshowTimer.Start();
            return;
        }

        var current = _viewModel.Current;
        var allowed = await _viewModel.CanAutoAdvanceAsync();
        // 待っている間に送られた・止められたら、そちらを優先する
        if (!_viewModel.IsSlideshow || !ReferenceEquals(_viewModel.Current, current))
        {
            return;
        }

        if (!allowed)
        {
            StopSlideshow();
        }
        else if (_viewModel.IsFileBusy)
        {
            _slideshowTimer.Start();
        }
        else
        {
            _viewModel.MoveWrapped();
        }
    }

    private void OnViewModelNavigated(object? sender, EventArgs e)
    {
        ArmSlideshow();

        // フィルムストリップの選択中のコマを見える位置へ寄せる
        if (_viewModel.Index >= 0 && Filmstrip.IsVisible)
        {
            Filmstrip.ScrollIntoView(_viewModel.Index);
        }
    }

    private void OnViewModelVideoEnded(object? sender, EventArgs e)
    {
        // ループ再生中は終わらないので、ここへ来るのはループ OFF のときだけ
        if (_viewModel.IsSlideshow && _viewModel.Video.IsVideoPreview && !_viewModel.Video.IsVideoLooping)
        {
            _ = AdvanceSlideshowAsync();
        }
    }

    private void OnViewModelFilesChanged(object? sender, EventArgs e) => _afterFileChange?.Invoke();

    private void OnViewModelBecameEmpty(object? sender, EventArgs e) => Close();

    // ===== フィルムストリップ =====

    private void FilmstripItem_DataContextChanged(object? sender, EventArgs e)
    {
        if (sender is not Control container)
        {
            return;
        }

        // コンテナーが別のコマへ使い回されたら、前のコマは画面の外へ出たので、順番待ちの取得を取りやめさせる
        var current = container.DataContext as ViewerThumb;
        if (container.Tag is ViewerThumb previous && !ReferenceEquals(previous, current))
        {
            previous.MarkOffscreen();
        }

        container.Tag = current;
        if (current is not null)
        {
            _ = current.EnsureLoadedAsync();
        }
    }

    private void FilmstripThumb_DragDelta(object? sender, VectorEventArgs e)
        // フィルムストリップは下側なので、上へのドラッグで広げる
        => _viewModel.FilmstripHeight -= e.Vector.Y;

    private void Filmstrip_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        // 縦のホイールで横へ送る
        if (Filmstrip.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroller)
        {
            scroller.Offset = scroller.Offset.WithX(scroller.Offset.X - e.Delta.Y * 80);
            e.Handled = true;
        }
    }

    private void Filmstrip_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // 右ボタンを押した時点でそのコマが選ばれているので、表示中のファイルのメニューを出せばよい
        if (e.InitialPressMouseButton == MouseButton.Right
            && e.Source is Visual visual && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { IsSelected: true })
        {
            ShowShellMenu(this.PointToScreen(e.GetPosition(this)));
            e.Handled = true;
        }
    }

    // ===== 名前の変更・パスのコピー =====

    private async Task RenameCurrentAsync()
    {
        if (_renaming || _viewModel.Current is not { } entry)
        {
            return;
        }

        StopSlideshow();
        _renaming = true;
        try
        {
            var dialog = new TextInputDialog(
                LocalizationService.Text("Text.Command.Rename"),
                entry.Name,
                Path.GetFileNameWithoutExtension(entry.Name).Length,
                useAcrylic: false);
            if (await dialog.ShowDialog<string?>(this) is { } newName
                && await _viewModel.RenameAsync(entry, newName) is { } newPath)
            {
                _followRename?.Invoke(entry.FullPath, newPath);
            }
        }
        catch (Exception ex)
        {
            Logger.LogException("ビューアーで名前を変更できませんでした", ex);
        }
        finally
        {
            _renaming = false;
        }

        ImageArea.Focus();
    }

    private async Task CopyCurrentPathAsync()
    {
        if (_viewModel.Current is not { } entry || Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync($"\"{entry.FullPath}\"");
            _viewModel.ShowNotice(LocalizationService.Text("Text.Clipboard.CopiedToClipboard"));
        }
        catch (Exception ex)
        {
            // 他プロセスがクリップボードを掴んでいる場合など
            Logger.LogException("パスのコピーに失敗しました", ex);
            _viewModel.ShowNotice(LocalizationService.Text("Text.Clipboard.CopyFailed"));
        }
    }

    // ===== シェルのメニュー（フォトの「…」・右クリックに当たる）=====

    private void More_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control button)
        {
            var point = button.PointToScreen(new Point(0, button.Bounds.Height));
            ShowShellMenu(point);
        }
    }

    /// <summary>
    /// 表示中のファイルのシェルのコンテキストメニュー（印刷・背景に設定・プログラムから開く・プロパティなど）を出す。
    /// メニューの中で削除・移動されることがあるので、閉じたあとに消えていたら送り先から外す。
    /// </summary>
    private async void ShowShellMenu(PixelPoint screenPoint)
    {
        if (_viewModel.Current is not { } entry || TryGetPlatformHandle()?.Handle is not { } handle || handle == 0)
        {
            return;
        }

        // メニューを出したまま次の画像へ進むと、見えているものと違うファイルを操作してしまう
        StopSlideshow();
        // 再生中の動画はファイルを掴むので、メニューの削除・名前変更が通るよう先に止める
        var releasedVideo = _viewModel.ReleaseVideoForExternalOperation();
        ShellContextMenuService.Show(handle, entry.FullPath, screenPoint.X, screenPoint.Y);
        await _viewModel.RemoveIfMissingAsync(entry);
        if (releasedVideo && ReferenceEquals(_viewModel.Current, entry))
        {
            _viewModel.ReloadCurrent();
        }

        _afterFileChange?.Invoke();
    }

    // ===== ポインター操作 =====

    private void ImageArea_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _imageArea = sender as Control;
        _viewModel.SetViewport(e.NewSize, RenderScaling);
    }

    private Control? _imageArea;

    /// <summary>拡大率の違うモニターへ移ると、論理寸法が同じでも物理寸法は変わる。</summary>
    private void OnWindowScalingChanged(object? sender, EventArgs e)
    {
        if (_imageArea is { } area)
        {
            _viewModel.SetViewport(area.Bounds.Size, RenderScaling);
        }
    }

    private void ImageArea_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // オーバーレイ（バー・前後ボタン）上の押下は、そのコントロールの操作。
        // ここでパンを始めると、拡大中にスライダーを掴んだだけで画像が動いてしまう。
        if (IsOverlaySource(e.Source))
        {
            return;
        }

        ImageArea.Focus();
        var properties = e.GetCurrentPoint(this).Properties;

        // スライドショー中のクリックは、フォトと同じく終了の合図
        if (_viewModel.IsSlideshow)
        {
            StopSlideshow();
            e.Handled = true;
            return;
        }

        // マウスの戻る・進むボタンで前後へ送る
        if (properties.IsXButton1Pressed || properties.IsXButton2Pressed)
        {
            _viewModel.Move(properties.IsXButton1Pressed ? -1 : 1);
            e.Handled = true;
            ShowOverlay();
            return;
        }

        var leftPressed = properties.IsLeftButtonPressed;
        var position = e.GetPosition(this);

        // ダブルクリック: 静止画は収めた状態 ⇔ 実寸（クリックした所を基点に拡大）、動画は全画面の切り替え
        if (leftPressed && e.ClickCount == 2)
        {
            _panOrigin = null;
            _videoClickOrigin = null;
            if (_viewModel.Video.IsVideoPreview)
            {
                ToggleFullScreen();
            }
            else
            {
                _viewModel.ToggleActualSize(e.GetPosition(ImageArea));
            }

            e.Handled = true;
            ShowOverlay();
            return;
        }

        // 動画は「クリックで再生 / 一時停止」を優先する（手のひらドラッグは始めない）
        _panOrigin = leftPressed && !_viewModel.Video.IsVideoPreview && _viewModel.IsZoomed ? position : null;
        _videoClickOrigin = leftPressed && _viewModel.Video.IsVideoPreview ? position : null;
        UpdateCursor();
    }

    private void ImageArea_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_panOrigin is { } origin)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                var current = e.GetPosition(this);
                _viewModel.PanBy(current.X - origin.X, current.Y - origin.Y);
                _panOrigin = current;
            }
            else
            {
                _panOrigin = null;
            }
        }

        // 手のひらカーソルは領域へ入った時点で出す（ドラッグを始めなくても操作方法が分かるように）
        UpdateCursor();
        ShowOverlay();
    }

    private void ImageArea_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _panOrigin = null;

        // 右クリックはシェルのメニュー（フォトの右クリックメニューに当たる）
        if (e.InitialPressMouseButton == MouseButton.Right && !IsOverlaySource(e.Source))
        {
            _videoClickOrigin = null;
            ShowShellMenu(this.PointToScreen(e.GetPosition(this)));
            e.Handled = true;
            return;
        }

        if (_videoClickOrigin is { } origin)
        {
            _videoClickOrigin = null;
            var current = e.GetPosition(this);
            if (!IsOverlaySource(e.Source)
                && Math.Abs(current.X - origin.X) <= ClickSlop && Math.Abs(current.Y - origin.Y) <= ClickSlop)
            {
                _viewModel.Video.ToggleVideoPlayback();
            }
        }

        UpdateCursor();
    }

    private void ImageArea_PointerExited(object? sender, PointerEventArgs e)
    {
        // PointerExited はバブルするので、領域そのものから出たとき（Source が領域自身）だけ畳む
        if (ReferenceEquals(e.Source, sender))
        {
            _viewModel.IsOverlayVisible = false;
        }
    }

    private void ImageArea_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        // バー上のスライダーやドロップダウンのホイールは、そのコントロールの操作
        if (IsOverlaySource(e.Source))
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            // Ctrl+ホイールは前後送り（上で前、下で次）
            if (e.Delta.Y != 0)
            {
                _viewModel.Move(e.Delta.Y > 0 ? -1 : 1);
            }
        }
        else
        {
            // ホイールはカーソルの指す所を基点に拡大縮小する
            _viewModel.ZoomAt(_viewModel.Zoom * Math.Pow(1.15, e.Delta.Y), e.GetPosition(ImageArea));
        }

        e.Handled = true;
        ShowOverlay();
    }

    /// <summary>手のひらカーソル。ドラッグ中は握った手にする。動画はクリックで再生 / 一時停止なので矢印のまま。</summary>
    private void UpdateCursor()
        => ImageArea.Cursor = _viewModel.Video.IsVideoPreview
            ? Cursor.Default
            : _panOrigin is null ? HandCursors.Open : HandCursors.Grabbing;

    // ===== オーバーレイ =====

    private void ShowOverlay()
    {
        _viewModel.IsOverlayVisible = true;
        _overlayTimer.Stop();
        _overlayTimer.Start();
    }

    private void OnOverlayTimerTick(object? sender, EventArgs e)
    {
        _overlayTimer.Stop();

        // オーバーレイを操作している最中（その上でカーソルが止まった、スライダーを掴んだまま動かしていない）なら消さない
        if (ImageArea.GetVisualDescendants().OfType<Control>().Any(c => IsOverlayControl(c) && c.IsPointerOver))
        {
            _overlayTimer.Start();
            return;
        }

        _viewModel.IsOverlayVisible = false;
    }

    private static bool IsOverlaySource(object? source)
        => source is Visual visual
           && visual.GetSelfAndVisualAncestors().OfType<Control>().Any(IsOverlayControl);

    private static bool IsOverlayControl(Control control)
        => control.Classes.Contains("gallerybar") || control.Classes.Contains("gallerynav");
}
