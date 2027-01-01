using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

internal sealed partial class MediaViewerViewModel : ObservableObject, IDisposable
{
    public const double SlideshowIntervalSeconds = 5;

    private const double ZoomStepRatio = 1.25;

    private static readonly TimeSpan NoticeDuration = TimeSpan.FromSeconds(3);

    public const double ZoomMinimum = TabViewModel.GalleryZoomMinimum;

    public const double ZoomMaximum = TabViewModel.GalleryZoomMaximum;

    private const int ShellDecodeSize = 2560;


    private List<FileSystemEntry> _items = [];
    private int _index = -1;
    private bool _disposed;

    private CancellationTokenSource? _loadCts;

    private readonly TranslateTransform _center = new();
    private readonly RotateTransform _rotate = new();
    private readonly ScaleTransform _scale = new();
    private readonly TranslateTransform _pan = new();
    private Size _viewport;
    private double _scaling = 1.0;
    private double _panX;
    private double _panY;

    public MediaViewerViewModel(Action<Action<TimeSpan>> requestAnimationFrame)
    {
        Video = new VideoPlayerViewModel(callback =>
        {
            requestAnimationFrame(callback);
            return true;
        });
        Video.Ended += OnVideoEnded;
        Video.FrameSizeChanged += OnVideoFrameSizeChanged;
        Video.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VideoPlayerViewModel.VideoDurationSeconds))
            {
                PrefetchBesideVideo();
            }
        };
        ImageTransform = new TransformGroup { Children = { _center, _rotate, _scale, _pan } };
        LocalizationService.Changed += OnLocalizationChanged;
    }

    private void OnLocalizationChanged(object? sender, EventArgs e)
    {
        if (IsInfoVisible)
        {
            _ = LoadMetadataAsync();
        }
    }

    public static (List<FileSystemEntry> Items, int Index) BuildItems(
        IEnumerable<FileSystemEntry> entries, FileSystemEntry current)
    {
        var items = entries
            .Where(e => !e.IsDirectory
                        && (TabViewModel.IsGalleryImage(e.FullPath) || TabViewModel.IsGalleryVideo(e.FullPath)))
            .ToList();
        var index = items.FindIndex(e => string.Equals(e.FullPath, current.FullPath, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            items.Add(current);
            index = items.Count - 1;
        }

        return (items, index);
    }

    public void Load(IReadOnlyList<FileSystemEntry> items, int index)
    {
        _items = [.. items];
        if (_items.Count == 0)
        {
            return;
        }

        _removed.Clear();
        RebuildThumbs();
        _index = Math.Clamp(index, 0, _items.Count - 1);
        OnPropertyChanged(nameof(Count));
        ShowCurrent();
    }

    public int Count => _items.Count;

    public int Index
    {
        get => _index;
        set
        {
            if (value < 0 || value >= _items.Count || value == _index)
            {
                return;
            }

            _index = value;
            ShowCurrent();
        }
    }

    public FileSystemEntry? Current => _index >= 0 && _index < _items.Count ? _items[_index] : null;

    public bool CanMovePrevious => _index > 0;

    public bool CanMoveNext => _index >= 0 && _index < _items.Count - 1;

    public string PositionText => _index < 0 ? "" : $"{_index + 1} / {_items.Count}";

    [ObservableProperty]
    private string _title = "";

    public event EventHandler? Navigated;

    public event EventHandler? FilesChanged;

    public event EventHandler? BecameEmpty;

    public event EventHandler? VideoEnded;

    public bool Move(int delta)
    {
        if (_items.Count == 0 || delta == 0)
        {
            return false;
        }

        var next = Math.Clamp(_index + delta, 0, _items.Count - 1);
        if (next == _index)
        {
            return false;
        }

        _index = next;
        ShowCurrent();
        return true;
    }

    public bool MoveToEdge(bool last) => Move(last ? _items.Count : -_items.Count);

    public void MoveWrapped()
    {
        if (_items.Count <= 1)
        {
            return;
        }

        _index = (_index + 1) % _items.Count;
        ShowCurrent();
    }

    public async Task<bool> CanAutoAdvanceAsync()
    {
        if (Current is not { } entry)
        {
            return false;
        }

        try
        {
            await Task.Run(() => NetworkAuthenticationError.ThrowIfDenied(
                Path.GetDirectoryName(entry.FullPath) ?? entry.FullPath, automatic: true));
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"共有を読めないためスライドショーを止めます: {entry.FullPath} ({ex.Message})", LogLevel.Warning);
            if (!_disposed)
            {
                ShowNotice(ex.Message);
            }

            return false;
        }
    }

    [RelayCommand]
    private void MovePrevious() => Move(-1);

    [RelayCommand]
    private void MoveNext() => Move(1);

    private void ShowCurrent()
    {
        if (Current is not { } entry)
        {
            return;
        }

        Title = entry.Name;
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(Index));
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(CanMovePrevious));
        OnPropertyChanged(nameof(CanMoveNext));

        ResetZoom();
        IsCannotDisplay = false;

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        _prefetchCts?.Cancel();
        NotifyMlState();

        var isVideo = TabViewModel.IsGalleryVideo(entry.FullPath);
        CanRotate = isVideo || ImageRotationService.CanRotate(Path.GetExtension(entry.FullPath), entry.Size);

        if (isVideo)
        {
            ClearImage();
            _videoPrefetchPending = true;
            Video.Start(entry.FullPath);
        }
        else
        {
            _videoPrefetchPending = false;
            Video.Stop();
            _ = LoadImageAsync(entry, cts);
        }

        if (IsInfoVisible)
        {
            _ = LoadMetadataAsync();
        }

        Navigated?.Invoke(this, EventArgs.Empty);
    }

    private void ShowCurrentUnavailable(FileSystemEntry entry)
    {
        Title = entry.Name;
        OnPropertyChanged(nameof(Current));
        _loadCts?.Cancel();
        _prefetchCts?.Cancel();
        _videoPrefetchPending = false;
        Video.Stop();
        ClearImage();
        _shown = null;
        CanRotate = false;
        IsCannotDisplay = true;
        NotifyMlState();
        Navigated?.Invoke(this, EventArgs.Empty);
    }

    private (FileSystemEntry Entry, DateTime ModifiedUtc, long Length)? _shown;

    internal TimeSpan ShellWriteGrace { get; set; } = TimeSpan.FromSeconds(1);

    public async Task ReloadIfChangedAsync(FileSystemEntry entry)
    {
        if (_shown is not { } shown || !ReferenceEquals(shown.Entry, entry)) return;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) await Task.Delay(ShellWriteGrace);
            if (_shown is { } latest && ReferenceEquals(latest.Entry, entry)) shown = latest;
            var position = _items.IndexOf(entry);
            if (_disposed || IsFileBusy || position < 0) return;

            var denied = _thumbsDenied;
            var changed = await Task.Run(() =>
            {
                try
                {
                    if (NetworkAuthenticationError.IsItemDenied(entry.FullPath, denied)) return false;
                    var file = new FileInfo(entry.FullPath);
                    return file.Exists && (file.LastWriteTimeUtc != shown.ModifiedUtc || file.Length != shown.Length);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    NetworkAuthenticationError.RecordAccessDenial(entry.FullPath, ex);
                    return false;
                }
            });
            position = _items.IndexOf(entry);
            if (_disposed || position < 0) return;
            if (!changed) continue;

            Thumbs[position].Reset();
            if (ReferenceEquals(Current, entry)) ReloadCurrent();
        }
    }

    [ObservableProperty]
    private Bitmap? _previewBitmap;

    [ObservableProperty]
    private bool _isCannotDisplay;

    partial void OnPreviewBitmapChanged(Bitmap? value)
    {
        ApplyTransform();
        OnPropertyChanged(nameof(ZoomText));
    }

    private Bitmap? _sourceBitmap;

    private double _appliedGamma = GammaAdjustService.Neutral;

    private Bitmap? _gammaInput;

    private void ClearImage() => SetImage(null, null, GammaAdjustService.Neutral);

    private void SetImage(Bitmap? source, Bitmap? adjusted, double gamma)
    {
        var oldPreview = PreviewBitmap;
        var oldSource = _sourceBitmap;
        _sourceBitmap = source;
        _appliedGamma = gamma;
        PreviewBitmap = adjusted ?? source;

        if (!ReferenceEquals(oldPreview, oldSource))
        {
            oldPreview?.Dispose();
        }

        if (!ReferenceEquals(oldSource, source) && !ReferenceEquals(oldSource, _gammaInput))
        {
            oldSource?.Dispose();
        }
    }

    private static double s_gamma = GammaAdjustService.Neutral;

    private const double GammaKeyStep = TabViewModel.GammaKeyStep;

    public double Gamma
    {
        get => s_gamma;
        set
        {
            var clamped = Math.Clamp(value, GammaAdjustService.Minimum, GammaAdjustService.Maximum);
            if (Math.Abs(clamped - s_gamma) < 0.0005)
            {
                return;
            }

            s_gamma = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GammaText));
            OnPropertyChanged(nameof(CanResetGamma));
            _ = RenderGammaAsync();
        }
    }

    public string GammaText => $"γ {Gamma:0.00}";

    public bool CanResetGamma => !GammaAdjustService.IsNeutralValue(Gamma);

    [RelayCommand]
    private void ResetGamma() => Gamma = GammaAdjustService.Neutral;

    public void AdjustGamma(int direction) => Gamma += direction * GammaKeyStep;

    private async Task RenderGammaAsync()
    {
        if (_gammaInput is not null)
        {
            return;
        }

        while (_sourceBitmap is { } source && Math.Abs(_appliedGamma - s_gamma) >= 0.0005)
        {
            var gamma = s_gamma;
            _gammaInput = source;
            var adjusted = await Task.Run(() => GammaAdjustService.CreateAdjusted(source, gamma));
            _gammaInput = null;

            if (!ReferenceEquals(_sourceBitmap, source))
            {
                adjusted?.Dispose();
                source.Dispose();
                continue;
            }

            SetImage(source, adjusted, gamma);
        }
    }

    private async Task LoadImageAsync(FileSystemEntry entry, CancellationTokenSource cts)
    {
        var token = cts.Token;
        Bitmap? bitmap;
        Bitmap? adjusted = null;
        var gamma = s_gamma;
        (DateTime ModifiedUtc, long Length)? stamp = null;
        _prefetched.Remove(entry.FullPath, out var prefetched);
        try
        {
            (bitmap, adjusted) = await Task.Run(() =>
            {
                var decoded = ReadImage(prefetched, entry, token, out stamp);
                return (decoded, decoded is null ? null : GammaAdjustService.CreateAdjusted(decoded, gamma));
            });
        }
        catch (Exception ex)
        {
            Logger.Log($"ビューアーの画像読み込みに失敗しました: {entry.FullPath} ({ex.GetType().Name}: {ex.Message})", LogLevel.Debug);
            bitmap = null;
        }

        if (_disposed || token.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
        {
            adjusted?.Dispose();
            bitmap?.Dispose();
            return;
        }

        SetImage(bitmap, adjusted, gamma);
        _shown = stamp is var (modified, length) ? (entry, modified, length) : null;
        IsCannotDisplay = bitmap is null;

        _ = RenderGammaAsync();

        if (bitmap is not null)
        {
            RetryDeniedThumbs(entry.FullPath);
            _ = PrefetchNeighborsAsync();
        }
    }

    private sealed record PrefetchedImage(Bitmap Bitmap, DateTime ModifiedUtc, long Length);

    private readonly Dictionary<string, PrefetchedImage> _prefetched = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _prefetchCts;

    private bool _videoPrefetchPending;

    private void PrefetchBesideVideo()
    {
        if (_videoPrefetchPending && !_disposed && Video.VideoDurationSeconds > 0)
        {
            _videoPrefetchPending = false;
            _ = PrefetchNeighborsAsync();
        }
    }

    private async Task PrefetchNeighborsAsync()
    {
        _prefetchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _prefetchCts = cts;
        var token = cts.Token;

        var targets = new[] { _index + 1, _index - 1 }
            .Where(i => i >= 0 && i < _items.Count)
            .Select(i => _items[i])
            .Where(TabViewModel.IsPreviewableImage)
            .ToList();
        foreach (var path in _prefetched.Keys
                     .Where(path => !targets.Any(e => string.Equals(e.FullPath, path, StringComparison.OrdinalIgnoreCase)))
                     .ToList())
        {
            _prefetched.Remove(path, out var stale);
            stale?.Bitmap.Dispose();
        }

        foreach (var entry in targets.Where(e => !_prefetched.ContainsKey(e.FullPath)))
        {
            PrefetchedImage? image;
            try
            {
                image = await Task.Run(() =>
                {
                    var file = new FileInfo(entry.FullPath);
                    var (modified, length) = (file.LastWriteTimeUtc, file.Length);
                    return DecodeImage(entry, token) is { } decoded ? new PrefetchedImage(decoded, modified, length) : null;
                });
            }
            catch (Exception ex)
            {
                Logger.Log($"ビューアーの先読みに失敗しました: {entry.FullPath} ({ex.GetType().Name}: {ex.Message})", LogLevel.Debug);
                return;
            }

            if (_disposed || token.IsCancellationRequested)
            {
                image?.Bitmap.Dispose();
                return;
            }

            if (image is null)
            {
                return;
            }

            _prefetched[entry.FullPath] = image;
        }
    }

    private static Bitmap? ReadImage(PrefetchedImage? prefetched, FileSystemEntry entry, CancellationToken token,
        out (DateTime ModifiedUtc, long Length)? stamp)
    {
        try
        {
            var file = new FileInfo(entry.FullPath);
            stamp = (file.LastWriteTimeUtc, file.Length);
            if (prefetched is not null && stamp == (prefetched.ModifiedUtc, prefetched.Length))
            {
                return prefetched.Bitmap;
            }
        }
        catch
        {
            prefetched?.Bitmap.Dispose();
            throw;
        }

        prefetched?.Bitmap.Dispose();
        return DecodeImage(entry, token);
    }

    private void ClearPrefetched()
    {
        _prefetchCts?.Cancel();
        foreach (var image in _prefetched.Values)
        {
            image.Bitmap.Dispose();
        }

        _prefetched.Clear();
    }

    [ObservableProperty]
    private int _videoRenderRevision;

    public void RefreshRendering()
    {
        ClearPrefetched();
        if (_disposed || Current is not { } entry)
        {
            return;
        }

        if (Video.IsVideoPreview)
        {
            VideoRenderRevision++;
            _videoPrefetchPending = true;
            PrefetchBesideVideo();
            return;
        }

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        _ = LoadImageAsync(entry, cts);
    }

    private static Bitmap? DecodeImage(FileSystemEntry entry, CancellationToken token)
    {
        if (!TabViewModel.IsPreviewableImage(entry))
        {
            return null;
        }

        var path = entry.FullPath;
        Bitmap? bitmap;
        if (TabViewModel.IsShellDecodedImage(Path.GetExtension(path).ToLowerInvariant()))
        {
            bitmap = ShellThumbnailService.WaitForThumbnail(path, ShellDecodeSize, token);
            if (token.IsCancellationRequested)
            {
                bitmap?.Dispose();
                return null;
            }
        }
        else
        {
            bitmap = ImageDecodeService.TryDecodeToWidth(path, int.MaxValue, token, fitToPixelLimit: true);
        }

        if (bitmap is null || token.IsCancellationRequested)
        {
            bitmap?.Dispose();
            return null;
        }

        return ContrastAdaptiveSharpenService.Enabled ? ContrastAdaptiveSharpenService.Apply(bitmap) : bitmap;
    }

    public Transform ImageTransform { get; }

    [ObservableProperty]
    private double _zoom = 1.0;

    partial void OnZoomChanged(double value)
    {
        var clamped = Math.Clamp(value, ZoomMinimum, ZoomMaximum);
        if (Math.Abs(clamped - value) > double.Epsilon)
        {
            Zoom = clamped;
            return;
        }

        if (clamped <= 1.0)
        {
            _panX = 0;
            _panY = 0;
        }

        ApplyTransform();
        OnPropertyChanged(nameof(IsZoomed));
        OnPropertyChanged(nameof(ZoomText));
        OnPropertyChanged(nameof(CanResetZoom));
    }

    public string ZoomText => $"{Zoom * FitScale() * _scaling * 100:0}%";

    public bool CanResetZoom => Math.Abs(Zoom - 1.0) > 0.005 || _panX != 0 || _panY != 0 || DisplayRotation != 0;

    [ObservableProperty]
    private double _displayRotation;

    partial void OnDisplayRotationChanged(double value)
    {
        ApplyTransform();
        OnPropertyChanged(nameof(ZoomText));
        OnPropertyChanged(nameof(CanResetZoom));
    }

    private bool IsQuarterTurned => DisplayRotation % 180 != 0;

    private double RotationFitScale()
    {
        return Video.IsVideoPreview && IsQuarterTurned
            ? RotationFit.QuarterTurnScale(_viewport, ContentSize)
            : 1.0;
    }

    public bool IsZoomed => Zoom > 1.0;

    public void ZoomAt(double newZoom, Point anchor)
    {
        newZoom = Math.Clamp(newZoom, ZoomMinimum, ZoomMaximum);
        var old = Zoom;
        if (Math.Abs(newZoom - old) < 1e-9)
        {
            return;
        }

        var qx = anchor.X - _viewport.Width / 2;
        var qy = anchor.Y - _viewport.Height / 2;
        var ratio = newZoom / old;
        _panX = qx - (qx - _panX) * ratio;
        _panY = qy - (qy - _panY) * ratio;
        Zoom = newZoom;
    }

    public void ZoomStep(bool zoomIn)
        => ZoomAt(zoomIn ? Zoom * ZoomStepRatio : Zoom / ZoomStepRatio, new Point(_viewport.Width / 2, _viewport.Height / 2));

    [RelayCommand]
    private void ZoomIn() => ZoomStep(true);

    [RelayCommand]
    private void ZoomOut() => ZoomStep(false);

    public double ActualSizeZoom()
    {
        var fit = FitScale();
        return fit <= 0 || _scaling <= 0 ? 1.0 : Math.Clamp(1.0 / _scaling / fit, ZoomMinimum, ZoomMaximum);
    }

    public void ToggleActualSize(Point anchor)
    {
        if (CanResetZoom)
        {
            ResetZoom();
            return;
        }

        var target = ActualSizeZoom();
        ZoomAt(target > 1.05 ? target : 2.0, anchor);
    }

    public void ZoomToActualSize()
        => ZoomAt(ActualSizeZoom(), new Point(_viewport.Width / 2, _viewport.Height / 2));

    public void PanBy(double deltaX, double deltaY)
    {
        if (!IsZoomed)
        {
            return;
        }

        _panX += deltaX;
        _panY += deltaY;
        ApplyTransform();
        OnPropertyChanged(nameof(CanResetZoom));
    }

    [RelayCommand]
    public void ResetZoom()
    {
        _panX = 0;
        _panY = 0;
        DisplayRotation = 0;
        Zoom = 1.0;
        ApplyTransform();
        OnPropertyChanged(nameof(CanResetZoom));
    }

    public void SetViewport(Size size, double scaling)
    {
        _viewport = size;
        _scaling = scaling > 0 ? scaling : 1.0;
        ApplyTransform();
        OnPropertyChanged(nameof(ZoomText));
    }

    private Size ContentSize
        => Video.VideoFrame is { } frame && Video.IsVideoPreview
            ? new Size(frame.Size.Width, frame.Size.Height)
            : PreviewBitmap is { } bitmap ? new Size(bitmap.PixelSize.Width, bitmap.PixelSize.Height) : default;

    private double FitScale()
    {
        var content = ContentSize;
        if (content.Width <= 0 || content.Height <= 0 || _viewport.Width <= 0 || _viewport.Height <= 0)
        {
            return 1.0;
        }

        var fit = Math.Min(_viewport.Width / content.Width, _viewport.Height / content.Height);
        return Video.IsVideoPreview ? fit * RotationFitScale() : Math.Min(fit, 1.0);
    }

    private void ApplyTransform()
    {
        var centerX = _viewport.Width / 2;
        var centerY = _viewport.Height / 2;

        var content = ContentSize;
        if (content.Width > 0 && content.Height > 0)
        {
            var fit = FitScale();
            var shownWidth = IsQuarterTurned ? content.Height : content.Width;
            var shownHeight = IsQuarterTurned ? content.Width : content.Height;
            var maxX = Math.Max(0, (shownWidth * fit * Zoom - _viewport.Width) / 2);
            var maxY = Math.Max(0, (shownHeight * fit * Zoom - _viewport.Height) / 2);
            _panX = Math.Clamp(_panX, -maxX, maxX);
            _panY = Math.Clamp(_panY, -maxY, maxY);
        }

        var scale = Zoom * RotationFitScale();
        _center.X = -centerX;
        _center.Y = -centerY;
        _rotate.Angle = DisplayRotation;
        _scale.ScaleX = scale;
        _scale.ScaleY = scale;
        _pan.X = centerX + _panX;
        _pan.Y = centerY + _panY;
    }

    [ObservableProperty]
    private bool _isFullScreen;

    [ObservableProperty]
    private bool _isOverlayVisible;

    private CancellationTokenSource? _noticeCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    private string _notice = "";

    public bool HasNotice => Notice.Length > 0;

    public async void ShowNotice(string message)
    {
        _noticeCts?.Cancel();
        var cts = new CancellationTokenSource();
        _noticeCts = cts;
        Notice = message;

        try
        {
            await Task.Delay(NoticeDuration, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!_disposed && ReferenceEquals(_noticeCts, cts))
        {
            Notice = "";
        }
    }

    [ObservableProperty]
    private bool _canRotate;

    [ObservableProperty]
    private bool _isFileBusy;

    public bool IsClosePending { get; private set; }

    private int _closeRequests;

    public void RequestClose()
    {
        IsClosePending = true;
        _closeRequests++;
    }

    public void CancelPendingClose() => IsClosePending = false;

    [RelayCommand]
    private Task RotateLeft() => RotateAsync(clockwise: false);

    [RelayCommand]
    private Task RotateRight() => RotateAsync(clockwise: true);

    public async Task RotateAsync(bool clockwise)
    {
        if (!CanRotate || IsFileBusy || Current is not { } entry)
        {
            return;
        }

        if (TabViewModel.IsGalleryVideo(entry.FullPath))
        {
            DisplayRotation = (DisplayRotation + (clockwise ? 90 : 270)) % 360;
            return;
        }

        var path = entry.FullPath;
        if (!TabViewModel.RotatingPaths.TryAdd(path, 0))
        {
            return;
        }

        IsFileBusy = true;
        bool rotated;
        try
        {
            var work = Task.Run(() => ImageRotationService.TryRotate(path, clockwise));
            rotated = await TabViewModel.WaitForRotationCompletionAsync(
                work,
                TimeSpan.FromSeconds(60),
                () => Logger.Log($"画像の回転に時間がかかっています（ファイルがロックされている可能性）: {path}", LogLevel.Warning));
        }
        finally
        {
            TabViewModel.RotatingPaths.TryRemove(path, out _);
            IsFileBusy = false;
        }

        if (_disposed)
        {
            return;
        }

        if (!rotated)
        {
            ShowNotice(LocalizationService.Text("Text.Gallery.RotateFailed"));
            return;
        }

        FilesChanged?.Invoke(this, EventArgs.Empty);

        Thumbs.FirstOrDefault(t => ReferenceEquals(t.Entry, entry))?.Reset();
        if (ReferenceEquals(Current, entry))
        {
            ShowCurrent();
        }
        else
        {
            ClearPrefetched();
            _ = PrefetchNeighborsAsync();
        }
    }

    [RelayCommand]
    private Task DeleteCurrent() => DeleteCurrentAsync(permanent: false);

    public async Task DeleteCurrentAsync(bool permanent)
    {
        if (IsFileBusy || Current is not { } entry)
        {
            return;
        }

        IsFileBusy = true;
        try
        {
            var path = entry.FullPath;
            var wasVideo = Video.IsVideoPreview;
            if (wasVideo)
            {
                Video.Stop();
            }

            var recycled = new List<RecycledItem>();
            var (result, _) = await DeleteWorkflow.DeleteWithPermanentFallbackAsync([path], permanent, recycled);
            FileUndoService.RecordDeleted(recycled);
            if (_disposed)
            {
                return;
            }

            var gone = result.IsSuccess || await Task.Run(() => FileHistoryExecutor.IsConfirmedAbsent(path));
            if (_disposed)
            {
                return;
            }

            if (gone)
            {
                if (recycled.Count > 0)
                {
                    RememberRemoved(entry);
                }

                RemoveEntry(entry);
                return;
            }

            if (wasVideo && ReferenceEquals(Current, entry))
            {
                ShowCurrent();
            }

            if (!result.IsCancelled)
            {
                ShowNotice(LocalizationService.Text("Text.Op.DeleteFailed", DeleteWorkflow.FormatOpError(result.NativeErrorCode)));
            }
        }
        finally
        {
            IsFileBusy = false;
        }
    }

    public bool ReleaseVideoForExternalOperation()
    {
        if (!Video.IsVideoPreview)
        {
            return false;
        }

        Video.Stop();
        return true;
    }

    public void ReloadCurrent()
    {
        if (!_disposed && Current is not null)
        {
            ShowCurrent();
        }
    }

    public async Task RemoveIfMissingAsync(FileSystemEntry entry)
    {
        if (await Task.Run(() => FileHistoryExecutor.IsConfirmedAbsent(entry.FullPath)) && !_disposed)
        {
            RemoveEntry(entry);
        }
    }

    private void RemoveEntry(FileSystemEntry entry)
    {
        var position = _items.IndexOf(entry);
        if (position < 0)
        {
            return;
        }

        var beforeCurrent = position < _index;
        _items.RemoveAt(position);
        if (beforeCurrent)
        {
            _index--;
        }

        if (position < Thumbs.Count)
        {
            Thumbs[position].Dispose();
            Thumbs.RemoveAt(position);
        }

        OnPropertyChanged(nameof(Count));
        FilesChanged?.Invoke(this, EventArgs.Empty);

        if (_items.Count == 0)
        {
            _index = -1;
            Video.Stop();
            ClearImage();
            BecameEmpty?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (position != _index || beforeCurrent)
        {
            OnPropertyChanged(nameof(Index));
            OnPropertyChanged(nameof(PositionText));
            OnPropertyChanged(nameof(CanMovePrevious));
            OnPropertyChanged(nameof(CanMoveNext));
            return;
        }

        _index = Math.Min(position, _items.Count - 1);
        ShowCurrent();
    }

    [RelayCommand]
    public void CopyCurrent()
    {
        if (Current is not { } entry)
        {
            return;
        }

        ShowNotice(ClipboardFileService.SetFiles([entry.FullPath], cut: false)
            ? LocalizationService.Text("Text.Op.Copied", 1)
            : LocalizationService.Text("Text.Clipboard.WriteFailed"));
    }

    public ObservableCollection<GalleryMetadataItem> Metadata { get; } = [];

    [ObservableProperty]
    private bool _isInfoVisible;

    [ObservableProperty]
    private bool _metadataEmpty;

    private CancellationTokenSource? _metadataCts;

    partial void OnIsInfoVisibleChanged(bool value)
    {
        if (value)
        {
            _ = LoadMetadataAsync();
        }
        else
        {
            _metadataCts?.Cancel();
        }
    }

    private async Task LoadMetadataAsync()
    {
        _metadataCts?.Cancel();
        var cts = new CancellationTokenSource();
        _metadataCts = cts;
        Metadata.Clear();
        MetadataEmpty = false;

        if (Current is not { } entry)
        {
            return;
        }

        var path = entry.FullPath;
        List<(string Label, string Value)> items;
        try
        {
            items = await Task.Run(() => ImageMetadataService.Read(path), cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Log($"ビューアーの画像情報の取得に失敗しました: {ex.Message}", LogLevel.Debug);
            return;
        }

        if (_disposed || cts.IsCancellationRequested || !ReferenceEquals(_metadataCts, cts))
        {
            return;
        }

        foreach (var (label, value) in items)
        {
            Metadata.Add(new GalleryMetadataItem(label, value));
        }

        MetadataEmpty = Metadata.Count == 0;
    }

    public ObservableCollection<ViewerThumb> Thumbs { get; } = [];

    [ObservableProperty]
    private bool _isFilmstripVisible;

    private static double s_filmstripHeight = 88;

    public double FilmstripHeight
    {
        get => s_filmstripHeight;
        set
        {
            var clamped = Math.Round(Math.Clamp(value, 54, ViewerThumb.ThumbSize + FilmstripPadding));
            if (clamped == s_filmstripHeight)
            {
                return;
            }

            s_filmstripHeight = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FilmstripThumbSize));
        }
    }

    private const double FilmstripPadding = 12;

    public double FilmstripThumbSize => FilmstripHeight - FilmstripPadding;

    internal const int MaxOffscreenThumbs = 1000;

    private readonly Queue<ViewerThumb> _offscreenThumbs = new();

    internal void NoteThumbOffscreen(ViewerThumb thumb)
    {
        thumb.MarkOffscreen();
        _offscreenThumbs.Enqueue(thumb);
        while (_offscreenThumbs.Count > MaxOffscreenThumbs)
        {
            _offscreenThumbs.Dequeue().ReleaseIfOffscreen();
        }
    }

    private void RebuildThumbs()
    {
        _offscreenThumbs.Clear();
        foreach (var thumb in Thumbs)
        {
            thumb.Dispose();
        }

        Thumbs.Clear();
        _thumbsDenied = new DeniedShares();
        foreach (var entry in _items)
        {
            Thumbs.Add(new ViewerThumb(entry, _thumbsDenied));
        }
    }

    private DeniedShares _thumbsDenied = new();

    private void RetryDeniedThumbs(string path)
    {
        if (_thumbsDenied.IsEmpty) return;
        NetworkAuthenticationError.ClearDenial(path);
        if (!_thumbsDenied.Remove(path)) return;
        foreach (var thumb in Thumbs)
        {
            thumb.RetryAfterDenial();
        }
    }

    [ObservableProperty]
    private bool _isSlideshow;

    public VideoPlayerViewModel Video { get; }

    public bool TryHandleVideoArrow(int direction)
    {
        if (!Video.IsVideoPreview || !Video.IsPlaybackReady)
        {
            return false;
        }

        if (Video.IsSessionPaused)
        {
            Video.StepVideoFrame(direction);
        }
        else
        {
            Video.SeekVideoBy(direction * VideoPlayerViewModel.SeekStepSeconds);
        }

        return true;
    }

    private void OnVideoEnded(object? sender, EventArgs e) => VideoEnded?.Invoke(this, EventArgs.Empty);

    private void OnVideoFrameSizeChanged(object? sender, EventArgs e)
    {
        ApplyTransform();
        OnPropertyChanged(nameof(ZoomText));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        LocalizationService.Changed -= OnLocalizationChanged;

        Video.Dispose();

        _loadCts?.Cancel();
        _loadCts = null;
        _metadataCts?.Cancel();
        _noticeCts?.Cancel();
        UnwatchEnhance();
        ClearPrefetched();

        foreach (var thumb in Thumbs)
        {
            thumb.Dispose();
        }

        Thumbs.Clear();
        ClearImage();
    }
}

internal sealed partial class ViewerThumb : ObservableObject, IDisposable
{
    internal const int ThumbSize = 160;

    private static readonly SemaphoreSlim Gate = new(3);

    private bool _requested;
    private bool _disposed;

    private bool _offscreen;

    private int _generation;

    private readonly DeniedShares _denied;

    internal ViewerThumb(FileSystemEntry entry, DeniedShares? denied = null)
    {
        Entry = entry;
        _denied = denied ?? new DeniedShares();
    }

    private bool _deniedSkipped;

    public void RetryAfterDenial()
    {
        if (!_deniedSkipped || _offscreen) return;
        _deniedSkipped = false;
        _ = EnsureLoadedAsync();
    }

    public FileSystemEntry Entry { get; }

    [ObservableProperty]
    private Bitmap? _thumbnail;

    public async Task EnsureLoadedAsync()
    {
        _offscreen = false;
        if (_requested || _disposed)
        {
            return;
        }

        _requested = true;
        var generation = _generation;
        Bitmap? bitmap;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var isPending = false;
                await Gate.WaitAsync();
                try
                {
                    if (_disposed || generation != _generation)
                    {
                        return;
                    }

                    if (_offscreen)
                    {
                        _requested = false;
                        return;
                    }

                    var denied = false;
                    bitmap = await Task.Run(() =>
                    {
                        denied = NetworkAuthenticationError.IsItemDenied(Entry.FullPath, _denied);
                        var loaded = denied ? null : ShellThumbnailService.TryGetThumbnail(Entry.FullPath, ThumbSize, out isPending);
                        if (!denied && loaded is null)
                        {
                            denied = NetworkAuthenticationError.IsItemDeniedAfterFailure(Entry.FullPath, _denied);
                        }

                        return loaded;
                    });
                    if (denied)
                    {
                        _deniedSkipped = true;
                        _requested = false;
                        return;
                    }
                }
                finally
                {
                    Gate.Release();
                }

                if (!isPending)
                {
                    break;
                }

                if (ShellThumbnailService.GetPendingThumbnailRetryDelay(attempt) is not { } delay)
                {
                    if (generation == _generation)
                    {
                        _requested = false;
                    }

                    return;
                }

                await Task.Delay(delay);
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"ビューアーのサムネイル取得に失敗しました: {Entry.FullPath} ({ex.GetType().Name}: {ex.Message})", LogLevel.Debug);
            return;
        }

        if (_disposed || generation != _generation)
        {
            bitmap?.Dispose();
            return;
        }

        var old = Thumbnail;
        Thumbnail = bitmap;
        old?.Dispose();
    }

    public void MarkOffscreen() => _offscreen = true;

    public void ReleaseIfOffscreen()
    {
        if (!_offscreen || _disposed) return;
        var old = Thumbnail;
        Thumbnail = null;
        old?.Dispose();
        _generation++;
        _requested = false;
    }

    public void Reset()
    {
        var old = Thumbnail;
        Thumbnail = null;
        old?.Dispose();
        _generation++;
        _requested = false;
        _ = EnsureLoadedAsync();
    }

    public void Dispose()
    {
        _disposed = true;
        var old = Thumbnail;
        Thumbnail = null;
        old?.Dispose();
    }
}
