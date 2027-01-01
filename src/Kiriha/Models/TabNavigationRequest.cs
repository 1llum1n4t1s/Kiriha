namespace Kiriha.Models;

internal sealed record TabNavigationRequest(
    string Path,
    IReadOnlyList<string> BackHistory,
    IReadOnlyList<string> ForwardHistory);
