using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Metadata;
using Kiriha.ViewModels;

namespace Kiriha.Controls;

/// <summary>
/// 詳細表示の列セルを、列の種類（<see cref="DetailColumnViewModel.Key"/>）ごとのテンプレートで組み立てる。
/// 1 つのセルに全種類の要素を置いて隠すと、行 × 列の数だけ見えない要素が増える。
/// 再利用型（IRecyclingDataTemplate）にはしない。別の列へ使い回すと違う種類のセルが残るため。
/// </summary>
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
