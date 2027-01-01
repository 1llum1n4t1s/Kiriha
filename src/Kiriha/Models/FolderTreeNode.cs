using Avalonia.Collections;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Kiriha.Services;

namespace Kiriha.Models;

public partial class FolderTreeNode : ObservableObject
{
    public enum NodeKind
    {
        Folder,

        Computer,
    }

    public required string Name { get; init; }

    public required string Path { get; init; }

    public required string Icon { get; init; }

    public NodeKind Kind { get; init; } = NodeKind.Folder;

    public bool IsDrive { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIconImage))]
    private IImage? _iconImage;

    public bool HasIconImage => IconImage is not null;

    public bool IsDiscarded { get; private set; }

    public int Depth { get; internal set; }

    internal int IconGeneration { get; set; }

    internal static Func<Action, Task> RunOnUi = action => Dispatcher.UIThread.InvokeAsync(action).GetTask();

    private Task? _loadTask;
    private int _loadGeneration;
    private bool _retryLoad;

    internal long? FailedAt { get; set; }

    internal bool LoadFailed => FailedAt is { } at && Environment.TickCount64 - at < 30_000;

    internal Func<bool> ShowHidden { get; set; } = static () => false;

    public AvaloniaList<FolderTreeNode> Children { get; } = [];

    [ObservableProperty]
    private bool _isExpanded;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value)
        {
            _ = EnsureChildrenAsync();
        }
    }

    public void AddPlaceholder()
        => Children.Add(_placeholder = CreatePlaceholder());

    private FolderTreeNode? _placeholder;

    private static FolderTreeNode CreatePlaceholder()
        => new() { Name = LocalizationService.Text("Text.Tree.Loading"), Path = "", Icon = "" };

    partial void OnIsExpandedChanging(bool value)
    {
        if (value && _placeholder is { } old && Children.IndexOf(old) is var index and >= 0
            && old.Name != LocalizationService.Text("Text.Tree.Loading"))
        {
            Children[index] = _placeholder = CreatePlaceholder();
        }
    }

    public Task EnsureChildrenAsync()
    {
        if (_loadTask is not null && !_retryLoad)
        {
            return _loadTask;
        }

        _retryLoad = false;
        var generation = ++_loadGeneration;
        return _loadTask = LoadChildrenAsync(generation);
    }

    public bool HasLoadedChildren => _loadTask is not null && !_retryLoad;

    public Task ReloadChildrenAsync()
    {
        _retryLoad = false;
        var generation = ++_loadGeneration;
        _loadTask = LoadChildrenAsync(generation);
        return _loadTask;
    }

    private async Task LoadChildrenAsync(int generation)
    {
        var kind = Kind;
        var path = Path;
        var showHidden = ShowHidden();
        List<FolderTreeNode> children;
        var failed = false;
        try
        {
            children = await Task.Run(() => BuildChildren(kind, path, showHidden));
        }
        catch (Exception ex)
        {
            Logger.LogException($"ツリーの子フォルダーを列挙できませんでした: {path}", ex);
            children = [];
            failed = true;
        }

        await RunOnUi(() =>
        {
            if (generation != _loadGeneration)
            {
                return;
            }

            FailedAt = failed ? Environment.TickCount64 : null;
            if (failed)
            {
                if (!Children.Any(child => child is not NewTreeItemNode && !ReferenceEquals(child, _placeholder)))
                {
                    _retryLoad = true;
                    if (Children.Count == 0)
                    {
                        AddPlaceholder();
                    }

                    if (!Children.Any(child => child is NewTreeItemNode))
                    {
                        IsExpanded = false;
                    }
                }

                return;
            }

            var inputs = Children.TakeWhile(child => child is NewTreeItemNode).Count();
            var removed = Children.Skip(inputs).ToArray();
            if (inputs == 0)
            {
                Children.Clear();
            }
            else if (removed.Length > 0)
            {
                Children.RemoveRange(inputs, removed.Length);
            }

            foreach (var old in removed)
            {
                old.Discard();
            }

            foreach (var child in children)
            {
                child.IsDiscarded = IsDiscarded;
                child.ShowHidden = ShowHidden;
            }

            Children.AddRange(children);
        });
    }

    internal void Discard()
    {
        IsDiscarded = true;
        foreach (var child in Children)
        {
            child.Discard();
        }
    }

    internal bool TryAdoptChildren(FolderTreeNode previous)
    {
        var kept = previous.Children
            .Where(child => child is not NewTreeItemNode && !ReferenceEquals(child, previous._placeholder))
            .ToArray();
        if (FailedAt is null || kept.Length == 0)
        {
            return false;
        }

        foreach (var child in kept)
        {
            child.Restore(IsDiscarded);
        }

        Children.Clear();
        Children.AddRange(kept);
        _loadTask = Task.CompletedTask;
        _retryLoad = false;
        return true;
    }

    private void Restore(bool discarded)
    {
        IsDiscarded = discarded;
        IconGeneration = 0;
        foreach (var child in Children)
        {
            child.Restore(discarded);
        }
    }

    private static List<FolderTreeNode> BuildChildren(NodeKind kind, string path, bool showHidden)
        => kind switch
        {
            NodeKind.Computer => BuildDriveChildren(),
            _ => EnumerateSubfolderNodes(path, showHidden),
        };

    private static List<FolderTreeNode> BuildDriveChildren()
    {
        var children = new List<FolderTreeNode>();
        foreach (var drive in FileSystemService.GetReadyDrives())
        {
            try
            {
                children.Add(CreateFolderNode(
                    drive.RootDirectory.FullName,
                    FileSystemService.GetDriveLabel(drive),
                    "💾",
                    isDrive: true));
            }
            catch (Exception ex)
            {
                Logger.LogException($"ドライブをツリーに追加できませんでした: {drive.Name}", ex);
            }
        }

        return children;
    }

    private static List<FolderTreeNode> EnumerateSubfolderNodes(string path, bool showHidden)
    {
        var children = new List<FolderTreeNode>();
        if (path.Length == 0)
        {
            return children;
        }

        NetworkAuthenticationError.ThrowIfDenied(path, automatic: true);
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };
        try
        {
            foreach (var dir in new DirectoryInfo(path).EnumerateDirectories("*", options)
                         .Where(d => FileSystemService.IsListed(d.Attributes, showHidden))
                         .OrderBy(d => Services.NameSortKey.Create(d.Name)))
            {
                children.Add(CreateFolderNode(dir.FullName, dir.Name, "📁"));
            }
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception ex)
        {
            NetworkAuthenticationError.RecordDenial(path, ex);
            throw;
        }

        return children;
    }

    private static FolderTreeNode CreateFolderNode(string path, string name, string icon, bool isDrive = false)
    {
        var node = new FolderTreeNode { Name = name, Path = path, Icon = icon, IsDrive = isDrive };
        node.AddPlaceholder();
        return node;
    }
}
