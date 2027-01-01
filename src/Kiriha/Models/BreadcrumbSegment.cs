using CommunityToolkit.Mvvm.ComponentModel;

namespace Kiriha.Models;

public sealed partial class BreadcrumbSegment : ObservableObject
{
    [ObservableProperty]
    public required partial string Name { get; set; }

    public required string Path { get; init; }

    [ObservableProperty]
    private bool _hasSubfolders = true;
}
