namespace Kiriha.Services;

public enum DirectoryChangeKind
{
    Created,

    Deleted,

    Updated,
}

public sealed record DirectoryChange(DirectoryChangeKind Kind, string FullPath);

public sealed class DirectoryChangeBatch
{
    public required DateTime LastEventUtc { get; init; }

    public required bool NeedsFullReload { get; init; }

    public required IReadOnlyList<DirectoryChange> Changes { get; init; }
}
