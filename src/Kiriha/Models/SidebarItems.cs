using CommunityToolkit.Mvvm.ComponentModel;

namespace Kiriha.Models;

public interface ISidebarItem
{
    string AccessibleName { get; }
}

public sealed partial class SidebarHeader : ObservableObject, ISidebarItem
{
    public required string Title { get; init; }

    public string AccessibleName => Title;

    [ObservableProperty]
    private bool _isDropAfter;
}

public sealed partial class SidebarLink : ObservableObject, ISidebarItem
{
    public required string Name { get; init; }

    public string AccessibleName => Name;

    public required string Path { get; init; }

    public required string Icon { get; init; }

    public Avalonia.Media.IImage? IconImage { get; init; }

    public bool OwnsIconImage { get; init; }

    public bool HasIconImage => IconImage is not null;

    public bool IsQuickAccess { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDropBefore))]
    [NotifyPropertyChangedFor(nameof(IsDropAfter))]
    private BookmarkDropMark _dropMark;

    public bool IsDropBefore => DropMark == BookmarkDropMark.Before;

    public bool IsDropAfter => DropMark == BookmarkDropMark.After;

    public string? Tooltip { get; init; }

    public bool IsShellCommand { get; init; }

    public bool IsFile { get; init; }
}
