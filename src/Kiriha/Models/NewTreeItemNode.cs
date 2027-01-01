using CommunityToolkit.Mvvm.ComponentModel;

namespace Kiriha.Models;

public sealed partial class NewTreeItemNode : FolderTreeNode
{
    public required bool IsFile { get; init; }

    [ObservableProperty]
    private string _editText = "";

    [ObservableProperty]
    private string? _validationError;
}
