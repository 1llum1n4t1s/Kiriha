using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Metadata;
using Kiriha.ViewModels;

namespace Kiriha.Controls;

public sealed class DetailCellTemplateSelector : IDataTemplate
{
    [Content]
    public Dictionary<string, IDataTemplate> Templates { get; } = [];

    public Control? Build(object? param)
        => param is DetailColumnViewModel column && Templates.TryGetValue(column.Key, out var template)
            ? template.Build(column)
            : null;

    public bool Match(object? data) => data is DetailColumnViewModel;
}
