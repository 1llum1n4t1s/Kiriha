using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

using SysEntry = System.IO.Enumeration.FileSystemEntry;

namespace Kiriha.ViewModels;

public static class SortKeys
{
    public const string Name = "Name";
    public const string Modified = "Modified";
    public const string Created = "Created";
    public const string Type = "Type";
    public const string Size = "Size";
    public const string Location = "Location";
}

public partial class TabViewModel : ObservableObject
{
    private readonly Stack<string> _back = new();
    private readonly Stack<string> _forward = new();
    private object? _historyNavigationOwner;
    private readonly ShellOptions _options;
    private readonly FolderViewSettingsService? _folderViewSettings;

    private readonly Func<FolderViewSettings>? _defaultViewSettings;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _filterDebounceCts;
    private bool _isDetached;
    private bool _isApplyingFolderViewSettings;
    private bool _suppressSearchFilter;
    private long _searchGeneration;
    private long _navigationGeneration;

    private long _destinationGeneration;

    internal long DestinationGeneration => _destinationGeneration;

    private string? _loadingPath;
    private long _addressRequestGeneration;

    private long _resolvingAddressRequest;

    internal Func<string, bool> AddressFileExists { get; set; } = File.Exists;
    private readonly Task _initialNavigationTask = Task.CompletedTask;

    private readonly long _initialDestinationGeneration;

    internal Task InitialNavigationTask => _initialNavigationTask;
    private long _tabIconGeneration;
    private string? _tabIconPath;
    private FileIconSet? _tabIconSet;
    private bool _ownsTabIconImage;

    internal bool IsApplyingFolderViewSettings => _isApplyingFolderViewSettings;

    [ObservableProperty]
    private string _title = "PC";

