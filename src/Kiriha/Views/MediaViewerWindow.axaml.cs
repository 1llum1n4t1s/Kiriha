using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kiriha.Controls;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

internal sealed partial class MediaViewerWindow : Window
{
    private static readonly TimeSpan OverlayHideDelay = TimeSpan.FromSeconds(2);

    private const double ClickSlop = 4;

    private readonly MediaViewerViewModel _viewModel;
    private readonly Action<double, double, int, int, bool> _saveBounds;
    private readonly DispatcherTimer _overlayTimer;
    private readonly DispatcherTimer _slideshowTimer;

    private Action? _afterFileChange;

    private Action<string, string>? _followRename;

    private bool _renaming;

    private Point? _panOrigin;
    private Point? _videoClickOrigin;

    private double _normalWidth;
    private double _normalHeight;
    private int _normalX = int.MinValue;
    private int _normalY = int.MinValue;
    private bool _wasMaximized;
    private WindowState _preFullScreenState = WindowState.Normal;

    private WindowState _preSlideshowState = WindowState.Normal;
    private bool _slideshowHadInfo;
    private bool _slideshowHadFilmstrip;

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

    internal MediaViewerViewModel ViewModel => _viewModel;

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

    public void SavePlacement()
    {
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
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        SavePlacement();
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
        ReleaseSlideshowAwake();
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

    internal static bool IsForOpenDropDown(object? source, object? focused)
        => IsInOpenDropDown(source) || IsInOpenDropDown(focused);

    private static bool IsInOpenDropDown(object? element)
        => element is ILogical logical
           && logical.GetSelfAndLogicalAncestors().OfType<ComboBox>().Any(combo => combo.IsDropDownOpen);

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsForOpenDropDown(e.Source, FocusManager?.GetFocusedElement()))
        {
            return;
        }

        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var ctrl = ShortcutKeys.IsControl(e.KeyModifiers);
        var controlDown = e.KeyModifiers.HasFlag(KeyModifiers.Control);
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
            case Key.Left when !controlDown && _viewModel.TryHandleVideoArrow(-1):
            case Key.Right when !controlDown && _viewModel.TryHandleVideoArrow(1):
                break;
            case Key.Left:
            case Key.PageUp:
                _viewModel.Move(-1);
                break;
            case Key.Right:
            case Key.PageDown:
                _viewModel.Move(1);
                break;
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
            case Key.Enter when ShortcutKeys.IsAlt(e.KeyModifiers):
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

        _slideshowHadInfo = _viewModel.IsInfoVisible;
        _slideshowHadFilmstrip = _viewModel.IsFilmstripVisible;
        _viewModel.IsInfoVisible = false;
        _viewModel.IsFilmstripVisible = false;

        if (_viewModel.Video is { IsVideoPreview: true, IsVideoUnavailable: false, IsVideoPlaying: false })
        {
            _viewModel.Video.ToggleVideoPlayback();
        }

