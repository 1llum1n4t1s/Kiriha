namespace Kiriha.Services;

internal enum FileHistoryOperationKind
{
    Deleted,

    Created,

    Moved,
}

internal sealed record FileHistoryEntry(
    FileHistoryOperationKind Kind,
    IReadOnlyList<RecycledItem> RecycledItems,
    IReadOnlyList<string> CreatedPaths,
    IReadOnlyList<FileOperationTransfer> Transfers)
{
    public long Sequence { get; init; }

    public int ItemCount => Kind switch
    {
        FileHistoryOperationKind.Deleted => RecycledItems.Count,
        FileHistoryOperationKind.Created => CreatedPaths.Count,
        FileHistoryOperationKind.Moved => Transfers.Count,
        _ => 0,
    };

    public static FileHistoryEntry Deleted(IReadOnlyList<RecycledItem> items)
        => new(FileHistoryOperationKind.Deleted, items.ToArray(), [], []);

    public static FileHistoryEntry Created(IReadOnlyList<string> paths)
        => new(FileHistoryOperationKind.Created, [], paths.ToArray(), []);

    public static FileHistoryEntry Moved(IReadOnlyList<FileOperationTransfer> transfers)
        => new(FileHistoryOperationKind.Moved, [], [], transfers.ToArray());
}

internal sealed record FileHistoryTransaction(FileHistoryEntry Entry, long NewOperationVersion, long ForgottenVersion, long Sequence);

internal sealed record FileHistoryMark(long Sequence, long ForgottenVersion);

internal static class FileUndoService
{
    private const int Capacity = 32;

    private static readonly List<FileHistoryEntry> UndoEntries = [];
    private static readonly List<FileHistoryEntry> RedoEntries = [];
    private static readonly Lock Gate = new();
    private static long NewOperationVersion;
    private static long ForgottenVersion;
    private static long LastSequence;

    public static bool CanUndo
    {
        get
        {
            lock (Gate)
            {
                return UndoEntries.Count > 0;
            }
        }
    }

    public static bool CanRedo
    {
        get
        {
            lock (Gate)
            {
                return RedoEntries.Count > 0;
            }
        }
    }

    public static void RecordDeleted(IReadOnlyList<RecycledItem> recycled)
    {
        if (recycled.Count > 0)
        {
            RecordNew(FileHistoryEntry.Deleted(recycled));
        }
    }

    public static void RecordCompletedTransfers(
        IReadOnlyList<FileOperationTransfer> transfers, bool move, FileHistoryMark? started = null)
    {
        transfers = [.. transfers.Where(transfer =>
            !WindowsPathIdentity.Instance.Equals(transfer.SourcePath, transfer.DestinationPath))];
        if (transfers.Count == 0)
        {
            return;
        }

        lock (Gate)
        {
            if (started is not null && started.ForgottenVersion != ForgottenVersion)
            {
                ClearEntries();
                return;
            }

            if (transfers.Any(transfer => !transfer.Undoable))
            {
                ClearEntries();
            }

            if (move)
            {
                RecordMoved(transfers, started);
            }
            else
            {
                RecordCreated(
                    [.. transfers.Where(transfer => transfer.Undoable).Select(transfer => transfer.DestinationPath)], started);
            }
        }
    }

    public static FileHistoryMark MarkStart()
    {
        lock (Gate)
        {
            return new FileHistoryMark(++LastSequence, ForgottenVersion);
        }
    }

    public static void RecordCreated(IReadOnlyList<string> paths, FileHistoryMark? started = null)
    {
        var distinct = paths
            .Where(path => path.Length > 0)
            .Distinct(WindowsPathIdentity.Instance)
            .ToArray();
        if (distinct.Length > 0)
        {
            RecordNew(FileHistoryEntry.Created(distinct), started);
        }
    }

    public static void RecordMoved(IReadOnlyList<FileOperationTransfer> transfers, FileHistoryMark? started = null)
    {
        var distinct = transfers
            .Where(transfer => transfer.Undoable && transfer.SourcePath.Length > 0 && transfer.DestinationPath.Length > 0)
            .DistinctBy(transfer => transfer.SourcePath, WindowsPathIdentity.Instance)
            .ToArray();
        if (distinct.Length > 0)
        {
            RecordNew(FileHistoryEntry.Moved(distinct), started);
        }
    }

    public static void ForgetCreatedPath(string path)
    {
        lock (Gate)
        {
            RemoveCreatedPath(UndoEntries, path);
            RemoveCreatedPath(RedoEntries, path);
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            ClearEntries();
        }
    }

