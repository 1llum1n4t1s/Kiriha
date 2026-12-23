using CommunityToolkit.Mvvm.ComponentModel;

namespace Kiriha.Models;

/// <summary>アドレスバーのパンくずリスト 1 要素。</summary>
public sealed partial class BreadcrumbSegment : ObservableObject
{
    public required string Name { get; init; }

    public required string Path { get; init; }

    /// <summary>「›」を出すか。エクスプローラーと同じく、サブフォルダーのない現在フォルダーだけ false にする
    /// （途中の階層は、次の階層があるので必ず持っている）。</summary>
    [ObservableProperty]
    private bool _hasSubfolders = true;
}
