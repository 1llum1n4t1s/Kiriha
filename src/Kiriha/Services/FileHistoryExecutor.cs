using Kiriha.Models;

namespace Kiriha.Services;

internal sealed record HistoryExecutionResult(
    FileHistoryEntry? Remaining,
    FileHistoryEntry? Counterpart,
    FileOperationResult OperationResult,
    int CompletedCount,
    bool TouchedExisting = false);

internal static class FileHistoryExecutor
{
    public static async Task<(FileHistoryEntry Entry, HistoryExecutionResult Execution)?> RunLatestAsync(
        bool undo, Action<FileHistoryEntry>? before = null)
    {
        var transaction = undo ? FileUndoService.TakeUndo() : FileUndoService.TakeRedo();
        if (transaction is null)
        {
            return null;
        }

        HistoryExecutionResult execution;
        try
        {
            before?.Invoke(transaction.Entry);
            execution = await ExecuteAsync(transaction.Entry, undo);
        }
        catch
        {
            Complete(transaction, undo, transaction.Entry, null);
            throw;
        }

        var counterpart = execution.Counterpart;
        if (execution.TouchedExisting)
        {
            FileUndoService.ClearKeeping(transaction, counterpart is null
                ? null
                : counterpart with { Transfers = [.. counterpart.Transfers.Where(transfer => transfer.Undoable)] }, undo);
        }
        else
        {
            Complete(transaction, undo, execution.Remaining, counterpart);
        }

        return (transaction.Entry, execution);
    }

    private static void Complete(
        FileHistoryTransaction transaction, bool undo, FileHistoryEntry? remaining, FileHistoryEntry? counterpart)
    {
        if (undo)
        {
            FileUndoService.CompleteUndo(transaction, remaining, counterpart);
        }
        else
        {
            FileUndoService.CompleteRedo(transaction, remaining, counterpart);
        }
    }

    public static async Task<HistoryExecutionResult> ExecuteAsync(FileHistoryEntry entry, bool undo)
    {
        var paths = entry.RecycledItems.Select(item => item.OriginalPath)
            .Concat(entry.CreatedPaths)
            .Concat(entry.Transfers.SelectMany(transfer => new[] { transfer.SourcePath, transfer.DestinationPath }));
        if (await Task.Run(() => FileOperationService.CheckShareAuthentication(paths)) is { } denied)
        {
            return new HistoryExecutionResult(entry, null, denied, 0);
        }

        return entry.Kind switch
        {
            FileHistoryOperationKind.Deleted => await RestoreHistoryEntryAsync(entry),
            FileHistoryOperationKind.Created => await DeleteHistoryEntryAsync(entry),
            FileHistoryOperationKind.Moved => await MoveHistoryEntryAsync(entry, undo),
            _ => new HistoryExecutionResult(entry, null, new FileOperationResult(FileOperationOutcome.Failed, 0), 0),
        };
    }

    private sealed record Triage<T>(List<T> Runnable, HashSet<T> Gone, int Blocked, FileOperationResult? Denied);

    private static Triage<T> Sort<T>(
        IReadOnlyList<T> items,
        Func<T, bool> isGone,
        Func<T, string> source,
        Func<T, string> destination,
        Func<T, bool>? staysInFolder = null)
    {
        var runnable = new List<T>();
        var gone = new HashSet<T>();
        var blocked = 0;
        var parents = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool Exists(string folder)
        {
            if (!parents.TryGetValue(folder, out var exists))
            {
                exists = NetworkAuthenticationError.DirectoryExists(folder);
                parents.Add(folder, exists);
            }

            return exists;
        }

        foreach (var item in items)
        {
            var path = destination(item);
            try
            {
                var missing = isGone(item);
                if (NetworkAuthenticationError.HasRecentAccessDenial(source(item)))
                {
                    path = source(item);
                    NetworkAuthenticationError.ThrowIfAccessDenied(path, automatic: true);
                }

                if (missing)
                {
                    gone.Add(item);
                }
                else if (staysInFolder?.Invoke(item) != true
                         && Path.GetDirectoryName(path) is { Length: > 0 } parent
                         && !Exists(parent))
                {
                    blocked++;
                }
                else
                {
                    runnable.Add(item);
                }
            }
            catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is { } code)
            {
                NetworkAuthenticationError.RecordAccessDenial(path, ex);
                return new Triage<T>([], [], 0, new FileOperationResult(FileOperationOutcome.Failed, code, path));
            }
        }

