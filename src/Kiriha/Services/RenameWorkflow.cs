namespace Kiriha.Services;

internal enum RenameStatus
{
    Renamed,
    Failed,
    Cancelled,
    RevertedToOriginal,
    StuckAsTemporary,
}

internal sealed record RenameOutcome(
    RenameStatus Status, int NativeErrorCode = 0, string ActualPath = "", string TemporaryName = "");

internal enum RenamePlanStatus
{
    Unchanged,
    InvalidChars,
    NoFolder,
    Ready,
}

internal sealed record RenamePlan(
    RenamePlanStatus Status, string Name = "", string? Folder = null, string NewPath = "");

internal enum RenameTargetStatus
{
    Available,
    AlreadyExists,
    Denied,
}

internal sealed record RenameTargetCheck(RenameTargetStatus Status, int NativeErrorCode = 0);

internal static class RenameWorkflow
{
    public static RenamePlan PlanRename(string path, string input, string currentName)
    {
        if (NormalizeNewName(input, currentName) is not { } name) return new(RenamePlanStatus.Unchanged);

        var folder = Path.GetDirectoryName(path);
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return new(RenamePlanStatus.InvalidChars, name, folder);
        }

        return folder is null
            ? new(RenamePlanStatus.NoFolder, name)
            : new(RenamePlanStatus.Ready, name, folder, Path.Combine(folder, name));
    }

    public static async Task<RenameTargetCheck> CheckTargetAsync(
        string path, RenamePlan plan, CancellationToken cancellationToken = default)
    {
        var newPath = plan.NewPath;
        if (IsCaseOnly(path, newPath)) return new(RenameTargetStatus.Available);

        try
        {
            var exists = await Task.Run(() =>
            {
                NetworkAuthenticationError.ThrowIfDenied(plan.Folder!, automatic: false);
                return NetworkAuthenticationError.ItemExists(newPath);
            }, cancellationToken);
            return new(exists ? RenameTargetStatus.AlreadyExists : RenameTargetStatus.Available);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(newPath, ex))
        {
            Logger.LogException($"名前の変更先を確認できませんでした: {newPath}", ex);
            return new(RenameTargetStatus.Denied, NetworkAuthenticationError.GetCode(ex) ?? 0);
        }
    }

    public static string? NormalizeNewName(string input, string currentName)
    {
        var name = input.Trim();
        if (input == currentName || name == currentName) return null;
        name = name.TrimEnd('.', ' ');
        return name.Length == 0 || name == currentName ? null : name;
    }

    public static bool IsCaseOnly(string path, string newPath)
        => string.Equals(path, newPath, StringComparison.OrdinalIgnoreCase);

    public static async Task<RenameOutcome> RenameAsync(string path, string newPath)
    {
        if (!IsCaseOnly(path, newPath))
        {
            var completed = new List<FileOperationTransfer>();
            var result = await Task.Run(() => FileOperationService.Rename(path, newPath, completed));
            if (!result.IsSuccess)
            {
                return Failure(result.IsCancelled, result.NativeErrorCode);
            }

            FileUndoService.RecordMoved(completed);
            return new(RenameStatus.Renamed, ActualPath: completed.FirstOrDefault()?.DestinationPath ?? newPath);
        }

        var temporary = Path.Combine(Path.GetDirectoryName(newPath)!, $".kiriha-rename-{Guid.NewGuid():N}");
        var first = await Task.Run(() => FileOperationService.Rename(path, temporary));
        if (!first.IsSuccess)
        {
            return Failure(first.IsCancelled, first.NativeErrorCode);
        }

        var renamed = new List<FileOperationTransfer>();
        var second = await Task.Run(() => FileOperationService.Rename(temporary, newPath, renamed));
        if (!second.IsSuccess)
        {
            var rollback = await Task.Run(() => FileOperationService.Rename(temporary, path));
            return rollback.IsSuccess
                ? new(RenameStatus.RevertedToOriginal)
                : new(RenameStatus.StuckAsTemporary, rollback.NativeErrorCode, TemporaryName: Path.GetFileName(temporary));
        }

        var actual = renamed.FirstOrDefault()?.DestinationPath;
        if (actual is not null)
        {
            FileUndoService.RecordMoved([new FileOperationTransfer(path, actual)]);
        }

        return new(RenameStatus.Renamed, ActualPath: actual ?? newPath);
    }

    private static RenameOutcome Failure(bool cancelled, int nativeErrorCode)
        => new(cancelled ? RenameStatus.Cancelled : RenameStatus.Failed, nativeErrorCode);
}