    public static void ClearKeeping(FileHistoryTransaction transaction, FileHistoryEntry? counterpart, bool undo)
    {
        lock (Gate)
        {
            var interrupted = transaction.ForgottenVersion != ForgottenVersion
                || transaction.NewOperationVersion != NewOperationVersion;
            ClearEntries();
            if (!interrupted && counterpart is not null && counterpart.ItemCount > 0)
            {
                if (undo)
                {
                    PushRedo(counterpart);
                }
                else
                {
                    InsertUndo(counterpart, transaction.Sequence);
                }
            }
        }
    }

    private static void ClearEntries()
    {
        UndoEntries.Clear();
        RedoEntries.Clear();
        ForgottenVersion++;
    }

    public static FileHistoryTransaction? TakeUndo()
        => Take(UndoEntries);

    public static FileHistoryTransaction? TakeRedo()
        => Take(RedoEntries);

    public static void CompleteUndo(
        FileHistoryTransaction transaction,
        FileHistoryEntry? remainingUndo,
        FileHistoryEntry? redo)
    {
        lock (Gate)
        {
            if (!TryContinue(transaction))
            {
                return;
            }

            if (remainingUndo is { ItemCount: > 0 })
            {
                InsertUndo(remainingUndo, transaction.Entry.Sequence);
            }

            if (transaction.NewOperationVersion == NewOperationVersion && redo is { ItemCount: > 0 })
            {
                PushRedo(redo);
            }
        }
    }

    public static void CompleteRedo(
        FileHistoryTransaction transaction,
        FileHistoryEntry? remainingRedo,
        FileHistoryEntry? undo)
    {
        lock (Gate)
        {
            if (!TryContinue(transaction))
            {
                return;
            }

            if (transaction.NewOperationVersion != NewOperationVersion)
            {
                if (undo is { ItemCount: > 0 })
                {
                    UndoEntries.RemoveAll(entry => entry.Sequence < transaction.Sequence);
                    ForgottenVersion++;
                }

                return;
            }

            if (remainingRedo is { ItemCount: > 0 })
            {
                PushRedo(remainingRedo);
            }

            if (undo is { ItemCount: > 0 })
            {
                InsertUndo(undo, transaction.Sequence);
            }
        }
    }

    internal static void ClearForTests()
    {
        lock (Gate)
        {
            UndoEntries.Clear();
            RedoEntries.Clear();
            NewOperationVersion++;
        }
    }

    private static void RecordNew(FileHistoryEntry entry, FileHistoryMark? started = null)
    {
        lock (Gate)
        {
            InsertUndo(entry, started?.Sequence ?? ++LastSequence);
            RedoEntries.Clear();
            NewOperationVersion++;
        }
    }

    private static FileHistoryTransaction? Take(List<FileHistoryEntry> entries)
    {
        lock (Gate)
        {
            if (entries.Count == 0)
            {
                return null;
            }

            var entry = entries[^1];
            entries.RemoveAt(entries.Count - 1);
            return new FileHistoryTransaction(entry, NewOperationVersion, ForgottenVersion, ++LastSequence);
        }
    }

    private static bool TryContinue(FileHistoryTransaction transaction)
    {
        if (transaction.ForgottenVersion == ForgottenVersion)
        {
            return true;
        }

        ClearEntries();
        return false;
    }

    private static void PushRedo(FileHistoryEntry entry)
    {
        RedoEntries.Add(entry);
        TrimToCapacity(RedoEntries);
    }

    private static void InsertUndo(FileHistoryEntry entry, long sequence)
    {
        UndoEntries.Insert(
            UndoEntries.FindLastIndex(other => other.Sequence <= sequence) + 1,
            entry with { Sequence = sequence });
        TrimToCapacity(UndoEntries);
    }

    private static void TrimToCapacity(List<FileHistoryEntry> entries)
    {
        if (entries.Count > Capacity)
        {
            entries.RemoveAt(0);
        }
    }

    private static void RemoveCreatedPath(List<FileHistoryEntry> entries, string path)
    {
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (entry.Kind != FileHistoryOperationKind.Created)
            {
                continue;
            }

            var remaining = entry.CreatedPaths
                .Where(candidate => !WindowsPathIdentity.Instance.Equals(candidate, path))
                .ToArray();
            if (remaining.Length == entry.CreatedPaths.Count)
            {
                continue;
            }

            if (remaining.Length == 0)
            {
                entries.RemoveAt(i);
            }
            else
            {
                entries[i] = entry with { CreatedPaths = remaining };
            }
        }
    }
}