        return new Triage<T>(runnable, gone, blocked, null);
    }

    private static FileOperationResult Conclude<T>(FileOperationResult? run, Triage<T> triage)
    {
        const int fileNotFound = 2;
        const int pathNotFound = 3;
        if (run is { } result && (!result.IsSuccess || triage.Blocked + triage.Gone.Count == 0))
        {
            return result;
        }

        return new FileOperationResult(FileOperationOutcome.Failed, triage.Blocked > 0 ? pathNotFound : fileNotFound);
    }

    private static async Task<HistoryExecutionResult> RestoreHistoryEntryAsync(FileHistoryEntry entry)
    {
        var restored = new List<FileOperationTransfer>();
        var existingBeforeRestore = new HashSet<string>(WindowsPathIdentity.Instance);
        var existingFolders = new HashSet<string>(WindowsPathIdentity.Instance);
        FileOperationResult? run = null;
        var triage = await Task.Run(() =>
        {
            var sorted = Sort(
                entry.RecycledItems,
                item => FileOperationService.IsShellItemMissing(item.RecycledParsingName)
                        && IsRootReachable(item.OriginalPath),
                item => item.OriginalPath,
                item => item.OriginalPath);
            foreach (var item in sorted.Runnable)
            {
                if (!IsConfirmedAbsent(item.OriginalPath))
                {
                    existingBeforeRestore.Add(item.OriginalPath);
                    if (Directory.Exists(item.OriginalPath))
                    {
                        existingFolders.Add(item.OriginalPath);
                    }
                }
            }

            if (sorted.Runnable.Count > 0)
            {
                run = FileOperationService.RestoreFromRecycleBin(sorted.Runnable, restored);
            }

            return sorted;
        });
        if (triage.Denied is { } denied)
        {
            return new HistoryExecutionResult(entry, null, denied, 0);
        }

        var restoredPaths = new List<string>();
        var remaining = new List<RecycledItem>();
        var restoredCount = 0;
        var restoredBySource = new Dictionary<string, FileOperationTransfer>(WindowsPathIdentity.Instance);
        foreach (var transfer in restored)
        {
            restoredBySource.TryAdd(transfer.SourcePath, transfer);
        }

        foreach (var item in entry.RecycledItems.Where(item => !triage.Gone.Contains(item)))
        {
            if (!restoredBySource.TryGetValue(item.RecycledParsingName, out var transfer))
            {
                remaining.Add(item);
            }
            else
            {
                restoredCount++;
                if (IsSafeToRedoRestore(item, transfer, existingBeforeRestore))
                {
                    restoredPaths.Add(transfer.DestinationPath);
                }
            }
        }

        var result = Conclude(
            run is { } shell ? RequireTrackedCompletion(shell, remaining.Count - triage.Blocked, entry.ItemCount) : null, triage);
        return new HistoryExecutionResult(
            remaining.Count > 0 ? FileHistoryEntry.Deleted(remaining) : null,
            restoredPaths.Count > 0 ? FileHistoryEntry.Created(restoredPaths) : null,
            result,
            restoredCount,
            restoredPaths.Count < restoredCount || remaining.Any(item => existingFolders.Contains(item.OriginalPath)));
    }

    internal static bool IsSafeToRedoRestore(
        RecycledItem item,
        FileOperationTransfer transfer,
        IReadOnlySet<string> existingBeforeRestore)
        => !existingBeforeRestore.Contains(item.OriginalPath)
           || !WindowsPathIdentity.Instance.Equals(transfer.DestinationPath, item.OriginalPath);

    private static async Task<HistoryExecutionResult> DeleteHistoryEntryAsync(FileHistoryEntry entry)
    {
        var targets = entry.CreatedPaths.ToList();
        var recycled = new List<RecycledItem>();
        var result = await Task.Run(() => FileOperationService.DeleteToRecycleBin(targets, permanent: false, recycled));
        if (!result.IsSuccess)
        {
            result = await DeleteWorkflow.RetryAfterClosingLockingProcessesAsync(targets, permanent: false, recycled, result);
            result = await DeleteWorkflow.ContinueDeleteWithShellUiAsync(targets, permanent: false, recycled, result);
        }

        var remaining = await Task.Run(() => ResolveUndoneCreationRemaining(
            entry.CreatedPaths,
            recycled,
            IsConfirmedAbsent));
        result = RequireTrackedCompletion(result, remaining.Length, entry.ItemCount);
        return new HistoryExecutionResult(
            remaining.Length > 0 ? FileHistoryEntry.Created(remaining) : null,
            recycled.Count > 0 ? FileHistoryEntry.Deleted(recycled) : null,
            result,
            entry.CreatedPaths.Count - remaining.Length);
    }

    internal static string[] ResolveUndoneCreationRemaining(
        IReadOnlyList<string> createdPaths,
        IReadOnlyList<RecycledItem> recycled,
        Func<string, bool> isConfirmedAbsent)
    {
        var recycledPaths = new HashSet<string>(
            recycled.Select(item => item.OriginalPath), WindowsPathIdentity.Instance);
        return createdPaths
            .Where(path => !recycledPaths.Contains(path) && !isConfirmedAbsent(path))
            .ToArray();
    }

    internal static bool IsConfirmedAbsent(string path)
    {
        if (NetworkAuthenticationError.HasRecentAccessDenial(path))
        {
            return false;
        }

        try
        {
            _ = NetworkAuthenticationError.ReadAttributes(ExtendedPathDeleter.ToExtendedPath(path) ?? path);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return IsRootReachable(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            NetworkAuthenticationError.RecordAccessDenial(path, ex);
            return false;
        }
    }

    private static bool IsRootReachable(string path)
    {
        if (Path.GetPathRoot(path) is not { Length: > 0 } root)
        {
            return false;
        }

        try
        {
            _ = NetworkAuthenticationError.ReadAttributes(Path.EndsInDirectorySeparator(root) ? root : root + "\\");
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            NetworkAuthenticationError.RecordAccessDenial(path, ex);
            return false;
        }
    }

    private static async Task<HistoryExecutionResult> MoveHistoryEntryAsync(FileHistoryEntry entry, bool undo)
    {
        var requested = entry.Transfers
            .Select(transfer => undo
                ? new FileOperationTransfer(transfer.DestinationPath, transfer.SourcePath)
                : transfer)
            .ToArray();
        var completed = new List<FileOperationTransfer>();
        var unfinished = new List<FileOperationTransfer>();
        FileOperationResult? run = null;
        var triage = await Task.Run(() =>
        {
            var sorted = Sort(
                requested,
                transfer => IsConfirmedAbsent(transfer.SourcePath),
                transfer => transfer.SourcePath,
                transfer => transfer.DestinationPath,
                transfer => WindowsPathIdentity.Instance.Equals(
                    Path.GetDirectoryName(transfer.SourcePath), Path.GetDirectoryName(transfer.DestinationPath)));
            if (sorted.Runnable.Count > 0)
            {
                run = FileOperationService.MoveToPaths(sorted.Runnable, completed, unfinished);
            }

            return sorted;
        });
        if (triage.Denied is { } denied)
        {
            return new HistoryExecutionResult(entry, null, denied, 0);
        }

        var remaining = new List<FileOperationTransfer>();
        var counterpart = new List<FileOperationTransfer>();
        var completedBySource = new Dictionary<string, FileOperationTransfer>(WindowsPathIdentity.Instance);
        foreach (var transfer in completed)
        {
            completedBySource.TryAdd(transfer.SourcePath, transfer);
        }

        var goneSources = triage.Gone.Select(gone => gone.SourcePath).ToHashSet(StringComparer.Ordinal);
        foreach (var transfer in entry.Transfers)
        {
            var requestedSource = undo ? transfer.DestinationPath : transfer.SourcePath;
            if (goneSources.Contains(requestedSource))
            {
                continue;
            }

            if (!completedBySource.TryGetValue(requestedSource, out var actual))
            {
                remaining.Add(transfer);
                continue;
            }

            counterpart.Add(undo
                ? new FileOperationTransfer(actual.DestinationPath, transfer.DestinationPath, actual.Undoable)
                : new FileOperationTransfer(transfer.SourcePath, actual.DestinationPath, actual.Undoable));
        }

        var result = Conclude(
            run is { } shell ? RequireTrackedCompletion(shell, remaining.Count - triage.Blocked, entry.ItemCount) : null, triage);
        return new HistoryExecutionResult(
            remaining.Count > 0 ? FileHistoryEntry.Moved(remaining) : null,
            counterpart.Count > 0 ? FileHistoryEntry.Moved(counterpart) : null,
            result,
            counterpart.Count,
            counterpart.Any(transfer => !transfer.Undoable)
                || unfinished.Any(transfer => !undo || transfer.Target is { IsOccupied: true }));
    }

    private static FileOperationResult RequireTrackedCompletion(
        FileOperationResult result,
        int remainingCount,
        int requestedCount)
    {
        return result.IsSuccess && requestedCount > 0 && remainingCount > 0
            ? new FileOperationResult(FileOperationOutcome.Failed, 0)
            : result;
    }
}
