using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private const int CurrentDetailColumnDefaultsVersion = 1;
    private const double LegacySizeColumnDefaultWidth = 100;
    private const double SizeColumnDefaultWidth = 60;

    private readonly AppSettings _settings;
    private readonly FolderViewSettingsService _folderViewSettings;
    private DispatcherTimer? _settingsSaveTimer;

    private bool _isResettingSettings;

    private bool _isPropagatingCompactView;

    public AppSettings Settings => _settings;

    public ObservableCollection<TabViewModel> Tabs { get; } = new();

    public ObservableCollection<object> SidebarItems { get; } = new();

    public ShellOptions Options { get; }

    public ObservableCollection<BookmarkNode> BookmarkItems { get; } = new();

    [ObservableProperty]
    private TabViewModel? _selectedTab;

    public string WindowTitle
        => SelectedTab is { } tab && tab.Title.Length > 0 ? $"{tab.Title} - Kiriha" : "Kiriha";

    partial void OnSelectedTabChanged(TabViewModel? oldValue, TabViewModel? newValue)
    {
        if (_isMovingTab)
        {
            return;
        }

        OnPropertyChanged(nameof(WindowTitle));
        newValue?.EnsureCurrentPathAvailable();
        if (SidebarTreeSyncActive)
        {
            _ = SyncSidebarTreeToCurrentPathAsync();
        }

        oldValue?.SuspendGalleryVideo();
        newValue?.ResumeGalleryVideo();

        if (newValue is not { IsGalleryView: true })
        {
            IsGalleryFullScreen = false;
        }

        NotifyGalleryEdgeToEdge();
    }

    [ObservableProperty]
    private bool _showStatusBar = true;

    [RelayCommand]
    private void ToggleStatusBar() => ShowStatusBar = !ShowStatusBar;

    [ObservableProperty]
    private double _previewWidth = AppSettings.DefaultPreviewWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GalleryThumbSize))]
    private double _galleryStripHeight = AppSettings.DefaultGalleryStripHeight;

    public double GalleryThumbSize => Math.Clamp(GalleryStripHeight - 36, 18, 424);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGalleryChromeVisible))]
    private bool _isGalleryFullScreen;

    public bool IsGalleryChromeVisible => !IsGalleryFullScreen;

    [ObservableProperty]
    private bool _isWindowMaximized;

    partial void OnIsWindowMaximizedChanged(bool value) => NotifyGalleryEdgeToEdge();

    partial void OnIsGalleryFullScreenChanged(bool value) => NotifyGalleryEdgeToEdge();

    public bool IsGalleryEdgeToEdge
        => IsGalleryFullScreen || (IsWindowMaximized && SelectedTab is { IsGalleryView: true });

    public Thickness ContentIslandMargin => IsGalleryEdgeToEdge ? default : new Thickness(0, 6, 6, 6);

    public CornerRadius ContentIslandCornerRadius => IsGalleryEdgeToEdge ? default : new CornerRadius(10);

    public bool IsContentIslandOutlineVisible => !IsGalleryEdgeToEdge;

    public Thickness GalleryImageMargin => IsGalleryEdgeToEdge ? default : new Thickness(18, 18, 18, 6);

    private void NotifyGalleryEdgeToEdge()
    {
        OnPropertyChanged(nameof(IsGalleryEdgeToEdge));
        OnPropertyChanged(nameof(ContentIslandMargin));
        OnPropertyChanged(nameof(ContentIslandCornerRadius));
        OnPropertyChanged(nameof(IsContentIslandOutlineVisible));
        OnPropertyChanged(nameof(GalleryImageMargin));
    }

    private readonly Stack<string> _closedTabPaths = new();

    [ObservableProperty]
    private bool _showSidebar = true;

    [ObservableProperty]
    private double _sidebarWidth = AppSettings.DefaultSidebarWidth;

    [ObservableProperty]
    private double _verticalTabWidth = AppSettings.DefaultVerticalTabWidth;

    [ObservableProperty]
    private bool _showPreviewPane;

    partial void OnShowSidebarChanged(bool value)
    {
        _settings.ShowSidebar = value;
        SaveSettings();
    }

    partial void OnShowStatusBarChanged(bool value)
    {
        _settings.ShowStatusBar = value;
        SaveSettings();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSidebarQuickAccess))]
    [NotifyPropertyChangedFor(nameof(IsSidebarTree))]
    [NotifyPropertyChangedFor(nameof(IsSidebarBookmarks))]
    private Models.SidebarMode _sidebarMode;

    public bool IsSidebarQuickAccess
    {
        get => SidebarMode == Models.SidebarMode.QuickAccess;
        set { if (value) { SidebarMode = Models.SidebarMode.QuickAccess; } else { OnPropertyChanged(); } }
    }

    public bool IsSidebarTree
    {
        get => SidebarMode == Models.SidebarMode.Tree;
        set { if (value) { SidebarMode = Models.SidebarMode.Tree; } else { OnPropertyChanged(); } }
    }

    public bool IsSidebarBookmarks
    {
        get => SidebarMode == Models.SidebarMode.Bookmarks;
        set { if (value) { SidebarMode = Models.SidebarMode.Bookmarks; } else { OnPropertyChanged(); } }
    }

    public ObservableCollection<Models.FolderTreeNode> SidebarTreeRoots { get; } = [];

    public FolderTreeRows SidebarTreeRows { get; } = [];

    private Models.FolderTreeNode? _sidebarTreeSelectedItem;

    public Models.FolderTreeNode? SidebarTreeSelectedItem
    {
        get => _sidebarTreeSelectedItem;
        set
        {
            if (value is not null && SetProperty(ref _sidebarTreeSelectedItem, value) && !IsSyncingSidebarTree)
            {
                _treeUserSelectionVersion++;
            }
        }
    }

    internal void RestoreSidebarTreeSelection(Action<Models.FolderTreeNode> select)
    {
        if (SidebarTreeSelectedItem is not { } node || !SidebarTreeRows.Contains(node))
        {
            return;
        }

        _sidebarTreeSyncDepth++;
        try
        {
            select(node);
        }
        finally
        {
            _sidebarTreeSyncDepth--;
        }
    }

    private void ClearDiscardedTreeSelection()
    {
        if (_sidebarTreeSelectedItem is { IsDiscarded: true })
        {
            SetProperty(ref _sidebarTreeSelectedItem, null, nameof(SidebarTreeSelectedItem));
        }
    }

    partial void OnSidebarModeChanged(Models.SidebarMode value)
    {
        _settings.SidebarMode = value.ToString();
        SaveSettings();
        if (value == Models.SidebarMode.Tree)
        {
            EnsureSidebarTree();
            if (SidebarTreeSyncActive)
            {
                _ = SyncSidebarTreeToCurrentPathAsync();
            }
        }
    }

    [ObservableProperty]
    private bool _sidebarTreeSyncActive = true;

    partial void OnSidebarTreeSyncActiveChanged(bool value)
    {
        _settings.SidebarTreeSyncActive = value;
        SaveSettings();
        if (value)
        {
            _ = SyncSidebarTreeToCurrentPathAsync();
        }
    }

    private int _treeSyncGeneration;

    private int _sidebarTreeSyncDepth;

    internal bool IsSyncingSidebarTree => _sidebarTreeSyncDepth > 0 || SidebarTreeRows.IsChanging;

    private int _treeUserSelectionVersion;

    public async Task SyncSidebarTreeToCurrentPathAsync()
    {
        try
        {
            await SyncSidebarTreeToCurrentPathCoreAsync();
        }
        catch (Exception ex)
        {
            Logger.LogException("サイドバーツリーの現在地同期に失敗しました", ex);
        }
    }

    private async Task SyncSidebarTreeToCurrentPathCoreAsync()
    {
        if (!IsSidebarTree || SidebarTreeRoots.Count == 0
            || SelectedTab is not { IsSettingsTab: false } tab)
        {
            return;
        }

        var path = tab.CurrentPath;
        var generation = Interlocked.Increment(ref _treeSyncGeneration);
        var userSelection = _treeUserSelectionVersion;
        var node = SidebarTreeRoots[0];

        if (path == FileSystemService.ComputerPath)
        {
            SelectTreeNode(node);
            return;
        }

        node.IsExpanded = true;
        await node.EnsureChildrenAsync();
        if (generation != _treeSyncGeneration || userSelection != _treeUserSelectionVersion)
        {
            return;
        }

        var reloaded = false;
        while (!WindowsPathIdentity.Instance.Equals(node.Path, path))
        {
            var next = node.Children.FirstOrDefault(c => IsSelfOrAncestorOf(c.Path, path));
            if (next is null && !reloaded && !node.LoadFailed)
            {
                reloaded = true;
                var parent = node;
                if (await Task.Run(() => HasUnlistedTreeChild(parent, path, parent.ShowHidden())))
                {
                    if (generation != _treeSyncGeneration || userSelection != _treeUserSelectionVersion)
                    {
                        return;
                    }

                    node = await ReloadTreeNodeAsync(parent);
                    ReselectTreeNodeByPath(SidebarTreeRoots[0]);
                    ClearDiscardedTreeSelection();
                }

                if (generation != _treeSyncGeneration || userSelection != _treeUserSelectionVersion)
                {
                    return;
                }

                continue;
            }

            if (next is null)
            {
                Logger.Log(
                    $"ツリー同期: {node.Name} (子 {node.Children.Count} 件) から {path} へ降下できませんでした",
                    LogLevel.Warning);
                return;
            }

            node = next;
            node.IsExpanded = true;
            await node.EnsureChildrenAsync();
            if (generation != _treeSyncGeneration || userSelection != _treeUserSelectionVersion)
            {
                return;
            }
        }

        SelectTreeNode(node);
    }

    private static bool HasUnlistedTreeChild(Models.FolderTreeNode node, string path, bool showHidden)
    {
        if (node.Kind == Models.FolderTreeNode.NodeKind.Computer)
        {
            return HasUnlistedDrive(path, static root => FileSystemService.IsDriveReady(new DriveInfo(root)));
        }

        if (node.Path.Length == 0 || !IsSelfOrAncestorOf(node.Path, path))
        {
            return false;
        }

        var segments = Path.GetRelativePath(node.Path, path)
            .Split(TreeInputSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var child = Path.Combine(node.Path, segments[0]);
        try
        {
            NetworkAuthenticationError.ThrowIfDenied(child, automatic: true);
            var directory = new DirectoryInfo(child);
            return directory.Exists && FileSystemService.IsListed(directory.Attributes, showHidden);
        }
        catch (Exception ex)
        {
            NetworkAuthenticationError.RecordDenial(child, ex);
            Logger.LogException($"ツリー同期の移動先を確認できませんでした: {child}", ex);
            return false;
        }
    }

    internal static bool HasUnlistedDrive(string path, Func<string, bool> isReady)
    {
        if (Path.GetPathRoot(path) is not [var letter, ':', '\\'] root || !char.IsAsciiLetter(letter))
        {
            return false;
        }

        try
        {
            return isReady(root);
        }
        catch (Exception ex)
        {
            Logger.LogException($"ツリー同期の移動先のドライブを確認できませんでした: {root}", ex);
            return false;
        }
    }

    private void SelectTreeNode(Models.FolderTreeNode? node)
    {
        if (node is null)
        {
            return;
        }

        if (!node.LoadFailed)
        {
            node.IsExpanded = true;
        }

        if (ReferenceEquals(SidebarTreeSelectedItem, node))
        {
            return;
        }

        AssignTreeSelection(node);
    }

    private void AssignTreeSelection(Models.FolderTreeNode node)
    {
        _sidebarTreeSyncDepth++;
        try
        {
            SidebarTreeSelectedItem = node;
        }
        finally
        {
            _sidebarTreeSyncDepth--;
        }
    }

    private void ReselectTreeNodeByPath(Models.FolderTreeNode root)
    {
        if (SidebarTreeSelectedItem?.Path is { Length: > 0 } path
            && FindLoadedNodeByPath(root, path) is { } node)
        {
            AssignTreeSelection(node);
        }

        ClearDiscardedTreeSelection();
    }

    private static bool IsSelfOrAncestorOf(string candidate, string target)
        => WindowsPathIdentity.IsSelfOrDescendant(candidate, target);

    private void EnsureSidebarTree()
    {
        if (SidebarTreeRoots.Count > 0)
        {
            return;
        }

        var root = new Models.FolderTreeNode
        {
            Name = LocalizationService.Text("Text.Tree.Computer"),
            Path = FileSystemService.ComputerPath,
            Icon = "💻",
            Kind = Models.FolderTreeNode.NodeKind.Computer,
            ShowHidden = () => Options.ShowHidden,
        };
        SidebarTreeRoots.Add(root);
        SidebarTreeRows.SetRoot(root);
        root.IsExpanded = true;
    }

    private Models.NewTreeItemNode? _treeInputNode;

    private Models.FolderTreeNode? _treeInputParent;

    private int _treeInputGeneration;

    private int _treeValidationGeneration;

    private static readonly TimeSpan TreeValidationDelay = TimeSpan.FromMilliseconds(150);

    private Models.NewTreeItemNode? _committingTreeItem;

    public async Task BeginNewTreeItemAsync(bool isFile, Models.FolderTreeNode? node = null)
    {
        if (!IsSidebarTree || SidebarTreeRoots.Count == 0)
        {
            return;
        }

        CancelNewTreeItem();
        if ((node ?? SidebarTreeSelectedItem) is not Models.FolderTreeNode { Path.Length: > 0, IsDiscarded: false } target
            || target is Models.NewTreeItemNode)
        {
            return;
        }

        var generation = _treeInputGeneration;
        try
        {
            target.IsExpanded = true;
            await target.EnsureChildrenAsync();
        }
        catch (Exception ex)
        {
            Logger.LogException($"新規作成先の子フォルダーを列挙できませんでした: {target.Path}", ex);
        }

        if (generation != _treeInputGeneration || target.IsDiscarded)
        {
            return;
        }

        var input = new Models.NewTreeItemNode
        {
            Name = "",
            Path = "",
            Icon = isFile ? "📄" : "📁",
            IsFile = isFile,
        };
        input.PropertyChanged += TreeInputNode_PropertyChanged;
        _treeInputNode = input;
        _treeInputParent = target;
        target.Children.Insert(0, input);
    }

    private void TreeInputNode_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Models.NewTreeItemNode.EditText)
            && sender is Models.NewTreeItemNode node
            && ReferenceEquals(node, _treeInputNode)
            && _treeInputParent is { } parent)
        {
            var generation = ++_treeValidationGeneration;
            node.ValidationError = ValidateNewTreeItemFormat(node.EditText);
            if (node.ValidationError is null)
            {
                _ = ValidateNewTreeItemExistenceAsync(node, parent.Path, node.EditText, generation);
            }
        }
    }

    private async Task ValidateNewTreeItemExistenceAsync(
        Models.NewTreeItemNode node, string parentPath, string input, int generation)
    {
        await Task.Delay(TreeValidationDelay);
        if (generation != _treeValidationGeneration)
        {
            return;
        }

        var name = input.Trim();
        var exists = await Task.Run(() =>
        {
            try
            {
                return !IsShareDenied(parentPath) && NewTreeItemExists(parentPath, name);
            }
            catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
            {
                NetworkAuthenticationError.RecordDenial(parentPath, ex);
                return false;
            }
        });
        if (exists && generation == _treeValidationGeneration && ReferenceEquals(node, _treeInputNode))
        {
            node.ValidationError = LocalizationService.Text("Text.Tree.NewItemExists", name);
        }
    }

    public void CancelNewTreeItem()
    {
        _treeInputGeneration++;
        if (_treeInputNode is { } node)
        {
            RemoveTreeInput(node);
        }
    }

    public bool IsNewTreeItem(Models.NewTreeItemNode node) => ReferenceEquals(node, _treeInputNode);

    private void RemoveTreeInput(Models.NewTreeItemNode node)
    {
        if (!ReferenceEquals(node, _treeInputNode))
        {
            return;
        }

        node.PropertyChanged -= TreeInputNode_PropertyChanged;
        var parent = _treeInputParent;
        _treeInputNode = null;
        _treeInputParent = null;
        parent?.Children.Remove(node);
    }

    public async Task<bool> CommitNewTreeItemAsync()
    {
        if (_treeInputNode is not { } node || _treeInputParent is not { } parent
            || ReferenceEquals(node, _committingTreeItem))
        {
            return true;
        }

        var name = node.EditText.Trim();
        if (name.Length == 0)
        {
            node.ValidationError = LocalizationService.Text("Text.Tree.NewItemEmpty");
            return false;
        }

        if (ValidateNewTreeItemFormat(name) is { } error)
        {
            node.ValidationError = error;
            return false;
        }

        _committingTreeItem = node;
        _treeValidationGeneration++;
        try
        {
            var (denial, exists) = await Task.Run(() =>
            {
                try
                {
                    NetworkAuthenticationError.ThrowIfDenied(parent.Path, automatic: false);
                    return ((string?)null, NewTreeItemExists(parent.Path, name));
                }
                catch (Exception ex) when (ex is IOException || NetworkAuthenticationError.GetCode(ex) is not null)
                {
                    NetworkAuthenticationError.RecordDenial(parent.Path, ex);
                    return (ex.Message, false);
                }
            });
            if (!ReferenceEquals(node, _treeInputNode))
            {
                return true;
            }

            if (denial is not null)
            {
                node.ValidationError = LocalizationService.Text("Text.Tree.CreateFailed", denial);
                return false;
            }

            if (exists)
            {
                node.ValidationError = LocalizationService.Text("Text.Tree.NewItemExists", name);
                return false;
            }

            var segments = name.Split(TreeInputSeparators, StringSplitOptions.RemoveEmptyEntries);
            var isFile = node.IsFile;
            var userSelection = _treeUserSelectionVersion;
            string? firstCreatedDirectory = null;
            try
            {
                var undoRoot = await Task.Run(() =>
                {
                    var dirPath = isFile
                        ? Path.Combine([parent.Path, .. segments[..^1]])
                        : Path.Combine([parent.Path, .. segments]);
                    var current = parent.Path;
                    var directorySegments = isFile ? segments[..^1] : segments;
                    foreach (var segment in directorySegments)
                    {
                        current = Path.Combine(current, segment);
                        if (FileSystemService.TryCreateDirectory(current))
                        {
                            firstCreatedDirectory ??= current;
                        }
                    }

                    if (isFile)
                    {
                        var filePath = Path.Combine(dirPath, segments[^1]);
                        using var stream = new FileStream(filePath, FileMode.CreateNew);
                        return firstCreatedDirectory ?? filePath;
                    }

                    return firstCreatedDirectory;
                });
                if (undoRoot is not null)
                {
                    FileUndoService.RecordCreated([undoRoot]);
                    Logger.Log($"ツリーから新規作成しました: {undoRoot}");
                }
            }
            catch (Exception ex)
            {
                Logger.LogException($"ツリーからの新規作成に失敗しました: {parent.Path} / {name}", ex);
                node.ValidationError = LocalizationService.Text("Text.Tree.CreateFailed", ex.Message);
                if (firstCreatedDirectory is not null)
                {
                    FileUndoService.RecordCreated([firstCreatedDirectory]);
                    await ReloadTreeNodeAsync(parent);
                    ReselectTreeNodeByPath(SidebarTreeRoots[0]);
                }

                return false;
            }

            RemoveTreeInput(node);
            var current = await ReloadTreeNodeAsync(parent);
            var walked = parent.Path;
            Models.FolderTreeNode? reveal = null;
            var folderDepth = isFile ? segments.Length - 1 : segments.Length;
            for (var i = 0; i < folderDepth; i++)
            {
                walked = Path.Combine(walked, segments[i]);
                await current.EnsureChildrenAsync();
                var child = current.Children.FirstOrDefault(
                    c => WindowsPathIdentity.Instance.Equals(c.Path, walked));
                if (child is null)
                {
                    break;
                }

                reveal = child;
                current = child;
            }

            if (userSelection == _treeUserSelectionVersion)
            {
                SelectTreeNode(reveal);
                ClearDiscardedTreeSelection();
            }
            else
            {
                ReselectTreeNodeByPath(SidebarTreeRoots[0]);
            }

            return true;
        }
        finally
        {
            if (ReferenceEquals(node, _committingTreeItem)) _committingTreeItem = null;
        }
    }

    private static readonly char[] TreeInputSeparators = ['/', '\\'];

    private static readonly string[] ReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    internal static bool NewTreeItemExists(string parentPath, string name)
    {
        var fullPath = Path.Combine([parentPath, .. name.Split(TreeInputSeparators, StringSplitOptions.RemoveEmptyEntries)]);
        return NetworkAuthenticationError.ItemExists(fullPath);
    }

    internal static string? ValidateNewTreeItemFormat(string input)
    {
        var name = input.Trim();
        if (name.Length == 0)
        {
            return LocalizationService.Text("Text.Tree.NewItemEmpty");
        }

        var segments = name.Split(TreeInputSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return LocalizationService.Text("Text.Tree.NewItemInvalid", name);
        }

        foreach (var segment in segments)
        {
            if (segment is "." or ".."
                || segment.EndsWith('.') || segment.EndsWith(' ')
                || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || ReservedDeviceNames.Contains(
                    segment.Split('.')[0].TrimEnd(), StringComparer.OrdinalIgnoreCase))
            {
                return LocalizationService.Text("Text.Tree.NewItemInvalid", segment);
            }
        }

        return null;
    }

    public Task RefreshSidebarTreeAsync()
    {
        if (SidebarTreeRoots.Count == 0)
        {
            return Task.CompletedTask;
        }

        CancelNewTreeItem();
        _treeRefreshRequested = true;
        if (_treeRefreshTask is not { IsCompleted: false })
        {
            _treeRefreshTask = RunTreeRefreshAsync();
        }

        return _treeRefreshTask;
    }

    private async Task<Models.FolderTreeNode> ReloadTreeNodeAsync(Models.FolderTreeNode node)
    {
        while (_treeRefreshTask is { IsCompleted: false } running) await running;
        node = Live(node);
        await (_treeRefreshTask = ReloadAsync(node));
        return Live(node);

        Models.FolderTreeNode Live(Models.FolderTreeNode target)
            => target.IsDiscarded ? FindLoadedNodeByPath(SidebarTreeRoots[0], target.Path) ?? target : target;

        async Task ReloadAsync(Models.FolderTreeNode target)
        {
            try
            {
                await ReloadNodeRecursivelyAsync(target, target);
            }
            catch (Exception ex)
            {
                Logger.LogException($"ツリーの再列挙に失敗しました: {target.Path}", ex);
            }

            await RunTreeRefreshAsync();
        }
    }

    private Task? _treeRefreshTask;
    private bool _treeRefreshRequested;

    private async Task RunTreeRefreshAsync()
    {
        while (_treeRefreshRequested)
        {
            _treeRefreshRequested = false;
            try
            {
                RefreshTreeIcons();
                var root = SidebarTreeRoots[0];
                await ReloadNodeRecursivelyAsync(root, root);
                ReselectTreeNodeByPath(root);
            }
            catch (Exception ex)
            {
                Logger.LogException("ツリーの再列挙に失敗しました", ex);
            }
        }
    }

    internal static async Task ReloadNodeRecursivelyAsync(
        Models.FolderTreeNode fresh, Models.FolderTreeNode previous)
    {
        if (!previous.HasLoadedChildren)
        {
            return;
        }

        var old = new Dictionary<string, Models.FolderTreeNode>(WindowsPathIdentity.Instance);
        foreach (var child in previous.Children)
        {
            if (ReloadKeyOf(child) is { } key)
            {
                old[key] = child;
            }
        }

        await (ReferenceEquals(fresh, previous) || !fresh.HasLoadedChildren
            ? fresh.ReloadChildrenAsync()
            : fresh.EnsureChildrenAsync());

        if (fresh.FailedAt is not null)
        {
            if (!ReferenceEquals(fresh, previous) && fresh.TryAdoptChildren(previous) && previous.IsExpanded)
            {
                fresh.IsExpanded = true;
            }

            return;
        }

        foreach (var child in fresh.Children.ToArray())
        {
            if (ReloadKeyOf(child) is not { } key || !old.TryGetValue(key, out var prev))
            {
                continue;
            }

            var openedByUser = child.HasLoadedChildren;
            var reload = ReloadNodeRecursivelyAsync(child, prev);
            if (prev.IsExpanded && !openedByUser)
            {
                child.IsExpanded = true;
            }

            await reload;
        }
    }

    private static string? ReloadKeyOf(Models.FolderTreeNode node)
        => node.Path.Length > 0
            ? node.Path
            : node.Kind == Models.FolderTreeNode.NodeKind.Computer ? "\0computer" : null;

    internal static Models.FolderTreeNode? FindLoadedNodeByPath(Models.FolderTreeNode node, string path)
    {
        if (node.Path.Length > 0 && WindowsPathIdentity.Instance.Equals(node.Path, path))
        {
            return node;
        }

        foreach (var child in node.Children)
        {
            if (FindLoadedNodeByPath(child, path) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    public void CollapseSidebarTree()
    {
        CancelNewTreeItem();
        _sidebarTreeSyncDepth++;
        try
        {
            foreach (var root in SidebarTreeRoots)
            {
                foreach (var child in root.Children)
                {
                    CollapseRecursively(child);
                }
            }
        }
        finally
        {
            _sidebarTreeSyncDepth--;
        }
    }

    private static void CollapseRecursively(Models.FolderTreeNode node)
    {
        node.IsExpanded = false;
        foreach (var child in node.Children)
        {
            CollapseRecursively(child);
        }
    }

    partial void OnPreviewWidthChanged(double value)
    {
        _settings.PreviewWidth = value;
    }

    partial void OnGalleryStripHeightChanged(double value)
    {
        _settings.GalleryStripHeight = value;
    }

    partial void OnSidebarWidthChanged(double value)
    {
        _settings.SidebarWidth = value;
    }

    public const double MinVerticalTabWidth = 96;

    public const double MaxVerticalTabWidth = 420;

    partial void OnVerticalTabWidthChanged(double value)
    {
        _settings.VerticalTabWidth = value;
    }

    public const double MinVerticalTabHeight = 26;

    public const double MaxVerticalTabHeight = 60;

    public double VerticalTabHeight
    {
        get => _settings.VerticalTabHeight;
        set
        {
            var clamped = Math.Round(Math.Clamp(
                double.IsFinite(value) ? value : AppSettings.DefaultVerticalTabHeight, MinVerticalTabHeight, MaxVerticalTabHeight));
            if (Math.Abs(_settings.VerticalTabHeight - clamped) < 0.01)
            {
                return;
            }

            _settings.VerticalTabHeight = clamped;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    partial void OnShowPreviewPaneChanged(bool value)
    {
        _settings.ShowPreviewPane = value;
        SaveSettings();
        foreach (var tab in Tabs)
        {
            tab.SetPreviewEnabled(value);
        }
    }

    [RelayCommand]
    private void ToggleSidebar() => ShowSidebar = !ShowSidebar;

    [RelayCommand]
    private void TogglePreviewPane() => ShowPreviewPane = !ShowPreviewPane;

    public string OptTheme
    {
        get => _settings.ThemePreference;
        set
        {
            _settings.ThemePreference = value;
            SaveSettings();
            ApplyTheme(value);
            OnPropertyChanged();
        }
    }

    private void ApplyTheme(string preference)
    {
        if (Avalonia.Application.Current is { } app)
        {
            app.RequestedThemeVariant = preference switch
            {
                "Light" => Avalonia.Styling.ThemeVariant.Light,
                "Dark" => Avalonia.Styling.ThemeVariant.Dark,
                "OneDark" => Services.ThemeService.OneDark,
                "Dim" => Services.ThemeService.Dim,
                _ => Avalonia.Styling.ThemeVariant.Default,
            };

            Services.ThemeService.SetAcrylicEnabled(app, _settings.UseAcrylicBackground);
        }
    }

    public bool OptUseAcrylicBackground
    {
        get => _settings.UseAcrylicBackground;
        set
        {
            _settings.UseAcrylicBackground = value;
            SaveSettings();
            if (Avalonia.Application.Current is { } app)
            {
                Services.ThemeService.SetAcrylicEnabled(app, value);
            }

            OnPropertyChanged();
        }
    }

    public bool OptRunTerminalAsAdmin
    {
        get => _settings.RunTerminalAsAdmin;
        set
        {
            _settings.RunTerminalAsAdmin = value;
            SaveSettings();
            Services.TerminalLauncher.RunAsAdmin = value;
            foreach (var tab in Tabs)
            {
                tab.NotifyTerminalOptionChanged();
            }

            OnPropertyChanged();
        }
    }

    public bool OptSharpenGallery
    {
        get => _settings.SharpenGallery;
        set
        {
            _settings.SharpenGallery = value;
            SaveSettings();
            Services.ContrastAdaptiveSharpenService.Enabled = value;
            foreach (var tab in Tabs)
            {
                tab.ReloadGalleryPreview();
            }

            OnPropertyChanged();
        }
    }

    public string OptSharpenStrength
    {
        get => _settings.SharpenStrength;
        set
        {
            _settings.SharpenStrength = value;
            SaveSettings();
            Services.ContrastAdaptiveSharpenService.Strength = ParseSharpenStrength(value);
            foreach (var tab in Tabs)
            {
                tab.ReloadGalleryPreview();
            }

            OnPropertyChanged();
        }
    }

    public string OptGalleryMlModel
    {
        get => Services.GalleryMlService.NormalizeModel(_settings.GalleryMlModel);
        set
        {
            var normalized = Services.GalleryMlService.NormalizeModel(value);
            if (OptGalleryMlModel == normalized) return;
            _settings.GalleryMlModel = normalized;
            SaveSettings();
            Services.GalleryMlService.Model = _settings.GalleryMlModel;
            OnPropertyChanged();
            OnGalleryMlModelChanged();
        }
    }

    public double OptVideoSeekSeconds
    {
        get => _settings.VideoSeekSeconds;
        set
        {
            var clamped = Math.Clamp(double.IsFinite(value) ? value : 1.0, 0.1, 60.0);
            _settings.VideoSeekSeconds = clamped;
            SaveSettings();
            VideoPlayerViewModel.SeekStepSeconds = clamped;
            OnPropertyChanged();
        }
    }

    public bool OptOpenImagesInGallery
    {
        get => _settings.OpenImagesInGallery;
        set
        {
            _settings.OpenImagesInGallery = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OptOpenVideosInGallery
    {
        get => _settings.OpenVideosInGallery;
        set
        {
            _settings.OpenVideosInGallery = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    private static Services.SharpenStrength ParseSharpenStrength(string value)
        => Enum.TryParse<Services.SharpenStrength>(value, ignoreCase: true, out var parsed)
            ? parsed
            : Services.SharpenStrength.Normal;

    public string OptTabDoubleClickAction
    {
        get => _settings.TabDoubleClickAction;
        set
        {
            _settings.TabDoubleClickAction = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string OptTabMiddleClickAction
    {
        get => _settings.TabMiddleClickAction;
        set
        {
            _settings.TabMiddleClickAction = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OptAvoidDuplicateTabs
    {
        get => _settings.AvoidDuplicateTabs;
        set
        {
            _settings.AvoidDuplicateTabs = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string OptBackgroundDoubleClickAction
    {
        get => _settings.BackgroundDoubleClickAction;
        set
        {
            _settings.BackgroundDoubleClickAction = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string OptBackgroundMiddleClickAction
    {
        get => _settings.BackgroundMiddleClickAction;
        set
        {
            _settings.BackgroundMiddleClickAction = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OptSidebarTreeDragDisabled
    {
        get => _settings.SidebarTreeDragDisabled;
        set
        {
            _settings.SidebarTreeDragDisabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OptSidebarTreeDropDisabled
    {
        get => _settings.SidebarTreeDropDisabled;
        set
        {
            _settings.SidebarTreeDropDisabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    private string? _startupPathInput;

    public string OptStartupPath
    {
        get => _startupPathInput is { } input && input.Trim() == _settings.StartupPath ? input : _settings.StartupPath;
        set
        {
            _startupPathInput = value ?? "";
            _settings.StartupPath = _startupPathInput.Trim();
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OptRestoreAllTabs
    {
        get => _settings.RestoreAllTabs;
        set
        {
            _settings.RestoreAllTabs = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OptRememberWindowBounds
    {
        get => _settings.RememberWindowBounds;
        set
        {
            _settings.RememberWindowBounds = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OptMinimizeToTray
    {
        get => _settings.MinimizeToTray;
        set
        {
            _settings.MinimizeToTray = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OptStartMinimizedToTray
    {
        get => _settings.StartMinimizedToTray;
        set
        {
            _settings.StartMinimizedToTray = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool OptRunAtStartup
    {
        get => WindowsIntegrationService.IsStartupEnabled();
        set
        {
            WindowsIntegrationService.SetStartupEnabled(value);
            OnPropertyChanged();
        }
    }

    public bool OptExplorerContextMenu
    {
        get => WindowsIntegrationService.IsExplorerMenuEnabled();
        set
        {
            WindowsIntegrationService.SetExplorerMenuEnabled(value);
            OnPropertyChanged();
        }
    }

    public bool OptDefaultFolderApp
    {
        get => WindowsIntegrationService.IsDefaultFolderAppEnabled();
        set
        {
            _ = WindowsIntegrationService.SetDefaultFolderAppEnabled(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(OptDefaultFolderAppStatus));
        }
    }

    public string OptDefaultFolderAppStatus => OptDefaultFolderApp
        ? LocalizationService.Text("Text.Settings.DefaultFolderApp.On")
        : LocalizationService.Text("Text.Settings.DefaultFolderApp.Off");

    [RelayCommand]
    private void ResetSettings()
    {
        _isResettingSettings = true;
        try
        {
            ApplyDefaultSettings();
        }
        finally
        {
            _isResettingSettings = false;
            SaveSettings();
        }
    }

    private void ApplyDefaultSettings()
    {
        var defaults = new AppSettings();

        OptGalleryMlEnabled = false;
        OptGalleryMlModel = defaults.GalleryMlModel;
        OptGalleryMlStrengthPercent = defaults.GalleryMlStrengthPercent;
        OptGalleryMlMemoryMode = defaults.GalleryMlMemoryMode;
        OptGalleryMlDenoise = defaults.GalleryMlDenoise;
        OptVideoEnhanceKind = defaults.VideoEnhanceKind;
        OptVideoEnhanceFormat = defaults.VideoEnhanceFormat;
        OptVideoEnhanceDenoise = defaults.VideoEnhanceDenoise;
        SelectMlComputer(defaults.GalleryMlRemoteId);
        OptGalleryMlFallbackToLocal = defaults.GalleryMlFallbackToLocal;
        OptGalleryMlLend = defaults.GalleryMlLend;

        if (OptSharpenGallery != defaults.SharpenGallery) OptSharpenGallery = defaults.SharpenGallery;
        if (OptSharpenStrength != defaults.SharpenStrength) OptSharpenStrength = defaults.SharpenStrength;

        OptContextMenuStyle = nameof(Models.ContextMenuStyle.Modern);
        OptRunTerminalAsAdmin = defaults.RunTerminalAsAdmin;
        OptVideoSeekSeconds = defaults.VideoSeekSeconds;
        OptOpenImagesInGallery = defaults.OpenImagesInGallery;
        OptOpenVideosInGallery = defaults.OpenVideosInGallery;
        SidebarTreeSyncActive = defaults.SidebarTreeSyncActive;

        OptShowHidden = false;
        OptShowExtensions = false;
        OptShowCheckBoxes = false;
        OptIconSet = nameof(FileIconSet.Original);
        OptCheckUpdatesOnStartup = true;
        OptRestoreAllTabs = false;
        OptStartupPath = "";
        OptTheme = "System";
        OptUseAcrylicBackground = true;
        OptRememberWindowBounds = true;
        OptRunAtStartup = false;
        OptExplorerContextMenu = false;
        OptDefaultFolderApp = false;
        OptMinimizeToTray = false;
        OptStartMinimizedToTray = false;
        ShowSidebar = true;
        SidebarMode = Models.SidebarMode.QuickAccess;
        OptSidebarTreeDragDisabled = false;
        OptSidebarTreeDropDisabled = false;
        OptAvoidDuplicateTabs = true;
        OptTabDoubleClickAction = "None";
        OptTabMiddleClickAction = "Close";
        OptBackgroundDoubleClickAction = "None";
        OptBackgroundMiddleClickAction = "None";
        SidebarWidth = AppSettings.DefaultSidebarWidth;
        VerticalTabWidth = AppSettings.DefaultVerticalTabWidth;
        VerticalTabHeight = AppSettings.DefaultVerticalTabHeight;
        ShowPreviewPane = false;
        PreviewWidth = AppSettings.DefaultPreviewWidth;
        GalleryStripHeight = AppSettings.DefaultGalleryStripHeight;
        ShowStatusBar = true;

        foreach (var tab in Tabs.Where(t => !t.IsSettingsTab))
        {
            tab.IsCompactView = false;
        }

        _settings.CompactView = false;

        _settings.ColNameWidth = AppSettings.DefaultColNameWidth;
        _settings.ColModifiedWidth = AppSettings.DefaultColModifiedWidth;
        _settings.ColCreatedWidth = AppSettings.DefaultColCreatedWidth;
        _settings.ColTypeWidth = AppSettings.DefaultColTypeWidth;
        _settings.ColSizeWidth = AppSettings.DefaultColSizeWidth;
        _settings.ColLocationWidth = AppSettings.DefaultColLocationWidth;
        _settings.ShowColModified = defaults.ShowColModified;
        _settings.ShowColCreated = defaults.ShowColCreated;
        _settings.ShowColType = defaults.ShowColType;
        _settings.ShowColSize = defaults.ShowColSize;
        _settings.DefaultViewMode = "Details";
        _settings.DefaultIconSize = 28;
        _settings.DefaultSortKey = SortKeys.Name;
        _settings.DefaultSortAscending = true;
        OnPropertyChanged(nameof(OptDefaultViewMode));
        OnPropertyChanged(nameof(OptDefaultSortKey));
        OnPropertyChanged(nameof(OptDefaultSortOrder));
        ResetNewFileItems();
        _folderViewSettings.Clear();
        ApplyDefaultFolderViewToTabs();
        foreach (var tab in Tabs.Where(t => !t.IsSettingsTab))
        {
            tab.ShowColModified = defaults.ShowColModified;
            tab.ShowColCreated = defaults.ShowColCreated;
            tab.ShowColType = defaults.ShowColType;
            tab.ShowColSize = defaults.ShowColSize;
        }

        _folderViewSettings.Flush();
    }

    [RelayCommand]
    private void OpenLogFolder()
    {
        var dir = AppStoragePaths.LogsDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            TrustedProcessLauncher.Start("explorer.exe", [dir], Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }
        catch (Exception ex)
        {
            Logger.LogException("ログフォルダーを開けませんでした", ex);
        }
    }

    [RelayCommand]
    private void ReloadSidebar() => RefreshSidebar();

    public bool OptShowHidden
    {
        get => Options.ShowHidden;
        set { Options.ShowHidden = value; OnPropertyChanged(); }
    }

    public bool OptShowExtensions
    {
        get => Options.ShowExtensions;
        set { Options.ShowExtensions = value; OnPropertyChanged(); }
    }

    public bool OptShowCheckBoxes
    {
        get => Options.ShowCheckBoxes;
        set { Options.ShowCheckBoxes = value; OnPropertyChanged(); }
    }

    public string? OptIconSet
    {
        get => Options.IconSet.ToString();
        set
        {
            if (!Enum.TryParse<FileIconSet>(value, out var selected) || !Enum.IsDefined(selected)) return;
            if (Options.IconSet == selected) return;
            Options.IconSet = selected;
            OnPropertyChanged();
        }
    }

    public string? OptContextMenuStyle
    {
        get => ContextMenuStyle.ToString();
        set
        {
            if (value is null || !Enum.TryParse<ContextMenuStyle>(value, out var style) || !Enum.IsDefined(style)) return;
            if (ContextMenuStyle == style) return;
            ContextMenuStyle = style;
            _settings.ContextMenuStyle = style.ToString();
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public ContextMenuStyle ContextMenuStyle { get; private set; } = Models.ContextMenuStyle.Modern;

    public string? OptDefaultViewMode
    {
        get => _settings.DefaultViewMode;
        set
        {
            if (value is null || !Enum.TryParse<ViewMode>(value, out var mode) || !Enum.IsDefined(mode)) return;
            if (_settings.DefaultViewMode == value) return;
            _settings.DefaultViewMode = value;
            _settings.DefaultIconSize = mode switch
            {
                ViewMode.ExtraLargeIcons => 96,
                ViewMode.LargeIcons => 56,
                ViewMode.MediumIcons => 32,
                _ => _settings.DefaultIconSize,
            };
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string? OptDefaultSortKey
    {
        get => _settings.DefaultSortKey;
        set
        {
            if (value is not (SortKeys.Name or SortKeys.Modified or SortKeys.Created or SortKeys.Type or SortKeys.Size)) return;
            if (_settings.DefaultSortKey == value) return;
            _settings.DefaultSortKey = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string? OptDefaultSortOrder
    {
        get => _settings.DefaultSortAscending ? "Ascending" : "Descending";
        set
        {
            if (value is not ("Ascending" or "Descending")) return;
            var ascending = value == "Ascending";
            if (_settings.DefaultSortAscending == ascending) return;
            _settings.DefaultSortAscending = ascending;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private string _folderViewResetMessage = "";

    [RelayCommand]
    private void ResetFolderViewSettings()
    {
        _folderViewSettings.Clear();
        ApplyDefaultFolderViewToTabs();
        FolderViewResetMessage = LocalizationService.Text("Text.Settings.DefaultView.ResetDone");
    }

    private void ApplyDefaultFolderViewToTabs()
    {
        foreach (var tab in Tabs.Where(tab => !tab.IsSettingsTab))
        {
            var defaults = CreateDefaultFolderViewSettings(tab.CurrentPath);
            if (tab.CurrentPath == FileSystemService.ComputerPath)
            {
                defaults.ViewMode = nameof(ViewMode.Tiles);
            }

            tab.ApplyFolderViewSettings(defaults);
            tab.ResortEntries();
        }
    }

    public IReadOnlyList<Models.Locale> LocaleOptions { get; } = Models.Locale.Supported;

    public Models.Locale? OptLocale
    {
        get => Models.Locale.Supported.FirstOrDefault(l => l.Key == LocalizationService.CurrentLocale);
        set
        {
            if (value is null || value.Key == LocalizationService.CurrentLocale) return;
            _settings.Locale = value.Key;
            SaveSettings();
            LocalizationService.SetLocale(value.Key);
            OnPropertyChanged();
        }
    }

    public bool OptCheckUpdatesOnStartup
    {
        get => _settings.CheckUpdatesOnStartup;
        set
        {
            _settings.CheckUpdatesOnStartup = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string VersionText => $"Kiriha {typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "?"}";

    [RelayCommand]
    private void OpenSettings()
    {
        var existing = Tabs.FirstOrDefault(t => t.IsSettingsTab);
        if (existing is not null)
        {
            SelectedTab = existing;
            return;
        }

        var tab = AddSettingsTab(pinned: false);
        SelectedTab = tab;
    }

    [ObservableProperty]
    private int _settingsCategoryIndex;

    internal const int AboutSettingsCategoryIndex = 7;

    [RelayCommand]
    private void OpenAbout()
    {
        OpenSettings();
        SettingsCategoryIndex = AboutSettingsCategoryIndex;
    }

    [RelayCommand]
    private void ReopenClosedTab()
    {
        if (_closedTabPaths.Count > 0)
        {
            var path = _closedTabPaths.Pop();
            OpenInNewTab(path);
        }
    }

    [RelayCommand]
    private void ToggleBookmarksPane()
    {
        ShowSidebar = true;
        SidebarMode = IsSidebarBookmarks ? Models.SidebarMode.QuickAccess : Models.SidebarMode.Bookmarks;
    }

    public void ShowBookmarksPane()
    {
        ShowSidebar = true;
        SidebarMode = Models.SidebarMode.Bookmarks;
    }

    private void MigrateDetailColumnDefaults()
    {
        if (_settings.DetailColumnDefaultsVersion >= CurrentDetailColumnDefaultsVersion)
        {
            return;
        }

        if (_settings.ColSizeWidth.Equals(LegacySizeColumnDefaultWidth))
        {
            _settings.ColSizeWidth = SizeColumnDefaultWidth;
        }

        _folderViewSettings.ReplaceDefaultColumnWidth(
            SortKeys.Size,
            LegacySizeColumnDefaultWidth,
            SizeColumnDefaultWidth);
        _folderViewSettings.Flush();

        _settings.DetailColumnDefaultsVersion = CurrentDetailColumnDefaultsVersion;
        SaveSettings();
    }

    public MainWindowViewModel()
    {
        _settings = SettingsService.Load();
        LocalizationService.SetLocale(_settings.Locale);
        LocalizationService.Changed += OnLocalizationChanged;
        MaterialIconService.ThemeChanged += OnIconThemeChanged;
        _folderViewSettings = new FolderViewSettingsService();
        InitializeNewFileItems();
        MigrateDetailColumnDefaults();
        Options = new ShellOptions
        {
            ShowHidden = _settings.ShowHidden,
            ShowExtensions = _settings.ShowExtensions,
        };
        Options.ShowCheckBoxes = _settings.ShowCheckBoxes;
        Options.IconSet = Enum.TryParse<FileIconSet>(_settings.IconSet, out var iconSet) && Enum.IsDefined(iconSet)
            ? iconSet
            : _settings.UseMaterialIcons ? FileIconSet.Material : FileIconSet.Original;
        _settings.IconSet = Options.IconSet.ToString();
        _settings.UseMaterialIcons = false;
        ContextMenuStyle = Enum.TryParse<ContextMenuStyle>(_settings.ContextMenuStyle, out var menuStyle)
                           && Enum.IsDefined(menuStyle)
            ? menuStyle
            : Models.ContextMenuStyle.Modern;
        Options.Changed += (_, e) =>
        {
            _settings.ShowHidden = Options.ShowHidden;
            _settings.ShowExtensions = Options.ShowExtensions;
            _settings.ShowCheckBoxes = Options.ShowCheckBoxes;
            _settings.IconSet = Options.IconSet.ToString();
            _settings.UseMaterialIcons = false;
            SaveSettings();
            if (e.Kind == ShellOptionKind.IconSet)
            {
                RefreshSidebar();
                RefreshTreeIcons();
                _ = RefreshBookmarkIconsAsync();
            }
            else if (e.Kind == ShellOptionKind.ShowHidden)
            {
                _ = RefreshSidebarTreeAsync();
            }
        };

        _showSidebar = _settings.ShowSidebar;
        _sidebarWidth = _settings.SidebarWidth is > 120 and < 600 ? Math.Round(_settings.SidebarWidth) : AppSettings.DefaultSidebarWidth;
        _verticalTabWidth = _settings.VerticalTabWidth is >= MinVerticalTabWidth and <= MaxVerticalTabWidth
            ? Math.Round(_settings.VerticalTabWidth)
            : AppSettings.DefaultVerticalTabWidth;
        _settings.SidebarWidth = _sidebarWidth;
        _settings.VerticalTabWidth = _verticalTabWidth;
        _settings.VerticalTabHeight =
            _settings.VerticalTabHeight is >= MinVerticalTabHeight and <= MaxVerticalTabHeight
                ? Math.Round(_settings.VerticalTabHeight)
                : AppSettings.DefaultVerticalTabHeight;
        _showPreviewPane = _settings.ShowPreviewPane;
        _previewWidth = _settings.PreviewWidth is >= 180 and <= 600 ? _settings.PreviewWidth : AppSettings.DefaultPreviewWidth;
        _galleryStripHeight = _settings.GalleryStripHeight is >= 54 and <= 460 ? _settings.GalleryStripHeight : AppSettings.DefaultGalleryStripHeight;

        Services.TerminalLauncher.RunAsAdmin = _settings.RunTerminalAsAdmin;

        Services.ContrastAdaptiveSharpenService.Enabled = _settings.SharpenGallery;
        Services.ContrastAdaptiveSharpenService.Strength = ParseSharpenStrength(_settings.SharpenStrength);
        InitializeGalleryMl();
        VideoPlayerViewModel.SeekStepSeconds = _settings.VideoSeekSeconds is >= 0.1 and <= 60 ? _settings.VideoSeekSeconds : 1.0;

        VideoPlayerViewModel.LoadVideoPreferences(_settings.VideoVolume, _settings.VideoMuted, _settings.VideoRate);
        VideoPlayerViewModel.VideoPreferencesChanged = (volume, muted, rate) =>
        {
            var onlyVolume = muted == _settings.VideoMuted && rate.Equals(_settings.VideoRate);
            _settings.VideoVolume = volume;
            _settings.VideoMuted = muted;
            _settings.VideoRate = rate;
            if (onlyVolume)
            {
                ScheduleSettingsSave();
                return;
            }

            SaveSettings();
        };
        _showStatusBar = _settings.ShowStatusBar;
        _sidebarMode = Models.SidebarModes.Resolve(_settings.SidebarMode, _settings.SidebarShowTree);
        _settings.SidebarMode = _sidebarMode.ToString();
        _settings.SidebarShowTree = false;
        _sidebarTreeSyncActive = _settings.SidebarTreeSyncActive;
        if (_sidebarMode == Models.SidebarMode.Tree)
        {
            EnsureSidebarTree();
        }
        ApplyTheme(_settings.ThemePreference);

        RefreshBookmarks();
        BuildSidebar(QuickAccessService.GetFallbackSnapshot(), [], [], ownsIcons: false);

        TabViewModel? lastSelectedCandidate = null;

        if (_settings.PinnedSettingsTab)
        {
            var settingsTab = AddSettingsTab(pinned: true);
            if (_settings.LastSelectedTabIsSettings)
            {
                lastSelectedCandidate = settingsTab;
            }
        }

        var addedPinnedTab = false;
        foreach (var path in _settings.PinnedPaths)
        {
            var tab = AddTab(path, pinned: true, savePinned: false);
            addedPinnedTab = true;
            if (!_settings.LastSelectedTabIsSettings && WindowsPathIdentity.Instance.Equals(path, _settings.LastSelectedTabPath))
            {
                lastSelectedCandidate = tab;
            }
        }

        if (addedPinnedTab)
        {
            SavePinned();
        }

        var restored = false;
        if (_settings.RestoreAllTabs)
        {
            if (_settings.OpenSettingsTab && !_settings.PinnedSettingsTab)
            {
                var settingsTab = AddSettingsTab(pinned: false);
                SelectedTab = settingsTab;
                restored = true;
                if (_settings.LastSelectedTabIsSettings)
                {
                    lastSelectedCandidate = settingsTab;
                }
            }

            foreach (var path in _settings.OpenTabPaths)
            {
                var tab = AddTab(path, pinned: false);
                SelectedTab = tab;
                restored = true;
                if (!_settings.LastSelectedTabIsSettings && WindowsPathIdentity.Instance.Equals(path, _settings.LastSelectedTabPath))
                {
                    lastSelectedCandidate = tab;
                }
            }
        }

        var openedFromArgs = OpenShellPaths(Program.StartupArgs);
        restored |= openedFromArgs;

        if (!restored)
        {
            NewTab();
        }

        if (!openedFromArgs && lastSelectedCandidate is not null)
        {
            SelectedTab = lastSelectedCandidate;
        }

    }

    private string NewTabPath
        => _settings.StartupPath is { Length: > 0 } p
            && WindowsPathIdentity.TryNormalizeShellPath(p, out var normalized)
            ? normalized
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [RelayCommand]
    private void NewTab()
    {
        var tab = AddTab(NewTabPath, pinned: false);
        SelectedTab = tab;
    }

    private TabViewModel AddTab(string path, bool pinned, TabNavigationRequest? navigationRequest = null, bool savePinned = true,
        bool openedByUser = false)
    {
        var initialViewSettings = _folderViewSettings.TryGet(path, out var savedViewSettings)
            ? savedViewSettings
            : CreateDefaultFolderViewSettings(path);
        var tab = new TabViewModel(path, Options, _folderViewSettings, initialViewSettings,
            defaultViewSettings: () => CreateDefaultFolderViewSettings(""), initiallyPinned: pinned,
            navigationRequest: navigationRequest, openedByUser: openedByUser)
        {
            ColNameWidth = _settings.ColNameWidth,
            ColModifiedWidth = _settings.ColModifiedWidth,
            ColCreatedWidth = _settings.ColCreatedWidth,
            ColTypeWidth = _settings.ColTypeWidth,
            ColSizeWidth = _settings.ColSizeWidth,
            ColLocationWidth = _settings.ColLocationWidth,
            ShowColModified = _settings.ShowColModified,
            ShowColCreated = _settings.ShowColCreated,
            ShowColType = _settings.ShowColType,
            ShowColSize = _settings.ShowColSize,
            IsCompactView = _settings.CompactView,
        };

        tab.SuspendGalleryVideo();

        tab.ApplyFolderViewSettings(initialViewSettings);

        Tabs.Add(tab);
        tab.CloseRequested += (_, _) => CloseTab(tab);
        tab.PinnedNavigationRequested += OpenPinnedNavigationInNewTab;
        tab.RenamedByHistory += Tab_RenamedByHistory;
        tab.PropertyChanged += Tab_PropertyChanged;
        if (pinned)
        {
            ReorderPinned(tab);
            if (savePinned)
            {
                SavePinned();
            }
        }
        tab.SetPreviewEnabled(ShowPreviewPane);
        return tab;
    }

    private FolderViewSettings CreateDefaultFolderViewSettings(string path)
        => new()
        {
            Path = path,
            ViewMode = _settings.DefaultViewMode,
            IconSize = _settings.DefaultIconSize,
            SortKey = _settings.DefaultSortKey,
            SortAscending = _settings.DefaultSortAscending,
            ColumnWidths = new Dictionary<string, double>
            {
                [SortKeys.Name] = _settings.ColNameWidth,
                [SortKeys.Modified] = _settings.ColModifiedWidth,
                [SortKeys.Created] = _settings.ColCreatedWidth,
                [SortKeys.Type] = _settings.ColTypeWidth,
                [SortKeys.Size] = _settings.ColSizeWidth,
                [SortKeys.Location] = _settings.ColLocationWidth,
            },
        };

    private TabViewModel AddSettingsTab(bool pinned)
    {
        var tab = new TabViewModel(FileSystemService.ComputerPath, Options, isSettingsTab: true)
        {
            IsPinned = pinned,
        };
        Tabs.Add(tab);
        tab.CloseRequested += (_, _) => CloseTab(tab);
        tab.RenamedByHistory += Tab_RenamedByHistory;
        tab.PropertyChanged += Tab_PropertyChanged;
        tab.SetPreviewEnabled(false);
        return tab;
    }

    private void Tab_RenamedByHistory(string oldPath, string newPath)
    {
        FollowRename(oldPath, newPath);
        if (RenameWorkflow.IsCaseOnly(oldPath, newPath)) _ = RefreshSidebarTreeAsync();
    }

    private void Tab_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TabViewModel tab)
        {
            return;
        }

        if (e.PropertyName == nameof(TabViewModel.IsGalleryView))
        {
            if (ReferenceEquals(tab, SelectedTab))
            {
                if (!tab.IsGalleryView)
                {
                    IsGalleryFullScreen = false;
                }

                NotifyGalleryEdgeToEdge();
            }
        }
        else if (e.PropertyName == nameof(TabViewModel.IsPinned))
        {
            ReorderPinned(tab);
            if (!_isPinningTabs) SavePinned();
        }
        else if (e.PropertyName == nameof(TabViewModel.Title) && ReferenceEquals(tab, SelectedTab))
        {
            OnPropertyChanged(nameof(WindowTitle));
        }
        else if (e.PropertyName == nameof(TabViewModel.IconSize))
        {
            if (tab.IsApplyingFolderViewSettings) return;
            _settings.DefaultIconSize = tab.IconSize;
        }
        else if (e.PropertyName is nameof(TabViewModel.ColNameWidth) or nameof(TabViewModel.ColModifiedWidth)
                 or nameof(TabViewModel.ColCreatedWidth) or nameof(TabViewModel.ColTypeWidth) or nameof(TabViewModel.ColSizeWidth)
                 or nameof(TabViewModel.ColLocationWidth))
        {
            if (tab.IsApplyingFolderViewSettings) return;
            switch (e.PropertyName)
            {
                case nameof(TabViewModel.ColNameWidth): _settings.ColNameWidth = tab.ColNameWidth; break;
                case nameof(TabViewModel.ColModifiedWidth): _settings.ColModifiedWidth = tab.ColModifiedWidth; break;
                case nameof(TabViewModel.ColCreatedWidth): _settings.ColCreatedWidth = tab.ColCreatedWidth; break;
                case nameof(TabViewModel.ColTypeWidth): _settings.ColTypeWidth = tab.ColTypeWidth; break;
                case nameof(TabViewModel.ColSizeWidth): _settings.ColSizeWidth = tab.ColSizeWidth; break;
                case nameof(TabViewModel.ColLocationWidth): _settings.ColLocationWidth = tab.ColLocationWidth; break;
            }
        }
        else if (e.PropertyName == nameof(TabViewModel.CurrentPath))
        {
            if (tab.IsPinned) SavePinned();
            if (SidebarTreeSyncActive && ReferenceEquals(tab, SelectedTab))
            {
                _ = SyncSidebarTreeToCurrentPathAsync();
            }
        }
        else if (e.PropertyName == nameof(TabViewModel.IsCompactView))
        {
            if (!_isPropagatingCompactView)
            {
                _isPropagatingCompactView = true;
                try
                {
                    foreach (var t in Tabs)
                    {
                        t.IsCompactView = tab.IsCompactView;
                    }
                }
                finally
                {
                    _isPropagatingCompactView = false;
                }

                _settings.CompactView = tab.IsCompactView;
                SaveSettings();
            }
        }
        else if (e.PropertyName is nameof(TabViewModel.ShowColModified) or nameof(TabViewModel.ShowColCreated)
                 or nameof(TabViewModel.ShowColType) or nameof(TabViewModel.ShowColSize))
        {
            _settings.ShowColModified = tab.ShowColModified;
            _settings.ShowColCreated = tab.ShowColCreated;
            _settings.ShowColType = tab.ShowColType;
            _settings.ShowColSize = tab.ShowColSize;
            SaveSettings();
        }
    }

    private void ReorderPinned(TabViewModel tab)
    {
        var index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        var target = Tabs.Count(t => t != tab && t.IsPinned);
        if (index != target)
        {
            MoveTabPreservingSelection(index, target);
        }
    }

    private void MoveTabPreservingSelection(int from, int to)
        => MutateTabsPreservingSelection(() => Tabs.Move(from, to));

    internal void InsertTransientTab(TabViewModel tab, int index)
        => MutateTabsPreservingSelection(() => Tabs.Insert(Math.Clamp(index, 0, Tabs.Count), tab));

    internal void RemoveTransientTab(TabViewModel tab)
        => MutateTabsPreservingSelection(() => Tabs.Remove(tab));

    private void MutateTabsPreservingSelection(Action mutation)
    {
        var previousSelection = SelectedTab;
        _isMovingTab = true;
        try
        {
            mutation();
            if (!ReferenceEquals(SelectedTab, previousSelection))
            {
                SelectedTab = previousSelection;
            }
        }
        finally
        {
            _isMovingTab = false;
        }
    }

    private bool _isMovingTab;

    private void SavePinned()
    {
        _settings.PinnedPaths = Tabs.Where(t => t.IsPinned && !t.IsSettingsTab).Select(t => t.CurrentPath).ToList();
        _settings.PinnedSettingsTab = Tabs.Any(t => t.IsSettingsTab && t.IsPinned);
        SaveSettings();
    }

    internal TabViewModel? MergeDuplicateTabIntoPinned(TabViewModel navigatedTab)
    {
        var pinnedTab = FindPinnedDuplicateTab(Tabs, navigatedTab, _settings.AvoidDuplicateTabs);
        if (pinnedTab is null)
        {
            return null;
        }

        var selectPinnedTab = ReferenceEquals(SelectedTab, navigatedTab);
        if (selectPinnedTab)
        {
            pinnedTab.RestoreNavigationHistory(navigatedTab.BackHistory, navigatedTab.ForwardHistory);
            SelectedTab = pinnedTab;
        }

        RemoveTab(navigatedTab, rememberAsClosed: false);
        if (selectPinnedTab && !ReferenceEquals(SelectedTab, pinnedTab))
        {
            SelectedTab = pinnedTab;
        }
        return pinnedTab;
    }

    internal static TabViewModel? FindPinnedDuplicateTab(
        IEnumerable<TabViewModel> tabs,
        TabViewModel navigatedTab,
        bool avoidDuplicateTabs)
    {
        if (!avoidDuplicateTabs || navigatedTab.IsPinned || navigatedTab.IsSettingsTab)
        {
            return null;
        }

        return tabs.FirstOrDefault(candidate =>
            !ReferenceEquals(candidate, navigatedTab)
            && candidate.IsPinned
            && !candidate.IsSettingsTab
            && WindowsPathIdentity.Instance.Equals(candidate.CurrentPath, navigatedTab.CurrentPath));
    }

    [RelayCommand]
    private void CloseTab(TabViewModel tab)
        => RemoveTab(tab, rememberAsClosed: true);

    private void RemoveTab(TabViewModel tab, bool rememberAsClosed)
    {
        var index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        tab.Detach();
        tab.PinnedNavigationRequested -= OpenPinnedNavigationInNewTab;
        tab.PropertyChanged -= Tab_PropertyChanged;
        if (rememberAsClosed && !tab.IsSettingsTab)
        {
            _closedTabPaths.Push(tab.CurrentPath);
        }

        Tabs.RemoveAt(index);
        if (tab.IsPinned)
        {
            SavePinned();
        }

        if (Tabs.Count == 0)
        {
            NewTab();
            return;
        }

        if (SelectedTab is null || !Tabs.Contains(SelectedTab))
        {
            SelectedTab = Tabs[Math.Min(index, Tabs.Count - 1)];
        }
    }

    public bool HasNoBookmarks => BookmarkItems.Count == 0;

    internal Action<Action>? RebuildBookmarks { get; set; }

    private void FillBookmarkItems()
    {
        BookmarkItems.Clear();
        foreach (var node in _settings.Bookmarks)
        {
            BookmarkItems.Add(node);
        }

        OnPropertyChanged(nameof(HasNoBookmarks));
    }

    public void RefreshBookmarks()
    {
        if (RebuildBookmarks is { } rebuild) rebuild(FillBookmarkItems);
        else FillBookmarkItems();
        _ = RefreshBookmarkIconsAsync();
    }

    public async Task RefreshBookmarkIconsAsync()
    {
        ApplyComputerBookmarkIcons(_settings.Bookmarks);

        var generation = ++_bookmarkIconGeneration;
        var nodes = new List<BookmarkNode>();
        CollectBookmarkLinks(_settings.Bookmarks, nodes);
        if (nodes.Count == 0)
        {
            return;
        }

        var iconSet = Options.IconSet;
        var preferLight = iconSet == FileIconSet.Material && MaterialIconService.IsLightTheme();
        var paths = nodes.Select(n => n.Path!).ToList();
        var known = nodes.Select(n => (n.ResolvedDisplayName, n.IsDirectoryTarget)).ToList();
        var resolved = await Task.Run(() => ResolveBookmarkIcons(paths, known, iconSet, preferLight));

        if (generation != _bookmarkIconGeneration)
        {
            if (iconSet == FileIconSet.Windows)
            {
                foreach (var entry in resolved)
                {
                    if (entry.Image is Avalonia.Media.Imaging.Bitmap stale) stale.Dispose();
                }
            }

            return;
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            var (displayName, icon, image, isDirectory) = resolved[i];
            nodes[i].ResolvedDisplayName = displayName;
            nodes[i].SetIcon(icon, image, ownsImage: iconSet == FileIconSet.Windows, isDirectory);
        }
    }

    private int _bookmarkIconGeneration;

    private static void CollectBookmarkLinks(List<BookmarkNode> nodes, List<BookmarkNode> into)
    {
        foreach (var node in nodes)
        {
            if (node.Children is { } children)
            {
                CollectBookmarkLinks(children, into);
            }
            else if (node.Path is { Length: > 0 })
            {
                into.Add(node);
            }
        }
    }

    private static void ApplyComputerBookmarkIcons(List<BookmarkNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Children is { } children)
            {
                ApplyComputerBookmarkIcons(children);
            }
            else if (node.Path == FileSystemService.ComputerPath)
            {
                node.Icon = "🖥";
            }
        }
    }

    private static List<(string? DisplayName, string Icon, Avalonia.Media.IImage? Image, bool IsDirectory)> ResolveBookmarkIcons(
        List<string> paths,
        List<(string? DisplayName, bool IsDirectory)> known,
        FileIconSet iconSet,
        bool preferLight)
    {
        var result = new List<(string?, string, Avalonia.Media.IImage?, bool)>(paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } n ? n : path;
            var denied = IsShareDenied(path);
            var isDirectory = denied ? known[i].IsDirectory : SafeIsDirectory(path);
            var displayName = denied
                ? known[i].DisplayName
                : isDirectory ? ShellDisplayService.GetFolderDisplayName(path, name) : null;
            var icon = FileSystemEntry.ResolveEmojiIcon(name, isDirectory);
            var image = denied && iconSet == FileIconSet.Windows
                ? null
                : ResolveIconImage(path, name, isDirectory, iconSet, preferLight);
            result.Add((displayName, icon, image, isDirectory));
        }

        return result;
    }

    private static Avalonia.Media.IImage? ResolveIconImage(
        string path,
        string name,
        bool isDirectory,
        FileIconSet iconSet,
        bool preferLight)
        => iconSet switch
        {
            FileIconSet.Windows => ShellThumbnailService.TryGetIcon(path, 32, isDirectory),
            FileIconSet.Material => MaterialIconService.ResolveIconKey(name, isDirectory, preferLight) is { Length: > 0 } key
                ? MaterialIconService.GetImage(key)
                : null,
            _ => null,
        };

    internal static bool IsShareDenied(string path)
    {
        try
        {
            NetworkAuthenticationError.ThrowIfDenied(path, automatic: true);
            return false;
        }
        catch (Exception ex)
        {
            return NetworkAuthenticationError.GetCode(ex) is not null;
        }
    }

    private static bool SafeIsDirectory(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception ex)
        {
            Logger.LogException($"お気に入りの実体を判定できませんでした: {path}", ex);
            return false;
        }
    }

    public void SaveBookmarks()
    {
        SaveSettings();
        RefreshBookmarks();
    }

    public void AddBookmark(string path, BookmarkNode? parent = null)
        => AddBookmarks([path], parent);

    public void AddBookmarks(IReadOnlyList<string> paths, BookmarkNode? parent = null)
    {
        var missing = MissingBookmarkPaths(_settings.Bookmarks, paths);
        if (missing.Count == 0)
        {
            return;
        }

        var target = parent?.Children ?? _settings.Bookmarks;
        foreach (var path in missing)
        {
            target.Add(NewBookmark(path));
        }

        SaveBookmarks();
    }

    internal static List<string> MissingBookmarkPaths(List<BookmarkNode> existing, IEnumerable<string> paths)
    {
        var missing = new List<string>();
        var seen = new HashSet<string>(WindowsPathIdentity.Instance);
        IndexBookmarkPaths(existing, seen);
        foreach (var path in paths)
        {
            if (!seen.Add(path))
            {
                continue;
            }

            missing.Add(path);
        }

        return missing;
    }

    private static void IndexBookmarkPaths(List<BookmarkNode> bookmarks, HashSet<string> paths)
    {
        foreach (var node in bookmarks)
        {
            if (node.Children is { } children)
            {
                IndexBookmarkPaths(children, paths);
            }
            else if (node.Path is { } path)
            {
                paths.Add(path);
            }
        }
    }

    internal static List<string> ResolveBookmarkAddPaths(
        string currentPath,
        IReadOnlyList<FileSystemEntry> selection)
        => selection.Count > 0
            ? selection.Select(entry => entry.FullPath).ToList()
            : [currentPath];

    private static BookmarkNode NewBookmark(string path)
        => new()
        {
            Name = path == FileSystemService.ComputerPath ? "PC" : "",
            Path = path,
        };

    public void InsertBookmark(string path, BookmarkNode? reference, BookmarkDropMark mark)
    {
        InsertBookmarkCore(_settings.Bookmarks, path, reference, mark);
        SaveBookmarks();
    }

    private static void InsertBookmarkCore(
        List<BookmarkNode> bookmarks, string path, BookmarkNode? reference, BookmarkDropMark mark)
    {
        var (target, index) = ResolveBookmarkInsertion(bookmarks, reference, mark);

        if (FindBookmarkByPath(bookmarks, path) is { } existing)
        {
            var sourceIndex = target.IndexOf(existing);
            if (sourceIndex >= 0 && sourceIndex < index)
            {
                index--;
            }

            RemoveBookmarkRecursive(bookmarks, existing);
            target.Insert(Math.Clamp(index, 0, target.Count), existing);
            return;
        }

        target.Insert(Math.Clamp(index, 0, target.Count), NewBookmark(path));
    }

    public void InsertBookmarks(IReadOnlyList<string> paths, BookmarkNode? reference, BookmarkDropMark mark)
    {
        if (paths.Count == 1)
        {
            InsertBookmark(paths[0], reference, mark);
            return;
        }

        if (InsertMissingBookmarks(_settings.Bookmarks, paths, reference, mark))
        {
            SaveBookmarks();
        }
    }

    internal static bool InsertMissingBookmarks(
        List<BookmarkNode> bookmarks, IReadOnlyList<string> paths, BookmarkNode? reference, BookmarkDropMark mark)
    {
        var inserted = false;
        var node = reference;
        var current = mark;
        foreach (var path in paths)
        {
            if (FindBookmarkByPath(bookmarks, path) is not null)
            {
                continue;
            }

            InsertBookmarkCore(bookmarks, path, node, current);
            inserted = true;

            node = FindBookmarkByPath(bookmarks, path) ?? node;
            current = node is null ? BookmarkDropMark.None : BookmarkDropMark.After;
        }

        return inserted;
    }

    internal static (List<BookmarkNode> Target, int Index) ResolveBookmarkInsertion(
        List<BookmarkNode> bookmarks, BookmarkNode? reference, BookmarkDropMark mark)
    {
        if (reference is null || mark == BookmarkDropMark.None)
        {
            return (bookmarks, bookmarks.Count);
        }

        if (mark == BookmarkDropMark.Into && reference.Children is { } children)
        {
            return (children, children.Count);
        }

        var parent = FindBookmarkParent(bookmarks, reference) ?? bookmarks;
        var index = parent.IndexOf(reference);
        if (index < 0)
        {
            return (bookmarks, bookmarks.Count);
        }

        return (parent, mark == BookmarkDropMark.After ? index + 1 : index);
    }

    private static List<BookmarkNode>? FindBookmarkParent(List<BookmarkNode> list, BookmarkNode node)
    {
        if (list.Contains(node))
        {
            return list;
        }

        foreach (var child in list)
        {
            if (child.Children is { } children && FindBookmarkParent(children, node) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    internal static BookmarkNode? FindBookmarkByPath(List<BookmarkNode> list, string path)
    {
        foreach (var node in list)
        {
            if (node.Children is { } children)
            {
                if (FindBookmarkByPath(children, path) is { } found)
                {
                    return found;
                }
            }
            else if (node.Path is { } target && WindowsPathIdentity.Instance.Equals(target, path))
            {
                return node;
            }
        }

        return null;
    }

    public BookmarkNode? FindBookmark(string path) => FindBookmarkByPath(_settings.Bookmarks, path);

    public void ClearBookmarkDropMarks() => ClearBookmarkDropMarks(_settings.Bookmarks);

    private static void ClearBookmarkDropMarks(List<BookmarkNode> list)
    {
        foreach (var node in list)
        {
            node.DropMark = BookmarkDropMark.None;
            if (node.Children is { } children)
            {
                ClearBookmarkDropMarks(children);
            }
        }
    }

    public void SetBookmarkDropMark(BookmarkNode? node, BookmarkDropMark mark)
    {
        ClearBookmarkDropMarks();
        if (node is not null)
        {
            node.DropMark = mark;
        }
    }

    public void RemoveBookmark(BookmarkNode node)
    {
        RemoveBookmarkRecursive(_settings.Bookmarks, node);
        SaveBookmarks();
    }

    public void RemoveBookmarks(IReadOnlyList<BookmarkNode> nodes)
    {
        if (RemoveBookmarksRecursive(_settings.Bookmarks, nodes))
        {
            SaveBookmarks();
        }
    }

    internal static bool RemoveBookmarksRecursive(List<BookmarkNode> list, IReadOnlyList<BookmarkNode> nodes)
    {
        var removed = false;
        foreach (var node in nodes)
        {
            removed |= RemoveBookmarkRecursive(list, node);
        }

        return removed;
    }

    private static bool RemoveBookmarkRecursive(List<BookmarkNode> list, BookmarkNode node)
    {
        if (list.Remove(node))
        {
            return true;
        }

        return list.Any(child => child.Children is not null && RemoveBookmarkRecursive(child.Children, node));
    }

    public void UpdateBookmarkPaths(string oldPath, string newPath)
    {
        if (oldPath.Length == 0 || newPath.Length == 0)
        {
            return;
        }

        if (UpdateBookmarkPaths(_settings.Bookmarks, oldPath.TrimEnd(Path.DirectorySeparatorChar), newPath.TrimEnd(Path.DirectorySeparatorChar)))
        {
            SaveBookmarks();
        }
    }

    internal static bool UpdateBookmarkPaths(List<BookmarkNode> list, string oldPath, string newPath)
    {
        var changed = false;
        foreach (var node in list)
        {
            if (node.Children is { } children)
            {
                changed |= UpdateBookmarkPaths(children, oldPath, newPath);
                continue;
            }

            if (node.Path is not { Length: > 0 } path)
            {
                continue;
            }

            if (RebasePath(path.TrimEnd(Path.DirectorySeparatorChar), oldPath, newPath) is { } rebased)
            {
                node.Path = rebased;
                changed = true;
            }
        }

        return changed;
    }

    private static string? RebasePath(string path, string oldPath, string newPath)
    {
        if (WindowsPathIdentity.Instance.Equals(path, oldPath))
        {
            return newPath;
        }

        return path.Length > oldPath.Length
               && path[oldPath.Length] == Path.DirectorySeparatorChar
               && WindowsPathIdentity.Instance.Equals(path[..oldPath.Length], oldPath)
            ? newPath + path[oldPath.Length..]
            : null;
    }

    private void UpdateQuickAccessOrder(string oldPath, string newPath)
    {
        var changed = false;
        var order = _settings.QuickAccessOrder;
        for (var i = 0; i < order.Count; i++)
        {
            if (RebasePath(order[i], oldPath, newPath) is not { } path) continue;
            order[i] = path;
            changed = true;
        }

        if (changed) SaveSettings();
    }

    public void FollowRename(string oldPath, string newPath)
    {
        UpdateBookmarkPaths(oldPath, newPath);
        UpdateQuickAccessOrder(oldPath, newPath);

        if (!RenameWorkflow.IsCaseOnly(oldPath, newPath))
        {
            return;
        }

        foreach (var tab in Tabs.Where(tab => !tab.IsSettingsTab).ToList())
        {
            tab.FollowEntryFolderCase(newPath);
            if (RebasePath(tab.CurrentPath, oldPath, newPath) is { } path)
            {
                _ = tab.FollowCaseRenameAsync(path);
            }
        }

        for (var i = 0; i < SidebarItems.Count; i++)
        {
            if (SidebarItems[i] is SidebarLink { IsQuickAccess: true } link
                && RebasePath(link.Path, oldPath, newPath) is { } path)
            {
                SidebarItems[i] = new SidebarLink
                {
                    Name = QuickAccessDisplayName(path),
                    Path = path,
                    Icon = link.Icon,
                    IconImage = link.IconImage,
                    OwnsIconImage = link.OwnsIconImage,
                    IsQuickAccess = true,
                    Tooltip = path,
                };
            }
        }
    }

    public void SortBookmarks(bool byPath, bool ascending = true)
    {
        _settings.Bookmarks = SortBookmarkList(_settings.Bookmarks, byPath, ascending);
        SaveBookmarks();
    }

    internal static List<BookmarkNode> SortBookmarkList(List<BookmarkNode> list, bool byPath, bool ascending)
    {
        foreach (var folder in list.Where(b => b.Children is not null))
        {
            folder.Children = SortBookmarkList(folder.Children!, byPath, ascending);
        }

        var ordered = list.OrderByDescending(b => b.IsFolder);
        return (ascending
                ? ordered.ThenBy(Key, StringComparer.CurrentCultureIgnoreCase)
                : ordered.ThenByDescending(Key, StringComparer.CurrentCultureIgnoreCase))
            .ToList();

        string Key(BookmarkNode node) => byPath ? node.Path ?? "" : node.DisplayName;
    }

    public void SaveWindowBounds(
        double width,
        double height,
        int x,
        int y,
        bool maximized,
        (int X, int Y, int Width, int Height)? monitorWorkingArea)
    {
        if (_settings.RememberWindowBounds)
        {
            if (!maximized)
            {
                _settings.WindowWidth = width;
                _settings.WindowHeight = height;
                _settings.WindowX = x;
                _settings.WindowY = y;
            }

            _settings.WindowMaximized = maximized;
            SaveWindowMonitor(monitorWorkingArea);
        }

        SaveOpenTabsAndSettings();
    }

    public void SaveWindowMaximizedFlag(
        bool maximized,
        (int X, int Y, int Width, int Height)? monitorWorkingArea)
    {
        if (_settings.RememberWindowBounds)
        {
            _settings.WindowMaximized = maximized;
            SaveWindowMonitor(monitorWorkingArea);
        }

        SaveOpenTabsAndSettings();
    }

    private void SaveWindowMonitor((int X, int Y, int Width, int Height)? monitorWorkingArea)
    {
        if (monitorWorkingArea is not { Width: > 0, Height: > 0 } monitor)
        {
            return;
        }

        _settings.WindowMonitorX = monitor.X;
        _settings.WindowMonitorY = monitor.Y;
        _settings.WindowMonitorWidth = monitor.Width;
        _settings.WindowMonitorHeight = monitor.Height;
    }

    public void Shutdown()
    {
        if (_settingsSaveTimer is { IsEnabled: true }) SaveSettings();
        StopMlPreparation();
        GalleryMlService.Enabled = false;
        _ = GalleryMlService.CancelForShutdown();
        VideoEnhanceService.Shutdown();
        ShutdownRemoteMl();
        LocalizationService.Changed -= OnLocalizationChanged;
        MaterialIconService.ThemeChanged -= OnIconThemeChanged;
        ShutdownNewFileItems();
        try
        {
            _folderViewSettings.Dispose();
        }
        catch (Exception ex)
        {
            Logger.LogException("終了処理でフォルダー別表示設定を保存できませんでした", ex);
        }
    }

    private void SaveSettings()
    {
        if (_isResettingSettings) return;
        _settingsSaveTimer?.Stop();
        SettingsService.Save(_settings);
    }

    private void ScheduleSettingsSave()
    {
        if (_isResettingSettings) return;
        if (_settingsSaveTimer is null)
        {
            _settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _settingsSaveTimer.Tick += (_, _) => SaveSettings();
        }

        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    private void SaveOpenTabsAndSettings()
    {
        _settings.OpenTabPaths = Tabs
            .Where(t => !t.IsSettingsTab && !t.IsPinned)
            .Select(t => t.CurrentPath)
            .ToList();
        _settings.OpenSettingsTab = Tabs.Any(t => t.IsSettingsTab && !t.IsPinned);

        _settings.LastSelectedTabIsSettings = SelectedTab?.IsSettingsTab ?? false;
        _settings.LastSelectedTabPath = SelectedTab is { IsSettingsTab: false } selected ? selected.CurrentPath : "";

        _folderViewSettings.Flush();
        SaveSettings();
    }

    public (double Width, double Height)? SavedWindowSize
        => _settings.WindowWidth > 200 && _settings.WindowHeight > 200
            ? (_settings.WindowWidth, _settings.WindowHeight)
            : null;

    public (int X, int Y)? SavedWindowPosition
        => _settings.WindowX != int.MinValue && _settings.WindowY != int.MinValue
            ? (_settings.WindowX, _settings.WindowY)
            : null;

    public bool SavedWindowMaximized => _settings.WindowMaximized;

    public (int X, int Y, int Width, int Height)? SavedWindowMonitorWorkingArea
        => _settings.WindowMonitorX != int.MinValue
           && _settings.WindowMonitorY != int.MinValue
           && _settings.WindowMonitorWidth > 0
           && _settings.WindowMonitorHeight > 0
            ? (_settings.WindowMonitorX, _settings.WindowMonitorY,
                _settings.WindowMonitorWidth, _settings.WindowMonitorHeight)
            : null;

    internal MediaViewerSavedPlacement? MediaViewerPlacement
        => _settings.RememberWindowBounds
            ? new MediaViewerSavedPlacement(
                _settings.ViewerWindowWidth,
                _settings.ViewerWindowHeight,
                _settings.ViewerWindowX,
                _settings.ViewerWindowY,
                _settings.ViewerWindowMaximized)
            : null;

    public void SaveMediaViewerBounds(double width, double height, int x, int y, bool maximized)
    {
        if (!_settings.RememberWindowBounds)
        {
            return;
        }

        _settings.ViewerWindowWidth = width;
        _settings.ViewerWindowHeight = height;
        _settings.ViewerWindowX = x;
        _settings.ViewerWindowY = y;
        _settings.ViewerWindowMaximized = maximized;
        SaveSettings();
    }

    public bool ShouldOpenInViewer(FileSystemEntry entry)
        => !entry.IsDirectory
           && ((OptOpenImagesInGallery && TabViewModel.IsGalleryImage(entry.FullPath))
               || (OptOpenVideosInGallery && TabViewModel.IsGalleryVideo(entry.FullPath)));

    public void OpenInNewTab(string path)
    {
        var tab = AddTab(path, pinned: false, openedByUser: true);
        SelectedTab = tab;
    }

    private void OpenPinnedNavigationInNewTab(TabNavigationRequest request)
    {
        var tab = AddTab(request.Path, pinned: false, navigationRequest: request, openedByUser: true);
        SelectedTab = tab;
    }

    public void OpenInNewTabBackground(string path) => AddTab(path, pinned: false);

    public IReadOnlyList<string> ClosedTabPaths => _closedTabPaths.Take(10).ToList();

    public void ReopenClosedPath(string path)
    {
        var list = _closedTabPaths.ToList();
        if (list.Remove(path))
        {
            _closedTabPaths.Clear();
            for (var i = list.Count - 1; i >= 0; i--)
            {
                _closedTabPaths.Push(list[i]);
            }
        }

        OpenInNewTab(path);
    }

    public void MoveSelectedTab(int direction)
    {
        if (SelectedTab is { } tab)
        {
            MoveTab(tab, Tabs.IndexOf(tab) + direction);
        }
    }

    public void NotifyClipboardChanged()
    {
        foreach (var tab in Tabs)
        {
            tab.NotifyClipboardChanged();
        }
    }

    public void NewTabToRight(TabViewModel anchor)
    {
        var tab = AddTab(NewTabPath, pinned: false);
        var index = Tabs.IndexOf(anchor);
        Tabs.Move(Tabs.IndexOf(tab), Math.Min(Math.Max(index + 1, Tabs.Count(t => t.IsPinned)), Tabs.Count - 1));
        SelectedTab = tab;
    }

    public void SelectAdjacentTab(int direction)
    {
        if (Tabs.Count == 0 || SelectedTab is null)
        {
            return;
        }

        var index = (Tabs.IndexOf(SelectedTab) + direction + Tabs.Count) % Tabs.Count;
        SelectedTab = Tabs[index];
    }

    public void DuplicateTab(TabViewModel source)
    {
        if (source.IsSettingsTab)
        {
            return;
        }

        var tab = AddTab(source.CurrentPath, pinned: false);
        var index = Tabs.IndexOf(source);
        Tabs.Move(Tabs.IndexOf(tab), Math.Min(Math.Max(index + 1, Tabs.Count(t => t.IsPinned)), Tabs.Count - 1));
        SelectedTab = tab;
    }

    public void CloseTabsToRight(TabViewModel anchor)
    {
        var index = Tabs.IndexOf(anchor);
        foreach (var tab in Tabs.Skip(index + 1).Where(t => !t.IsPinned).ToList())
        {
            CloseTab(tab);
        }
    }

    public void CloseOtherTabs(TabViewModel keep)
    {
        foreach (var tab in Tabs.Where(t => t != keep && !t.IsPinned).ToList())
        {
            CloseTab(tab);
        }

        SelectedTab = keep;
    }

    public void MoveTab(TabViewModel tab, int targetIndex)
    {
        var from = Tabs.IndexOf(tab);
        var target = ResolveTabMoveTarget(from, targetIndex, Tabs.Count, Tabs.Count(t => t.IsPinned), tab.IsPinned);
        if (target < 0)
        {
            return;
        }

        MoveTabPreservingSelection(from, target);

        if (tab.IsPinned)
        {
            SavePinned();
        }
    }

    internal static int ResolveTabMoveTarget(int from, int targetIndex, int tabCount, int pinnedCount, bool isPinned)
    {
        if (from < 0 || targetIndex < 0 || targetIndex >= tabCount || from == targetIndex)
        {
            return -1;
        }

        if (isPinned && targetIndex >= pinnedCount)
        {
            targetIndex = pinnedCount - 1;
        }
        else if (!isPinned && targetIndex < pinnedCount)
        {
            targetIndex = pinnedCount;
        }

        return from == targetIndex ? -1 : targetIndex;
    }

    public async Task OpenFolderTabsAtAsync(IEnumerable<string> paths, int index)
    {
        var snapshot = paths.ToArray();
        var folders = await Task.Run(() => FilterExistingFolderPaths(snapshot));
        OpenFolderTabsAtCore(folders, index);
    }

    private void OpenFolderTabsAtCore(IReadOnlyList<string> paths, int index)
    {
        var pinnedCount = Tabs.Count(t => t.IsPinned);
        index = Math.Clamp(index, pinnedCount, Tabs.Count);
        foreach (var path in paths)
        {
            var tab = AddTab(path, pinned: false);
            MoveTab(tab, Math.Min(index, Tabs.Count - 1));
            SelectedTab = tab;
            index = Tabs.IndexOf(tab) + 1;
        }
    }

    internal static List<string> FilterExistingFolderPaths(IEnumerable<string> paths)
        => NormalizeShellPaths(paths)
            .Where(path => !IsShareDenied(path) && Directory.Exists(path))
            .Distinct(WindowsPathIdentity.Instance)
            .ToList();

    public void OpenFolderTabs(IEnumerable<string> paths)
    {
        TabViewModel? last = null;
        foreach (var path in NormalizeShellPaths(paths))
        {
            last = AddTab(path, pinned: false);
        }

        if (last is not null)
        {
            SelectedTab = last;
        }
    }

    public void PinFolderTabs(IEnumerable<string> paths)
    {
        var added = false;
        foreach (var path in NormalizeShellPaths(paths))
        {
            AddTab(path, pinned: true, savePinned: false);
            added = true;
        }

        if (added)
        {
            SavePinned();
        }
    }

    public bool OpenShellPaths(IEnumerable<string> paths)
    {
        var opened = false;
        foreach (var path in NormalizeShellPaths(paths))
        {
            SelectedTab = AddTab(path, pinned: false);
            opened = true;
        }

        return opened;
    }

    private void OnIconThemeChanged()
    {
        if (Options.IconSet != FileIconSet.Material) return;
        RefreshSidebar();
        RefreshTreeIcons();
        _ = RefreshBookmarkIconsAsync();
        foreach (var tab in Tabs) tab.RefreshThemeIcons();
    }

    private void OnLocalizationChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(MlModelStatusText));
        OnPropertyChanged(nameof(MlLendStatusText));
        RefreshMlComputers();
        OnPropertyChanged(nameof(OptDefaultFolderAppStatus));
        RefreshNewFileItemsLocale();
        FolderViewResetMessage = "";
        NewFileItemError = "";
        _ = WindowsIntegrationService.RefreshMenuLabelAsync();
        RefreshSidebar();
    }

    private static IEnumerable<string> NormalizeShellPaths(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (WindowsPathIdentity.TryNormalizeShellPath(path, out var normalized))
            {
                yield return normalized;
            }
        }
    }

    public void ExecuteTabManagement(string actionId, TabViewModel anchor)
    {
        if (!Tabs.Contains(anchor)) return;
        var index = Tabs.IndexOf(anchor);
        var normal = Tabs.Where(t => !t.IsSettingsTab).ToList();
        switch (actionId)
        {
            case "tab.close-left":
                foreach (var tab in Tabs.Take(index).Where(t => !t.IsPinned).ToList()) CloseTab(tab);
                break;
            case "tab.close-duplicates":
                foreach (var group in normal.GroupBy(t => t.CurrentPath, WindowsPathIdentity.Instance))
                    foreach (var tab in group.Skip(1).Where(t => !t.IsPinned).ToList()) CloseTab(tab);
                break;
            case "tab.close-unpinned":
                foreach (var tab in normal.Where(t => !t.IsPinned).ToList()) CloseTab(tab);
                break;
            case "tab.pin-all": SetPinned(normal, true); break;
            case "tab.unpin-all": SetPinned(normal, false); break;
            case "tab.pin-left": SetPinned(Tabs.Take(index).Where(t => !t.IsSettingsTab).ToList(), true); break;
            case "tab.pin-right": SetPinned(Tabs.Skip(index + 1).Where(t => !t.IsSettingsTab).ToList(), true); break;
            case "tab.reload-all": RefreshTabs(normal); break;
            case "tab.reload-left": RefreshTabs(Tabs.Take(index)); break;
            case "tab.reload-right": RefreshTabs(Tabs.Skip(index + 1)); break;
            case "tab.move-first": MoveTab(anchor, anchor.IsPinned ? 0 : Tabs.Count(t => t.IsPinned)); break;
            case "tab.move-last": MoveTab(anchor, anchor.IsPinned ? Math.Max(0, Tabs.Count(t => t.IsPinned) - 1) : Tabs.Count - 1); break;
            case "tab.sort-title": SortTabsByName(); break;
            case "tab.sort-path": SortTabsByPath(); break;
            case "tab.reverse": ReverseTabOrder(); break;
            case "tab.open-parent":
                if (anchor.CurrentPath != FileSystemService.ComputerPath)
                    OpenInNewTab(Directory.GetParent(anchor.CurrentPath)?.FullName ?? FileSystemService.ComputerPath);
                break;
            default:
                Logger.Log($"未対応のタブ操作 ID です: {actionId}", LogLevel.Warning);
                break;
        }
    }

    [RelayCommand]
    private void SortTabsByName()
        => ReorderTabs(Tabs.Where(t => !t.IsSettingsTab)
            .OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList());

    [RelayCommand]
    private void SortTabsByPath()
        => ReorderTabs(Tabs.Where(t => !t.IsSettingsTab)
            .OrderBy(t => t.CurrentPath, StringComparer.OrdinalIgnoreCase)
            .ToList());

    [RelayCommand]
    private void ReverseTabOrder()
        => ReorderTabs(Tabs.Where(t => !t.IsSettingsTab).Reverse().ToList());

    private static void RefreshTabs(IEnumerable<TabViewModel> tabs)
    {
        foreach (var tab in tabs.Where(t => !t.IsSettingsTab).ToList()) tab.RefreshCommand.Execute(null);
    }

    private void SetPinned(IEnumerable<TabViewModel> tabs, bool pinned)
    {
        var targets = pinned ? tabs.ToList() : tabs.Reverse().ToList();
        _isPinningTabs = true;
        try
        {
            foreach (var tab in targets) tab.IsPinned = pinned;
        }
        finally
        {
            _isPinningTabs = false;
            SavePinned();
        }
    }

    private bool _isPinningTabs;

    private void ReorderTabs(IEnumerable<TabViewModel> ordered)
    {
        var orderedList = ordered.ToList();
        var settingsTabs = Tabs.Where(t => t.IsSettingsTab).ToList();
        var pinned = orderedList.Where(t => t.IsPinned)
            .Concat(settingsTabs.Where(t => t.IsPinned))
            .ToList();
        var unpinned = orderedList.Where(t => !t.IsPinned)
            .Concat(settingsTabs.Where(t => !t.IsPinned))
            .ToList();
        var target = pinned.Concat(unpinned).ToList();
        for (var i = 0; i < target.Count; i++)
        {
            var current = Tabs.IndexOf(target[i]);
            if (current != i) MoveTabPreservingSelection(current, i);
        }
        SavePinned();
    }

    public void RefreshSidebar()
        => _ = RefreshSidebarAsync();

    public void PlaceQuickAccessPath(string path, int insertionIndex)
    {
        var currentPaths = SidebarItems.OfType<SidebarLink>()
            .Where(link => link.IsQuickAccess)
            .Select(link => link.Path)
            .ToList();
        var ordered = ReorderQuickAccessPaths(currentPaths, path, insertionIndex);
        _settings.QuickAccessOrder = _quickAccessShownIsLive
            ? ordered
            : MergeQuickAccessOrder(_settings.QuickAccessOrder, ordered);
        SaveSettings();

        var link = SidebarItems.OfType<SidebarLink>()
            .FirstOrDefault(item => item.IsQuickAccess && WindowsPathIdentity.Instance.Equals(item.Path, path));
        var quickHeaderIndex = SidebarItems
            .Select((item, index) => (item, index))
            .FirstOrDefault(pair => pair.item is SidebarHeader).index;
        var desiredIndex = ordered.FindIndex(item => WindowsPathIdentity.Instance.Equals(item, path));
        var collectionIndex = quickHeaderIndex + 1 + desiredIndex;

        if (link is null)
        {
            SidebarItems.Insert(collectionIndex, new SidebarLink
            {
                Name = QuickAccessDisplayName(path),
                Path = path,
                Icon = IconFor(path),
                IsQuickAccess = true,
                Tooltip = path,
            });
            return;
        }

        var oldIndex = SidebarItems.IndexOf(link);
        if (oldIndex != collectionIndex)
        {
            SidebarItems.Move(oldIndex, collectionIndex);
        }
    }

    private bool _quickAccessShownIsLive;

    internal static List<string> MergeQuickAccessOrder(IReadOnlyList<string> saved, IReadOnlyList<string> displayed)
    {
        var result = displayed.ToList();
        var insertAt = 0;
        foreach (var path in saved)
        {
            var index = result.FindIndex(item => WindowsPathIdentity.Instance.Equals(item, path));
            if (index >= 0)
            {
                insertAt = index + 1;
            }
            else
            {
                result.Insert(insertAt++, path);
            }
        }

        return result;
    }

    public void RemoveQuickAccessPath(string path)
    {
        _settings.QuickAccessOrder.RemoveAll(item => WindowsPathIdentity.Instance.Equals(item, path));
        SaveSettings();
        _pendingQuickAccess.Remove(path);

        var link = SidebarItems.OfType<SidebarLink>()
            .FirstOrDefault(item => item.IsQuickAccess && WindowsPathIdentity.Instance.Equals(item.Path, path));
        if (link is null)
        {
            return;
        }

        if (link is { OwnsIconImage: true, IconImage: Avalonia.Media.Imaging.Bitmap bitmap })
        {
            bitmap.Dispose();
        }
        SidebarItems.Remove(link);
    }

    public List<string> GetNewQuickAccessPaths(IEnumerable<string> paths)
        => SelectNewQuickAccessPaths(
            SidebarItems.OfType<SidebarLink>()
                .Where(link => link.IsQuickAccess)
                .Select(link => link.Path),
            paths);

    internal static List<string> SelectNewQuickAccessPaths(
        IEnumerable<string> currentPaths,
        IEnumerable<string> candidatePaths)
    {
        var seen = currentPaths.ToHashSet(WindowsPathIdentity.Instance);
        var result = new List<string>();
        foreach (var path in candidatePaths)
        {
            if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
            {
                result.Add(path);
            }
        }

        return result;
    }

    internal static List<string> ReorderQuickAccessPaths(
        IReadOnlyList<string> currentPaths,
        string path,
        int insertionIndex)
    {
        var result = currentPaths.ToList();
        var oldIndex = result.FindIndex(item => WindowsPathIdentity.Instance.Equals(item, path));
        insertionIndex = Math.Clamp(insertionIndex, 0, result.Count);
        if (oldIndex >= 0)
        {
            result.RemoveAt(oldIndex);
            if (oldIndex < insertionIndex)
            {
                insertionIndex--;
            }
        }

        result.Insert(Math.Clamp(insertionIndex, 0, result.Count), path);
        return result;
    }

    internal static List<(string Name, string Path)> OrderQuickAccessFolders(
        IReadOnlyList<(string Name, string Path)> folders,
        IReadOnlyList<string> preferredOrder)
    {
        var remaining = new Dictionary<string, (string Name, string Path)>(WindowsPathIdentity.Instance);
        foreach (var folder in folders)
        {
            remaining.TryAdd(folder.Path, folder);
        }

        var result = new List<(string Name, string Path)>(remaining.Count);
        foreach (var path in preferredOrder)
        {
            if (remaining.Remove(path, out var folder))
            {
                result.Add(folder);
            }
        }

        foreach (var folder in folders)
        {
            if (remaining.Remove(folder.Path, out var value))
            {
                result.Add(value);
            }
        }

        return result;
    }

    private static string QuickAccessDisplayName(string path)
        => Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            is { Length: > 0 } name ? name : path;

    private int _sidebarRefreshGeneration;

    public Task RefreshSidebarAsync()
        => RefreshSidebarAsync(awaitShell: false);

    public Task RefreshSidebarAfterQuickAccessChangeAsync(string path, bool expectedPresent)
        => RefreshSidebarAfterQuickAccessChangeAsync([path], expectedPresent);

    public Task RefreshSidebarAfterQuickAccessChangeAsync(
        IEnumerable<string> paths,
        bool expectedPresent)
    {
        var added = false;
        foreach (var path in paths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            _pendingQuickAccess[path] = new PendingQuickAccess(expectedPresent);
            added = true;
        }

        return RefreshSidebarAsync(awaitShell: added);
    }

    private readonly Dictionary<string, PendingQuickAccess> _pendingQuickAccess = new(WindowsPathIdentity.Instance);

    private const int PendingQuickAccessLimit = 5;

    private sealed class PendingQuickAccess(bool expectedPresent)
    {
        public bool ExpectedPresent { get; } = expectedPresent;

        public int Waited { get; set; }
    }

    private async Task RefreshSidebarAsync(bool awaitShell)
    {
        var generation = ++_sidebarRefreshGeneration;
        var iconSet = Options.IconSet;
        var preferLight = iconSet == FileIconSet.Material && MaterialIconService.IsLightTheme();
        var pending = _pendingQuickAccess.ToArray();
        var expected = pending.GroupBy(item => item.Value.ExpectedPresent, item => item.Key)
            .Select(group => (Present: group.Key, Paths: group.ToArray()))
            .ToArray();
        var (snapshot, reflected, drives, icons) = await Task.Run(() =>
        {
            var snap = QuickAccessService.GetSnapshot();
            if (awaitShell)
            {
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    if (!snap.IsLive
                        || expected.All(e => QuickAccessExpectationSatisfied(snap.Folders, e.Paths, e.Present)))
                    {
                        break;
                    }

                    Thread.Sleep(50 * (attempt + 1));
                    snap = QuickAccessService.GetSnapshot();
                }
            }

            var confirmed = snap.IsLive
                ? pending.Where(item => QuickAccessExpectationSatisfied(snap.Folders, [item.Key], item.Value.ExpectedPresent))
                    .Select(item => item.Key)
                    .ToHashSet(WindowsPathIdentity.Instance)
                : [];
            foreach (var e in expected) ApplyQuickAccessExpectation(snap.Folders, e.Paths, e.Present);

            var driveList = GetDriveDisplays();
            return (snap, confirmed, driveList, BuildSidebarIconImages(snap, driveList, iconSet, preferLight));
        });

        if (generation != _sidebarRefreshGeneration)
        {
            foreach (var image in icons.Values)
            {
                if (iconSet == FileIconSet.Windows && image is Avalonia.Media.Imaging.Bitmap stale) stale.Dispose();
            }
            return;
        }

        foreach (var (path, item) in pending)
        {
            if (reflected.Contains(path) || ++item.Waited >= PendingQuickAccessLimit)
            {
                _pendingQuickAccess.Remove(path);
            }
        }

        snapshot = snapshot with { Folders = OrderQuickAccessFolders(snapshot.Folders, _settings.QuickAccessOrder) };

        foreach (var link in SidebarItems.OfType<SidebarLink>())
        {
            if (link is { OwnsIconImage: true, IconImage: Avalonia.Media.Imaging.Bitmap bitmap }) bitmap.Dispose();
        }

        SidebarItems.Clear();
        BuildSidebar(snapshot, drives, icons, ownsIcons: iconSet == FileIconSet.Windows);
    }

    internal static bool QuickAccessExpectationSatisfied(
        IReadOnlyList<(string Name, string Path)> folders,
        IReadOnlyList<string> paths,
        bool expectedPresent)
    {
        if (paths.Count == 0) return true;
        if (folders.Count == 0) return !expectedPresent;

        if (paths.Count == 1)
        {
            foreach (var folder in folders)
            {
                if (WindowsPathIdentity.Instance.Equals(folder.Path, paths[0])) return expectedPresent;
            }

            return !expectedPresent;
        }

        var folderPaths = new HashSet<string>(WindowsPathIdentity.Instance);
        foreach (var folder in folders) folderPaths.Add(folder.Path);
        foreach (var path in paths)
        {
            if (folderPaths.Contains(path) != expectedPresent) return false;
        }

        return true;
    }

    internal static void ApplyQuickAccessExpectation(
        List<(string Name, string Path)> folders,
        IReadOnlyList<string> paths,
        bool expectedPresent)
    {
        foreach (var path in paths.Distinct(WindowsPathIdentity.Instance))
        {
            var index = folders.FindIndex(folder =>
                WindowsPathIdentity.Instance.Equals(folder.Path, path));
            if (expectedPresent && index < 0)
            {
                folders.Add((QuickAccessDisplayName(path), path));
            }
            else if (!expectedPresent && index >= 0)
            {
                folders.RemoveAt(index);
            }
        }
    }

    internal static Dictionary<string, Avalonia.Media.IImage> BuildSidebarIconImages(
        QuickAccessService.Snapshot quickAccess,
        IReadOnlyList<DriveDisplay> drives,
        FileIconSet iconSet,
        bool preferLight)
    {
        var icons = new Dictionary<string, Avalonia.Media.IImage>(WindowsPathIdentity.Instance);
        if (iconSet == FileIconSet.Original)
        {
            return icons;
        }

        void Add(string path, string name, bool isDirectory)
        {
            if (path.Length == 0 || icons.ContainsKey(path))
            {
                return;
            }

            Avalonia.Media.IImage? image;
            if (iconSet == FileIconSet.Windows)
            {
                image = IsShareDenied(path) ? null : ShellThumbnailService.TryGetIcon(path, 32, isDirectory);
            }
            else
            {
                var key = MaterialIconService.ResolveIconKey(name, isDirectory, preferLight);
                image = key.Length > 0 ? MaterialIconService.GetImage(key) : null;
            }

            if (image is not null)
            {
                icons[path] = image;
            }
        }

        foreach (var (name, path) in quickAccess.Folders) Add(path, name, isDirectory: true);
        foreach (var (name, path) in quickAccess.RecentFiles) Add(path, name, isDirectory: false);
        if (iconSet == FileIconSet.Windows)
        {
            foreach (var drive in drives) Add(drive.Path, drive.Name, isDirectory: true);
            Add("shell:RecycleBinFolder", LocalizationService.Text("Text.Sidebar.RecycleBin"), isDirectory: true);
        }

        return icons;
    }

    internal readonly record struct DriveDisplay(string Name, string Path, string Tooltip);

    private static List<DriveDisplay> GetDriveDisplays()
    {
        var result = new List<DriveDisplay>();
        foreach (var drive in FileSystemService.GetReadyDrives())
        {
            try
            {
                result.Add(new DriveDisplay(
                    FileSystemService.GetDriveLabel(drive),
                    drive.RootDirectory.FullName,
                    FileSystemService.GetDriveSpace(drive).SizeText));
            }
            catch (Exception ex)
            {
                Logger.LogException($"ドライブをサイドバーに追加できませんでした: {drive.Name}", ex);
            }
        }

        return result;
    }

    private void BuildSidebar(
        QuickAccessService.Snapshot quickAccess,
        IReadOnlyList<DriveDisplay> drives,
        Dictionary<string, Avalonia.Media.IImage> icons,
        bool ownsIcons)
    {
        _quickAccessShownIsLive = quickAccess.IsLive;
        SidebarItems.Add(new SidebarHeader { Title = LocalizationService.Text("Text.Sidebar.QuickAccess") });
        var specialFolderIcons = ResolveSpecialFolderIcons();
        foreach (var (name, path) in quickAccess.Folders)
        {
            SidebarItems.Add(new SidebarLink
            {
                Name = name,
                Path = path,
                Icon = IconFor(path, specialFolderIcons),
                IconImage = icons.GetValueOrDefault(path),
                OwnsIconImage = ownsIcons,
                IsQuickAccess = true,
                Tooltip = path,
            });
        }

        SidebarItems.Add(new SidebarHeader { Title = "PC" });
        SidebarItems.Add(new SidebarLink { Name = "PC", Path = FileSystemService.ComputerPath, Icon = "🖥", Tooltip = LocalizationService.Text("Text.Sidebar.Drives") });
        foreach (var drive in drives)
        {
            SidebarItems.Add(new SidebarLink
            {
                Name = drive.Name,
                Path = drive.Path,
                Icon = "💾",
                IconImage = icons.GetValueOrDefault(drive.Path),
                OwnsIconImage = ownsIcons,
                Tooltip = drive.Tooltip,
            });
        }

        SidebarItems.Add(new SidebarLink
        {
            Name = LocalizationService.Text("Text.Sidebar.RecycleBin"),
            Path = "shell:RecycleBinFolder",
            Icon = "🗑",
            IconImage = icons.GetValueOrDefault("shell:RecycleBinFolder"),
            OwnsIconImage = ownsIcons,
            IsShellCommand = true,
            Tooltip = LocalizationService.Text("Text.Sidebar.RecycleBinTip"),
        });

        var recent = quickAccess.RecentFiles;
        if (recent.Count > 0)
        {
            SidebarItems.Add(new SidebarHeader { Title = LocalizationService.Text("Text.Sidebar.RecentFiles") });
            foreach (var (name, path) in recent)
            {
                SidebarItems.Add(new SidebarLink
                {
                    Name = name,
                    Path = path,
                    Icon = "🕒",
                    IconImage = icons.GetValueOrDefault(path),
                    OwnsIconImage = ownsIcons,
                    IsFile = true,
                    Tooltip = path,
                });
            }
        }
    }

    private static string IconFor(string path) => IconFor(path, ResolveSpecialFolderIcons());

    private static (string Path, string Icon)[] ResolveSpecialFolderIcons()
    {
        static string Known(Environment.SpecialFolder folder)
            => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

        return
        [
            (Known(Environment.SpecialFolder.Desktop), "🖥"),
            (Path.Combine(Known(Environment.SpecialFolder.UserProfile), "Downloads"), "⬇"),
            (Known(Environment.SpecialFolder.MyDocuments), "📄"),
            (Known(Environment.SpecialFolder.MyPictures), "🖼"),
            (Known(Environment.SpecialFolder.MyMusic), "🎵"),
            (Known(Environment.SpecialFolder.MyVideos), "🎬"),
        ];
    }

    private static string IconFor(string path, (string Path, string Icon)[] specialFolders)
    {
        foreach (var (folder, icon) in specialFolders)
        {
            if (WindowsPathIdentity.Instance.Equals(path, folder))
            {
                return icon;
            }
        }

        return "📁";
    }
}
