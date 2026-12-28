namespace Kiriha.Services;

/// <summary>アプリ全体で記録するファイル操作履歴の種別。</summary>
internal enum FileHistoryOperationKind
{
    /// <summary>現在はごみ箱にあり、元に戻すと復元する項目。</summary>
    Deleted,

    /// <summary>現在はファイルシステムにあり、元に戻すとごみ箱へ送る項目。</summary>
    Created,

    /// <summary>現在のパスと元のパスの間を移動する項目（名前変更を含む）。</summary>
    Moved,
}

/// <summary>
/// 元に戻す / やり直す 1 回分の操作。要求時のパスではなく Shell が完了通知で返した実パスを持つため、
/// 名前衝突時の自動改名・部分成功・ごみ箱内の同名項目を取り違えない。
/// </summary>
internal sealed record FileHistoryEntry(
    FileHistoryOperationKind Kind,
    IReadOnlyList<RecycledItem> RecycledItems,
    IReadOnlyList<string> CreatedPaths,
    IReadOnlyList<FileOperationTransfer> Transfers)
{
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

/// <summary>
/// Undo / Redo 実行中に別の利用者操作が完了したかを照合するための履歴取り出し記録。
/// 非同期の Shell 操作が終わるまでに新しい操作が積まれた場合、古い Redo を復活させない。
/// </summary>
internal sealed record FileHistoryTransaction(FileHistoryEntry Entry, long NewOperationVersion);

/// <summary>
/// Ctrl+Z / Ctrl+Y 用の操作履歴。ウィンドウやタブではなくアプリ全体で 1 本持つため、
/// どこから実行したファイル操作でも直後のショートカットで同じ順序に戻せる。
/// </summary>
internal static class FileUndoService
{
    /// <summary>積みっぱなしでメモリを食わないよう、エクスプローラー同様に履歴数を制限する。</summary>
    private const int Capacity = 32;

    private static readonly List<FileHistoryEntry> UndoEntries = [];
    private static readonly List<FileHistoryEntry> RedoEntries = [];
    private static readonly Lock Gate = new();
    // 通常の利用者操作が 1 件記録されるごとに進める。Undo / Redo 自身では進めないため、
    // 非同期の履歴操作中に別操作が完了したことだけを見分けられる。
    private static long NewOperationVersion;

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

    /// <summary>ごみ箱へ移した実項目を履歴へ追加する。</summary>
    public static void RecordDeleted(IReadOnlyList<RecycledItem> recycled)
    {
        if (recycled.Count > 0)
        {
            RecordNew(FileHistoryEntry.Deleted(recycled));
        }
    }

    /// <summary>コピー・移動で完了した実項目を、その操作に対応する履歴へ追加する。</summary>
    public static void RecordCompletedTransfers(IReadOnlyList<FileOperationTransfer> transfers, bool move)
    {
        if (move)
        {
            RecordMoved(transfers);
        }
        else
        {
            RecordCreated(transfers.Select(transfer => transfer.DestinationPath).ToArray());
        }
    }

    /// <summary>新規作成・コピーで新たに生まれた実パスを履歴へ追加する。</summary>
    public static void RecordCreated(IReadOnlyList<string> paths)
    {
        var distinct = paths
            .Where(path => path.Length > 0)
            .Distinct(WindowsPathIdentity.Instance)
            .ToArray();
        if (distinct.Length > 0)
        {
            RecordNew(FileHistoryEntry.Created(distinct));
        }
    }

    /// <summary>移動・名前変更の実際の前後パスを履歴へ追加する。</summary>
    public static void RecordMoved(IReadOnlyList<FileOperationTransfer> transfers)
    {
        var distinct = transfers
            .Where(transfer => transfer.Undoable && transfer.SourcePath.Length > 0 && transfer.DestinationPath.Length > 0)
            .DistinctBy(transfer => transfer.SourcePath, WindowsPathIdentity.Instance)
            .ToArray();
        if (distinct.Length > 0)
        {
            RecordNew(FileHistoryEntry.Moved(distinct));
        }
    }

    /// <summary>新規フォルダー・新規ファイルの名前入力をキャンセルして実体を消したとき、その作成履歴も取り除く。</summary>
    public static void ForgetCreatedPath(string path)
    {
        lock (Gate)
        {
            RemoveCreatedPath(UndoEntries, path);
            RemoveCreatedPath(RedoEntries, path);
        }
    }

    /// <summary>Undo スタックの最新項目を処理中として取り出す。</summary>
    public static FileHistoryTransaction? TakeUndo()
        => Take(UndoEntries);

    /// <summary>Redo スタックの最新項目を処理中として取り出す。</summary>
    public static FileHistoryTransaction? TakeRedo()
        => Take(RedoEntries);

    /// <summary>
    /// Undo の結果を履歴へ反映する。部分成功時は未処理分を Undo 側に、成功分だけを Redo 側に残し、
    /// 既に戻せた項目を次回 Ctrl+Z で再実行しない。
    /// </summary>
    public static void CompleteUndo(
        FileHistoryTransaction transaction,
        FileHistoryEntry? remainingUndo,
        FileHistoryEntry? redo)
        => Complete(
            UndoEntries,
            transaction.NewOperationVersion,
            remainingUndo,
            RedoEntries,
            redo,
            keepRemainingAfterNewOperation: true);

    /// <summary>Redo の結果を Undo / Redo スタックへ反映する。</summary>
    public static void CompleteRedo(
        FileHistoryTransaction transaction,
        FileHistoryEntry? remainingRedo,
        FileHistoryEntry? undo)
        => Complete(
            RedoEntries,
            transaction.NewOperationVersion,
            remainingRedo,
            UndoEntries,
            undo,
            keepRemainingAfterNewOperation: false);

    /// <summary>テストの開始状態を安定させるため履歴を空にする。</summary>
    internal static void ClearForTests()
    {
        lock (Gate)
        {
            UndoEntries.Clear();
            RedoEntries.Clear();
            NewOperationVersion++;
        }
    }

    private static void RecordNew(FileHistoryEntry entry)
    {
        lock (Gate)
        {
            Push(UndoEntries, entry);
            // 新しい利用者操作の後に古い Redo を実行すると、既に別用途へ変わったパスを壊し得る。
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
            return new FileHistoryTransaction(entry, NewOperationVersion);
        }
    }

    private static void Complete(
        List<FileHistoryEntry> source,
        long expectedNewOperationVersion,
        FileHistoryEntry? remainingSource,
        List<FileHistoryEntry> destination,
        FileHistoryEntry? completedDestination,
        bool keepRemainingAfterNewOperation)
    {
        lock (Gate)
        {
            if (expectedNewOperationVersion != NewOperationVersion)
            {
                // Undo の途中で新しい操作が終わったとき、既に一部だけ戻せなかった項目は
                // その新しい操作より古い位置へ残す。一方、Redo は新操作で無効になるため、
                // 再実行途中だった項目も含めて復活させない。
                if (keepRemainingAfterNewOperation && remainingSource is not null && remainingSource.ItemCount > 0)
                {
                    var newEntries = Math.Min(
                        (ulong)source.Count,
                        (ulong)(NewOperationVersion - expectedNewOperationVersion));
                    source.Insert(source.Count - (int)newEntries, remainingSource);
                    TrimToCapacity(source);
                }

                return;
            }

            if (remainingSource is not null && remainingSource.ItemCount > 0)
            {
                Push(source, remainingSource);
            }

            if (completedDestination is not null && completedDestination.ItemCount > 0)
            {
                Push(destination, completedDestination);
            }
        }
    }

    private static void Push(List<FileHistoryEntry> entries, FileHistoryEntry entry)
    {
        entries.Add(entry);
        TrimToCapacity(entries);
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
                entries[i] = FileHistoryEntry.Created(remaining);
            }
        }
    }
}