        _viewModel.IsOverlayVisible = false;
        _slideshowAwake ??= new SleepBlocker("Kiriha: slideshow", display: true);
        ArmSlideshow();
    }

    private SleepBlocker? _slideshowAwake;

    private void ReleaseSlideshowAwake()
    {
        _slideshowAwake?.Dispose();
        _slideshowAwake = null;
    }

    private void StopSlideshow()
    {
        if (!_viewModel.IsSlideshow)
        {
            return;
        }

        _viewModel.IsSlideshow = false;
        ReleaseSlideshowAwake();
        _slideshowTimer.Stop();
        _viewModel.IsInfoVisible = _slideshowHadInfo;
        _viewModel.IsFilmstripVisible = _slideshowHadFilmstrip;

        if (WindowState == WindowState.FullScreen && _preSlideshowState != WindowState.FullScreen)
        {
            ToggleFullScreen();
        }
    }

    private void ArmSlideshow()
    {
        _slideshowTimer.Stop();
        if (!_viewModel.IsSlideshow)
        {
            return;
        }

        if (_viewModel.Count < 2)
        {
            StopSlideshow();
            return;
        }

        if (!_viewModel.Video.IsVideoPreview || _viewModel.Video.IsVideoUnavailable || _viewModel.Video.IsVideoLooping)
        {
            _slideshowTimer.Start();
        }
    }

    private void OnVideoPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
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

    private async Task AdvanceSlideshowAsync()
    {
        if (!_viewModel.IsSlideshow)
        {
            return;
        }

        if (_viewModel.IsFileBusy)
        {
            _slideshowTimer.Start();
            return;
        }

        var current = _viewModel.Current;
        var allowed = await _viewModel.CanAutoAdvanceAsync();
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

        if (_viewModel.Index >= 0 && Filmstrip.IsVisible)
        {
            Filmstrip.ScrollIntoView(_viewModel.Index);
        }
    }

    private void OnViewModelVideoEnded(object? sender, EventArgs e)
    {
        if (_viewModel.IsSlideshow && _viewModel.Video.IsVideoPreview && !_viewModel.Video.IsVideoLooping)
        {
            _ = AdvanceSlideshowAsync();
        }
    }

    private void OnViewModelFilesChanged(object? sender, EventArgs e) => _afterFileChange?.Invoke();

    private void OnViewModelBecameEmpty(object? sender, EventArgs e) => Close();

    private void FilmstripItem_DataContextChanged(object? sender, EventArgs e)
    {
        if (sender is not Control container)
        {
            return;
        }

        var current = container.DataContext as ViewerThumb;
        if (container.Tag is ViewerThumb previous && !ReferenceEquals(previous, current))
        {
            _viewModel.NoteThumbOffscreen(previous);
        }

        container.Tag = current;
        if (current is not null)
        {
            _ = current.EnsureLoadedAsync();
        }
    }

    private void FilmstripThumb_DragDelta(object? sender, VectorEventArgs e)
        => _viewModel.FilmstripHeight -= e.Vector.Y;

    private void Filmstrip_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (Filmstrip.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroller)
        {
            scroller.Offset = scroller.Offset.WithX(scroller.Offset.X - e.Delta.Y * 80);
            e.Handled = true;
        }
    }

    private void Filmstrip_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Right
            && e.Source is Visual visual && visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { IsSelected: true })
        {
            ShowShellMenu(this.PointToScreen(e.GetPosition(this)));
            e.Handled = true;
        }
    }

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
            Logger.LogException("パスのコピーに失敗しました", ex);
            _viewModel.ShowNotice(LocalizationService.Text("Text.Clipboard.CopyFailed"));
        }
    }

    private void More_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control button)
        {
            var point = button.PointToScreen(new Point(0, button.Bounds.Height));
            ShowShellMenu(point);
        }
    }

    private async void ShowShellMenu(PixelPoint screenPoint)
    {
        if (_viewModel.Current is not { } entry || TryGetPlatformHandle()?.Handle is not { } handle || handle == 0)
        {
            return;
        }

        StopSlideshow();
        var releasedVideo = _viewModel.ReleaseVideoForExternalOperation();

        var action = ViewerShellAction.None;
        ShellContextMenuService.Show(handle, [entry.FullPath], screenPoint.X, screenPoint.Y,
            onShellCommandInvoked: null, extendedVerbs: false, tryHandleShellCommand: verb =>
            {
                var requested = ResolveShellAction(verb);
                if (requested == ViewerShellAction.None)
                {
                    return false;
                }

                if (ReferenceEquals(_viewModel.Current, entry) && !_viewModel.IsFileBusy)
                {
                    action = requested;
                }

                return true;
            }, isBackground: false);
        switch (action)
        {
            case ViewerShellAction.Delete:
                await _viewModel.DeleteCurrentAsync(permanent: false);
                break;
            case ViewerShellAction.Rename:
                await RenameCurrentAsync();
                break;
            case ViewerShellAction.Cut:
                _viewModel.CutCurrent();
                break;
            case ViewerShellAction.Copy:
                _viewModel.CopyCurrent();
                break;
            case ViewerShellAction.CopyPath:
                await CopyCurrentPathAsync();
                break;
        }

        await _viewModel.RemoveIfMissingAsync(entry);
        if (releasedVideo && ReferenceEquals(_viewModel.Current, entry))
        {
            _viewModel.ReloadCurrent();
        }

        _afterFileChange?.Invoke();
        await _viewModel.ReloadIfChangedAsync(entry);
    }

    internal enum ViewerShellAction { None, Delete, Rename, Cut, Copy, CopyPath }

    internal static ViewerShellAction ResolveShellAction(string? verb) => verb?.ToLowerInvariant() switch
    {
        "delete" => ViewerShellAction.Delete,
        "rename" => ViewerShellAction.Rename,
        "cut" => ViewerShellAction.Cut,
        "copy" => ViewerShellAction.Copy,
        "copyaspath" => ViewerShellAction.CopyPath,
        _ => ViewerShellAction.None,
    };

    private void ImageArea_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _imageArea = sender as Control;
        _viewModel.SetViewport(e.NewSize, RenderScaling);
    }

    private Control? _imageArea;

    private void OnWindowScalingChanged(object? sender, EventArgs e)
    {
        if (_imageArea is { } area)
        {
            _viewModel.SetViewport(area.Bounds.Size, RenderScaling);
        }
    }

    private void ImageArea_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsOverlaySource(e.Source))
        {
            return;
        }

        ImageArea.Focus();
        var properties = e.GetCurrentPoint(this).Properties;

        if (_viewModel.IsSlideshow)
        {
            StopSlideshow();
            e.Handled = true;
            return;
        }

        if (properties.IsXButton1Pressed || properties.IsXButton2Pressed)
        {
            _viewModel.Move(properties.IsXButton1Pressed ? -1 : 1);
            e.Handled = true;
            ShowOverlay();
            return;
        }

        var leftPressed = properties.IsLeftButtonPressed;
        var position = e.GetPosition(this);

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

        _panOrigin = leftPressed && !_viewModel.Video.IsVideoPreview && _viewModel.IsZoomed ? position : null;
        _videoClickOrigin = leftPressed && _viewModel.Video.IsVideoPreview ? position : null;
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

        ShowOverlay();
    }

    private void ImageArea_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _panOrigin = null;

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
    }

    private void ImageArea_PointerExited(object? sender, PointerEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && !IsOverlayHeldByKeyboard)
        {
            _viewModel.IsOverlayVisible = false;
        }
    }

    private bool _overlayKeyboardFocus;

    private bool IsOverlayHeldByKeyboard => _overlayKeyboardFocus && ImageArea.IsKeyboardFocusWithin;

    private void ImageArea_GotFocus(object? sender, FocusChangedEventArgs e)
    {
        _overlayKeyboardFocus = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional
            && IsOverlaySource(e.Source);
        if (_overlayKeyboardFocus)
        {
            ShowOverlay();
        }
    }

    private void ImageArea_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (IsOverlaySource(e.Source))
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Delta.Y != 0)
            {
                _viewModel.Move(e.Delta.Y > 0 ? -1 : 1);
            }
        }
        else
        {
            _viewModel.ZoomAt(_viewModel.Zoom * Math.Pow(1.15, e.Delta.Y), e.GetPosition(ImageArea));
        }

        e.Handled = true;
        ShowOverlay();
    }

    private void ShowOverlay()
    {
        _viewModel.IsOverlayVisible = true;
        _overlayTimer.Stop();
        _overlayTimer.Start();
    }

    private void OnOverlayTimerTick(object? sender, EventArgs e)
    {
        _overlayTimer.Stop();

        if (IsOverlayHeldByKeyboard
            || ImageArea.GetVisualDescendants().OfType<Control>().Any(c => IsOverlayControl(c) && c.IsPointerOver))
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
