namespace Kiriha.Models;

/// <summary>固定タブから開く通常タブの移動先と履歴。履歴の先頭が直前・直後の階層。</summary>
internal sealed record TabNavigationRequest(
    string Path,
    IReadOnlyList<string> BackHistory,
    IReadOnlyList<string> ForwardHistory);