    [ObservableProperty]
    private string _tabIcon = "📁";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTabIconImage))]
    private IImage? _tabIconImage;

    public bool HasTabIconImage => TabIconImage is not null;

    [ObservableProperty]
    private string _pathText = "";

    [ObservableProperty]
    private string _statusText = "";

    private string? _statusKey;
    private object?[] _statusArguments = [];
    private bool _isRefreshingStatusText;

    private sealed record StatusOperationError(int Code);

    private sealed record StatusResource(string Key);

    private long _operationErrorSequence = -1;

    internal void SetStatus(string key, params object?[] arguments)
    {
        _statusKey = key;
        _statusArguments = arguments;
        if (arguments.Any(argument => argument is StatusOperationError))
        {
            _operationErrorSequence = FileOperationService.OperationSequence;
        }

        RefreshStatusText();
    }

    internal void SetStatusError(string key, int code)
        => SetStatus(key, new StatusOperationError(code));

    internal void SetStatusError(string key, int count, int code)
        => SetStatus(key, count, new StatusOperationError(code));

    internal bool IsShowingOperationError
        => _statusKey is not null && _statusArguments.Any(argument => argument is StatusOperationError);

    private bool IsShowingLatestOperationError
        => IsShowingOperationError && _operationErrorSequence == FileOperationService.OperationSequence;

    private void ShowItemCountStatus(int count, string query)
    {
        if (query.Length == 0)
        {
            SetStatus("Text.Status.ItemCount", count);
        }
        else
        {
            SetStatus("Text.Status.ItemCountFiltered", count, query);
        }
    }

    partial void OnStatusTextChanged(string value)
    {
        if (!_isRefreshingStatusText)
        {
            _statusKey = null;
            _statusArguments = [];
        }
    }

    private void RefreshStatusText()
    {
        if (_statusKey is { } key)
        {
            _isRefreshingStatusText = true;
            try
            {
                StatusText = LocalizationService.Text(key, _statusArguments.Select(argument => argument switch
                {
                    StatusOperationError error => DeleteWorkflow.FormatOpError(error.Code),
                    StatusResource resource => LocalizationService.Text(resource.Key),
                    _ => argument,
                }).ToArray());
            }
            finally
            {
                _isRefreshingStatusText = false;
            }
        }
    }

    [ObservableProperty]
    private string _selectionText = "";

    [ObservableProperty]
    private FileSystemEntry? _selectedEntry;

    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBreadcrumbVisible), nameof(IsPathTextVisible))]
    private bool _isEditingPath;

    public bool IsBreadcrumbVisible => !IsEditingPath && SearchText.Length == 0 && Breadcrumbs.Count > 0;

    public bool IsPathTextVisible => !IsEditingPath && !IsBreadcrumbVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsDetailsView), nameof(IsListView), nameof(IsIconsView), nameof(IsTilesView),
        nameof(IconFontSize), nameof(UsesThumbnails),
        nameof(ListOrientation), nameof(IsGalleryView),
        nameof(IsViewExtraLarge), nameof(IsViewLarge), nameof(IsViewMedium),
        nameof(IsViewSmall), nameof(IsViewList), nameof(IsViewDetails), nameof(IsViewTiles),
        nameof(IsViewGallery))]
    private ViewMode _viewMode = ViewMode.Details;

    public event EventHandler? CloseRequested;

    internal event Action<TabNavigationRequest>? PinnedNavigationRequested;

    public event EventHandler<FileSystemEntry>? RenameRequested;

    public static event Action<TabViewModel, IReadOnlyList<FileSystemEntry>>? SelectionRestoreRequested;

    public static event Action<TabViewModel, RevealRequest>? RevealEntryRequested;

    public static event Action<TabViewModel, ToastRequest>? ToastRequested;

    public static event Action<TabViewModel>? NavigationCompleted;

    public static event Action<TabViewModel>? DisplayRefreshStarting;
    public static event Action<TabViewModel>? DisplayRefreshCompleted;

    public static event Action<TabViewModel, bool>? GalleryTransitioned;

    public static event Func<string, Task<bool>>? FolderAccessRequested;

    private static readonly HashSet<string> FolderAccessPending = new(WindowsPathIdentity.Instance);

    internal Func<string, Task<bool>>? FolderAccessConfirm { get; set; }

    internal Func<string, Task<FolderAccessGrantResult>> FolderAccessGranter { get; set; }
        = FolderAccessGrant.GrantReadAsync;

    public readonly record struct RevealRequest(FileSystemEntry Entry, bool Center);

    public readonly record struct ToastRequest(string Label, string Message);

    private List<FileSystemEntry> _selection = new();
    private readonly HashSet<string> _pendingNewItemPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _newItemGate = new(1, 1);
    internal static readonly SemaphoreSlim FileHistoryGate = new(1, 1);

    public ObservableCollection<DetailColumnViewModel> DetailColumns { get; }

    public IReadOnlyList<FileSystemEntry> Selection => _selection;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsSortByName), nameof(IsSortByModified), nameof(IsSortByCreated), nameof(IsSortByType), nameof(IsSortBySize), nameof(IsSortByLocation),
        nameof(NameSortGlyph), nameof(ModifiedSortGlyph), nameof(TypeSortGlyph), nameof(SizeSortGlyph), nameof(CreatedSortGlyph), nameof(LocationSortGlyph))]
    private string _sortKey = SortKeys.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsSortAscending), nameof(IsSortDescending),
        nameof(NameSortGlyph), nameof(ModifiedSortGlyph), nameof(TypeSortGlyph), nameof(SizeSortGlyph), nameof(CreatedSortGlyph), nameof(LocationSortGlyph))]
    private bool _sortAscendingFlag = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBreadcrumbVisible), nameof(IsPathTextVisible))]
    private string _searchText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private bool _isSearchResults;

    public Transform DetailHeaderTransform { get; }

    private readonly TranslateTransform _detailHeaderTranslate = new();

    private double _detailContentWidth;
    private double _detailPreferredContentWidth;

    public double DetailContentWidth => _detailContentWidth;

    public ScrollBarVisibility DetailHorizontalScrollBarVisibility
        => HasDetailHorizontalOverflow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;

    internal bool HasDetailHorizontalOverflow
        => _detailContentWidth > 0
           && DetailColumns.Where(column => column.IsVisible).Sum(column => column.DisplayWidth)
              - _detailContentWidth > 0.5;

    public double DetailLayoutWidth => Math.Max(_detailContentWidth, _detailPreferredContentWidth);

    public void SetDetailHeaderOffset(double offsetX)
        => _detailHeaderTranslate.X = -offsetX;

    public void SetDetailContentWidth(double width)
    {
        width = Math.Max(0, width);
        if (Math.Abs(_detailContentWidth - width) > 0.1)
        {
            _detailPreferredContentWidth = 0;
            SetProperty(ref _detailContentWidth, width, nameof(DetailContentWidth));
            OnPropertyChanged(nameof(DetailLayoutWidth));
            OnPropertyChanged(nameof(DetailHorizontalScrollBarVisibility));
        }
    }

    public void ResizeDetailColumn(DetailColumnViewModel column, double delta)
    {
        if (!double.IsFinite(delta) || Math.Abs(delta) < 0.01 || !DetailColumns.Contains(column))
        {
            return;
        }

        var columnIndex = DetailColumns.IndexOf(column);
        var followingColumns = DetailColumns
            .Skip(columnIndex + 1)
            .Where(candidate => candidate.IsVisible)
            .ToArray();

        if (!column.IsName)
        {
            ResizeFixedDetailColumn(column, delta, followingColumns);
            return;
        }

        var followingFixedColumns = followingColumns
            .Where(candidate => !candidate.IsName)
            .Reverse()
            .ToArray();
        if (followingFixedColumns.Length == 0)
        {
            return;
        }

        var currentDisplayWidth = column.DisplayWidth;
        if (delta < 0)
        {
            var requested = Math.Min(-delta, currentDisplayWidth - column.MinimumWidth);
            var capacity = followingFixedColumns.Sum(candidate =>
                Math.Max(0, DetailColumnViewModel.MaximumWidth - candidate.Width));
            var transferred = Math.Min(requested, capacity);
            if (transferred <= 0)
            {
                return;
            }

            column.Width = Math.Min(column.Width, currentDisplayWidth - transferred);
            TransferFollowingColumnWidths(followingFixedColumns, transferred, increase: true);
            return;
        }

        var shrinkCapacity = followingFixedColumns.Sum(candidate =>
            Math.Max(0, candidate.Width - candidate.MinimumWidth));
        var grown = Math.Min(delta, shrinkCapacity);
        if (grown <= 0)
        {
            return;
        }

        if (currentDisplayWidth <= column.Width + 0.1)
        {
            column.Width = currentDisplayWidth + grown;
        }

        TransferFollowingColumnWidths(followingFixedColumns, grown, increase: false);
    }

    internal void CompleteDetailColumnResize()
        => SetDetailPreferredContentWidth(0);

    private void ResizeFixedDetailColumn(
        DetailColumnViewModel column,
        double delta,
        IReadOnlyList<DetailColumnViewModel> followingColumns)
    {
        if (followingColumns.Count == 0)
        {
            column.Width += delta;
            return;
        }

        var followingFixedColumns = followingColumns
            .Where(candidate => !candidate.IsName)
            .ToArray();
        var nameFollows = followingColumns.FirstOrDefault(candidate => candidate.IsName);

        if (delta > 0)
        {
            var requested = Math.Min(delta, DetailColumnViewModel.MaximumWidth - column.Width);
            if (requested <= 0)
            {
                return;
            }

            var remaining = requested;
            var nameCapacity = nameFollows is null
                ? 0
                : Math.Max(0, nameFollows.DisplayWidth - nameFollows.MinimumWidth);
            var takenFromName = Math.Min(remaining, nameCapacity);
            remaining -= takenFromName;

            var fixedCapacity = followingFixedColumns.Sum(candidate =>
                Math.Max(0, candidate.Width - candidate.MinimumWidth));
            var takenFromFixed = Math.Min(remaining, fixedCapacity);
            remaining -= takenFromFixed;

            if (remaining > 0)
            {
                SetDetailPreferredContentWidth(DetailLayoutWidth + remaining);
            }

            column.Width += requested;
            TransferFollowingColumnWidths(followingFixedColumns, takenFromFixed, increase: false);
            return;
        }

        var shrinkRequested = Math.Min(-delta, column.Width - column.MinimumWidth);
        if (shrinkRequested <= 0)
        {
            return;
        }

        var remainingShrink = shrinkRequested;
        var overflow = Math.Max(0, DetailLayoutWidth - DetailContentWidth);
        var removedFromOverflow = Math.Min(remainingShrink, overflow);
        remainingShrink -= removedFromOverflow;

        var givenToName = nameFollows is null ? 0 : remainingShrink;
        remainingShrink -= givenToName;

        var growCapacity = followingFixedColumns.Sum(candidate =>
            Math.Max(0, DetailColumnViewModel.MaximumWidth - candidate.Width));
        var givenToFixed = Math.Min(remainingShrink, growCapacity);
        var applied = removedFromOverflow + givenToName + givenToFixed;
        if (applied <= 0)
        {
            return;
        }

        if (removedFromOverflow > 0)
        {
            SetDetailPreferredContentWidth(DetailLayoutWidth - removedFromOverflow);
        }

        column.Width -= applied;
        TransferFollowingColumnWidths(followingFixedColumns, givenToFixed, increase: true);
    }

    private void SetDetailPreferredContentWidth(double width)
    {
        width = width <= _detailContentWidth + 0.1 ? 0 : width;
        if (Math.Abs(_detailPreferredContentWidth - width) <= 0.1)
        {
            return;
        }

        _detailPreferredContentWidth = width;
        OnPropertyChanged(nameof(DetailLayoutWidth));
        OnPropertyChanged(nameof(DetailHorizontalScrollBarVisibility));
    }

    private static void TransferFollowingColumnWidths(
        IReadOnlyList<DetailColumnViewModel> columns,
        double amount,
        bool increase)
    {
        var remaining = amount;
        foreach (var column in columns)
        {
            var capacity = increase
                ? Math.Max(0, DetailColumnViewModel.MaximumWidth - column.Width)
                : Math.Max(0, column.Width - column.MinimumWidth);
            var change = Math.Min(remaining, capacity);
            if (change <= 0)
            {
                continue;
            }

            column.Width += increase ? change : -change;
            remaining -= change;
            if (remaining <= 0.01)
            {
                break;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colNameWidth = AppSettings.DefaultColNameWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colModifiedWidth = AppSettings.DefaultColModifiedWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colTypeWidth = AppSettings.DefaultColTypeWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colSizeWidth = AppSettings.DefaultColSizeWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colCreatedWidth = AppSettings.DefaultColCreatedWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colLocationWidth = AppSettings.DefaultColLocationWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private bool _showColModified = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private bool _showColType = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private bool _showColSize = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private bool _showColCreated;

    [ObservableProperty]
    private string _selectionModifiedText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowHeight), nameof(ListRowHeight))]
    private bool _isCompactView;

    public double RowHeight => IsCompactView ? 24 : 36;

    public double ListRowHeight => IsCompactView ? 18 : 22;

    private bool _previewEnabled;
    private CancellationTokenSource? _previewCts;

    [ObservableProperty]
    private Bitmap? _previewBitmap;

    [ObservableProperty]
    private Stretch _previewStretch = Stretch.Uniform;

    [ObservableProperty]
    private double _previewDisplayWidth = double.NaN;

    [ObservableProperty]
    private double _previewDisplayHeight = double.NaN;

    [ObservableProperty]
    private string _previewText = "";

    [ObservableProperty]
    private string _previewInfo = "";

    private static readonly string[] ImageExtensions =
        [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".ico"];

    private static readonly string[] ShellImageThumbnailExtensions =
        [".jxl", ".avif", ".heic", ".heif"];

    private static readonly string[] RawThumbnailExtensions =
    [
        ".3fr", ".ari", ".arw", ".bay", ".cap", ".cr2", ".cr3", ".crw", ".dcr", ".dcs",
        ".dng", ".drf", ".eip", ".erf", ".fff", ".gpr", ".iiq", ".k25", ".kdc", ".mef",
        ".mos", ".mrw", ".nef", ".nrw", ".orf", ".pef", ".ptx", ".pxn", ".raf", ".raw",
        ".rw2", ".rwl", ".rwz", ".sr2", ".srf", ".srw", ".x3f",
    ];

    private static readonly string[] TextExtensions =
        [".txt", ".md", ".log", ".json", ".xml", ".yaml", ".yml", ".ini", ".cs", ".js", ".ts", ".py", ".html", ".css", ".csv", ".bat", ".ps1"];

    public void SetPreviewEnabled(bool enabled)
    {
        _previewEnabled = enabled;
        if (IsGalleryView)
        {
            return;
        }

        if (!enabled)
        {
            ClearPreview();
        }
        else if (SelectedEntry is null)
        {
            UpdatePreview();
        }
        else
        {
            UpdatePreviewOrSummary();
        }
    }

    private FileSystemEntry? _autoSelectedEntry;

    private bool _userClearedSelection;

    internal void NoteUserPicked(FileSystemEntry entry)
    {
        if (IsAutoSelected(entry))
        {
            _autoSelectedEntry = null;
        }
    }

    internal void NoteUserClearedSelection() => _userClearedSelection = true;

    partial void OnSelectedEntryChanged(FileSystemEntry? value)
    {
        _autoSelectedEntry = null;
        if (value is not null)
        {
            _userClearedSelection = false;
        }

        NotifyEnhanceState();
        TrimRetainedThumbnails();
        var extension = value is { IsDirectory: false }
            ? Path.GetExtension(value.Name).ToLowerInvariant()
            : "";
        CanRotateSelected = ImageRotationService.CanRotate(extension, value?.Size)
            || VideoPlaybackSession.IsPlayable(extension);

        if (_previewEnabled || IsGalleryView)
        {
            ResetGalleryZoom();
            UpdatePreview();
        }

        if (IsGalleryView)
        {
            UpdateGalleryMetadata();
        }
    }

    public ObservableCollection<GalleryMetadataItem> GalleryMetadata { get; } = new();

    [ObservableProperty]
    private bool _galleryMetadataEmpty;

    private CancellationTokenSource? _metadataCts;

    private async void UpdateGalleryMetadata()
    {
        _metadataCts?.Cancel();
        _metadataCts?.Dispose();
        _metadataCts = null;

        GalleryMetadata.Clear();
        GalleryMetadataEmpty = false;

        var entry = SelectedEntry;
        if (!IsGalleryView || entry is null || entry.IsDirectory)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _metadataCts = cts;
        var path = entry.FullPath;
        List<(string Label, string Value)> items;
        try
        {
            items = await Task.Run(() => ImageMetadataService.Read(path), token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Log($"画像メタ情報の取得に失敗: {ex.Message}", LogLevel.Debug);
            return;
        }

        if (token.IsCancellationRequested || _isDetached || SelectedEntry != entry || !IsGalleryView)
        {
            return;
        }

        foreach (var (label, value) in items)
        {
            GalleryMetadata.Add(new GalleryMetadataItem(label, value));
        }

        GalleryMetadataEmpty = GalleryMetadata.Count == 0;
    }

    private void ClearGalleryMetadata()
    {
        _metadataCts?.Cancel();
        _metadataCts?.Dispose();
        _metadataCts = null;
        GalleryMetadata.Clear();
        GalleryMetadataEmpty = false;
    }

    public void MoveGallerySelection(int delta)
    {
        if (_entries.Count == 0)
        {
            return;
        }

        var current = SelectedEntry is { } sel ? _entries.IndexOf(sel) : -1;
        var next = current < 0
            ? (delta > 0 ? 0 : _entries.Count - 1)
            : Math.Clamp(current + delta, 0, _entries.Count - 1);
        SelectedEntry = _entries[next];
    }

    public const double GalleryZoomMinimum = 0.2;

    public const double GalleryZoomMaximum = 8.0;

    private readonly TranslateTransform _galleryCenter = new();
    private readonly RotateTransform _galleryRotate = new();
    private readonly ScaleTransform _galleryScale = new();
    private readonly TranslateTransform _galleryPan = new();

    private Size _galleryViewport;

    private double _galleryPanX;
    private double _galleryPanY;

    public Transform GalleryImageTransform { get; }

    [ObservableProperty]
    private double _galleryZoom = 1.0;

    partial void OnGalleryZoomChanged(double value)
    {
        var clamped = Math.Clamp(value, GalleryZoomMinimum, GalleryZoomMaximum);
        if (Math.Abs(clamped - value) > double.Epsilon)
        {
            GalleryZoom = clamped;
            return;
        }

        if (clamped <= 1.0)
        {
            _galleryPanX = 0;
            _galleryPanY = 0;
        }

        ApplyGalleryTransform();
        OnPropertyChanged(nameof(IsGalleryZoomed));
        OnPropertyChanged(nameof(GalleryZoomText));
        OnPropertyChanged(nameof(CanResetGalleryView));
        ScheduleGalleryReloadIfModeChanged();
    }

    public string GalleryZoomText => $"{GalleryZoom * 100:0}%";

    public bool CanResetGalleryView
        => Math.Abs(GalleryZoom - 1.0) > 0.005 || GalleryDisplayRotation != 0;

    private double _galleryScaling = 1.0;

    private DispatcherTimer? _viewportReloadTimer;

    public void SetGalleryViewport(Size size, double scaling)
    {
        var scalingChanged = Math.Abs(_galleryScaling - scaling) > 0.001;
        if (_galleryViewport == size && !scalingChanged)
        {
            return;
        }

        var needsReload = scalingChanged
                          || Math.Abs(_galleryViewport.Width - size.Width) >= 1
                          || Math.Abs(_galleryViewport.Height - size.Height) >= 1;

        _galleryViewport = size;
        _galleryScaling = scaling > 0 ? scaling : 1.0;
        ApplyGalleryTransform();

        if (!needsReload || !IsDisplaySizedPreview)
        {
            return;
        }

        _viewportReloadTimer ??= CreateViewportReloadTimer();
        _viewportReloadTimer.Stop();
        _viewportReloadTimer.Start();
    }

    private DispatcherTimer CreateViewportReloadTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            ReloadGalleryPreview();
        };
        return timer;
    }

    private bool IsDisplaySizedPreview
        => IsGalleryView
           && ContrastAdaptiveSharpenService.Enabled
           && _galleryViewport is { Width: >= 1, Height: >= 1 }
           && Math.Abs(GalleryZoom - 1.0) < 0.005;

    private bool _displaySizedPreviewActive;

    private void ApplyPreviewDisplaySize(GalleryImage? image)
    {
        _displaySizedPreviewActive = image is { DisplaySized: true } && IsDisplaySizedPreview;
        if (_displaySizedPreviewActive && image is { } shown)
        {
            PreviewDisplayWidth = shown.Bitmap.PixelSize.Width / _galleryScaling;
            PreviewDisplayHeight = shown.Bitmap.PixelSize.Height / _galleryScaling;
            PreviewStretch = Stretch.Fill;
            return;
        }

        PreviewDisplayWidth = double.NaN;
        PreviewDisplayHeight = double.NaN;
        PreviewStretch = Stretch.Uniform;
    }

    private void ScheduleGalleryReloadIfModeChanged()
    {
        if (IsDisplaySizedPreview != _displaySizedPreviewActive)
        {
            ScheduleGalleryReload();
        }
    }

    private void ScheduleGalleryReload()
    {
        if (!IsGalleryView)
        {
            return;
        }

        _viewportReloadTimer ??= CreateViewportReloadTimer();
        _viewportReloadTimer.Stop();
        _viewportReloadTimer.Start();
    }

    private PixelSize? GalleryDisplayPixelSize(PixelSize source)
    {
        if (!IsDisplaySizedPreview || source.Width < 1 || source.Height < 1)
        {
            return null;
        }

        var fit = Math.Min(_galleryViewport.Width / source.Width, _galleryViewport.Height / source.Height);
        var scale = Math.Min(fit, 1.0) * _galleryScaling;
        var width = (int)Math.Round(source.Width * scale);
        var height = (int)Math.Round(source.Height * scale);
        return width >= 2 && height >= 2 ? new PixelSize(width, height) : null;
    }

    private Bitmap? DecodeGallerySource(string path, CancellationToken token)
    {
        if (!IsShellDecodedImage(Path.GetExtension(path).ToLowerInvariant()))
        {
            var width = !IsDisplaySizedPreview
                ? int.MaxValue
                : (int)Math.Min(int.MaxValue, Math.Max(GalleryDecodeWidth,
                    Math.Ceiling(Math.Max(_galleryViewport.Width, _galleryViewport.Height) * _galleryScaling)));
            return ImageDecodeService.TryDecodeToWidth(path, width, token, fitToPixelLimit: true);
        }

        var shell = ShellThumbnailService.WaitForThumbnail(path, GalleryDecodeWidth, token);
        if (token.IsCancellationRequested)
        {
            shell?.Dispose();
            return null;
        }

        return shell;
    }

    private GalleryImage? DecodeGalleryBitmap(string path, CancellationToken token)
    {
        var bitmap = DecodeGallerySource(path, token);
        if (bitmap is null)
        {
            return null;
        }

        if (!ContrastAdaptiveSharpenService.Enabled)
        {
            return new GalleryImage(GammaAdjustService.Apply(bitmap), DisplaySized: false);
        }

        if (GalleryDisplayPixelSize(bitmap.PixelSize) is not { } size)
        {
            return new GalleryImage(
                GammaAdjustService.Apply(ContrastAdaptiveSharpenService.Apply(bitmap)),
                DisplaySized: false);
        }

        var result = GammaAdjustService.Apply(ContrastAdaptiveSharpenService.ApplyScaled(bitmap, size));
        return new GalleryImage(result, DisplaySized: result.PixelSize == size);
    }

    private void ApplyGalleryTransform()
    {
        var centerX = _galleryViewport.Width / 2;
        var centerY = _galleryViewport.Height / 2;
        var scale = GalleryZoom * RotationFitScale();

        _galleryCenter.X = -centerX;
        _galleryCenter.Y = -centerY;
        _galleryRotate.Angle = GalleryDisplayRotation;
        _galleryScale.ScaleX = scale;
        _galleryScale.ScaleY = scale;
        _galleryPan.X = centerX + _galleryPanX;
        _galleryPan.Y = centerY + _galleryPanY;
    }

    private double RotationFitScale()
    {
        if (GalleryDisplayRotation % 180 == 0)
        {
            return 1.0;
        }

        var source = Video.VideoFrame?.Size ?? PreviewBitmap?.PixelSize;
        return source is { } pixels
            ? RotationFit.QuarterTurnScale(_galleryViewport, new Size(pixels.Width, pixels.Height))
            : 1.0;
    }

    [ObservableProperty]
    private double _galleryDisplayRotation;

    partial void OnGalleryDisplayRotationChanged(double value)
    {
        ApplyGalleryTransform();
        OnPropertyChanged(nameof(CanResetGalleryView));
    }

    public bool IsGalleryZoomed => GalleryZoom > 1.0;

    public void ZoomGalleryBy(double delta)
        => GalleryZoom = Math.Clamp(GalleryZoom + delta, GalleryZoomMinimum, GalleryZoomMaximum);

    public void PanGalleryBy(double deltaX, double deltaY)
    {
        if (!IsGalleryZoomed)
        {
            return;
        }

        _galleryPanX += deltaX;
        _galleryPanY += deltaY;
        ApplyGalleryTransform();
    }

    [RelayCommand]
    public void ResetGalleryZoom()
    {
        _galleryPanX = 0;
        _galleryPanY = 0;
        GalleryDisplayRotation = 0;
        GalleryZoom = 1.0;
        ApplyGalleryTransform();
    }

    [ObservableProperty]
    private bool _canRotateSelected;

    private static readonly TimeSpan RotateTimeout = TimeSpan.FromSeconds(60);

    internal static readonly ConcurrentDictionary<string, byte> RotatingPaths = new(StringComparer.OrdinalIgnoreCase);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RotateSelectedLeft() => RotateSelectedAsync(clockwise: false);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RotateSelectedRight() => RotateSelectedAsync(clockwise: true);

    private async Task RotateSelectedAsync(bool clockwise)
    {
        if (!CanRotateSelected || SelectedEntry is not { IsDirectory: false } entry)
        {
            return;
        }

        if (Video.IsVideoPreview)
        {
            GalleryDisplayRotation = (GalleryDisplayRotation + (clockwise ? 90 : 270)) % 360;
            return;
        }

        var path = entry.FullPath;

        if (!RotatingPaths.TryAdd(path, 0))
        {
            return;
        }

        bool rotated;
        var work = Task.Run(() => ImageRotationService.TryRotate(path, clockwise));
        try
        {
            rotated = await WaitForRotationCompletionAsync(
                work,
                RotateTimeout,
                () => Logger.Log(
                    $"画像の回転に時間がかかっています（ファイルがロックされている可能性）: {path}",
                    LogLevel.Warning));
        }
        finally
        {
            RotatingPaths.TryRemove(path, out _);
        }

        if (_isDetached)
        {
            return;
        }

        if (!rotated)
        {
            SetStatus("Text.Gallery.RotateFailed");
            return;
        }

        if (_prefetched.Remove(path, out var stale))
        {
            stale.Image.Bitmap.Dispose();
        }

        var current = GetImageEntry(path) ?? entry;
        var selected = ReferenceEquals(SelectedEntry, current);
        if (selected)
        {
            ResetGalleryZoom();
        }

        ForgetRetainedThumbnail(current);
        current.InvalidateThumbnail();
        current.DisposeThumbnail();
        if (selected)
        {
            UpdatePreview();
            UpdateGalleryMetadata();
        }

        _ = EnsureThumbnailAsync(current);
    }

    internal static async Task<bool> WaitForRotationCompletionAsync(
        Task<bool> work,
        TimeSpan warningAfter,
        Action delayed)
    {
        if (await Task.WhenAny(work, Task.Delay(warningAfter)) != work)
        {
            delayed();
        }

        return await work;
    }

    private void ClearPreview()
    {
        _previewCts?.Cancel();
        _showingSelectionSummary = false;
        ClearPrefetched();
        Video.Stop();
        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
        PreviewText = "";
        PreviewInfo = "";
    }

    private const int GalleryDecodeWidth = 2560;

    private const int PreviewPaneDecodeWidth = 480;

    private const long PreviewSizeLimit = 64 * 1024 * 1024;

    internal static bool IsShellDecodedImage(string ext)
        => ShellImageThumbnailExtensions.Contains(ext) || RawThumbnailExtensions.Contains(ext);

    internal static bool IsPreviewableImage(FileSystemEntry entry)
    {
        if (entry.IsDirectory)
        {
            return false;
        }

        var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
        return IsShellDecodedImage(ext)
               || (ImageExtensions.Contains(ext) && (entry.Size is < PreviewSizeLimit
                   || (ext == ".png" && entry.Size is <= ImageDecodeService.MaxLargePngBytes)));
    }

    private readonly Dictionary<string, PrefetchedGalleryImage> _prefetched = new(StringComparer.OrdinalIgnoreCase);

    private sealed record PrefetchedGalleryImage(
        GalleryImage Image, DateTime ModifiedUtc, long Length, double Gamma, Size Viewport, double Scaling);

    private bool IsPrefetchedCurrent(PrefetchedGalleryImage prefetched)
        => IsCurrentGamma(prefetched.Gamma)
           && (!prefetched.Image.DisplaySized
               || (prefetched.Viewport == _galleryViewport && Math.Abs(prefetched.Scaling - _galleryScaling) <= 0.001));

    private double _appliedGamma = GammaAdjustService.Neutral;

    private static bool IsCurrentGamma(double gamma) => Math.Abs(gamma - GammaAdjustService.Gamma) < 0.0005;

    private readonly record struct GalleryImage(Bitmap Bitmap, bool DisplaySized);

    private CancellationTokenSource? _prefetchCts;

    private PrefetchedGalleryImage? TakePrefetched(string path)
    {
        if (!IsGalleryView)
        {
            return null;
        }

        if (!_prefetched.Remove(path, out var prefetched))
        {
            return null;
        }

        if (!IsPrefetchedCurrent(prefetched))
        {
            prefetched.Image.Bitmap.Dispose();
            return null;
        }

        return prefetched;
    }

    private GalleryImage? UsePrefetched(PrefetchedGalleryImage? prefetched, string path, CancellationToken token)
    {
        if (prefetched is not null)
        {
            var reused = false;
            try
            {
                var file = new FileInfo(path);
                reused = file.LastWriteTimeUtc == prefetched.ModifiedUtc && file.Length == prefetched.Length;
                if (reused)
                {
                    return prefetched.Image;
                }
            }
            finally
            {
                if (!reused)
                {
                    prefetched.Image.Bitmap.Dispose();
                }
            }
        }

        return token.IsCancellationRequested ? null : DecodeGalleryBitmap(path, token);
    }

    private void ClearPrefetched()
    {
        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        _prefetchCts = null;

        foreach (var prefetched in _prefetched.Values)
        {
            prefetched.Image.Bitmap.Dispose();
        }

        _prefetched.Clear();
    }

    public void ReloadGalleryPreview()
    {
        if (!IsGalleryView)
        {
            return;
        }

        if (Video.IsVideoPreview)
        {
            VideoRenderRevision++;
            ClearPrefetched();
            PrefetchGalleryNeighbors();
            return;
        }

        ClearPrefetched();
        UpdatePreview();
    }

    private void PrefetchGalleryNeighbors()
    {
        if (!IsGalleryView || SelectedEntry is not { } current)
        {
            ClearPrefetched();
            return;
        }

        var index = _entries.IndexOf(current);
        if (index < 0)
        {
            ClearPrefetched();
            return;
        }

        var targets = new List<FileSystemEntry>(2);
        foreach (var offset in new[] { -1, 1 })
        {
            var neighbor = index + offset;
            if (neighbor >= 0 && neighbor < _entries.Count && IsPrefetchable(_entries[neighbor]))
            {
                targets.Add(_entries[neighbor]);
            }
        }

        foreach (var path in _prefetched.Keys.ToList())
        {
            if (!IsPrefetchedCurrent(_prefetched[path])
                || !targets.Any(entry => string.Equals(entry.FullPath, path, StringComparison.OrdinalIgnoreCase)))
            {
                _prefetched[path].Image.Bitmap.Dispose();
                _prefetched.Remove(path);
            }
        }

        var pending = targets.Where(entry => !_prefetched.ContainsKey(entry.FullPath)).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        var previous = _prefetchCts;
        var scope = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _prefetchCts = scope;
        previous?.Cancel();
        previous?.Dispose();

        var token = scope.Token;
        foreach (var entry in pending)
        {
            _ = PrefetchAsync(entry.FullPath, scope, token);
        }
    }

    private static bool IsPrefetchable(FileSystemEntry entry)
        => IsPreviewableImage(entry);

    private async Task PrefetchAsync(string path, CancellationTokenSource scope, CancellationToken token)
    {
        try
        {
            var thumbnails = _thumbnailScope;
            var gamma = GammaAdjustService.Gamma;
            var (viewport, scaling) = (_galleryViewport, _galleryScaling);
            var image = await Task.Run(() =>
                {
                    if (IsAccessDenied(thumbnails, path))
                    {
                        return null;
                    }

                    var file = new FileInfo(path);
                    var (modified, length) = (file.LastWriteTimeUtc, file.Length);
                    if (DecodeGalleryBitmap(path, token) is { } bitmap)
                    {
                        return new PrefetchedGalleryImage(bitmap, modified, length, gamma, viewport, scaling);
                    }

                    _ = IsAccessDeniedAfterFailure(thumbnails, path);
                    return null;
                }, token)
                .ConfigureAwait(false);
            if (image is not { } decoded)
            {
                return;
            }

            Dispatcher.UIThread.Post(
                () =>
                {
                    if (!ReferenceEquals(scope, _prefetchCts) || _prefetched.ContainsKey(path))
                    {
                        decoded.Image.Bitmap.Dispose();
                        return;
                    }

                    _prefetched[path] = decoded;
                },
                DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Log($"ギャラリーの先読みに失敗: {path} ({ex.Message})", LogLevel.Debug);
        }
    }

    public VideoPlayerViewModel Video { get; }

    private static bool RequestMainWindowFrame(Action<TimeSpan> callback)
    {
        var topLevel = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (topLevel is null)
        {
            return false;
        }

        topLevel.RequestAnimationFrame(callback);
        return true;
    }

    [ObservableProperty]
    private bool _isGalleryOverlayVisible;

    [ObservableProperty]
    private int _videoRenderRevision;

    public bool TryHandleVideoArrow(int direction)
    {
        if (!IsGalleryView || !Video.IsVideoPreview || !Video.IsPlaybackReady)
        {
            return false;
        }

        if (Video.IsVideoPlaying)
        {
            Video.SeekVideoBy(direction * VideoPlayerViewModel.SeekStepSeconds);
        }
        else
        {
            Video.StepVideoFrame(direction);
        }

        return true;
    }

    public double GalleryGamma
    {
        get => GammaAdjustService.Gamma;
        set
        {
            var clamped = Math.Clamp(value, GammaAdjustService.Minimum, GammaAdjustService.Maximum);
            if (Math.Abs(clamped - GammaAdjustService.Gamma) < 0.0005)
            {
                return;
            }

            GammaAdjustService.Gamma = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GalleryGammaText));
            OnPropertyChanged(nameof(CanResetGalleryGamma));
            ScheduleGalleryReload();
        }
    }

    public string GalleryGammaText => $"γ {GalleryGamma:0.00}";

    public bool CanResetGalleryGamma => !GammaAdjustService.IsNeutral;

    [RelayCommand]
    private void ResetGalleryGamma() => GalleryGamma = GammaAdjustService.Neutral;

    internal const double GammaKeyStep = 0.05;

    public void AdjustGalleryGamma(int direction)
    {
        if (!IsGalleryView)
        {
            return;
        }

        GalleryGamma += direction * GammaKeyStep;
    }

    public void SuspendGalleryVideo()
    {
        _isForeground = false;
        Video.Stop();
    }

    private bool _isForeground = true;

    public void ResumeGalleryVideo()
    {
        _isForeground = true;
        if (IsGalleryView && PreviewBitmap is not null && !IsCurrentGamma(_appliedGamma))
        {
            ReloadGalleryPreview();
            return;
        }

        if (Video.HasSession || !IsGalleryView || SelectedEntry is not { IsDirectory: false } entry)
        {
            return;
        }

        if (VideoPlaybackSession.IsPlayable(Path.GetExtension(entry.Name).ToLowerInvariant()))
        {
            UpdatePreview();
        }
    }

    private async void UpdatePreview()
    {
        _previewCts?.Cancel();
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        _showingSelectionSummary = false;

        var entry = SelectedEntry;

        var nextIsVideo = _isForeground
            && IsGalleryView
            && entry is { IsDirectory: false }
            && VideoPlaybackSession.IsPlayable(Path.GetExtension(entry.Name).ToLowerInvariant());
        if (!nextIsVideo)
        {
            Video.Stop();
        }

        if (entry is null || entry.IsDirectory)
        {
            ClearPrefetched();
            PreviewBitmap?.Dispose();
            PreviewBitmap = null;
            PreviewText = "";
            if (entry is null)
            {
                ShowPreviewInfo(() => _selection.Count > 1
                    ? LocalizationService.Text("Text.Status.ItemsSelected", _selection.Count)
                    : "");
            }
            else
            {
                ShowPreviewInfo(() => $"{entry.Name}\n" + LocalizationService.Text("Text.Type.FileFolder"));
                _ =LoadFolderPreviewInfoAsync(entry, cts.Token);
            }

            return;
        }

        ShowPreviewInfo(() => $"{entry.Name}\n{entry.TypeText}  {entry.SizeText}\n" + LocalizationService.Text("Text.Tooltip.Modified", entry.ModifiedText));
        var ext = Path.GetExtension(entry.Name).ToLowerInvariant();

        if (IsGalleryView && VideoPlaybackSession.IsPlayable(ext))
        {
            PreviewBitmap?.Dispose();
            PreviewBitmap = null;
            PreviewText = "";
            if (_isForeground)
            {
                Video.Start(entry.FullPath);
            }

            PrefetchGalleryNeighbors();
            return;
        }

        try
        {
            var isShellImage = IsShellDecodedImage(ext);
            if (IsPreviewableImage(entry))
            {
                var displaySized = IsDisplaySizedPreview;
                var prefetched = TakePrefetched(entry.FullPath);
                var gamma = GammaAdjustService.Gamma;
                var image = IsGalleryView
                    ? await Task.Run(
                        () => UsePrefetched(prefetched, entry.FullPath, cts.Token),
                        prefetched is null ? cts.Token : CancellationToken.None)
                    : await Task.Run(
                        () => isShellImage
                            ? ShellThumbnailService.WaitForThumbnail(entry.FullPath, PreviewPaneDecodeWidth, cts.Token)
                            : ImageDecodeService.TryDecodeToWidth(entry.FullPath, PreviewPaneDecodeWidth, cts.Token),
                        cts.Token) is { } plain
                        ? new GalleryImage(plain, DisplaySized: false)
                        : null;
                if (cts.IsCancellationRequested)
                {
                    image?.Bitmap.Dispose();
                    return;
                }

                if (image is { } shown)
                {
                    var bmp = shown.Bitmap;
                    PreviewBitmap?.Dispose();
                    ApplyPreviewDisplaySize(shown);
                    PreviewBitmap = bmp;
                    _appliedGamma = gamma;
                    if (displaySized != IsDisplaySizedPreview)
                    {
                        ScheduleGalleryReload();
                    }

                    PreviewText = "";
                    var dimensions = $"{bmp.PixelSize.Width}×{bmp.PixelSize.Height}";
                    ShowPreviewInfo(() => $"{entry.Name}\n{entry.TypeText}  {entry.SizeText}  {dimensions}\n" + LocalizationService.Text("Text.Tooltip.Modified", entry.ModifiedText));
                    PrefetchGalleryNeighbors();
                    return;
                }

            }

            if (TextExtensions.Contains(ext) && entry.Size is < 512 * 1024)
            {
                var text = await Task.Run(() =>
                {
                    var lines = File.ReadLines(entry.FullPath).Take(300);
                    return string.Join(Environment.NewLine, lines);
                }, cts.Token);
                if (!cts.IsCancellationRequested)
                {
                    PreviewBitmap?.Dispose();
                    PreviewBitmap = null;
                    PreviewText = text;
                }

                return;
            }
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                Logger.LogException($"プレビューを生成できませんでした: {entry.FullPath}", ex);
            }
        }

        if (!ReferenceEquals(cts, _previewCts))
        {
            return;
        }

        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
        PreviewText = "";
    }

    private async Task LoadFolderPreviewInfoAsync(FileSystemEntry entry, CancellationToken token)
    {
        try
        {
            var (count, size, capped) = await Task.Run(() =>
            {
                NetworkAuthenticationError.ThrowIfDenied(entry.FullPath, automatic: true);
                var files = EnumerateFileSizes(entry.FullPath, token);

                long total = 0;
                var n = 0;
                foreach (var fileSize in files)
                {
                    if (token.IsCancellationRequested || n >= 20000)
                    {
                        return (n, total, true);
                    }

                    n++;
                    total += fileSize;
                }

                return (n, total, false);
            }, token);

            if (!token.IsCancellationRequested && SelectedEntry == entry)
            {
                ShowPreviewInfo(() => $"{entry.Name}\n" + LocalizationService.Text("Text.Type.FileFolder") + "\n"
                + LocalizationService.Text("Text.Preview.FolderSummary", $"{count}{(capped ? "+" : "")}", FileSystemEntry.FormatSize(size))
                + (capped ? LocalizationService.Text("Text.Preview.OrMore") : ""));
            }
        }
        catch (Exception ex)
        {
            NetworkAuthenticationError.RecordDenial(entry.FullPath, ex);
            if (ex is not OperationCanceledException)
            {
                Logger.LogException($"フォルダー情報を計算できませんでした: {entry.FullPath}", ex);
            }
        }
    }

    private IDisposable? _watcherSubscription;

    private string? _watcherPath;

    private void SetupWatcher(string path)
    {
        if (_watcherSubscription is not null && WindowsPathIdentity.Instance.Equals(_watcherPath, path))
        {
            return;
        }

        _watcherSubscription?.Dispose();
        _watcherSubscription = null;
        if (_isDetached || path == FileSystemService.ComputerPath)
        {
            return;
        }

        _ = SubscribeWatcherAsync(path, previous: null);
    }

    private async Task SubscribeWatcherAsync(string path, IDisposable? previous)
    {
        var subscription = await Task.Run(() =>
        {
            previous?.Dispose();
            return DirectoryObservationService.Subscribe(path, OnObservedDirectoryChanged);
        });
        if (subscription is null)
        {
            return;
        }

        if (_isDetached || _watcherSubscription is not null || !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            subscription.Dispose();
            return;
        }

        _watcherSubscription = subscription;
        _watcherPath = path;
    }

    private async Task RestartWatcherAsync(string path)
    {
        if (_watcherSubscription is not { } own) return;
        var missed = await Task.Run(() => DirectoryObservationService.Rebuild(own));
        if (missed && _watcherSubscription is not null)
        {
            await CatchUpWithFolderAsync(path);
        }
    }

    private sealed class ArrivalWatch(TabViewModel tab, string? watchedPath) : IDisposable
    {
        private const int EstablishWaitMilliseconds = 200;

        private readonly List<DirectoryChangeBatch> _batches = [];
        private Task<IDisposable?>? _subscription;
        private string? _path;
        private bool _late;
        private bool _committed;
        private bool _closed;

        public void Start(string path)
        {
            if (path == FileSystemService.ComputerPath || WindowsPathIdentity.Instance.Equals(path, watchedPath)) return;
            if (WindowsPathIdentity.Instance.Equals(path, _path)
                && _subscription is { } current && (!current.IsCompleted || current.Result is not null)) return;

            Close();
            _path = path;
            _subscription = null;
            try
            {
                if (!NetworkAuthenticationError.DirectoryExists(path)) return;
            }
            catch (Exception ex) when (NetworkAuthenticationError.RecordDenial(path, ex))
            {
                throw;
            }

            _subscription = Task.Run(() => DirectoryObservationService.Subscribe(path, OnChanged));
            _late = !_subscription.Wait(EstablishWaitMilliseconds);
        }

        private void OnChanged(DirectoryChangeBatch batch)
            => Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                if (_committed) tab.HandleObservedBatch(batch);
                else _batches.Add(batch);
            });

        public bool TryCommit(string path)
        {
            if (_subscription is not { } pending || !WindowsPathIdentity.Instance.Equals(path, _path)
                || (pending.IsCompleted && pending.Result is null)) return false;

            _committed = true;
            tab._watcherSubscription?.Dispose();
            tab._watcherSubscription = null;
            _ = AdoptAsync(pending, path);
            return true;
        }

        private async Task AdoptAsync(Task<IDisposable?> pending, string path)
        {
            if (await pending is not { } subscription) return;
            if (tab._isDetached || tab._watcherSubscription is not null
                || !WindowsPathIdentity.Instance.Equals(path, tab.CurrentPath))
            {
                subscription.Dispose();
                return;
            }

            tab._watcherSubscription = subscription;
            tab._watcherPath = path;
            if (_late) await tab.CatchUpWithFolderAsync(path);
        }

        public DirectoryChangeBatch[] TakeBatches()
        {
            if (!_committed) return [];
            DirectoryChangeBatch[] taken = [.. _batches];
            _batches.Clear();
            return taken;
        }

        private void Close()
            => _subscription?.ContinueWith(
                done => done.Result?.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

        public void Dispose()
        {
            if (_committed) return;
            _closed = true;
            Close();
        }
    }

    private async Task CatchUpWithFolderAsync(string path)
    {
        List<FileSystemEntry> found;
        try
        {
            found = await Task.Run(() => FileSystemService.GetEntries(path, _options), _lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            NetworkAuthenticationError.RecordDenial(path, ex);
            Logger.Log($"監視の張り直し後の列挙に失敗しました: {path}: {ex.GetType().Name}", LogLevel.Warning);
            return;
        }

        if (_isDetached || !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            DisposeEntryImages(found);
            return;
        }

        var foundPaths = found.Select(entry => entry.FullPath).ToHashSet(WindowsPathIdentity.Instance);
        var changes = _allEntries
            .Where(entry => !foundPaths.Contains(entry.FullPath))
            .Select(entry => new DirectoryChange(DirectoryChangeKind.Deleted, entry.FullPath))
            .Concat(found
                .Where(entry => _entryByPath.GetValueOrDefault(entry.FullPath) is not { } shown
                                || !shown.IsSameRowAs(entry)
                                || shown.Size != entry.Size
                                || shown.Modified != entry.Modified
                                || shown.Created != entry.Created
                                || shown.IsHidden != entry.IsHidden)
                .Select(entry => new DirectoryChange(DirectoryChangeKind.Updated, entry.FullPath)))
            .ToList();
        DisposeEntryImages(found);
        if (changes.Count == 0)
        {
            return;
        }

        if (SearchText.Length > 0)
        {
            HasSkippedChanges = true;
            return;
        }

        await ApplyDirectoryChangesAsync(new DirectoryChangeBatch
        {
            LastEventUtc = DateTime.UtcNow,
            NeedsFullReload = false,
            Changes = changes,
        });
    }

    internal DateTime LastListLoadStartUtc { get; private set; }

    internal bool NeedsShellRefreshBackup
        => _watcherSubscription is null && SearchText.Length == 0;

    private void OnObservedDirectoryChanged(DirectoryChangeBatch batch)
    {
        Dispatcher.UIThread.Post(() => HandleObservedBatch(batch));
    }

    private void HandleObservedBatch(DirectoryChangeBatch batch)
    {
        if (_isDetached)
        {
            return;
        }

        if (SearchText.Length > 0)
        {
            HasSkippedChanges = true;
            return;
        }

        if (batch.NeedsFullReload)
        {
            ReloadForExternalChange();
            return;
        }

        _ = ApplyDirectoryChangesAsync(batch);
    }

    internal async Task ApplyDirectoryChangesAsync(DirectoryChangeBatch batch)
    {
        if (_isLoadingEntries)
        {
            _batchesDuringLoad.Add(batch);
        }

        _pendingChangeBatches.Enqueue(batch);
        if (_isApplyingChangeBatches)
        {
            return;
        }

        _isApplyingChangeBatches = true;
        try
        {
            while (_pendingChangeBatches.Count > 0)
            {
                await ApplyDirectoryChangeBatchAsync(_pendingChangeBatches.Dequeue());
            }
        }
        finally
        {
            _isApplyingChangeBatches = false;
        }
    }

    private readonly Queue<DirectoryChangeBatch> _pendingChangeBatches = new();

    private bool _isApplyingChangeBatches;

    private readonly List<DirectoryChangeBatch> _batchesDuringLoad = [];

    internal bool HasSkippedChanges { get; set; }

    private bool _operationReloadPending;

    private bool _changesSkippedBeforeLoad;

    internal async Task ApplyDirectoryChangeBatchAsync(DirectoryChangeBatch batch)
    {
        while (true)
        {
            if (SearchText.Length > 0)
            {
                HasSkippedChanges = true;
                return;
            }

            var path = CurrentPath;
            if (path == FileSystemService.ComputerPath)
            {
                ReloadForExternalChange();
                return;
            }

            var generation = _navigationGeneration;
            var options = _options;
            var icons = CurrentIconState();
            var targets = batch.Changes
                .Where(change => IsDirectChild(path, change.FullPath))
                .ToList();
            if (targets.Count == 0)
            {
                return;
            }

            (List<(DirectoryChange Change, FileSystemEntry? Fresh)> Items, bool Incomplete) resolved;
            try
            {
                resolved = await Task.Run(
                    () =>
                    {
                        var items = ResolveChanges(path, targets, options, out var incomplete);
                        return (items, incomplete);
                    },
                    _lifetimeCts.Token);
            }
            catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is { } code)
            {
                NetworkAuthenticationError.RecordDenial(path, ex);
                Logger.Log($"共有への認証が拒否されたため、フォルダーの変更を反映しませんでした: {path}: code={code}", LogLevel.Warning);
                HasSkippedChanges = true;
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var fresh = resolved.Items.Select(item => item.Fresh).OfType<FileSystemEntry>();
            if (_isDetached || !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
            {
                DisposeEntryImages(fresh);
                return;
            }

            if (SearchText.Length == 0 && generation == _navigationGeneration)
            {
                HasSkippedChanges |= resolved.Incomplete;
                RefreshLoadedState(fresh, icons.Set, icons.LightTheme);
                ApplyResolvedChanges(resolved.Items);
                return;
            }

            DisposeEntryImages(fresh);
        }
    }

    internal static List<(DirectoryChange Change, FileSystemEntry? Fresh)> ResolveChanges(
        string folder, List<DirectoryChange> targets, ShellOptions options, out bool incomplete)
    {
        incomplete = false;
        var resolved = new List<(DirectoryChange Change, FileSystemEntry? Fresh)>(targets.Count);
        try
        {
            NetworkAuthenticationError.ThrowIfDenied(folder, automatic: true);
            foreach (var change in targets)
            {
                var fresh = FileSystemService.TryCreateEntry(change.FullPath, options);
                if (fresh is null)
                {
                    try
                    {
                        _ = NetworkAuthenticationError.ReadAttributes(change.FullPath);
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                    }
                    catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is null)
                    {
                        Logger.Log($"項目の状態を確かめられませんでした: {change.FullPath}: {ex.GetType().Name}", LogLevel.Warning);
                        if (!NetworkAuthenticationError.IsDisconnection(ex)) continue;
                        incomplete = true;
                        break;
                    }
                }

                resolved.Add((change, fresh));
            }

            return resolved;
        }
        catch
        {
            foreach (var (_, fresh) in resolved) fresh?.DisposeWindowsIcon();
            throw;
        }
    }

    private void ApplyResolvedChanges(List<(DirectoryChange Change, FileSystemEntry? Fresh)> resolved)
    {
        var removed = new HashSet<FileSystemEntry>();
        var replacements = new Dictionary<FileSystemEntry, FileSystemEntry>();
        var additions = new List<FileSystemEntry>();
        var changed = false;
        var orderChanged = false;
        var selectionChanged = false;
        FileSystemEntry? changedSelected = null;

        foreach (var (change, fresh) in resolved)
        {
            var existing = _entryByPath.GetValueOrDefault(change.FullPath);
            if (fresh is null)
            {
                if (existing is null || !removed.Add(existing))
                {
                    continue;
                }

                DisposeRetainedThumbnail(existing);
                existing.DisposeWindowsIcon();
                changed = true;
                continue;
            }

            if (existing is null)
            {
                additions.Add(fresh);
                changed = true;
                continue;
            }

            if (!existing.IsSameRowAs(fresh))
            {
                replacements[existing] = fresh;
                DisposeRetainedThumbnail(existing);
                existing.DisposeWindowsIcon();
                changed = true;
                continue;
            }

            var (size, modified, created) = (existing.Size, existing.Modified, existing.Created);
            var contentChanged = existing.UpdateFrom(fresh);
            selectionChanged |= contentChanged && _selection.Contains(existing);
            if (contentChanged && ReferenceEquals(existing, SelectedEntry)) changedSelected = existing;
            var keyChanged = SortKey switch
            {
                SortKeys.Size => size != existing.Size,
                SortKeys.Modified => modified != existing.Modified,
                SortKeys.Created => created != existing.Created,
                _ => false,
            };
            orderChanged |= keyChanged;
            changed |= keyChanged;
            if (!contentChanged)
            {
                continue;
            }

            changed = true;
            existing.InvalidateThumbnail();
            _ = EnsureThumbnailAsync(existing);
        }

        if (!changed)
        {
            return;
        }

        var needsSort = additions.Count > 0 || replacements.Count > 0 || orderChanged;
        if (needsSort || removed.Count > 0)
        {
            var all = new List<FileSystemEntry>(_allEntries.Count - removed.Count + additions.Count);
            foreach (var existing in _allEntries)
            {
                if (removed.Contains(existing))
                {
                    continue;
                }

                all.Add(replacements.GetValueOrDefault(existing) ?? existing);
            }
            all.AddRange(additions);

            SetAllEntries(needsSort ? ApplySort(all).ToList() : all);
        }

        ApplyFilter(keepOperationError: true);
        ReconcileSelectionWithEntries();
        if (selectionChanged) RefreshSelectionTexts();
        RefreshPreviewForChangedContent(changedSelected);
    }

    private void ReconcileSelectionWithEntries()
    {
        if (SelectedEntry is null && _selection.Count == 0) return;

        var alive = new HashSet<FileSystemEntry>(_allEntries);
        if (SelectedEntry is { } anchor && !alive.Contains(anchor))
        {
            SelectedEntry = null;
        }

        if (_selection.Count > 0 && _selection.Exists(e => !alive.Contains(e)))
        {
            SetSelection(_selection.Where(alive.Contains).ToList());
        }
    }

    private static bool IsDirectChild(string parent, string path)
    {
        try
        {
            return Path.GetDirectoryName(path) is { Length: > 0 } directory
                   && WindowsPathIdentity.Instance.Equals(directory, parent);
        }
        catch
        {
            return false;
        }
    }

    private CancellationTokenSource? _searchCts;

    public async Task SearchRecursiveAsync(bool redoAfterOperation = false)
    {
        var query = SearchText.Trim();
        if (_isDetached || query.Length == 0 || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        _operationReloadPending = false;

        _filterDebounceCts?.Cancel();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _searchCts = cts;
        var token = cts.Token;
        var generation = Interlocked.Increment(ref _searchGeneration);
        if (!redoAfterOperation) SetStatus("Text.Search.Searching");
        var statusBefore = (_statusKey, _statusArguments);

        var root = CurrentPath;
        var showExt = _options.ShowExtensions;
        var showHidden = _options.ShowHidden;
        var searchIconSet = _options.IconSet;
        var useMaterialIcons = searchIconSet == FileIconSet.Material;
        var preferLight = useMaterialIcons && MaterialIconService.IsLightTheme();

        var run = RecursiveSearchWalker.Start(
            root,
            query,
            showHidden,
            (ref SysEntry e) =>
            {
                var name = e.FileName.ToString();
                var isDir = e.IsDirectory;
                var fullPath = e.ToFullPath();
                return new FileSystemEntry
                {
                    Name = name,
                    DisplayName = isDir
                        ? ShellDisplayService.GetFolderDisplayName(fullPath, name, e.Attributes)
                        : !showExt && Path.GetFileNameWithoutExtension(name) is { Length: > 0 } stem ? stem : name,
                    FullPath = fullPath,
                    IsDirectory = isDir,
                    Size = isDir ? null : e.Length,
                    Modified = e.LastWriteTimeUtc.LocalDateTime,
                    Created = e.CreationTimeUtc.LocalDateTime,
                    IsHidden = (e.Attributes & FileAttributes.Hidden) != 0,
                    Location = e.Directory.ToString(),
                    MaterialIconKey = useMaterialIcons
                        ? MaterialIconService.ResolveIconKey(name, isDir, preferLight)
                        : "",
                };
            },
            workerCount: null,
            token);

        var shown = new List<FileSystemEntry>();
        var pending = new List<FileSystemEntry>();
        var started = false;
        var truncated = false;

        bool IsCurrent()
            => !cts.IsCancellationRequested && !_isDetached && generation == _searchGeneration
               && string.Equals(root, CurrentPath, StringComparison.OrdinalIgnoreCase)
               && string.Equals(query, SearchText.Trim(), StringComparison.Ordinal);

        bool HoldsPartialResults() => redoAfterOperation && !started && HasSelection;

        void Flush()
        {
            if (!started)
            {
                started = true;
                if (UsesThumbnails) ResetThumbnailScope();
                ClearSearchEntries();
                IsSearchResults = true;
            }

            RefreshLoadedState(pending, searchIconSet, preferLight);
            AlignFolderCase(pending, CurrentPath);
            foreach (var entry in pending)
            {
                _searchEntryByPath[entry.FullPath] = entry;
            }

            shown.AddRange(pending);
            pending.Clear();
            ReplaceEntries(ApplySort(shown));
        }

        try
        {
            var reader = run.Results;
            var lastFlush = Stopwatch.GetTimestamp();
            while (true)
            {
                var canRead = reader.WaitToReadAsync(token).AsTask();
                if (!HoldsPartialResults() && pending.Count > 0 && !canRead.IsCompleted
                    && await Task.WhenAny(canRead, Task.Delay(SearchFlushIntervalMs, token)) != canRead)
                {
                    if (!IsCurrent())
                    {
                        cts.Cancel();
                        return;
                    }

                    if (!HoldsPartialResults())
                    {
                        Flush();
                        lastFlush = Stopwatch.GetTimestamp();
                    }
                }

                if (!await canRead)
                {
                    break;
                }

                var holdsPartialResults = HoldsPartialResults();
                while ((holdsPartialResults || pending.Count < SearchBatchSize) && reader.TryRead(out var item))
                {
                    pending.Add(item);
                }

                if (!IsCurrent())
                {
                    cts.Cancel();
                    return;
                }

                if (holdsPartialResults) continue;

                if (!started
                    || pending.Count >= SearchBatchSize
                    || Stopwatch.GetElapsedTime(lastFlush).TotalMilliseconds >= SearchFlushIntervalMs)
                {
                    Flush();
                    lastFlush = Stopwatch.GetTimestamp();
                }
            }

            truncated = await run.Completion;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            cts.Cancel();
            NetworkAuthenticationError.RecordDenial(root, ex);
            Logger.LogException($"再帰検索に失敗しました: {root}", ex);
            if (!_isDetached && generation == _searchGeneration)
            {
                SetStatus("Text.Search.Failed", ex.Message);
            }

            return;
        }

        if (!IsCurrent())
        {
            return;
        }

        Flush();
        if (redoAfterOperation && (_statusKey == "Text.Nav.OpenFailed" || statusBefore != (_statusKey, _statusArguments))) return;
        SetStatus(truncated ? "Text.Search.Truncated" : "Text.Search.Found", shown.Count);
    }

    private const int SearchBatchSize = 128;

    private const int SearchFlushIntervalMs = 60;

    private ThumbnailScope? _thumbnailScope;
    private const long ThumbnailRetentionBudgetBytes = 128L * 1024 * 1024;
    private long _thumbnailRetainedBytes;
    private readonly LinkedList<FileSystemEntry> _thumbnailRecency = new();
    private readonly Dictionary<FileSystemEntry, (long Bytes, LinkedListNode<FileSystemEntry> Node)> _thumbnailRetention = new();
    private readonly Dictionary<object, FileSystemEntry> _thumbnailViewportOwners = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<FileSystemEntry, int> _thumbnailVisibleEntries = new();
    private bool _thumbnailTrimPending;

    public event EventHandler? ThumbnailViewportResetRequested;

    public void SetThumbnailViewport(object owner, FileSystemEntry? entry, bool visible)
    {
        if (_isDetached || !visible || entry is null || !ReferenceEquals(GetImageEntry(entry.FullPath), entry))
        {
            ClearThumbnailViewport(owner);
            return;
        }

        if (_thumbnailViewportOwners.TryGetValue(owner, out var previous) && ReferenceEquals(previous, entry))
        {
            TouchRetainedThumbnail(entry);
            return;
        }

        RemoveThumbnailViewportOwner(owner);
        _thumbnailViewportOwners[owner] = entry;
        _thumbnailVisibleEntries[entry] = _thumbnailVisibleEntries.TryGetValue(entry, out var count) ? count + 1 : 1;
        TouchRetainedThumbnail(entry);
        RequestThumbnailTrim();
    }

    public void ClearThumbnailViewport(object owner)
    {
        RemoveThumbnailViewportOwner(owner);
        RequestThumbnailTrim();
    }

    private void RemoveThumbnailViewportOwner(object owner)
    {
        if (!_thumbnailViewportOwners.Remove(owner, out var previous)) return;

        var count = _thumbnailVisibleEntries[previous];
        if (count == 1)
            _thumbnailVisibleEntries.TryRemove(previous, out _);
        else
            _thumbnailVisibleEntries[previous] = count - 1;
    }

    private void RetryDeniedImages(string path)
    {
        var thumbnails = _thumbnailScope?.Denied.Covers(path) == true;
        var icons = _windowsIconScope?.Denied.Covers(path) == true;
        if (!thumbnails && !icons) return;

        if (icons)
        {
            _windowsIconScope?.Cancel();
            _windowsIconScope = null;
        }

        if (thumbnails) ResetThumbnailScope();
        else ResetThumbnailViewports();
    }

    private void ResetThumbnailViewports()
    {
        _thumbnailViewportOwners.Clear();
        _thumbnailVisibleEntries.Clear();
        if (!_isDetached) ThumbnailViewportResetRequested?.Invoke(this, EventArgs.Empty);
        RequestThumbnailTrim();
    }

    private void RequestThumbnailTrim()
    {
        if (_thumbnailTrimPending || _isDetached) return;
        _thumbnailTrimPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _thumbnailTrimPending = false;
            TrimRetainedThumbnails();
        }, DispatcherPriority.Background);
    }

    private void TouchRetainedThumbnail(FileSystemEntry entry)
    {
        if (!_thumbnailRetention.TryGetValue(entry, out var retained)) return;
        _thumbnailRecency.Remove(retained.Node);
        _thumbnailRecency.AddLast(retained.Node);
    }

    private void ForgetRetainedThumbnail(FileSystemEntry entry)
    {
        if (!_thumbnailRetention.Remove(entry, out var retained)) return;
        _thumbnailRecency.Remove(retained.Node);
        _thumbnailRetainedBytes -= retained.Bytes;
    }

    private void RetainThumbnail(FileSystemEntry entry, Bitmap bitmap)
    {
        ForgetRetainedThumbnail(entry);
        var pixels = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height;
        var bytes = Math.Min(pixels, long.MaxValue / 4) * 4;
        _thumbnailRetention[entry] = (bytes, _thumbnailRecency.AddLast(entry));
        _thumbnailRetainedBytes += bytes;
        TrimRetainedThumbnails();
    }

    private void TrimRetainedThumbnails()
    {
        if (_thumbnailRetainedBytes <= ThumbnailRetentionBudgetBytes) return;
        var protectedEntries = new HashSet<FileSystemEntry>(_selection);
        if (SelectedEntry is { } selected) protectedEntries.Add(selected);
        for (var node = _thumbnailRecency.First; node is not null && _thumbnailRetainedBytes > ThumbnailRetentionBudgetBytes;)
        {
            var next = node.Next;
            var entry = node.Value;
            if (!_thumbnailVisibleEntries.ContainsKey(entry) && !protectedEntries.Contains(entry))
            {
                ForgetRetainedThumbnail(entry);
                entry.DisposeThumbnail();
            }
            node = next;
        }
    }

    private void DisposeRetainedThumbnail(FileSystemEntry entry)
    {
        ForgetRetainedThumbnail(entry);
        entry.DisposeThumbnail();
        if (_thumbnailVisibleEntries.ContainsKey(entry)) RemoveViewportOwnersOf(entry);
    }

    private void RemoveViewportOwnersOf(FileSystemEntry entry)
    {
        foreach (var owner in _thumbnailViewportOwners.Where(pair => ReferenceEquals(pair.Value, entry)).Select(pair => pair.Key).ToArray())
            RemoveThumbnailViewportOwner(owner);
    }

    private const int ThumbnailPixelSize = 320;
    private const int ThumbnailPreviewPixelSize = 96;
    private const int WindowsIconPixelSize = 256;
    private ThumbnailScope? _windowsIconScope;

    private sealed class ThumbnailScope
    {
        private readonly CancellationTokenSource _cts;

        public ThumbnailScope(CancellationToken lifetime)
            => _cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);

        public CancellationToken Token => _cts.Token;

        public SemaphoreSlim Gate { get; } = new(4, 4);

        public ConcurrentDictionary<string, byte> Loading { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<int, Bitmap> SharedIcons { get; } = [];

        public DeniedShares Denied { get; } = new();

        public void Cancel()
        {
            _cts.Cancel();
            _cts.Dispose();
        }
    }

    private void ResetThumbnailScope()
    {
        var previous = _thumbnailScope;
        _thumbnailScope = new ThumbnailScope(_lifetimeCts.Token);
        previous?.Cancel();
        ResetThumbnailViewports();
    }

    private void CancelThumbnailScope()
    {
        _thumbnailScope?.Cancel();
        _thumbnailScope = null;
        ResetThumbnailViewports();
    }

    partial void OnViewModeChanged(ViewMode value)
    {
        NotifyEnhanceState();
        if (_selection.Count > 1)
        {
            SelectionRestoreRequested?.Invoke(this, _selection.ToList());
        }

        IconSize = value switch
        {
            ViewMode.ExtraLargeIcons => 96,
            ViewMode.LargeIcons => 56,
            ViewMode.MediumIcons => 32,
            _ => IconSize,
        };

        if (UsesThumbnails)
        {
            ResetThumbnailScope();
        }
        else
        {
            CancelThumbnailScope();
        }

        HandleGalleryTransition();
        SaveFolderViewSettings();
    }

    partial void OnIconSizeChanged(double value)
    {
        SaveFolderViewSettings();
    }

    private bool _wasGalleryView;

    private void HandleGalleryTransition()
    {
        if (IsGalleryView == _wasGalleryView)
        {
            return;
        }

        _wasGalleryView = IsGalleryView;
        ResetGalleryZoom();
        GalleryTransitioned?.Invoke(this, IsGalleryView);
        if (IsGalleryView)
        {
            SelectFirstForGallery();
            UpdatePreview();
            UpdateGalleryMetadata();
        }
        else if (_previewEnabled)
        {
            UpdatePreviewOrSummary();
            ClearGalleryMetadata();
        }
        else
        {
            ClearPreview();
            ClearGalleryMetadata();
        }
    }

    partial void OnSortKeyChanged(string value)
        => SaveFolderViewSettings();

    partial void OnSortAscendingFlagChanged(bool value)
        => SaveFolderViewSettings();

    partial void OnColNameWidthChanged(double value) => SaveFolderViewSettings();

    partial void OnColModifiedWidthChanged(double value) => SaveFolderViewSettings();

    partial void OnColCreatedWidthChanged(double value) => SaveFolderViewSettings();

    partial void OnColTypeWidthChanged(double value) => SaveFolderViewSettings();

    partial void OnColSizeWidthChanged(double value) => SaveFolderViewSettings();

    partial void OnColLocationWidthChanged(double value) => SaveFolderViewSettings();

    public async Task EnsureThumbnailAsync(FileSystemEntry entry)
    {
        TouchRetainedThumbnail(entry);
        if (!UsesThumbnails || _isDetached || entry.IsDirectory || entry.IsThumbnailFinal
            || !_thumbnailVisibleEntries.ContainsKey(entry)
            || !ReferenceEquals(GetImageEntry(entry.FullPath), entry)
            || _thumbnailScope is not { } scope)
        {
            return;
        }

        var extension = Path.GetExtension(entry.Name).ToLowerInvariant();
        var isImage = ImageExtensions.Contains(extension);
        var isPdf = extension == ".pdf";
        var useShellThumbnail = VideoPlaybackSession.IsPlayable(extension)
            || RawThumbnailExtensions.Contains(extension)
            || ShellImageThumbnailExtensions.Contains(extension);
        if ((!isImage && !isPdf && !useShellThumbnail)
            || (isImage && entry.Size is null or > 32 * 1024 * 1024)
            || (isPdf && entry.Size is null or > PdfThumbnailService.MaxFileBytes)
            || !scope.Loading.TryAdd(entry.FullPath, 0))
        {
            return;
        }

        var token = scope.Token;
        var version = entry.ThumbnailVersion;
        var skippedOutsideViewport = false;
        var finalQueued = false;
        var shellPending = false;
        void RequireAccess()
        {
            if (IsAccessDenied(scope, entry.FullPath)) throw new OperationCanceledException();
        }
        void RequireVisible()
        {
            if (!_thumbnailVisibleEntries.ContainsKey(entry))
            {
                skippedOutsideViewport = true;
                throw new OperationCanceledException();
            }

            RequireAccess();
        }
        Task<Bitmap?> LoadShellThumbnailAsync(int size) => LoadThumbnailAsync(scope, token, () =>
        {
            RequireVisible();
            return ShellThumbnailService.TryGetThumbnail(entry.FullPath, size, out shellPending);
        });
        async Task<Bitmap?> WaitForShellThumbnailAsync(int size)
        {
            for (var attempt = 0; ; attempt++)
            {
                var bitmap = await LoadShellThumbnailAsync(size).ConfigureAwait(false);
                if (!shellPending || ShellThumbnailService.GetPendingThumbnailRetryDelay(attempt) is not { } delay)
                {
                    return bitmap;
                }

                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
        try
        {
            if (!useShellThumbnail)
            {
                useShellThumbnail = await Task.Run(() =>
                    {
                        RequireAccess();
                        return ShellThumbnailService.IsCloudOnly(entry.FullPath);
                    }, token)
                    .ConfigureAwait(false);
            }

            if ((!isPdf || useShellThumbnail) && entry.Thumbnail is null)
            {
                var preview = await LoadShellThumbnailAsync(ThumbnailPreviewPixelSize).ConfigureAwait(false);
                PostThumbnail(entry, preview, token, isFinal: false);
            }

            var full = useShellThumbnail
                ? await WaitForShellThumbnailAsync(ThumbnailPixelSize).ConfigureAwait(false)
                : await LoadThumbnailAsync(scope, token, () =>
                {
                    RequireVisible();
                    if (isPdf)
                    {
                        return PdfThumbnailService.TryGetThumbnail(entry.FullPath, ThumbnailPixelSize);
                    }

                    return ImageDecodeService.TryDecodeToWidth(entry.FullPath, ThumbnailPixelSize, token);
                }).ConfigureAwait(false);
            if (full is null && shellPending)
            {
                if (!useShellThumbnail)
                {
                    full = await WaitForShellThumbnailAsync(ThumbnailPreviewPixelSize).ConfigureAwait(false);
                }

                if (full is null && shellPending)
                {
                    return;
                }
            }

            if (full is null && await Task.Run(() => IsAccessDeniedAfterFailure(scope, entry.FullPath), token).ConfigureAwait(false))
            {
                return;
            }

            PostThumbnail(entry, full, token, isFinal: true, completedScope: scope, version);
            finalQueued = true;
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Logger.LogException($"サムネイルを読み込めませんでした: {entry.FullPath}", ex);
        }
        finally
        {
            if (!finalQueued) Dispatcher.UIThread.Post(() =>
            {
                scope.Loading.TryRemove(entry.FullPath, out _);
                if ((skippedOutsideViewport || entry.ThumbnailVersion != version) && ReferenceEquals(scope, _thumbnailScope) && !token.IsCancellationRequested
                    && GetImageEntry(entry.FullPath) is { } current && _thumbnailVisibleEntries.ContainsKey(current))
                    _ = EnsureThumbnailAsync(current);
            }, DispatcherPriority.Background);
        }
    }

    private static async Task<Bitmap?> LoadThumbnailAsync(
        ThumbnailScope scope,
        CancellationToken token,
        Func<Bitmap?> load)
    {
        await scope.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return load();
            }, token).ConfigureAwait(false);
        }
        finally
        {
            scope.Gate.Release();
        }
    }

    private static bool IsAccessDenied(ThumbnailScope? scope, string path)
        => NetworkAuthenticationError.IsItemDenied(path, scope?.Denied);

    private static bool IsAccessDeniedAfterFailure(ThumbnailScope? scope, string path)
        => NetworkAuthenticationError.IsItemDeniedAfterFailure(path, scope?.Denied);

    private void PostThumbnail(FileSystemEntry entry, Bitmap? bitmap, CancellationToken token, bool isFinal,
        ThumbnailScope? completedScope = null, int version = 0)
        => Dispatcher.UIThread.Post(() =>
        {
            FileSystemEntry? outdated = null;
            try
            {
                if (isFinal && entry.ThumbnailVersion != version && !token.IsCancellationRequested
                    && ReferenceEquals(GetImageEntry(entry.FullPath), entry))
                {
                    outdated = entry;
                    bitmap?.Dispose();
                }
                else
                {
                    PublishThumbnail(entry, bitmap, token, isFinal);
                }
            }
            finally
            {
                completedScope?.Loading.TryRemove(entry.FullPath, out _);
            }

            if (outdated is not null) _ = EnsureThumbnailAsync(outdated);
        }, DispatcherPriority.Background);

    private void PublishThumbnail(FileSystemEntry entry, Bitmap? bitmap, CancellationToken token, bool isFinal)
    {
        var target = token.IsCancellationRequested || _isDetached || !UsesThumbnails
            ? null
            : GetImageEntry(entry.FullPath);
        if (target is null || target.IsThumbnailFinal)
        {
            bitmap?.Dispose();
            return;
        }

        if (bitmap is not null)
        {
            target.SetThumbnail(bitmap, isFinal);
            RetainThumbnail(target, bitmap);
        }
        else if (isFinal && _thumbnailVisibleEntries.ContainsKey(target))
        {
            target.MarkThumbnailFinal();
        }
    }

    [RelayCommand]
    private void ToggleCompactView() => IsCompactView = !IsCompactView;

    private List<FileSystemEntry> _allEntries = new();

    private Dictionary<string, FileSystemEntry> _entryByPath = new(WindowsPathIdentity.Instance);

    private readonly Dictionary<string, FileSystemEntry> _searchEntryByPath = new(WindowsPathIdentity.Instance);

    private FileSystemEntry? GetImageEntry(string path)
        => (IsSearchResults ? _searchEntryByPath : _entryByPath).GetValueOrDefault(path);

    private void ClearSearchEntries()
    {
        DisposeEntryImages(_searchEntryByPath.Values);
        _searchEntryByPath.Clear();
    }

    private void SetAllEntries(List<FileSystemEntry> entries)
    {
        _allEntries = entries;
        var map = new Dictionary<string, FileSystemEntry>(entries.Count, WindowsPathIdentity.Instance);
        foreach (var entry in entries)
        {
            map[entry.FullPath] = entry;
        }
        _entryByPath = map;
        UpdateLastBreadcrumbSubfolders();
    }

    private void UpdateLastBreadcrumbSubfolders()
    {
        if (Breadcrumbs.Count > 0)
        {
            Breadcrumbs[^1].HasSubfolders = _allEntries.Exists(entry => entry.IsDirectory);
        }
    }

    private bool _isLoadingEntries = true;

    private bool _lastListLoadFailed;

    private bool _hasLoadedEntries;

    private bool IsLoadingAnotherFolder
        => _isLoadingEntries && _loadingPath is not null
           && !WindowsPathIdentity.Instance.Equals(_loadingPath, CurrentPath);

    public bool HasNoEntries
        => _allEntries.Count == 0
           && !_isLoadingEntries
           && !_lastListLoadFailed
           && SearchText.Trim().Length == 0;

    public bool IsListLoadFailed => _lastListLoadFailed;

    private void SetListLoadState(bool loading, bool failed)
    {
        _isLoadingEntries = loading;
        _lastListLoadFailed = failed;
        OnPropertyChanged(nameof(IsListLoadFailed));
        OnPropertyChanged(nameof(HasNoEntries));
        OnPropertyChanged(nameof(CanCreateNew));
        NotifySelectionCommandsChanged();
        RunGalleryMlCommand.NotifyCanExecuteChanged();
        PasteCommand.NotifyCanExecuteChanged();
    }

    private void NotifySelectionCommandsChanged()
    {
        CutCommand.NotifyCanExecuteChanged();
        CopyCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        EnhanceSelectionCommand.NotifyCanExecuteChanged();
        DeletePermanentCommand.NotifyCanExecuteChanged();
        RenameCommand.NotifyCanExecuteChanged();
    }

    private void CancelSelectionSizeWalk()
    {
        _selectionSizeCts?.Cancel();
        _selectionSizeCts?.Dispose();
        _selectionSizeCts = null;
    }

    private static string ToPathText(string path)
        => path == FileSystemService.ComputerPath ? "PC" : path;

    private void ClearEntriesForUnavailablePath()
    {
        ClearSearchEntries();
        IsSearchResults = false;
        DisposeEntryImages(_allEntries);
        SelectedEntry = null;
        if (_selection.Count > 0)
        {
            SetSelection([]);
        }

        SetAllEntries([]);
        ReplaceEntries([]);
    }

    private string SortGlyph(string key)
        => SortKey == key ? (SortAscendingFlag ? "\uE70E" : "\uE70D") : "";

    public string NameSortGlyph => SortGlyph(SortKeys.Name);
    public string ModifiedSortGlyph => SortGlyph(SortKeys.Modified);
    public string TypeSortGlyph => SortGlyph(SortKeys.Type);
    public string SizeSortGlyph => SortGlyph(SortKeys.Size);
    public string CreatedSortGlyph => SortGlyph(SortKeys.Created);
    public string LocationSortGlyph => SortGlyph(SortKeys.Location);

    public bool IsSortByName => SortKey == SortKeys.Name;
    public bool IsSortByModified => SortKey == SortKeys.Modified;
    public bool IsSortByCreated => SortKey == SortKeys.Created;
    public bool IsSortByType => SortKey == SortKeys.Type;
    public bool IsSortBySize => SortKey == SortKeys.Size;
    public bool IsSortByLocation => SortKey == SortKeys.Location;
    public bool IsSortAscending => SortAscendingFlag;
    public bool IsSortDescending => !SortAscendingFlag;

    private string _currentPath = FileSystemService.ComputerPath;

    public string CurrentPath
    {
        get => _currentPath;
        private set
        {
            if (SetProperty(ref _currentPath, value))
            {
                OnPropertyChanged(nameof(IsComputerRoot));
                OnPropertyChanged(nameof(CanChangeViewMode));
                OnPropertyChanged(nameof(CanCopyPath));
                OnPropertyChanged(nameof(CanCopyFolderPath));
            }
        }
    }

    public bool IsComputerRoot => CurrentPath == FileSystemService.ComputerPath;

    public bool CanChangeViewMode => !IsComputerRoot && !IsSettingsTab;

    private readonly FileEntryCollection _entries = new();

    public FileEntryCollection Entries => _entries;

    private int _entriesRevision;

    internal int EntriesVersion { get; private set; }

    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; } = new();

    public bool IsDetailsView => ViewMode == ViewMode.Details;

    public bool IsListView => ViewMode is ViewMode.List or ViewMode.SmallIcons;

    public bool IsIconsView => ViewMode is ViewMode.ExtraLargeIcons or ViewMode.LargeIcons or ViewMode.MediumIcons;

    public bool IsTilesView => ViewMode == ViewMode.Tiles;

    public bool UsesThumbnails => IsIconsView || IsTilesView || IsGalleryView;

    public Avalonia.Layout.Orientation ListOrientation
        => ViewMode == ViewMode.SmallIcons
            ? Avalonia.Layout.Orientation.Horizontal
            : Avalonia.Layout.Orientation.Vertical;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IconFontSize), nameof(IconItemWidth), nameof(IconCellWidth), nameof(IconCellHeight))]
    private double _iconSize = 28;

    public double IconFontSize => IconSize;

    public bool IsGalleryView => ViewMode == ViewMode.Gallery;

    public double IconItemWidth => Math.Max(96, IconSize * 1.7);

    public double IconCellWidth => IconItemWidth + 20;

    public double IconCellHeight => IconSize + 50;

    public bool IsViewExtraLarge => ViewMode == ViewMode.ExtraLargeIcons;
    public bool IsViewLarge => ViewMode == ViewMode.LargeIcons;
    public bool IsViewMedium => ViewMode == ViewMode.MediumIcons;
    public bool IsViewSmall => ViewMode == ViewMode.SmallIcons;
    public bool IsViewList => ViewMode == ViewMode.List;
    public bool IsViewDetails => ViewMode == ViewMode.Details;
    public bool IsViewTiles => ViewMode == ViewMode.Tiles;
    public bool IsViewGallery => ViewMode == ViewMode.Gallery;

    public bool ShowHidden => _options.ShowHidden;

    public bool ShowExtensions => _options.ShowExtensions;

    public bool IsSettingsTab { get; }

    public bool IsNormalTab => !IsSettingsTab;

    public IReadOnlyList<string> BackHistory => _back.ToArray();

    public IReadOnlyList<string> ForwardHistory => _forward.ToArray();

    internal void RestoreNavigationHistory(IReadOnlyList<string> back, IReadOnlyList<string> forward)
    {
        _back.Clear();
        for (var i = back.Count - 1; i >= 0; i--)
        {
            _back.Push(back[i]);
        }

        _forward.Clear();
        for (var i = forward.Count - 1; i >= 0; i--)
        {
            _forward.Push(forward[i]);
        }

        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    public void GoHistorySteps(int steps, bool back)
        => _ = NavigateHistoryAsync(steps, back);

    public TabViewModel(string initialPath, ShellOptions options, bool isSettingsTab = false)
        : this(initialPath, options, folderViewSettings: null, initialViewSettings: null, isSettingsTab)
    {
    }

    public async Task EnsureWindowsIconAsync(FileSystemEntry entry)
    {
        if (_options.IconSet != FileIconSet.Windows || _isDetached || entry.WindowsIcon is not null
            || !ReferenceEquals(GetImageEntry(entry.FullPath), entry))
        {
            return;
        }

        var scope = _windowsIconScope ??= new ThumbnailScope(_lifetimeCts.Token);
        if (!scope.Loading.TryAdd(entry.FullPath, 0)) return;
        var token = scope.Token;
        try
        {
            var isShared = false;
            var bitmap = await LoadThumbnailAsync(
                scope,
                token,
                () =>
                {
                    if (IsAccessDenied(scope, entry.FullPath)) return null;
                    var icon = ShellThumbnailService.TryGetIcon(
                        entry.FullPath, WindowsIconPixelSize, scope.SharedIcons, out isShared,
                        isDirectory: entry.IsDirectory || entry.IsDrive);
                    if (icon is null) _ = IsAccessDeniedAfterFailure(scope, entry.FullPath);
                    return icon;
                }).ConfigureAwait(false);
            Dispatcher.UIThread.Post(
                () => PublishWindowsIcon(entry, bitmap, isShared, token),
                DispatcherPriority.Background);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.LogException($"Windows標準アイコンを読み込めませんでした: {entry.FullPath}", ex);
        }
        finally
        {
            scope.Loading.TryRemove(entry.FullPath, out _);
        }
    }

    private void PublishWindowsIcon(FileSystemEntry entry, Bitmap? bitmap, bool isShared, CancellationToken token)
    {
        var target = bitmap is null || token.IsCancellationRequested || _isDetached || _options.IconSet != FileIconSet.Windows
            ? null
            : GetImageEntry(entry.FullPath);
        if (bitmap is not null && target is { WindowsIcon: null })
        {
            target.SetWindowsIcon(bitmap, isShared);
        }
        else if (!isShared)
        {
            bitmap?.Dispose();
        }
    }

    private static string FallbackTitle(string path)
        => path == FileSystemService.ComputerPath
            ? "PC"
            : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } name
                ? name
                : path;

    private (FileIconSet Set, bool LightTheme) CurrentIconState()
    {
        var set = _options.IconSet;
        return (set, set == FileIconSet.Material && MaterialIconService.IsLightTheme());
    }

    internal void RefreshLoadedState(IEnumerable<FileSystemEntry> entries, FileIconSet loadedIconSet, bool loadedLightTheme)
    {
        var (set, light) = CurrentIconState();
        var staleIcons = set != loadedIconSet || light != loadedLightTheme;
        foreach (var entry in entries)
        {
            entry.IsCut = ClipboardFileService.IsCutPath(entry.FullPath);
            if (staleIcons) entry.UpdateMaterialIconKey(set == FileIconSet.Material, light);
        }
    }

    internal void RefreshThemeIcons()
    {
        if (_options.IconSet != FileIconSet.Material) return;
        _tabIconSet = null;
        RefreshTabIcon();
        var preferLight = MaterialIconService.IsLightTheme();
        foreach (var entry in _allEntries.Concat(Entries).Distinct())
        {
            entry.UpdateMaterialIconKey(true, preferLight);
        }
    }

    private void RefreshTabIcon()
    {
        var path = CurrentPath;
        var iconSet = _options.IconSet;
        if (_tabIconSet == iconSet
            && _tabIconPath is not null
            && WindowsPathIdentity.Instance.Equals(_tabIconPath, path))
        {
            return;
        }

        _tabIconPath = path;
        _tabIconSet = iconSet;
        var generation = Interlocked.Increment(ref _tabIconGeneration);

        if (IsSettingsTab)
        {
            SetTabIcon("⚙", null, ownsImage: false);
            return;
        }

        if (path == FileSystemService.ComputerPath)
        {
            SetTabIcon("🖥", null, ownsImage: false);
            return;
        }

        var name = FallbackTitle(path);
        var icon = FileSystemEntry.ResolveEmojiIcon(name, isDirectory: true);
        if (iconSet == FileIconSet.Material)
        {
            var key = MaterialIconService.ResolveIconKey(name, isDirectory: true, MaterialIconService.IsLightTheme());
            SetTabIcon(icon, key.Length > 0 ? MaterialIconService.GetImage(key) : null, ownsImage: false);
            return;
        }

        SetTabIcon(icon, null, ownsImage: false);
        if (iconSet == FileIconSet.Windows)
        {
            _ = LoadWindowsTabIconAsync(path, icon, generation);
        }
    }

    private async Task LoadWindowsTabIconAsync(string path, string fallbackIcon, long generation)
    {
        var token = _lifetimeCts.Token;
        try
        {
            var denied = false;
            var bitmap = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                denied = IsAccessDenied(null, path);
                if (denied) return null;
                var icon = ShellThumbnailService.TryGetIcon(path, WindowsIconPixelSize);
                if (icon is null) denied = IsAccessDeniedAfterFailure(null, path);
                return icon;
            }, token).ConfigureAwait(false);

            Dispatcher.UIThread.Post(
                () =>
                {
                    if (denied && generation == _tabIconGeneration) _tabIconPath = null;
                    PublishWindowsTabIcon(path, fallbackIcon, generation, bitmap, token);
                },
                DispatcherPriority.Background);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.LogException($"タブのWindows標準アイコンを読み込めませんでした: {path}", ex);
        }
    }

    private void PublishWindowsTabIcon(
        string path,
        string fallbackIcon,
        long generation,
        Bitmap? bitmap,
        CancellationToken token)
    {
        if (bitmap is not null
            && !token.IsCancellationRequested
            && !_isDetached
            && generation == _tabIconGeneration
            && _options.IconSet == FileIconSet.Windows
            && WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            SetTabIcon(fallbackIcon, bitmap, ownsImage: true);
            return;
        }

        bitmap?.Dispose();
    }

    private void SetTabIcon(string icon, IImage? image, bool ownsImage)
    {
        var previous = TabIconImage;
        var ownedPrevious = _ownsTabIconImage;
        TabIcon = icon;
        TabIconImage = image;
        _ownsTabIconImage = ownsImage && image is not null;
        if (ownedPrevious && previous is Bitmap bitmap && !ReferenceEquals(previous, image))
        {
            bitmap.Dispose();
        }
    }

    public bool IsDropPreview { get; }

    public double TabRowOpacity => IsDropPreview ? 0.45 : 1.0;

    internal static TabViewModel CreateDropPreview(string path, ShellOptions options)
        => new(path, options, folderViewSettings: null, initialViewSettings: null,
            isSettingsTab: false, isDropPreview: true);

    internal TabViewModel(
        string initialPath,
        ShellOptions options,
        FolderViewSettingsService? folderViewSettings,
        FolderViewSettings? initialViewSettings,
        bool isSettingsTab = false,
        bool isDropPreview = false,
        Func<FolderViewSettings>? defaultViewSettings = null,
        bool initiallyPinned = false,
        TabNavigationRequest? navigationRequest = null,
        bool openedByUser = false)
    {
        initialPath = WindowsPathIdentity.Normalize(initialPath);
        _options = options;
        _folderViewSettings = folderViewSettings;
        _defaultViewSettings = defaultViewSettings;
        GalleryImageTransform = new TransformGroup
        {
            Children = { _galleryCenter, _galleryRotate, _galleryScale, _galleryPan },
        };
        Video = new VideoPlayerViewModel(RequestMainWindowFrame);
        Video.FrameSizeChanged += (_, _) => ApplyGalleryTransform();
        DetailHeaderTransform = _detailHeaderTranslate;
        DetailColumns =
        [
            new(this, SortKeys.Name, "Text.Column.Name"),
            new(this, SortKeys.Modified, "Text.Column.Modified"),
            new(this, SortKeys.Created, "Text.Column.Created"),
            new(this, SortKeys.Type, "Text.Column.Type"),
            new(this, SortKeys.Size, "Text.Column.Size"),
            new(this, SortKeys.Location, "Text.Column.Location"),
        ];
        IsSettingsTab = isSettingsTab;
        IsDropPreview = isDropPreview;
        IsPinned = initiallyPinned;
        if (!isSettingsTab && initialViewSettings is not null)
        {
            ApplyFolderViewSettings(initialViewSettings);
        }

        _entries.CollectionChanged += (_, _) => EntriesVersion++;
        _options.Changed += OnOptionsChanged;
        ClipboardFileService.CutStateChanged += OnCutStateChanged;

        LocalizationService.Changed += OnLocalizationChanged;

        if (isSettingsTab)
        {
            ApplySettingsTabTitle();
        }
        else if (isDropPreview)
        {
            CurrentPath = initialPath;
            PathText = initialPath;
            Title = FallbackTitle(initialPath);
            RefreshTabIcon();
        }
        else
        {
            CurrentPath = initialPath;
            if (!initiallyPinned && navigationRequest is not null)
            {
                RestoreNavigationHistory(navigationRequest.BackHistory, navigationRequest.ForwardHistory);
            }
            _initialNavigationTask = NavigateToCoreAsync(initialPath, record: false, allowPinnedPathUpdate: false,
                forceRefresh: false, userInitiated: openedByUser);
            _initialDestinationGeneration = _destinationGeneration;
        }
    }

    public void Detach()
    {
        if (_isDetached) return;
        _isDetached = true;
        SetHistoryNavigationOwner(null);
        Interlocked.Increment(ref _tabIconGeneration);
        SetTabIcon(TabIcon, null, ownsImage: false);
        _lifetimeCts.Cancel();
        _options.Changed -= OnOptionsChanged;
        ClipboardFileService.CutStateChanged -= OnCutStateChanged;
        LocalizationService.Changed -= OnLocalizationChanged;
        _watcherSubscription?.Dispose();
        _watcherSubscription = null;
        _pendingChangeBatches.Clear();
        _filterDebounceCts?.Cancel();
        _filterDebounceCts?.Dispose();
        _filterDebounceCts = null;
        _addressSearchCts?.Cancel();
        _addressSearchCts?.Dispose();
        _addressSearchCts = null;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        _metadataCts?.Cancel();
        _metadataCts?.Dispose();
        _metadataCts = null;
        _viewportReloadTimer?.Stop();
        _viewportReloadTimer = null;
        CancelSelectionSizeWalk();
        CancelThumbnailScope();
        _windowsIconScope?.Cancel();
        _windowsIconScope = null;
        foreach (var column in DetailColumns) column.Detach();
        ClearSearchEntries();
        DisposeEntryImages(_allEntries);
        ClearPreview();
    }

    private void OnOptionsChanged(object? sender, ShellOptionChangedEventArgs e)
    {
        if (e.Kind == ShellOptionKind.IconSet)
        {
            RefreshTabIcon();
            if (_options.IconSet != FileIconSet.Windows)
            {
                _windowsIconScope?.Cancel();
                _windowsIconScope = null;
            }

            var enabled = _options.IconSet == FileIconSet.Material;
            var preferLight = enabled && MaterialIconService.IsLightTheme();
            foreach (var entry in _allEntries.Concat(Entries).Distinct())
            {
                entry.UpdateMaterialIconKey(enabled, preferLight);
                if (_options.IconSet != FileIconSet.Windows)
                {
                    entry.DisposeWindowsIcon();
                }
            }

            OnPropertyChanged(nameof(ShowMaterialIcons));
            OnPropertyChanged(nameof(ShowWindowsIcons));
            OnPropertyChanged(nameof(ShowOriginalIcons));
            return;
        }

        OnPropertyChanged(nameof(ShowHidden));
        OnPropertyChanged(nameof(ShowExtensions));
        OnPropertyChanged(nameof(ShowCheckBoxes));
        OnPropertyChanged(nameof(ShowMaterialIcons));
        OnPropertyChanged(nameof(ShowWindowsIcons));
        OnPropertyChanged(nameof(ShowOriginalIcons));
        if (e.Kind != ShellOptionKind.ShowCheckBoxes && !IsSettingsTab && !IsDropPreview)
        {
            NavigateTo(CurrentPath, record: false);
        }
    }

    private void ApplySettingsTabTitle()
    {
        Title = LocalizationService.Text("Text.Nav.Settings");
        PathText = Title;
        RefreshTabIcon();
    }

    private void OnLocalizationChanged(object? sender, EventArgs e)
    {
        if (IsSettingsTab)
        {
            ApplySettingsTabTitle();
        }

        OnPropertyChanged(nameof(OpenTerminalText));
        RefreshStatusText();
        RefreshSelectionTexts();
        if (GalleryMetadata.Count > 0) UpdateGalleryMetadata();

        foreach (var entry in _allEntries.Concat(_searchEntryByPath.Values))
        {
            entry.RefreshLocalizedText();
        }

        if (SortKey == SortKeys.Type)
        {
            ResortEntries();
        }

        if (!IsSettingsTab && CurrentPath == FileSystemService.ComputerPath)
        {
            RebuildDriveTexts();
        }
    }

    private void RebuildDriveTexts()
    {
        if (SearchText.Length > 0)
        {
            HasSkippedChanges = true;
        }
        else if (_isLoadingEntries)
        {
            HasSkippedChanges = true;
        }
        else
        {
            ReloadForExternalChange();
        }
    }

    private void OnCutStateChanged(object? sender, EventArgs e)
    {
        foreach (var entry in _allEntries)
        {
            entry.IsCut = ClipboardFileService.IsCutPath(entry.FullPath);
        }

        foreach (var entry in _searchEntryByPath.Values)
        {
            entry.IsCut = ClipboardFileService.IsCutPath(entry.FullPath);
        }
    }

    public bool ShowCheckBoxes => _options.ShowCheckBoxes;

    public bool ShowMaterialIcons => _options.IconSet == FileIconSet.Material;

    public bool ShowWindowsIcons => _options.IconSet == FileIconSet.Windows;

    public bool ShowOriginalIcons => _options.IconSet == FileIconSet.Original;

    public void NavigateTo(string path, bool record = true)
        => _ = NavigateToAsync(path, record);

    internal void ReloadForExternalChange()
        => _ = ReloadForExternalChangeAsync();

    private Task ReloadForExternalChangeAsync()
        => NavigateToCoreAsync(CurrentPath, record: false, allowPinnedPathUpdate: false, forceRefresh: false,
            externalChange: true);

    private static object OpenFailedMessage(Exception ex)
        => ex is UnauthorizedAccessException
            ? new StatusResource("Text.Error.AccessDenied")
            : ex.Message;

    private sealed record SkippedNavigation(string Path, bool AllowPinnedPathUpdate, bool ForceRefresh, bool ExternalChange);

    private SkippedNavigation? _skippedDuringFolderAccess;

    private async Task ReplaySkippedNavigationAsync(SkippedNavigation skipped, string origin, Exception ex)
    {
        var before = Volatile.Read(ref _navigationGeneration);
        await NavigateToCoreAsync(skipped.Path, record: false, skipped.AllowPinnedPathUpdate, skipped.ForceRefresh,
            externalChange: skipped.ExternalChange);
        if (!_isDetached
            && Volatile.Read(ref _navigationGeneration) == before + 1
            && WindowsPathIdentity.Instance.Equals(CurrentPath, origin))
        {
            SetStatus("Text.Nav.OpenFailed", OpenFailedMessage(ex));
        }
    }

    public void EnsureCurrentPathAvailable()
        => _ = EnsureCurrentPathAvailableAsync();

    private async Task EnsureCurrentPathAvailableAsync()
    {
        if (_isDetached || IsSettingsTab || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        var path = CurrentPath;
        var generation = _navigationGeneration;
        try
        {
            var exists = await Task.Run(() =>
            {
                NetworkAuthenticationError.ThrowIfDenied(path, automatic: true);
                return NetworkAuthenticationError.DirectoryExists(path);
            }, _lifetimeCts.Token);
            if (exists)
            {
                DirectoryObservationService.ResumeAfterAuthentication(path);
                RetryDeniedImages(path);
            }
            if ((!exists || _lastListLoadFailed)
                && !_isDetached
                && generation == _navigationGeneration
                && string.Equals(path, CurrentPath, StringComparison.OrdinalIgnoreCase))
            {
                await ReloadForExternalChangeAsync();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
        {
            NetworkAuthenticationError.RecordDenial(path, ex);
            if (_isDetached || _isLoadingEntries || _lastListLoadFailed || generation != _navigationGeneration
                || !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
            {
                return;
            }

            Logger.LogException($"共有への認証が拒否されました: {path}", ex);
            if (IsPinned) ClearEntriesForUnavailablePath();
            SetStatus("Text.Nav.OpenFailed", OpenFailedMessage(ex));
            SetListLoadState(loading: false, failed: true);
        }
    }

    public Task NavigateToAsync(
        string path,
        bool record = true,
        bool allowPinnedPathUpdate = false,
        bool forceRefresh = false)
        => NavigateToCoreAsync(path, record, allowPinnedPathUpdate, forceRefresh);

    private static bool IsFolderAccessPending(string path)
    {
        lock (FolderAccessPending)
        {
            return FolderAccessPending.Contains(path);
        }
    }

    private enum FolderAccessOutcome { NotApplicable, Denied, Granted }

    private long? _folderAccessGeneration;

    private async Task<FolderAccessOutcome> ObtainFolderAccessAsync(string path, long generation)
    {
        _folderAccessGeneration = generation;
        _skippedDuringFolderAccess = null;
        try
        {
            var eligible = await Task.Run(() => FolderAccessGrant.IsGrantableDirectory(path), _lifetimeCts.Token);
            if (!eligible) return FolderAccessOutcome.NotApplicable;
            return await RequestFolderAccessAsync(path)
                ? FolderAccessOutcome.Granted
                : FolderAccessOutcome.Denied;
        }
        finally
        {
            if (_folderAccessGeneration == generation)
            {
                _folderAccessGeneration = null;
            }
        }
    }

    private async Task<bool> RequestFolderAccessAsync(string path)
    {
        var confirm = FolderAccessConfirm ?? FolderAccessRequested;
        if (confirm is null) return false;

        lock (FolderAccessPending)
        {
            if (!FolderAccessPending.Add(path)) return false;
        }

        try
        {
            if (!await confirm(path)) return false;
            if (_isDetached) return false;
            return await FolderAccessGranter(path) == FolderAccessGrantResult.Granted;
        }
        catch (Exception ex)
        {
            Logger.LogException($"フォルダーのアクセス権の取得に失敗しました: {path}", ex);
            return false;
        }
        finally
        {
            lock (FolderAccessPending)
            {
                FolderAccessPending.Remove(path);
            }
        }
    }

    private async Task NavigateToCoreAsync(
        string path,
        bool record,
        bool allowPinnedPathUpdate,
        bool forceRefresh,
        Action? onNavigationCommitted = null,
        object? historyNavigationOwner = null,
        bool externalChange = false,
        bool userInitiated = false,
        bool afterOperation = false,
        bool keepTypedSearch = false,
        bool accessChecked = false,
        bool reuseDenial = false)
    {
        if (_isDetached) return;

        path = WindowsPathIdentity.Normalize(path);

        if (IsPinned && !allowPinnedPathUpdate && !IsSettingsTab
            && !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            IsEditingPath = false;
            PathText = CurrentAddressText();
            PinnedNavigationRequested?.Invoke(new TabNavigationRequest(path,
                record ? [CurrentPath, .. _back] : _back.ToArray(),
                record ? [] : _forward.ToArray()));
            return;
        }

        var explicitOpen = record || historyNavigationOwner is not null || userInitiated;
        if (explicitOpen && IsFolderAccessPending(path)) return;
        var isUnrequestedReload = (externalChange || afterOperation) && !forceRefresh
            && WindowsPathIdentity.Instance.Equals(path, CurrentPath);
        _operationReloadPending |= afterOperation;
        if (isUnrequestedReload && IsLoadingAnotherFolder)
        {
            HasSkippedChanges = true;
            return;
        }

        var skipsRecentDenial = !explicitOpen && !forceRefresh && (!afterOperation || reuseDenial);
        if (!explicitOpen && _folderAccessGeneration == _navigationGeneration)
        {
            HasSkippedChanges |= WindowsPathIdentity.Instance.Equals(path, CurrentPath);
            _skippedDuringFolderAccess = new SkippedNavigation(path, allowPinnedPathUpdate, forceRefresh, externalChange);
            return;
        }

        if (_isLoadingEntries && _loadingPath is not null
            && WindowsPathIdentity.Instance.Equals(_loadingPath, CurrentPath)
            && !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            HasSkippedChanges = true;
        }

        forceRefresh |= _pendingForceRefreshPath is { } pending && WindowsPathIdentity.Instance.Equals(pending, path);
        _pendingForceRefreshPath = forceRefresh ? path : null;
        var keepsAddressInput = externalChange || afterOperation;
        var generation = Interlocked.Increment(ref _navigationGeneration);
        if (!isUnrequestedReload)
        {
            _destinationGeneration++;
            _resolvingAddressRequest = 0;
        }

        _loadingPath = path;
        var pathAtStart = CurrentPath;
        _batchesDuringLoad.Clear();
        if (!ReferenceEquals(_historyNavigationOwner, historyNavigationOwner))
        {
            SetHistoryNavigationOwner(null);
        }
        ResetThumbnailViewports();
        SetListLoadState(loading: true, failed: _lastListLoadFailed);
        _changesSkippedBeforeLoad |= HasSkippedChanges;
        HasSkippedChanges = false;

        using var arrival = new ArrivalWatch(this, _watcherSubscription is null ? null : _watcherPath);
        List<FileSystemEntry> entries;
        string folderDisplayName;
        string? requestedSelectionPath = null;
        (FileIconSet Set, bool LightTheme) loadedIcons = default;
        var folderAccessAsked = false;
        while (true)
        {
            try
            {
                LastListLoadStartUtc = DateTime.UtcNow;
                var loaded = await Task.Run(() =>
                {
                    var navigationPath = path;
                    string? selectionPath = null;
                    if (!accessChecked)
                    {
                        NetworkAuthenticationError.ThrowIfDenied(navigationPath, automatic: skipsRecentDenial);
                    }

                    if (File.Exists(navigationPath))
                    {
                        selectionPath = navigationPath;
                        navigationPath = Path.GetDirectoryName(navigationPath) ?? FileSystemService.ComputerPath;
                    }

                    arrival.Start(navigationPath);
                    loadedIcons = CurrentIconState();
                    var loadedEntries = FileSystemService.GetEntries(navigationPath, _options);
                    var displayName = navigationPath == FileSystemService.ComputerPath
                        ? "PC"
                        : ShellDisplayService.GetFolderDisplayName(navigationPath, FallbackTitle(navigationPath));
                    return (Entries: loadedEntries, DisplayName: displayName,
                        NavigationPath: navigationPath, SelectionPath: selectionPath);
                }, _lifetimeCts.Token);
                entries = loaded.Entries;
                folderDisplayName = loaded.DisplayName;
                path = loaded.NavigationPath;
                requestedSelectionPath = loaded.SelectionPath;
                break;
            }
            catch (OperationCanceledException) { return; }
            catch (DirectoryNotFoundException ex) when (path != FileSystemService.ComputerPath)
            {
                if (_isDetached || generation != _navigationGeneration) return;
                bool currentFolderExists;
                try
                {
                    currentFolderExists = await Task.Run(() => Directory.Exists(path), _lifetimeCts.Token);
                }
                catch (OperationCanceledException) { return; }

                if (_isDetached || generation != _navigationGeneration) return;

                if (currentFolderExists)
                {
                    Logger.LogException($"フォルダーを開けませんでした: {path}", ex);
                    FailNavigation(ex);
                    await ReloadSkippedChangesAfterFailureAsync(ex);
                    return;
                }

                if (IsPinned)
                {
                    Logger.Log($"固定タブのフォルダーが利用できないためパスを保持します: {path}: {ex.GetType().Name}",
                        LogLevel.Warning);
                    if (LosesPinnedList()) ClearEntriesForUnavailablePath();
                    FailNavigation(ex);
                    await ReloadSkippedChangesAfterFailureAsync(ex);
                    return;
                }

                Logger.Log($"フォルダーが存在しないため PC に移動します: {path}: {ex.GetType().Name}", LogLevel.Warning);
                path = FileSystemService.ComputerPath;
                requestedSelectionPath = null;
            }
            catch (UnauthorizedAccessException ex)
                when (explicitOpen && !folderAccessAsked && FolderAccessGrant.IsLocalDrivePath(path))
            {
                if (_isDetached || generation != _navigationGeneration) return;
                folderAccessAsked = true;
                var origin = CurrentPath;
                FolderAccessOutcome outcome;
                try
                {
                    outcome = await ObtainFolderAccessAsync(path, generation);
                }
                catch (OperationCanceledException)
                {
                    _skippedDuringFolderAccess = null;
                    return;
                }

                if (_isDetached || generation != _navigationGeneration) return;
                var skipped = _skippedDuringFolderAccess;
                _skippedDuringFolderAccess = null;
                if (outcome == FolderAccessOutcome.Granted) continue;
                FailOpenFolder(ex);
                if (skipped is not null && generation == _navigationGeneration)
                {
                    await ReplaySkippedNavigationAsync(skipped, origin, ex);
                }
                else
                {
                    await ReloadSkippedChangesAfterFailureAsync(ex);
                }
                return;
            }
            catch (Exception ex)
            {
                if (_isDetached || generation != _navigationGeneration) return;
                FailOpenFolder(ex);
                await ReloadSkippedChangesAfterFailureAsync(ex);
                return;
            }
        }

        async Task ReloadSkippedChangesAfterFailureAsync(Exception ex)
        {
            if (_isDetached || generation != _navigationGeneration || LosesPinnedList()
                || WindowsPathIdentity.Instance.Equals(path, CurrentPath))
            {
                return;
            }

            if (SearchText.Length > 0)
            {
                SearchAgainAfterOperation();
            }
            else if (HasSkippedChanges)
            {
                await ReplaySkippedNavigationAsync(
                    new SkippedNavigation(CurrentPath, AllowPinnedPathUpdate: false, ForceRefresh: false, ExternalChange: true),
                    CurrentPath, ex);
            }
        }

        bool LosesPinnedList()
            => IsPinned && (allowPinnedPathUpdate || WindowsPathIdentity.Instance.Equals(path, CurrentPath));

        void FailOpenFolder(Exception ex)
        {
            Logger.LogException($"フォルダーを開けませんでした: {path}", ex);
            if (LosesPinnedList())
            {
                ClearEntriesForUnavailablePath();
            }
            FailNavigation(ex);
        }

        void FailNavigation(Exception ex)
        {
            SetStatus("Text.Nav.OpenFailed", OpenFailedMessage(ex));
            if (!IsEditingPath && (!keepsAddressInput || !HasAddressInput))
            {
                PathText = CurrentAddressText();
            }

            HasSkippedChanges |= _changesSkippedBeforeLoad;
            _changesSkippedBeforeLoad = false;
            if (generation == _navigationGeneration)
            {
                _pendingForceRefreshPath = null;
                SetListLoadState(loading: false, failed: _lastListLoadFailed || !_hasLoadedEntries
                    || LosesPinnedList() || WindowsPathIdentity.Instance.Equals(path, CurrentPath));
            }
        }

        if (_isDetached || generation != _navigationGeneration)
        {
            DisposeEntryImages(entries);
            return;
        }

        _pendingForceRefreshPath = null;
        RefreshLoadedState(entries, loadedIcons.Set, loadedIcons.LightTheme);

        var isReload = WindowsPathIdentity.Instance.Equals(path, CurrentPath);
        var preserveSelection = isReload ? SelectedEntry?.FullPath : null;
        var preservesAutoSelection = isReload && IsAutoSelected(SelectedEntry);
        var isBackgroundReload = externalChange && isReload && !forceRefresh;
        var keepsTypedSearch = keepTypedSearch && isReload && IsEditingPath;
        if ((isBackgroundReload || keepsTypedSearch) && SearchText.Length > 0)
        {
            DisposeEntryImages(entries);
            _changesSkippedBeforeLoad = false;
            HasSkippedChanges = true;
            SetListLoadState(loading: false, failed: false);
            SearchAgainAfterOperation();
            return;
        }

        if (forceRefresh)
        {
            DisplayRefreshStarting?.Invoke(this);
            CancelThumbnailScope();
            if (UsesThumbnails) ResetThumbnailScope();
            _windowsIconScope?.Cancel();
            _windowsIconScope = null;
            ClearPreview();
            _tabIconPath = null;
            DriveLabelCache.Clear();
            MaterialIconService.ClearImageCache();
        }

        if (record && !WindowsPathIdentity.Instance.Equals(CurrentPath, path))
        {
            _back.Push(CurrentPath);
            _forward.Clear();
        }

        onNavigationCommitted?.Invoke();
        if (isReload && !string.Equals(pathAtStart, CurrentPath, StringComparison.Ordinal))
        {
            path = CurrentPath;
            folderDisplayName = Title;
            AlignFolderCase(entries, path);
        }

        CurrentPath = path;
        RestoreSortAfterSearch();
        ApplySavedFolderViewSettings(path);
        if (!keepsAddressInput || !isReload || !IsEditingPath)
        {
            IsEditingPath = false;
            if (!keepsAddressInput || !HasAddressInput)
            {
                PathText = ToPathText(path);
            }
        }

        Title = folderDisplayName;
        RefreshTabIcon();

        if (isReload && !forceRefresh)
        {
            MergeReloadedEntries(entries);
        }
        else
        {
            _windowsIconScope?.Cancel();
            _windowsIconScope = null;
            DisposeEntryImages(_allEntries);
        }

        SetAllEntries(ApplySort(entries).ToList());
        if (!isReload)
        {
            HasSkippedChanges = false;
        }

        _changesSkippedBeforeLoad = false;
        _operationReloadPending = false;
        _suppressSearchFilter = true;
        SearchText = "";
        _suppressSearchFilter = false;
        ApplyFilter(forceReset: forceRefresh || !isReload, keepOperationError: externalChange && isReload && !forceRefresh);
        _hasLoadedEntries = true;
        SetListLoadState(loading: false, failed: false);

        if (!isReload || forceRefresh || Breadcrumbs.Count == 0)
        {
            BuildBreadcrumbs(path);
            UpdateLastBreadcrumbSubfolders();
        }

        if (!isReload)
        {
            CancelSelectionSizeWalk();
            SelectionText = "";
            SelectionModifiedText = "";
        }

        if (!externalChange && path != FileSystemService.ComputerPath)
        {
            DirectoryObservationService.ResumeAfterAuthentication(path);
            RetryDeniedImages(path);
        }

        if (isReload && forceRefresh && _watcherSubscription is not null
            && WindowsPathIdentity.Instance.Equals(_watcherPath, path))
        {
            _ = RestartWatcherAsync(path);
        }
        else if (!arrival.TryCommit(path))
        {
            SetupWatcher(path);
        }

        _searchCts?.Cancel();
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
        OpenTerminalCommand.NotifyCanExecuteChanged();

        if (requestedSelectionPath is not null)
        {
            var requestedEntry = Entries.FirstOrDefault(e =>
                WindowsPathIdentity.Instance.Equals(e.FullPath, requestedSelectionPath));
            if (requestedEntry is not null)
            {
                SetSelection([requestedEntry]);
                SelectedEntry = requestedEntry;
            }
        }
        else if (preserveSelection is not null)
        {
            SelectedEntry = Entries.FirstOrDefault(e =>
                                string.Equals(e.FullPath, preserveSelection, StringComparison.OrdinalIgnoreCase))
                            ?? (SelectedEntry is { } anchor && Entries.Contains(anchor) ? anchor : null);
            if (preservesAutoSelection && SelectedEntry is { } kept
                && WindowsPathIdentity.Instance.Equals(kept.FullPath, preserveSelection))
            {
                _autoSelectedEntry = kept;
            }
        }

        if (UsesThumbnails)
        {
            if (!isReload || _thumbnailScope is null)
            {
                ResetThumbnailScope();
            }
        }
        else
        {
            CancelThumbnailScope();
        }

        if (IsGalleryView)
        {
            SelectFirstForGallery();
        }

        NavigationCompleted?.Invoke(this);
        if (forceRefresh) DisplayRefreshCompleted?.Invoke(this);

        if (_isDetached || generation != _navigationGeneration)
        {
            return;
        }

        var arrived = arrival.TakeBatches();
        HasSkippedChanges |= arrived.Any(batch => batch.NeedsFullReload);
        DirectoryChangeBatch[] lateBatches = isReload ? [.. _batchesDuringLoad, .. arrived] : arrived;
        _batchesDuringLoad.Clear();
        if (HasSkippedChanges && SearchText.Length == 0)
        {
            ReloadForExternalChange();
            return;
        }

        foreach (var batch in lateBatches)
        {
            _ = ApplyDirectoryChangesAsync(batch);
        }
    }

    private bool HasAddressInput => IsEditingPath || _resolvingAddressRequest != 0;

    private string? _lastViewSettingsPath;

    private string? _pendingForceRefreshPath;

    private void ApplySavedFolderViewSettings(string path)
    {
        var isInitialNavigation = _lastViewSettingsPath is null;
        var pathChanged = !isInitialNavigation
            && !WindowsPathIdentity.Instance.Equals(_lastViewSettingsPath, path);
        _lastViewSettingsPath = path;

        if (path == FileSystemService.ComputerPath)
        {
            _isApplyingFolderViewSettings = true;
            try
            {
                ViewMode = ViewMode.Tiles;
                if (pathChanged)
                {
                    SortKey = SortKeys.Name;
                    SortAscendingFlag = true;
                }
            }
            finally
            {
                _isApplyingFolderViewSettings = false;
            }

            return;
        }

        if (_folderViewSettings?.TryGet(path, out var settings) == true)
        {
            ApplyFolderViewSettings(settings);
            return;
        }

        if (!pathChanged)
        {
            return;
        }

        if (_defaultViewSettings?.Invoke() is { } defaults)
        {
            ApplyFolderViewSettings(defaults);
            return;
        }

        _isApplyingFolderViewSettings = true;
        try
        {
            SortKey = SortKeys.Name;
            SortAscendingFlag = true;
        }
        finally
        {
            _isApplyingFolderViewSettings = false;
        }
    }

    internal void ApplyFolderViewSettings(FolderViewSettings settings)
    {
        _isApplyingFolderViewSettings = true;
        try
        {
            if (Enum.TryParse<ViewMode>(settings.ViewMode, out var mode) && Enum.IsDefined(mode))
            {
                ViewMode = mode;
            }

            if (settings.IconSize is >= 24 and <= 160)
            {
                IconSize = settings.IconSize;
            }

            if (settings.SortKey is SortKeys.Name or SortKeys.Modified or SortKeys.Created or SortKeys.Type or SortKeys.Size)
            {
                SortKey = settings.SortKey;
                SortAscendingFlag = settings.SortAscending;
            }
            else if (settings.SortKey == SortKeys.Location)
            {
                SortKey = SortKeys.Name;
                SortAscendingFlag = true;
            }

            ApplyColumnWidths(settings.ColumnWidths);
        }
        finally
        {
            _isApplyingFolderViewSettings = false;
        }
    }

    private void ApplyColumnWidths(Dictionary<string, double>? widths)
    {
        if (widths is null || widths.Count == 0)
        {
            return;
        }

        foreach (var column in DetailColumns)
        {
            if (widths.TryGetValue(column.Key, out var width) && width is > 0 and <= 2000)
            {
                column.Width = width;
            }
        }
    }

    private void SaveFolderViewSettings()
    {
        if (_isApplyingFolderViewSettings || _isDetached || IsSettingsTab
            || _folderViewSettings is null || CurrentPath.Length == 0)
        {
            return;
        }

        var (sortKey, ascending) = (SortKey, SortAscendingFlag);
        if (sortKey == SortKeys.Location)
        {
            (sortKey, ascending) = _folderViewSettings.TryGet(CurrentPath, out var saved) && saved.SortKey != SortKeys.Location
                ? (saved.SortKey, saved.SortAscending)
                : _sortBeforeLocation ?? (SortKeys.Name, true);
        }

        _folderViewSettings.Set(CurrentPath, new FolderViewSettings
        {
            ViewMode = ViewMode.ToString(),
            IconSize = IconSize,
            SortKey = sortKey,
            SortAscending = ascending,
            ColumnWidths = DetailColumns.ToDictionary(column => column.Key, column => column.Width),
        });
    }

    private (string Key, bool Ascending)? _sortBeforeLocation;

    partial void OnSortKeyChanging(string value)
    {
        if (value == SortKeys.Location && SortKey != SortKeys.Location)
        {
            _sortBeforeLocation = (SortKey, SortAscendingFlag);
        }
    }

    private bool RestoreSortAfterSearch()
    {
        if (SortKey != SortKeys.Location)
        {
            return false;
        }

        var (key, ascending) = _sortBeforeLocation ?? (SortKeys.Name, true);
        _isApplyingFolderViewSettings = true;
        try
        {
            SortKey = key;
            SortAscendingFlag = ascending;
        }
        finally
        {
            _isApplyingFolderViewSettings = false;
        }

        return true;
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasNoEntries));
        _searchCts?.Cancel();
        Interlocked.Increment(ref _searchGeneration);
        if (_suppressSearchFilter || _isDetached) return;

        _filterDebounceCts?.Cancel();
        _filterDebounceCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _filterDebounceCts = cts;
        _ = ApplyFilterDebouncedAsync(cts.Token);
    }

    internal const int AddressSearchDebounceMs = 300;

    private CancellationTokenSource? _addressSearchCts;

    partial void OnPathTextChanged(string value)
    {
        _addressSearchCts?.Cancel();
        if (_isDetached || !IsEditingPath)
        {
            return;
        }

        var input = value.Trim();
        if (input.Length == 0)
        {
            if (SearchText.Length > 0)
            {
                SearchText = "";
            }

            return;
        }

        if (!LooksLikeSearchWord(input) || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        _addressSearchCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _addressSearchCts = cts;
        _ = SearchTypedWordDebouncedAsync(value, input, cts.Token);
    }

    private async Task SearchTypedWordDebouncedAsync(string typedText, string query, CancellationToken token)
    {
        try
        {
            await Task.Delay(AddressSearchDebounceMs, token);
            var path = CurrentPath;
            bool exists;
            try
            {
                exists = await Task.Run(
                    () =>
                    {
                        NetworkAuthenticationError.ThrowIfDenied(path, automatic: true);
                        return NetworkAuthenticationError.ItemExists(Path.Combine(path, query));
                    },
                    token);
            }
            catch (Exception ex) when (NetworkAuthenticationError.RecordDenial(path, ex))
            {
                Logger.LogException($"共有への認証が拒否されたため、検索しませんでした: {path}", ex);
                if (!token.IsCancellationRequested && !_isDetached) SetStatus("Text.Search.Failed", ex.Message);
                return;
            }

            if (token.IsCancellationRequested || _isDetached || !IsEditingPath || exists
                || !string.Equals(typedText, PathText, StringComparison.Ordinal)
                || !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
            {
                return;
            }

            _suppressSearchFilter = true;
            SearchText = query;
            _suppressSearchFilter = false;
            await SearchRecursiveAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ApplyFilterDebouncedAsync(CancellationToken token)
    {
        var statusBefore = _statusArguments;
        try
        {
            await Task.Delay(180, token);
            if (token.IsCancellationRequested || _isDetached)
            {
                return;
            }

            var keepStatus = SearchText.Trim().Length == 0
                && !ReferenceEquals(statusBefore, _statusArguments)
                && (_statusKey == "Text.Nav.OpenFailed" || IsShowingLatestOperationError);
            ApplyFilter(keepStatus: keepStatus);
            if (SearchText.Trim().Length > 0)
            {
                await SearchRecursiveAsync();
            }
            else if (SearchText.Length == 0 && HasSkippedChanges && !_isLoadingEntries)
            {
                ReloadForExternalChange();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void DisposeEntryImages(IEnumerable<FileSystemEntry> entries)
    {
        foreach (var entry in entries)
        {
            DisposeRetainedThumbnail(entry);
            entry.DisposeWindowsIcon();
        }
    }

    private void MergeReloadedEntries(List<FileSystemEntry> entries)
    {
        var previousByPath = _entryByPath;
        if (previousByPath.Count == 0)
        {
            return;
        }

        var reused = new HashSet<string>(previousByPath.Count, WindowsPathIdentity.Instance);
        var selectionChanged = false;
        FileSystemEntry? changedSelected = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var fresh = entries[i];
            if (!previousByPath.TryGetValue(fresh.FullPath, out var previous) || !previous.IsSameRowAs(fresh))
            {
                continue;
            }

            reused.Add(previous.FullPath);
            entries[i] = previous;
            var contentChanged = previous.UpdateFrom(fresh);
            selectionChanged |= contentChanged && _selection.Contains(previous);
            if (!contentChanged)
            {
                continue;
            }

            if (ReferenceEquals(previous, SelectedEntry)) changedSelected = previous;
            previous.InvalidateThumbnail();
            _ = EnsureThumbnailAsync(previous);
        }

        foreach (var previous in _allEntries)
        {
            if (!reused.Contains(previous.FullPath))
            {
                DisposeRetainedThumbnail(previous);
                previous.DisposeWindowsIcon();
            }
        }

        if (selectionChanged) RefreshSelectionTexts();
        RefreshPreviewForChangedContent(changedSelected);
    }

    private void RefreshPreviewForChangedContent(FileSystemEntry? changed)
    {
        if (changed is null || !ReferenceEquals(changed, SelectedEntry) || Video.IsVideoPreview)
        {
            return;
        }

        if ((_previewEnabled || IsGalleryView) && !_showingSelectionSummary)
        {
            UpdatePreview();
        }

        if (IsGalleryView)
        {
            UpdateGalleryMetadata();
        }
    }

    internal void ApplyFilter(bool forceReset = false, bool keepOperationError = false, bool keepStatus = false)
    {
        if (IsSearchResults && UsesThumbnails) ResetThumbnailScope();
        ClearSearchEntries();
        IsSearchResults = false;

        var query = SearchText.Trim();
        if (query.Length == 0 && RestoreSortAfterSearch())
        {
            SetAllEntries(ApplySort(_allEntries).ToList());
        }

        IEnumerable<FileSystemEntry> filteredQuery = _allEntries;
        if (query.Length > 0)
        {
            var matcher = new SearchNameMatcher(query);
            filteredQuery = filteredQuery.Where(e => matcher.IsMatch(e.Name));
        }
        var filtered = filteredQuery.ToList();

        ReplaceEntries(filtered, forceReset);

        if (keepStatus || (keepOperationError && IsShowingLatestOperationError))
        {
            return;
        }

        ShowItemCountStatus(filtered.Count, query);
    }

    private void ReplaceEntries(IEnumerable<FileSystemEntry> entries, bool forceReset = false)
    {
        var next = entries as List<FileSystemEntry> ?? entries.ToList();
        if (_thumbnailViewportOwners.Count > 0)
        {
            var present = new HashSet<FileSystemEntry>(next);
            foreach (var owner in _thumbnailViewportOwners.Where(pair => !present.Contains(pair.Value)).Select(pair => pair.Key).ToArray())
                RemoveThumbnailViewportOwner(owner);
            RequestThumbnailTrim();
        }

        if (IsSameEntrySequence(_entries, next))
        {
            return;
        }

        var selectionBeforePatch = _selection;
        var anchorBeforePatch = SelectedEntry;
        if (!forceReset && TryPatchEntries(next))
        {
            OnPropertyChanged(nameof(HasNoEntries));
            KeepSelectionAfterPatch(next, selectionBeforePatch, anchorBeforePatch);
            return;
        }

        var previousSelection = _selection.Count > 0
            ? new HashSet<string>(_selection.Select(e => e.FullPath), WindowsPathIdentity.Instance)
            : null;

        var autoSelectedPath = _autoSelectedEntry?.FullPath;
        SelectedEntry = null;
        if (_selection.Count > 0)
        {
            SetSelection([]);
        }

        _entries.Reset(next);
        _entriesRevision++;
        OnPropertyChanged(nameof(HasNoEntries));

        if (previousSelection is null)
        {
            return;
        }

        var restored = _entries.Where(e => previousSelection.Contains(e.FullPath)).ToList();
        if (restored.Count > 0)
        {
            SetSelection(restored);
            SelectedEntry = restored[0];
            if (WindowsPathIdentity.Instance.Equals(restored[0].FullPath, autoSelectedPath))
            {
                _autoSelectedEntry = restored[0];
            }
        }

        if (restored.Count > 1)
        {
            var revision = _entriesRevision;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_isDetached && revision == _entriesRevision)
                {
                    SelectionRestoreRequested?.Invoke(this, restored);
                }
            });
        }
    }

    private void KeepSelectionAfterPatch(
        List<FileSystemEntry> next, IReadOnlyList<FileSystemEntry> selection, FileSystemEntry? anchor)
    {
        if (selection.Count == 0 && anchor is null)
        {
            return;
        }

        var present = new HashSet<FileSystemEntry>(next);
        var remaining = selection.Where(present.Contains).ToList();
        var anchorRemoved = anchor is not null && !present.Contains(anchor);
        if (remaining.Count == selection.Count && !anchorRemoved)
        {
            return;
        }

        SetSelection(remaining);
        if (!anchorRemoved)
        {
            return;
        }

        SelectedEntry = remaining.FirstOrDefault();
        if (remaining.Count > 1)
        {
            SelectionRestoreRequested?.Invoke(this, remaining);
        }
    }

    private bool TryPatchEntries(List<FileSystemEntry> next)
    {
        if (_entries.Count == 0 || next.Count == 0)
        {
            return false;
        }

        var currentSet = new HashSet<FileSystemEntry>(_entries);
        var nextSet = new HashSet<FileSystemEntry>(next);
        var removed = _entries.Count(entry => !nextSet.Contains(entry));
        var added = next.Count(entry => !currentSet.Contains(entry));
        if (removed + added == 0 || removed + added > MaxPatchedEntryChanges)
        {
            return false;
        }

        if (removed == _entries.Count)
        {
            return false;
        }

        var keptCurrent = _entries.Where(nextSet.Contains).ToList();
        var keptNext = next.Where(currentSet.Contains).ToList();
        if (keptCurrent.Count != keptNext.Count)
        {
            return false;
        }

        for (var i = 0; i < keptCurrent.Count; i++)
        {
            if (!ReferenceEquals(keptCurrent[i], keptNext[i]))
            {
                return false;
            }
        }

        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (!nextSet.Contains(_entries[i]))
            {
                _entries.RemoveAt(i);
            }
        }

        for (var i = 0; i < next.Count; i++)
        {
            if (i >= _entries.Count || !ReferenceEquals(_entries[i], next[i]))
            {
                _entries.Insert(i, next[i]);
            }
        }

        return true;
    }

    private const int MaxPatchedEntryChanges = 128;

    private static bool IsSameEntrySequence(IReadOnlyList<FileSystemEntry> current, IReadOnlyList<FileSystemEntry> next)
    {
        if (ReferenceEquals(current, next)) return true;
        if (current.Count != next.Count) return false;
        for (var i = 0; i < current.Count; i++)
        {
            if (!ReferenceEquals(current[i], next[i])) return false;
        }

        return true;
    }

    [RelayCommand]
    private void SortByColumn(string key)
    {
        if (SortKey == key)
        {
            SortAscendingFlag = !SortAscendingFlag;
        }
        else
        {
            SortKey = key;
            SortAscendingFlag = true;
        }

        ResortEntries();
    }

    public void ResortEntries()
    {
        var selectedPath = SelectedEntry?.FullPath;
        var wasAutoSelected = IsAutoSelected(SelectedEntry);
        SetAllEntries(ApplySort(_allEntries).ToList());
        var sortedVisibleEntries = string.IsNullOrEmpty(SearchText) && Entries.Count == _allEntries.Count
            ? _allEntries
            : (IReadOnlyList<FileSystemEntry>)ApplySort(Entries.ToList()).ToList();
        ReplaceEntries(sortedVisibleEntries);

        if (selectedPath is not null)
        {
            SelectedEntry = Entries.FirstOrDefault(entry =>
                WindowsPathIdentity.Instance.Equals(entry.FullPath, selectedPath));
            if (wasAutoSelected)
            {
                _autoSelectedEntry = SelectedEntry;
            }
        }
    }

    public void SetSort(string key, bool ascending)
    {
        SortKey = key;
        SortAscendingFlag = ascending;
        ResortEntries();
    }

    private void BuildBreadcrumbs(string path)
    {
        Breadcrumbs.Clear();
        Breadcrumbs.Add(new BreadcrumbSegment { Name = "PC", Path = FileSystemService.ComputerPath });
        OnPropertyChanged(nameof(IsBreadcrumbVisible));
        OnPropertyChanged(nameof(IsPathTextVisible));

        if (path == FileSystemService.ComputerPath)
        {
            return;
        }

        var root = Path.GetPathRoot(path);
        if (root is not { Length: > 0 })
        {
            return;
        }

        var rootLabel = DriveLabelCache.TryGetValue(root, out var cachedLabel)
            ? cachedLabel
            : root.TrimEnd(Path.DirectorySeparatorChar);
        Breadcrumbs.Add(new BreadcrumbSegment { Name = rootLabel, Path = root });
        RefreshDriveLabelAsync(root);

        var rest = path[root.Length..].Trim(Path.DirectorySeparatorChar);
        if (rest.Length == 0)
        {
            return;
        }

        var current = root.TrimEnd(Path.DirectorySeparatorChar);
        foreach (var part in rest.Split(Path.DirectorySeparatorChar))
        {
            current = $"{current}{Path.DirectorySeparatorChar}{part}";
            Breadcrumbs.Add(new BreadcrumbSegment
            {
                Name = FolderLabelCache.GetValueOrDefault(current, part),
                Path = current,
            });
        }

        RefreshFolderLabels(path, root);
    }

    private static readonly Dictionary<string, string> FolderLabelCache = new(WindowsPathIdentity.Instance);

    internal static string GetLocationName(string path)
    {
        if (path == FileSystemService.ComputerPath)
        {
            return "PC";
        }

        return FolderLabelCache.TryGetValue(path, out var label)
            ? label
            : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } name ? name : path;
    }

    private void RefreshFolderLabels(string path, string root)
    {
        if (root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return;
        }

        var folders = Breadcrumbs.Skip(2).Select(segment => segment.Path).ToList();
        _ = Task.Run(() =>
        {
            var labels = ReadFolderLabels(root, folders);
            if (labels.Count > 0)
            {
                Dispatcher.UIThread.Post(() => ApplyFolderLabels(path, labels));
            }
        });
    }

    internal static List<(string Path, string Name)> ReadFolderLabels(string root, IReadOnlyList<string> folders)
    {
        var labels = new List<(string Path, string Name)>();
        try
        {
            if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom))
            {
                return labels;
            }

            foreach (var folder in folders)
            {
                labels.Add((folder, ShellDisplayService.GetFolderDisplayName(
                    folder, Path.GetFileName(folder), File.GetAttributes(folder))));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Logger.Log($"パンくずの表示名を取得できませんでした: {root} ({ex.GetType().Name})", LogLevel.Warning);
        }

        return labels;
    }

    internal void ApplyFolderLabels(string path, IReadOnlyList<(string Path, string Name)> labels)
    {
        foreach (var (folder, name) in labels)
        {
            if (string.Equals(name, Path.GetFileName(folder), StringComparison.Ordinal))
            {
                FolderLabelCache.Remove(folder);
            }
            else
            {
                FolderLabelCache[folder] = name;
            }
        }

        if (_isDetached || !WindowsPathIdentity.Instance.Equals(CurrentPath, path))
        {
            return;
        }

        foreach (var (folder, name) in labels)
        {
            if (Breadcrumbs.FirstOrDefault(segment => WindowsPathIdentity.Instance.Equals(segment.Path, folder)) is { } segment)
            {
                segment.Name = name;
            }
        }
    }

    private static readonly Dictionary<string, string> DriveLabelCache = new(WindowsPathIdentity.Instance);

    private void RefreshDriveLabelAsync(string root)
    {
        _ = Task.Run(() =>
        {
            string label;
            try
            {
                label = FileSystemService.GetDriveLabel(new DriveInfo(root));
            }
            catch
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                DriveLabelCache[root] = label;
                if (!_isDetached && Breadcrumbs.Count > 1 && Breadcrumbs[1].Path == root && Breadcrumbs[1].Name != label)
                {
                    Breadcrumbs[1] = new BreadcrumbSegment
                    {
                        Name = label,
                        Path = root,
                        HasSubfolders = Breadcrumbs[1].HasSubfolders,
                    };
                }
            });
        });
    }

    private ViewMode _viewModeBeforeGallery = ViewMode.LargeIcons;

    public void EnterGallery()
    {
        if (!CanChangeViewMode || IsGalleryView)
        {
            return;
        }

        _viewModeBeforeGallery = ViewMode;
        ViewMode = ViewMode.Gallery;
    }

    public void LeaveGallery()
    {
        if (!IsGalleryView)
        {
            return;
        }

        ViewMode = _viewModeBeforeGallery == ViewMode.Gallery
            ? ViewMode.LargeIcons
            : _viewModeBeforeGallery;
    }

    public static bool IsGalleryImage(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ImageExtensions.Contains(ext) || IsShellDecodedImage(ext);
    }

    public static bool IsGalleryVideo(string path)
        => VideoPlaybackSession.IsPlayable(Path.GetExtension(path));

    public void OpenInGallery(FileSystemEntry entry)
    {
        SelectedEntry = entry;
        EnterGallery();
        SelectedEntry = entry;
    }

    public void Open(FileSystemEntry entry)
    {
        if (entry.IsDirectory)
        {
            NavigateTo(entry.FullPath);
            return;
        }

        try
        {
            FileLauncher.Open(entry.FullPath);
        }
        catch (Exception ex)
        {
            Logger.LogException($"ファイルを開けませんでした: {entry.FullPath}", ex);
            SetStatus("Text.Launch.Failed", ex.Message);
        }
    }

    public void NavigateToPathText()
        => _ = NavigateToPathTextAsync();

    internal async Task NavigateToPathTextAsync()
    {
        if (_isDetached) return;
        var request = ++_addressRequestGeneration;
        var destination = _destinationGeneration;
        var origin = CurrentPath;
        var typedText = PathText;
        var input = PathText.Trim();
        if (input.Length == 0 || string.Equals(input, "PC", StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo(FileSystemService.ComputerPath);
            return;
        }

        var searchQuery = LooksLikeSearchWord(input) && CurrentPath != FileSystemService.ComputerPath
            ? input
            : null;

        input = Environment.ExpandEnvironmentVariables(input);
        if (input == "~"
            || input.StartsWith("~\\", StringComparison.Ordinal)
            || input.StartsWith("~/", StringComparison.Ordinal))
        {
            input = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                input.TrimStart('~', '\\', '/'));
        }

        input = ResolveTypedPath(input, CurrentPath);

        var accessChecked = false;
        bool isFile;
        bool existsAsFolder;
        _resolvingAddressRequest = request;
        try
        {
            (isFile, existsAsFolder) = await Task.Run(
                () =>
                {
                    NetworkAuthenticationError.ThrowIfDenied(input, automatic: false);
                    accessChecked = true;
                    return (AddressFileExists(input), searchQuery is not null && Directory.Exists(input));
                },
                _lifetimeCts.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (NetworkAuthenticationError.RecordDenial(input, ex))
        {
            Logger.LogException($"アドレスバーの入力先を確認できませんでした: {input}", ex);
            if (!_isDetached && request == _addressRequestGeneration && destination == _destinationGeneration
                && string.Equals(typedText, PathText, StringComparison.Ordinal))
            {
                SetStatus("Text.Nav.OpenFailed", OpenFailedMessage(ex));
                if (!IsEditingPath) PathText = CurrentAddressText();
            }

            return;
        }
        finally
        {
            if (_resolvingAddressRequest == request)
            {
                _resolvingAddressRequest = 0;
            }
        }

        if (_isDetached || request != _addressRequestGeneration || destination != _destinationGeneration
            || !string.Equals(typedText, PathText, StringComparison.Ordinal)) return;

        if (searchQuery is not null && !WindowsPathIdentity.Instance.Equals(origin, CurrentPath))
        {
            PathText = ToPathText(CurrentPath);
            return;
        }

        if (searchQuery is not null && !isFile && !existsAsFolder)
        {
            _suppressSearchFilter = true;
            SearchText = searchQuery;
            _suppressSearchFilter = false;
            PathText = searchQuery;
            await SearchRecursiveAsync();
            return;
        }

        if (isFile)
        {
            try
            {
                FileLauncher.Open(input);
                if (!IsEditingPath) PathText = CurrentAddressText();
            }
            catch (Exception ex)
            {
                Logger.LogException($"アドレスバーのファイルを開けませんでした: {input}", ex);
                SetStatus("Text.Launch.Failed", ex.Message);
            }

            return;
        }

        _ = NavigateToCoreAsync(input, record: true, allowPinnedPathUpdate: false, forceRefresh: false,
            accessChecked: accessChecked);
    }

    internal static bool LooksLikeSearchWord(string text)
        => text.Length > 0
           && text.IndexOfAny(['\\', '/', ':', '"', '%']) < 0
           && text[0] != '~';

    internal static string ResolveTypedPath(string input, string currentPath)
    {
        input = WindowsPathIdentity.TrimShellQuotes(input);
        if (input.Length == 0)
        {
            return input;
        }

        if (WindowsPathIdentity.ExpandDriveRelative(input) is var expanded && expanded != input)
        {
            return expanded;
        }

        try
        {
            var full = Path.IsPathFullyQualified(currentPath)
                ? Path.GetFullPath(input, currentPath)
                : Path.GetFullPath(input);
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception ex)
        {
            Logger.Log($"アドレスバーの入力を解決できませんでした: {input}: {ex.GetType().Name}", LogLevel.Warning);
            return input;
        }
    }

    public void CancelPathEditing()
    {
        _resolvingAddressRequest = 0;
        IsEditingPath = false;
        PathText = CurrentAddressText();
    }

    private string CurrentAddressText() => SearchText.Length > 0 ? SearchText : ToPathText(CurrentPath);

    public void ClearSearch()
    {
        SearchText = "";
        PathText = ToPathText(CurrentPath);
    }

    internal IEnumerable<FileSystemEntry> ApplySort(List<FileSystemEntry> entries)
    {
        var grouped = entries.OrderByDescending(e => e.IsDirectory);
        IOrderedEnumerable<FileSystemEntry> sorted = SortKey switch
        {
            SortKeys.Modified => SortAscendingFlag
                ? grouped.ThenBy(e => e.Modified)
                : grouped.ThenByDescending(e => e.Modified),
            SortKeys.Created => SortAscendingFlag
                ? grouped.ThenBy(e => e.Created)
                : grouped.ThenByDescending(e => e.Created),
            SortKeys.Type => SortAscendingFlag
                ? grouped.ThenBy(e => e.TypeText, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenByDescending(e => e.TypeText, StringComparer.CurrentCultureIgnoreCase),
            SortKeys.Size => SortAscendingFlag
                ? grouped.ThenBy(e => e.Size ?? -1)
                : grouped.ThenByDescending(e => e.Size ?? -1),
            SortKeys.Location => SortAscendingFlag
                ? grouped.ThenBy(e => NameSortKey.Create(e.Location))
                : grouped.ThenByDescending(e => NameSortKey.Create(e.Location)),
            _ => SortAscendingFlag
                ? grouped.ThenBy(e => e.NameSortKey)
                : grouped.ThenByDescending(e => e.NameSortKey),
        };
        return SortKey is SortKeys.Modified or SortKeys.Created or SortKeys.Type or SortKeys.Size or SortKeys.Location
            ? sorted.ThenBy(e => e.NameSortKey)
            : sorted;
    }

    public void SetSelection(IReadOnlyList<FileSystemEntry> selection)
    {
        _selection = selection.ToList();
        TrimRetainedThumbnails();
        NotifySelectionCommandsChanged();
        OnPropertyChanged(nameof(CanCopyPath));
        OnPropertyChanged(nameof(CanCopySelectedPath));

        CancelSelectionSizeWalk();

        if (_previewEnabled && _showingSelectionSummary && !IsGalleryView && selection.Count == 1
            && ReferenceEquals(selection[0], SelectedEntry))
        {
            UpdatePreview();
        }

        if (selection.Count == 0)
        {
            SelectionText = "";
            SelectionModifiedText = "";
            return;
        }

        List<string> folderPaths = CurrentPath != FileSystemService.ComputerPath
            ? [.. selection.Where(e => e.IsDirectory).Select(e => e.FullPath)]
            : [];
        _selectionFolderTotal = 0;
        _selectionFolderCount = folderPaths.Count;
        _selectionFolderComputing = folderPaths.Count > 0;
        BuildSelectionTexts();

        if (_previewEnabled && !IsGalleryView && selection.Count > 1)
        {
            ShowSelectionSummary();
        }

        if (folderPaths.Count > 0)
        {
            var cts = new CancellationTokenSource();
            _selectionSizeCts = cts;
            _ = SumFolderSizesAsync(folderPaths, selection.Count > 1, cts.Token);
        }
    }

    private long _selectionFolderTotal;
    private int _selectionFolderCount;
    private bool _selectionFolderComputing;

    private Func<string>? _buildPreviewInfo;

    private void ShowPreviewInfo(Func<string> build)
    {
        _buildPreviewInfo = build;
        PreviewInfo = build();
    }

    private void RefreshSelectionTexts()
    {
        if (_selection.Count > 0 && SelectionText.Length > 0) BuildSelectionTexts();
        if (PreviewInfo.Length > 0 && _buildPreviewInfo is { } build) PreviewInfo = build();
    }

    private void BuildSelectionTexts()
    {
        SelectionModifiedText = _selection.Count == 1 && _selection[0].ModifiedText is { Length: > 0 } modified
            ? LocalizationService.Text("Text.Status.Modified", modified)
            : "";

        long fileSize = 0;
        var hasSize = false;
        var folders = 0;
        foreach (var entry in _selection)
        {
            if (entry.Size is { } size)
            {
                fileSize = checked(fileSize + size);
                hasSize = true;
            }

            if (entry.IsDirectory) folders++;
        }

        var files = _selection.Count - folders;
        var breakdown = folders > 0 && files > 0 ? " " + LocalizationService.Text("Text.Status.Breakdown", folders, files) : "";

        SelectionText = BuildSelectionText(_selection.Count, fileSize + _selectionFolderTotal,
            hasSize || _selectionFolderCount > 0, breakdown, _selectionFolderComputing);
    }

    private bool _showingSelectionSummary;

    private void ShowSelectionSummary()
    {
        _previewCts?.Cancel();
        _previewCts = new CancellationTokenSource();
        _showingSelectionSummary = true;
        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
        PreviewText = "";
        ShowPreviewInfo(() => SelectionText);
    }

    private void UpdatePreviewOrSummary()
    {
        if (_selection.Count > 1)
        {
            ShowSelectionSummary();
        }
        else
        {
            UpdatePreview();
        }
    }

    private CancellationTokenSource? _selectionSizeCts;

    private static string BuildSelectionText(int count, long size, bool hasSize, string breakdown, bool computing)
    {
        var sizeText = hasSize ? $" {FileSystemEntry.FormatSize(size)}{(computing ? "…" : "")}" : "";
        return LocalizationService.Text("Text.Status.ItemsSelected", count) + sizeText + breakdown;
    }

    private static System.IO.Enumeration.FileSystemEnumerable<long> EnumerateFileSizes(string folder, CancellationToken token)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };

        return new System.IO.Enumeration.FileSystemEnumerable<long>(
            folder,
            (ref SysEntry entry) => entry.Length,
            options)
        {
            ShouldIncludePredicate = (ref SysEntry entry) =>
            {
                token.ThrowIfCancellationRequested();
                return !entry.IsDirectory;
            },
            ShouldRecursePredicate = (ref SysEntry entry) =>
            {
                token.ThrowIfCancellationRequested();
                return !DirectoryLink.IsLink(ref entry);
            },
        };
    }

    private async Task SumFolderSizesAsync(List<string> folders, bool isMultiple, CancellationToken token)
    {
        await Task.Run(() =>
        {
            var total = 0L;
            var nextReport = Environment.TickCount64 + SelectionSizeReportIntervalMs;
            foreach (var folder in folders)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    NetworkAuthenticationError.ThrowIfDenied(folder, automatic: true);
                    var sizes = EnumerateFileSizes(folder, token);

                    foreach (var size in sizes)
                    {
                        if (token.IsCancellationRequested) { return; }
                        total += size;
                        if (Environment.TickCount64 >= nextReport)
                        {
                            nextReport = Environment.TickCount64 + SelectionSizeReportIntervalMs;
                            Post(total, computing: true);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    Logger.Log($"サイズ集計の対象フォルダーが見つからなくなりました: {folder}", LogLevel.Debug);
                }
                catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
                {
                    NetworkAuthenticationError.RecordDenial(folder, ex);
                    Logger.LogException($"共有への認証が拒否されたため、サイズの集計を止めました: {folder}", ex);
                    break;
                }
                catch (Exception ex)
                {
                    Logger.LogException($"フォルダーのサイズを集計できませんでした: {folder}", ex);
                }
            }

            Post(total, computing: false);

            void Post(long folderTotal, bool computing)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isDetached || token.IsCancellationRequested) { return; }
                    _selectionFolderTotal = folderTotal;
                    _selectionFolderComputing = computing;
                    BuildSelectionTexts();
                    if (_previewEnabled && !IsGalleryView && isMultiple)
                    {
                        ShowPreviewInfo(() => SelectionText);
                    }
                });
            }
        }, CancellationToken.None);
    }

    private const int SelectionSizeReportIntervalMs = 300;

    [RelayCommand]
    private void ToggleColumn(string key)
    {
        switch (key)
        {
            case SortKeys.Modified:
                ShowColModified = !ShowColModified;
                break;
            case SortKeys.Type:
                ShowColType = !ShowColType;
                break;
            case SortKeys.Size:
                ShowColSize = !ShowColSize;
                break;
            case SortKeys.Created:
                ShowColCreated = !ShowColCreated;
                break;
        }
    }

    public void MoveDetailColumn(DetailColumnViewModel source, DetailColumnViewModel target)
    {
        var sourceIndex = DetailColumns.IndexOf(source);
        var targetIndex = DetailColumns.IndexOf(target);
        if (sourceIndex >= 0 && targetIndex >= 0 && sourceIndex != targetIndex)
            DetailColumns.Move(sourceIndex, targetIndex);
    }

    private bool HasSelection => _selection.Count > 0;

    public bool CanCopyPath => !IsSettingsTab && (HasSelection || CanCopyFolderPath);

    public bool CanCopyFolderPath => !IsSettingsTab && !IsComputerRoot && CurrentPath.Length > 0;

    public bool CanCopySelectedPath => !IsSettingsTab && HasSelection;

    private bool HasModifiableSelection
        => !_lastListLoadFailed && _selection.Count > 0 && _selection.All(e => !WindowsPathIdentity.IsRoot(e.FullPath));

    private List<FileSystemEntry> ModifiableSelection
        => _lastListLoadFailed
            ? []
            : _selection.Where(e => !WindowsPathIdentity.IsRoot(e.FullPath)).ToList();

    private bool HasSingleSelection
        => !_lastListLoadFailed && _selection.Count == 1 && !WindowsPathIdentity.IsRoot(_selection[0].FullPath);

    public bool CanCreateNew
        => !_lastListLoadFailed && CurrentPath != FileSystemService.ComputerPath && !IsSettingsTab;

    [RelayCommand(CanExecute = nameof(HasModifiableSelection))]
    private void Cut() => SetClipboard(cut: true);

    [RelayCommand(CanExecute = nameof(HasModifiableSelection))]
    private void Copy() => SetClipboard(cut: false);

    private void SetClipboard(bool cut)
    {
        var targets = ModifiableSelection;
        if (targets.Count == 0)
        {
            return;
        }

        if (ClipboardFileService.SetFiles(targets.Select(e => e.FullPath).ToList(), cut))
        {
            SetStatus(cut ? "Text.Clipboard.Cut" : "Text.Clipboard.Copied", targets.Count);
            var message = StatusText;
            ToastRequested?.Invoke(this, new ToastRequest(
                LocalizationService.Text(cut ? "Text.Command.Cut" : "Text.Common.Copy"), message));
            PasteCommand.NotifyCanExecuteChanged();
        }
        else
        {
            Logger.Log($"クリップボードへファイルを設定できませんでした: {targets.Count}件, 切り取り={cut}", LogLevel.Warning);
            SetStatus("Text.Clipboard.WriteFailed");
        }
    }

    private bool CanPaste
        => !_lastListLoadFailed && CurrentPath != FileSystemService.ComputerPath && ClipboardFileService.HasFiles();

    public void NotifyClipboardChanged() => PasteCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(CanPaste))]
    private async Task PasteAsync()
    {
        if (_lastListLoadFailed || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        if (!ClipboardFileService.TryGetFiles(out var files, out var isCut, out var clipboardSequence))
        {
            Logger.Log("クリップボードのファイルを読み取れませんでした", LogLevel.Warning);
            SetStatus("Text.Clipboard.ReadFailed");
            return;
        }

        var hasVirtualFiles = files.Count == 0 && ClipboardFileService.HasVirtualFiles();
        if (files.Count == 0 && !hasVirtualFiles)
        {
            return;
        }

        var dest = CurrentPath;
        if (hasVirtualFiles)
        {
            var pasteInvokedAtUtc = DateTime.UtcNow;
            if (!ShellContextMenuService.InvokeDirectoryBackgroundVerb(0, dest, "paste"))
            {
                SetStatus("Text.Clipboard.VirtualPasteFailed");
                return;
            }

            FileUndoService.Clear();
            foreach (var delayMs in (int[])[500, 2000])
            {
                await Task.Delay(delayMs);
                if (NeedsShellRefreshBackup && LastListLoadStartUtc <= pasteInvokedAtUtc)
                {
                    ReloadAfterOperation();
                }
            }

            return;
        }

        var result = await PasteWorkflow.PasteFilesAsync(files, dest, isCut, clipboardSequence);
        if (result.IsSuccess)
        {
            ReloadAfterOperation();
        }
        else
        {
            await ReloadAfterOperationAsync(operationError: result.NativeErrorCode);

            if (!result.IsCancelled)
            {
                SetStatusError("Text.Op.PasteFailed", result.NativeErrorCode);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(HasModifiableSelection))]
    private Task DeleteAsync() => DeleteCoreAsync(permanent: false);

    [RelayCommand(CanExecute = nameof(HasModifiableSelection))]
    private Task DeletePermanent() => DeleteCoreAsync(permanent: true);

    private async Task DeleteCoreAsync(bool permanent)
    {
        var deletable = ModifiableSelection;
        if (deletable.Count == 0)
        {
            return;
        }

        var targets = deletable.Select(e => e.FullPath).ToList();
        var anchorIndex = _entries.IndexOf(deletable[0]);
        var folder = CurrentPath;
        var wasSearchResults = IsSearchResults;
        var knownPaths = CaptureSelectionPaths(targets);

        var recycled = new List<RecycledItem>();
        var (result, permanentlyDeleted) = await DeleteWorkflow.DeleteWithPermanentFallbackAsync(targets, permanent, recycled);

        FileUndoService.RecordDeleted(recycled);

        var userMoved = HasSelectionOutside(knownPaths);
        await ReloadAfterOperationAsync(operationError: result.NativeErrorCode);
        userMoved |= HasSelectionOutside(knownPaths)
                     || SearchText.Length > 0
                     || IsSearchResults != wasSearchResults
                     || IsLoadingAnotherFolder
                     || !WindowsPathIdentity.Instance.Equals(CurrentPath, folder);

        void SelectAdjacent()
        {
            if (anchorIndex >= 0 && Entries.Count > 0)
            {
                RevealEntry(Entries[Math.Min(anchorIndex, Entries.Count - 1)].FullPath, center: false);
            }
        }

        if (!result.IsSuccess)
        {
            if (!result.IsCancelled)
            {
                if (permanentlyDeleted > 0)
                {
                    SetStatusError("Text.Op.PermanentDeletedPartial", permanentlyDeleted, result.NativeErrorCode);
                }
                else
                {
                    SetStatusError("Text.Op.DeleteFailed", result.NativeErrorCode);
                }
            }

            if (!userMoved && _selection.Count == 0 && SelectedEntry is null)
            {
                SelectAdjacent();
            }

            await DeleteWorkflow.ReportDeleteFailureAsync(targets, result);

            if (result.IsCancelled && permanentlyDeleted > 0 && CanShowResultOver(folder))
            {
                SetStatus("Text.Op.PermanentDeleted", permanentlyDeleted);
            }

            return;
        }

        if (permanentlyDeleted > 0 && CanShowResultOver(folder))
        {
            SetStatus("Text.Op.PermanentDeleted", permanentlyDeleted);
        }

        if (!userMoved)
        {
            SelectAdjacent();
        }
    }

    public Task UndoLastOperationAsync() => ExecuteHistoryAsync(undo: true);

    public Task RedoLastOperationAsync() => ExecuteHistoryAsync(undo: false);

    public event Action<string, string>? RenamedByHistory;

    internal static IEnumerable<(string OldPath, string NewPath)> RenamedPairs(FileHistoryEntry? counterpart, bool undo)
        => (counterpart?.Transfers ?? [])
            .Select(transfer => undo
                ? (OldPath: transfer.DestinationPath, NewPath: transfer.SourcePath)
                : (OldPath: transfer.SourcePath, NewPath: transfer.DestinationPath))
            .Where(pair => WindowsPathIdentity.Instance.Equals(
                Path.GetDirectoryName(pair.OldPath), Path.GetDirectoryName(pair.NewPath)));

    private async Task ExecuteHistoryAsync(bool undo)
    {
        await FileHistoryGate.WaitAsync();
        try
        {
            var folder = CurrentPath;
            if (await FileHistoryExecutor.RunLatestAsync(undo) is not { Execution: var execution })
            {
                return;
            }

            if (execution.CompletedCount > 0 || !execution.OperationResult.IsSuccess)
            {
                await ReloadAfterOperationAsync(operationError: execution.OperationResult.NativeErrorCode);
            }

            foreach (var (oldPath, newPath) in RenamedPairs(execution.Counterpart, undo))
            {
                RenamedByHistory?.Invoke(oldPath, newPath);
            }

            if (execution.CompletedCount > 0 && CanShowResultOver(folder))
            {
                SetStatus(
                    undo ? "Text.Op.Undone" : "Text.Op.Redone",
                    execution.CompletedCount);
            }

            if (!execution.OperationResult.IsSuccess && !execution.OperationResult.IsCancelled)
            {
                SetStatusError(
                    undo ? "Text.Op.UndoFailed" : "Text.Op.RedoFailed",
                    execution.OperationResult.NativeErrorCode);
            }
        }
        finally
        {
            FileHistoryGate.Release();
        }
    }

    [RelayCommand(CanExecute = nameof(HasSingleSelection))]
    private void Rename()
    {
        if (_selection.Count == 1)
        {
            RenameRequested?.Invoke(this, _selection[0]);
        }
    }

    public async Task<string?> CommitRenameAsync(FileSystemEntry entry, string newName)
    {
        if (_isDetached) return null;
        _pendingNewItemPaths.Remove(entry.FullPath);

        var plan = RenameWorkflow.PlanRename(entry.FullPath, newName, entry.Name);
        if (plan.Status == RenamePlanStatus.InvalidChars)
        {
            SetStatus("Text.Rename.InvalidChars");
            return null;
        }

        if (plan.Status != RenamePlanStatus.Ready)
        {
            return null;
        }

        var newPath = plan.NewPath;
        var knownPaths = CaptureSelectionPaths([entry.FullPath, newPath]);
        var originalPath = entry.FullPath;
        var folder = CurrentPath;
        var destination = _destinationGeneration;
        RenameTargetCheck target;
        try
        {
            target = await RenameWorkflow.CheckTargetAsync(originalPath, plan, _lifetimeCts.Token);
        }
        catch (OperationCanceledException) { return null; }

        if (target.Status == RenameTargetStatus.Denied)
        {
            SetStatusError("Text.Op.RenameFailed", target.NativeErrorCode);
            return null;
        }

        var movedAway = destination != _destinationGeneration
            && (IsLoadingAnotherFolder || !WindowsPathIdentity.Instance.Equals(folder, CurrentPath));
        if (_isDetached || movedAway
            || !string.Equals(originalPath, entry.FullPath, StringComparison.Ordinal)) return null;
        if (target.Status == RenameTargetStatus.AlreadyExists)
        {
            SetStatus("Text.Rename.AlreadyExists", plan.Name);
            return null;
        }

        var outcome = await RenameWorkflow.RenameAsync(entry.FullPath, newPath);
        switch (outcome.Status)
        {
            case RenameStatus.Cancelled:
                return null;
            case RenameStatus.Failed:
                SetStatusError("Text.Op.RenameFailed", outcome.NativeErrorCode);
                return null;
            case RenameStatus.RevertedToOriginal:
                await ReloadAfterOperationAsync();
                SetStatus("Text.Rename.RevertedToOriginal");
                return null;
            case RenameStatus.StuckAsTemporary:
                await ReloadAfterOperationAsync(operationError: outcome.NativeErrorCode);
                SetStatus("Text.Rename.StuckAsTemporary", outcome.TemporaryName);
                return null;
        }

        var actualPath = outcome.ActualPath;
        knownPaths.Add(actualPath);
        var userMoved = HasSelectionOutside(knownPaths);
        await ReloadAfterOperationAsync();
        if (userMoved || SearchText.Length > 0 || IsLoadingAnotherFolder || HasSelectionOutside(knownPaths))
        {
            return actualPath;
        }

        RevealEntry(actualPath, center: false);

        return actualPath;
    }

    [RelayCommand]
    private void ShowProperties()
    {
        IReadOnlyList<string> targets = _selection.Count > 0
            ? [.. _selection.Select(entry => entry.FullPath)]
            : [CurrentPath];
        ShellContextMenuService.ShowProperties(0, targets);
    }

    [RelayCommand]
    private void SetSortKey(string key)
    {
        SetSort(key, SortAscendingFlag);
    }

    [RelayCommand]
    private void SetSortAscending(string ascending)
    {
        SetSort(SortKey, ascending == "True");
    }

    public async Task DropFilesAsync(IReadOnlyList<string> files, string destDir, bool move)
    {
        if (files.Count == 0 || destDir.Length == 0)
        {
            return;
        }

        var (effective, renameOnCollision) = PrepareDropOperation(files, destDir, move);
        if (effective.Count == 0)
        {
            return;
        }

        var currentPathAtStart = CurrentPath;
        var destinationAtStart = _destinationGeneration;
        bool UserMoved() => destinationAtStart != _destinationGeneration
            && (IsLoadingAnotherFolder || !WindowsPathIdentity.Instance.Equals(currentPathAtStart, CurrentPath));
        var movedCurrentPath = ResolveMovedCurrentPath(effective, currentPathAtStart, destDir, move);
        var completed = new List<FileOperationTransfer>();
        var started = FileUndoService.MarkStart();
        var result = await Task.Run(() => FileOperationService.CopyOrMove(
            effective, destDir, move, renameOnCollision, completed));
        FileUndoService.RecordCompletedTransfers(completed, move, started);
        string? navigationTarget = null;
        object? openFailure = null;
        var denial = result.NativeErrorCode;
        if (movedCurrentPath is not null && !UserMoved()
            && !NetworkAuthenticationError.IsDenialCode(denial)
            && WindowsPathIdentity.Instance.Equals(CurrentPath, currentPathAtStart))
        {
            var checkedPath = currentPathAtStart;
            bool Exists(string path)
            {
                checkedPath = path;
                return NetworkAuthenticationError.DirectoryExists(path);
            }

            try
            {
                navigationTarget = await Task.Run(() =>
                    result.IsSuccess || (!Exists(currentPathAtStart) && Exists(movedCurrentPath))
                        ? ResolveMovedFolderNavigationTarget(movedCurrentPath, destDir, currentPathAtStart, Exists)
                        : null);
            }
            catch (Exception ex) when (NetworkAuthenticationError.RecordDenial(checkedPath, ex))
            {
                Logger.LogException($"移動後のフォルダーを確認できませんでした: {checkedPath}", ex);
                openFailure = OpenFailedMessage(ex);
                denial = NetworkAuthenticationError.GetCode(ex) ?? 0;
                if (!WindowsPathIdentity.Instance.Equals(checkedPath, currentPathAtStart)
                    && Path.GetDirectoryName(currentPathAtStart.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } parent
                    && !WindowsPathIdentity.Instance.Equals(
                        NetworkAuthenticationError.GetAuthenticationRoot(parent),
                        NetworkAuthenticationError.GetAuthenticationRoot(checkedPath)))
                {
                    navigationTarget = parent;
                }
            }

            if (UserMoved()) navigationTarget = null;
        }

        if (navigationTarget is not null)
        {
            await NavigateToAsync(
                navigationTarget,
                record: false,
                allowPinnedPathUpdate: true);
        }
        else
        {
            await ReloadAfterOperationAsync(operationError: denial);
        }

        if (!result.IsSuccess && !result.IsCancelled)
        {
            SetStatusError("Text.Op.Failed", result.NativeErrorCode);
            return;
        }

        if (!CanShowResultOver(navigationTarget ?? currentPathAtStart)) return;
        if (openFailure is not null)
        {
            SetStatus("Text.Nav.OpenFailed", openFailure);
            return;
        }

        if (result.IsCancelled) return;
        SetStatus(move ? "Text.Op.Moved" : "Text.Op.Copied", effective.Count);
    }

    internal static (List<string> Effective, bool RenameOnCollision) PrepareDropOperation(
        IReadOnlyList<string> files,
        string destDir,
        bool move)
    {
        var sameDirectory = files
            .Where(file => WindowsPathIdentity.Instance.Equals(Path.GetDirectoryName(file), destDir))
            .ToHashSet(WindowsPathIdentity.Instance);
        var effective = move
            ? files.Where(file => !sameDirectory.Contains(file)).ToList()
            : files.ToList();
        return (effective, !move && sameDirectory.Count > 0);
    }

    internal static string? ResolveMovedCurrentPath(
        IReadOnlyList<string> sources,
        string currentPath,
        string destDir,
        bool move)
    {
        if (!move || currentPath == FileSystemService.ComputerPath)
        {
            return null;
        }

        foreach (var source in sources)
        {
            if (!WindowsPathIdentity.IsSelfOrDescendant(source, currentPath))
            {
                continue;
            }

            var sourceName = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar));
            if (sourceName.Length == 0)
            {
                return null;
            }

            var movedRoot = Path.Combine(destDir, sourceName);
            var relative = Path.GetRelativePath(source, currentPath);
            return relative == "." ? movedRoot : Path.Combine(movedRoot, relative);
        }

        return null;
    }

    internal static string ResolveMovedFolderNavigationTarget(
        string expectedPath,
        string destDir,
        string previousPath,
        Func<string, bool> directoryExists)
    {
        if (directoryExists(expectedPath))
        {
            return expectedPath;
        }

        if (directoryExists(destDir))
        {
            return destDir;
        }

        var parent = Path.GetDirectoryName(previousPath.TrimEnd(Path.DirectorySeparatorChar));
        return parent is { Length: > 0 } && directoryExists(parent)
            ? parent
            : FileSystemService.ComputerPath;
    }

    public async Task DropShortcutsAsync(IReadOnlyList<string> files, string destDir)
        => await DropShortcutsCoreAsync(files.Count, destDir,
            created => ShellLinkService.Create(files, destDir, created));

    internal async Task DropShellShortcutsAsync(IReadOnlyList<byte[]> idLists, string destDir)
        => await DropShortcutsCoreAsync(idLists.Count, destDir,
            created => ShellLinkService.CreateShellItems(idLists, destDir, created));

    private async Task DropShortcutsCoreAsync(
        int count, string destDir, Func<List<string>, FileOperationResult> create)
    {
        if (count == 0 || destDir.Length == 0)
        {
            return;
        }

        var folder = CurrentPath;
        var created = new List<string>();
        var result = await Task.Run(() => create(created));
        FileUndoService.RecordCreated(created);
        if (result.IsSuccess)
        {
            await ReloadAfterOperationAsync();
            if (CanShowResultOver(folder))
            {
                SetStatus("Text.Op.ShortcutsCreated", created.Count);
            }
        }
        else
        {
            await ReloadAfterOperationAsync(operationError: result.NativeErrorCode);

            if (!result.IsCancelled)
            {
                SetStatusError("Text.Op.Failed", result.NativeErrorCode);
            }
        }
    }

    public void CreateNewFolder()
    {
        if (!CanCreateNew)
        {
            return;
        }

        var baseName = LocalizationService.Text("Text.New.FolderName");
        _ = CreateNewItemAsync(directory => CreateUniqueDirectory(directory, baseName));
    }

    public void CreateNewFile(NewFileChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        if (!CanCreateNew)
        {
            return;
        }

        var stem = NewFileItemRules.BuildStem(choice);
        var extension = choice.Extension;
        var content = choice.Content;
        _ = CreateNewItemAsync(directory => CreateUniqueFile(directory, stem, extension, content));
    }

    private async Task CreateNewItemAsync(Func<string, string> create)
    {
        if (CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        var hadAddressInput = HasAddressInput;
        var entered = false;
        try
        {
            await _newItemGate.WaitAsync(_lifetimeCts.Token);
            entered = true;
            var currentPath = CurrentPath;
            var path = await Task.Run(() => create(currentPath), _lifetimeCts.Token);
            FileUndoService.RecordCreated([path]);
            Logger.Log($"新規作成しました: {path}");
            if (_isDetached || !WindowsPathIdentity.Instance.Equals(CurrentPath, currentPath))
            {
                return;
            }

            await ReloadAfterOperationAsync(keepTypedSearch: !hadAddressInput);
            if (_isDetached || SearchText.Length > 0 || IsLoadingAnotherFolder
                || !WindowsPathIdentity.Instance.Equals(CurrentPath, currentPath))
            {
                return;
            }

            var created = Entries.FirstOrDefault(e => string.Equals(e.FullPath, path, StringComparison.OrdinalIgnoreCase));
            if (created is not null)
            {
                SelectedEntry = created;
                if (HasAddressInput && !hadAddressInput)
                {
                    return;
                }

                _pendingNewItemPaths.Add(path);
                RenameRequested?.Invoke(this, created);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogException($"新規作成に失敗しました: {CurrentPath}", ex);
            SetStatus("Text.New.CreateFailed", ex.Message);
        }
        finally
        {
            if (entered)
            {
                _newItemGate.Release();
            }
        }
    }

    internal static string CreateUniqueDirectory(string directory, string baseName)
    {
        const int maxAttempts = 16;
        for (var attempt = 1; ; attempt++)
        {
            var path = GetUniquePath(directory, baseName);
            try
            {
                if (FileSystemService.TryCreateDirectory(path))
                {
                    return path;
                }
            }
            catch (Win32Exception ex) when (FileSystemService.IsAlreadyExistsError(ex))
            {
            }

            if (attempt >= maxAttempts)
            {
                throw new IOException("同名フォルダーとの競合が続いたため作成できませんでした");
            }
        }
    }

    internal static string CreateUniqueFile(string directory, string stem, string extension, NewFileContent? content = null)
    {
        const int maxAttempts = 16;
        FileStream? template = null;
        try
        {
            if (content is { Kind: NewFileContentKind.Template })
            {
                template = new FileStream(
                    content.TemplatePath ?? throw new ArgumentException("テンプレートのパスがありません", nameof(content)),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
            }

            for (var attempt = 1; ; attempt++)
            {
                var path = GetUniquePath(directory, stem, extension);
                FileStream output;
                try
                {
                    output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }
                catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is null
                                             && NetworkAuthenticationError.ItemExists(path))
                {
                    if (attempt >= maxAttempts)
                    {
                        throw new IOException("同名ファイルとの競合が続いたため作成できませんでした");
                    }

                    continue;
                }

                try
                {
                    using (output)
                    {
                        if (template is not null)
                        {
                            template.CopyTo(output);
                        }
                        else if (content is { Kind: NewFileContentKind.Bytes, Data: { Length: > 0 } data })
                        {
                            output.Write(data);
                        }
                    }

                    return path;
                }
                catch
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException)
                    {
                        Logger.Log($"書き込みに失敗した新規ファイルを削除できませんでした: {path} ({deleteError.Message})", LogLevel.Warning);
                    }

                    throw;
                }
            }
        }
        finally
        {
            template?.Dispose();
        }
    }

    public void KeepPendingNewItem(FileSystemEntry entry) => _pendingNewItemPaths.Remove(entry.FullPath);

    public async Task CancelPendingNewItemAsync(FileSystemEntry entry)
    {
        if (!_pendingNewItemPaths.Remove(entry.FullPath))
        {
            return;
        }

        var isDirectory = entry.IsDirectory;
        try
        {
            var deleted = await Task.Run(() =>
            {
                if (isDirectory)
                {
                    if (!Directory.Exists(entry.FullPath))
                    {
                        return false;
                    }

                    Directory.Delete(entry.FullPath);
                    return true;
                }

                var file = new FileInfo(entry.FullPath);
                if (!file.Exists || file.Length != 0)
                {
                    return false;
                }

                file.Delete();
                return true;
            }, _lifetimeCts.Token);
            if (!deleted)
            {
                return;
            }

            FileUndoService.ForgetCreatedPath(entry.FullPath);
            Logger.Log($"名前の入力が取り消されたため、新規作成した項目を削除しました: {entry.FullPath}");
            await ReloadAfterOperationAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogException($"新規作成を取り消せませんでした: {entry.FullPath}", ex);
            SetStatus(isDirectory ? "Text.New.UndoFailed" : "Text.New.FileUndoFailed", ex.Message);
        }
    }

    public bool CanOpenTerminal => !IsSettingsTab && !IsComputerRoot && CurrentPath.Length > 0;

    public string OpenTerminalText => LocalizationService.Text(
        TerminalLauncher.RunAsAdmin ? "Text.Common.OpenInTerminalAsAdmin" : "Text.Common.OpenInTerminal");

    public void NotifyTerminalOptionChanged() => OnPropertyChanged(nameof(OpenTerminalText));

    [RelayCommand(CanExecute = nameof(CanOpenTerminal))]
    private void OpenTerminal() => OpenTerminalAt(CurrentPath);

    public void OpenTerminalAt(string path)
    {
        if (TerminalLauncher.TryOpen(path) is { } error)
        {
            SetStatus("Text.Launch.TerminalFailed", error);
        }
    }

    [RelayCommand]
    private void OpenInExplorer()
        => OpenFolderInExplorer(CurrentPath == FileSystemService.ComputerPath ? null : CurrentPath);

    public string? OpenFolderInExplorer(string? path)
    {
        try
        {
            TrustedProcessLauncher.Start(
                "explorer.exe",
                path is null ? [] : [path],
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            return null;
        }
        catch (Exception ex)
        {
            Logger.LogException($"エクスプローラーを開けませんでした: {path ?? "PC"}", ex);
            SetStatus("Text.Launch.ExplorerFailed", ex.Message);
            return ex.Message;
        }
    }

    private static string GetUniquePath(string directory, string baseName, string extension = "")
    {
        NetworkAuthenticationError.ThrowIfDenied(directory, automatic: false);
        var candidate = Path.Combine(directory, baseName + extension);
        var i = 2;
        try
        {
            while (NetworkAuthenticationError.ItemExists(candidate))
            {
                candidate = Path.Combine(directory, $"{baseName} ({i}){extension}");
                i++;
            }
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(candidate, ex))
        {
            throw;
        }

        return candidate;
    }

    private void SetHistoryNavigationOwner(object? owner)
    {
        if (ReferenceEquals(_historyNavigationOwner, owner)) return;
        _historyNavigationOwner = owner;
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    private bool CanGoBack => !_isDetached && _historyNavigationOwner is null && _back.Count > 0;

    private bool CanGoForward => !_isDetached && _historyNavigationOwner is null && _forward.Count > 0;

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void GoBack() => _ = NavigateHistoryAsync(1, back: true);

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private void GoForward() => _ = NavigateHistoryAsync(1, back: false);

    private async Task NavigateHistoryAsync(int steps, bool back)
    {
        var history = back ? _back : _forward;
        if (_isDetached || _historyNavigationOwner is not null || steps <= 0 || history.Count == 0)
        {
            return;
        }

        var destinations = history.Take(Math.Min(steps, history.Count)).ToArray();
        var opposite = back ? _forward : _back;
        var origin = CurrentPath;
        var remaining = history.Skip(destinations.Length).ToArray();
        var oppositeHistory = destinations.Take(destinations.Length - 1).Reverse()
            .Append(origin).Concat(opposite).ToArray();
        var request = new TabNavigationRequest(destinations[^1],
            back ? remaining : oppositeHistory,
            back ? oppositeHistory : remaining);

        if (IsPinned)
        {
            PinnedNavigationRequested?.Invoke(request);
            return;
        }

        var owner = new object();
        SetHistoryNavigationOwner(owner);
        try
        {
            await NavigateToCoreAsync(request.Path, record: false, allowPinnedPathUpdate: false,
                forceRefresh: false, onNavigationCommitted: () =>
                    RestoreNavigationHistory(request.BackHistory, request.ForwardHistory),
                historyNavigationOwner: owner);
        }
        finally
        {
            if (ReferenceEquals(_historyNavigationOwner, owner))
            {
                SetHistoryNavigationOwner(null);
            }
        }
    }

    [RelayCommand]
    private async Task GoUpAsync()
    {
        if (_destinationGeneration == _initialDestinationGeneration)
        {
            await _initialNavigationTask;
            if (_destinationGeneration != _initialDestinationGeneration) return;
        }

        if (_isDetached || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        var from = CurrentPath;
        var parent = Directory.GetParent(CurrentPath);
        await NavigateToAsync(parent?.FullName ?? FileSystemService.ComputerPath);
        RevealEntry(from, center: true);
    }

    private HashSet<string> CaptureSelectionPaths(IEnumerable<string> targets)
    {
        _userClearedSelection = false;
        var paths = new HashSet<string>(targets, WindowsPathIdentity.Instance);
        paths.UnionWith(_selection.Select(e => e.FullPath));
        if (SelectedEntry is { } anchor)
        {
            paths.Add(anchor.FullPath);
        }

        return paths;
    }

    private bool HasSelectionOutside(HashSet<string> paths)
        => _selection.Exists(e => !paths.Contains(e.FullPath) && !IsAutoSelected(e))
           || (SelectedEntry is { } anchor && !paths.Contains(anchor.FullPath) && !IsAutoSelected(anchor))
           || (_userClearedSelection && _selection.Count == 0 && SelectedEntry is null);

    private void SelectFirstForGallery()
    {
        if (SelectedEntry is null)
        {
            SelectedEntry = Entries.FirstOrDefault();
            _autoSelectedEntry = SelectedEntry;
        }
    }

    private bool IsAutoSelected(FileSystemEntry? entry)
        => entry is not null && ReferenceEquals(entry, _autoSelectedEntry);

    private void RevealEntry(string path, bool center)
    {
        if (_isDetached || _entryByPath.GetValueOrDefault(path) is not { } entry || !_entries.Contains(entry))
        {
            return;
        }

        SelectedEntry = entry;
        RevealEntryRequested?.Invoke(this, new RevealRequest(entry, center));
    }

    private string _typeAheadPrefix = "";
    private DateTime _typeAheadAtUtc;

    internal Func<DateTime> TypeAheadClock { get; set; } = () => DateTime.UtcNow;

    private static readonly TimeSpan TypeAheadResetDelay = TimeSpan.FromSeconds(1);

    public bool TypeAheadSelect(string text)
    {
        if (IsSettingsTab || text.Length == 0 || char.IsControl(text[0]))
        {
            return false;
        }

        var now = TypeAheadClock();
        var expired = now - _typeAheadAtUtc > TypeAheadResetDelay;
        if (text[0] == ' ' && (expired || _typeAheadPrefix.Length == 0))
        {
            return false;
        }

        _typeAheadPrefix = expired ? text : _typeAheadPrefix + text;
        _typeAheadAtUtc = now;

        var index = FindTypeAheadIndex(_entries, _typeAheadPrefix, _entries.IndexOf(SelectedEntry!));
        if (index < 0)
        {
            return false;
        }

        var entry = _entries[index];
        SelectedEntry = entry;
        RevealEntryRequested?.Invoke(this, new RevealRequest(entry, Center: false));
        return true;
    }

    internal static int FindTypeAheadIndex(IReadOnlyList<FileSystemEntry> entries, string prefix, int currentIndex)
    {
        if (entries.Count == 0 || prefix.Length == 0)
        {
            return -1;
        }

        var boundaries = StringInfo.ParseCombiningCharacters(prefix);
        var first = prefix[..(boundaries.Length > 1 ? boundaries[1] : prefix.Length)];
        var repeating = boundaries.Length > 1;
        for (var i = 1; repeating && i < boundaries.Length; i++)
        {
            var end = i + 1 < boundaries.Length ? boundaries[i + 1] : prefix.Length;
            repeating = prefix.AsSpan(boundaries[i], end - boundaries[i]).SequenceEqual(first.AsSpan());
        }
        var needle = repeating ? first : prefix;
        var advance = repeating || boundaries.Length == 1;
        var start = Math.Max(0, (advance ? currentIndex + 1 : currentIndex) % entries.Count);

        for (var i = 0; i < entries.Count; i++)
        {
            var index = (start + i) % entries.Count;
            if (entries[index].DisplayName.StartsWith(needle, StringComparison.CurrentCultureIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    [RelayCommand]
    private Task RefreshAsync() => NavigateToAsync(CurrentPath, record: false, forceRefresh: true);

    internal Task ReloadAfterOperationAsync(bool keepTypedSearch = true, int operationError = 0)
    {
        var denied = NetworkAuthenticationError.IsDenialCode(operationError);
        if (denied && NetworkAuthenticationError.GetAuthenticationRoot(CurrentPath) is not null
            && !NetworkAuthenticationError.HasRecentDenial(CurrentPath))
        {
            HasSkippedChanges = true;
            _operationReloadPending = true;
            return Task.CompletedTask;
        }

        return NavigateToCoreAsync(CurrentPath, record: false, allowPinnedPathUpdate: false, forceRefresh: false,
            afterOperation: true, keepTypedSearch: keepTypedSearch, reuseDenial: denied);
    }

    private static void AlignFolderCase(IEnumerable<FileSystemEntry> entries, string folder)
    {
        foreach (var entry in entries) entry.AlignFolderCase(folder);
    }

    internal void FollowEntryFolderCase(string folder)
    {
        AlignFolderCase(_allEntries, folder);
        AlignFolderCase(_searchEntryByPath.Values, folder);
    }

    internal Task FollowCaseRenameAsync(string path)
    {
        if (!IsLoadingAnotherFolder && !HasAddressInput && SearchText.Length == 0)
        {
            return NavigateToAsync(path, record: false, allowPinnedPathUpdate: true, forceRefresh: true);
        }

        var oldPathText = ToPathText(CurrentPath);
        CurrentPath = path;
        if (!HasAddressInput && PathText == oldPathText) PathText = ToPathText(path);
        var title = FallbackTitle(path);
        if (string.Equals(Title, title, StringComparison.OrdinalIgnoreCase)) Title = title;
        BuildBreadcrumbs(path);
        UpdateLastBreadcrumbSubfolders();
        return Task.CompletedTask;
    }

    private void ReloadAfterOperation() => _ = ReloadAfterOperationAsync();

    private void SearchAgainAfterOperation()
    {
        if (!_operationReloadPending) return;
        _ = SearchRecursiveAsync(redoAfterOperation: true);
    }

    private bool CanShowResultOver(string folder)
        => !_lastListLoadFailed && WindowsPathIdentity.Instance.Equals(CurrentPath, folder);

    [RelayCommand]
    private void NavigateToPath(string path)
        => _ = NavigateToBreadcrumbAsync(path);

    internal async Task NavigateToBreadcrumbAsync(string path)
    {
        var child = Breadcrumbs.SkipWhile(segment => segment.Path != path).Skip(1).FirstOrDefault()?.Path;
        await NavigateToAsync(path);
        if (child is not null && WindowsPathIdentity.Instance.Equals(CurrentPath, path))
        {
            RevealEntry(child, center: true);
        }
    }

    [RelayCommand]
    private void SetViewMode(string mode)
    {
        if (!CanChangeViewMode || !Enum.TryParse<ViewMode>(mode, out var value))
        {
            return;
        }

        if (value == ViewMode.Gallery)
        {
            EnterGallery();
            return;
        }

        ViewMode = value;
    }

    [RelayCommand]
    private void ToggleShowHidden() => _options.ShowHidden = !_options.ShowHidden;

    [RelayCommand]
    private void ToggleShowExtensions() => _options.ShowExtensions = !_options.ShowExtensions;

    [RelayCommand]
    private void ToggleShowCheckBoxes() => _options.ShowCheckBoxes = !_options.ShowCheckBoxes;

    [RelayCommand]
    private void TogglePin() => IsPinned = !IsPinned;

    partial void OnIsPinnedChanged(bool value)
    {
        if (!value)
        {
            return;
        }

        if (_historyNavigationOwner is not null)
        {
            Interlocked.Increment(ref _navigationGeneration);
            _destinationGeneration++;
            SetHistoryNavigationOwner(null);
            SetListLoadState(loading: false, failed: _lastListLoadFailed);
            HasSkippedChanges |= _changesSkippedBeforeLoad;
            _changesSkippedBeforeLoad = false;
            if (SearchText.Length > 0)
            {
                SearchAgainAfterOperation();
            }
            else if (HasSkippedChanges)
            {
                ReloadForExternalChange();
            }
        }
        _back.Clear();
        _forward.Clear();
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void CloseSelf() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
