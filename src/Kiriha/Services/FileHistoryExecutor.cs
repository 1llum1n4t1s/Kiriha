using Kiriha.Models;

namespace Kiriha.Services;

internal sealed record HistoryExecutionResult(
    FileHistoryEntry? Remaining,
    FileHistoryEntry? Counterpart,
    FileOperationResult OperationResult,
    int CompletedCount);

/// <summary>
/// 元に戻す・やり直しの履歴 1 件を実行し、残り（未完了分）と反対操作の履歴を返す。
/// 直列化、再読み込み、状態表示は呼び出し側が持つ。
/// </summary>
internal static class FileHistoryExecutor
{
    /// <summary>
    /// 直近の履歴 1 件を取り出して実行し、残りと反対操作を履歴へ確定する。履歴が無ければ null。
    /// 一覧とビューアーの両方から呼ぶ。同時に走らせないよう、呼び出し側が
    /// <see cref="ViewModels.TabViewModel.FileHistoryGate"/> を取ってから呼ぶ。
    /// </summary>
    /// <param name="before">対象が決まってから実行するまでに呼ぶ処理（動画の掴みを解くなど）。</param>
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
            // 取り出した履歴を失わないように戻す。
            Complete(transaction, undo, transaction.Entry, null);
            throw;
        }

        Complete(transaction, undo, execution.Remaining, execution.Counterpart);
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

    /// <summary>実行前の仕分け。<paramref name="Gone"/> は確実に無くなった項目、<paramref name="Blocked"/> は戻し先の
    /// フォルダーが無い項目の数。<paramref name="Denied"/> があれば何も実行しない。</summary>
    private sealed record Triage<T>(List<T> Runnable, HashSet<T> Gone, int Blocked, FileOperationResult? Denied);

    /// <summary>1 件が欠けるだけで Shell の操作全体が始まらないため、実行できる項目を先に選ぶ。
    /// 認証の拒否は最初の 1 件で止める。</summary>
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
                // 同じフォルダーの中での改名は、項目があれば親もある。
                else if (staysInFolder?.Invoke(item) != true
                         && Path.GetDirectoryName(path) is { Length: > 0 } parent
                         && !NetworkAuthenticationError.DirectoryExists(parent))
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

    /// <summary>除いた項目があることを、成功にせず呼び出し側の失敗表示で伝える。</summary>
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
                if (File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath))
                {
                    existingBeforeRestore.Add(item.OriginalPath);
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
                // 復元先に別項目が既にあり、ユーザーが置換を選んだ場合は、その別項目の
                // 内容をスナップショットしていない。Redo で復元済み項目を消すと置換前を戻せないため、
                // 自動リネームされた別パスだけを安全に Redo へ残す。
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
            restoredCount);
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
            // やり直し（Ctrl+Y）でごみ箱から戻せるのは、実際にごみ箱へ入った項目だけ。
            recycled.Count > 0 ? FileHistoryEntry.Deleted(recycled) : null,
            result,
            entry.CreatedPaths.Count - remaining.Length);
    }

    /// <summary>
    /// 作成の取り消し（コピー・新規作成の Ctrl+Z）で、まだ取り消せていない作成パスを求める。
    ///
    /// ごみ箱へ入った項目は進捗シンクが元パスを報告するので完了とする。ごみ箱が使えないボリューム
    /// （ごみ箱を使わない設定のドライブ等）では Windows が完全削除するため、シンクにごみ箱側の項目が
    /// 届かず、従来はこれを未完了と見なして「元に戻せませんでした（エラー 0）」と誤って表示し、
    /// 消えた項目を取り消し履歴に残していた。取り消しの目的は「作成した項目を無くすこと」なので、
    /// 削除後にそのパスが確実に無いと確認できれば完了として扱う。再試行・シェル標準 UI での続行を経ても
    /// 判定がずれないよう、通知の記録ではなく削除後の実在で判断する。
    /// 「確認できない」（ネットワーク切断・メディア未挿入・アクセス拒否など）は完了にしない。
    /// 実体が残っているのに履歴から消し、成功と表示してしまうのを防ぐため。
    /// </summary>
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

    /// <summary>
    /// パスが「確実に存在しない」と言えるときだけ true。File.Exists / Directory.Exists は到達できない
    /// パスでも false を返すため使わない。属性取得が「ファイル / パスが見つからない」で失敗し、かつ
    /// ボリュームのルート自体には到達できる場合だけを不在とみなす（ドライブごと外れている、ネットワーク
    /// 共有に届かない、準備ができていない、アクセス拒否などは「確認できない」として false）。
    /// </summary>
    internal static bool IsConfirmedAbsent(string path)
    {
        // 認証が拒否された共有は、項目ごとに試さない。
        if (NetworkAuthenticationError.HasRecentAccessDenial(path))
        {
            return false;
        }

        try
        {
            // 末尾が「.」や空白の名前・NUL を、別の名前として調べないように \\?\ の形で渡す。
            _ = NetworkAuthenticationError.ReadAttributes(ExtendedPathDeleter.ToExtendedPath(path) ?? path);
            return false; // 実在する（ファイルでもフォルダーでも）
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // 親フォルダーが無い場合も DirectoryNotFoundException になる。ドライブ文字ごと外れた場合も
            // 同じ例外になり得るので、ルートへ到達できることを確かめてから不在と判断する。
            return IsRootReachable(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            NetworkAuthenticationError.RecordAccessDenial(path, ex);
            return false; // 確認できない
        }
    }

    /// <summary>パスのルートまで届くか。配下だけに権限がある共有はルートの属性を読めないので、
    /// アクセス拒否は届いたとみなす。切断・未接続・認証の拒否は届かない。</summary>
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
                run = FileOperationService.MoveToPaths(sorted.Runnable, completed);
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

        foreach (var transfer in entry.Transfers)
        {
            var requestedSource = undo ? transfer.DestinationPath : transfer.SourcePath;
            if (triage.Gone.Any(gone => gone.SourcePath == requestedSource))
            {
                continue;
            }

            if (!completedBySource.TryGetValue(requestedSource, out var actual))
            {
                remaining.Add(transfer);
                continue;
            }

            // 競合ダイアログでユーザーが選んだ実際の出力名を次の反対操作の入力にする。
            counterpart.Add(undo
                ? new FileOperationTransfer(actual.DestinationPath, transfer.DestinationPath)
                : new FileOperationTransfer(transfer.SourcePath, actual.DestinationPath));
        }

        var result = Conclude(
            run is { } shell ? RequireTrackedCompletion(shell, remaining.Count - triage.Blocked, entry.ItemCount) : null, triage);
        return new HistoryExecutionResult(
            remaining.Count > 0 ? FileHistoryEntry.Moved(remaining) : null,
            counterpart.Count > 0 ? FileHistoryEntry.Moved(counterpart) : null,
            result,
            counterpart.Count);
    }

    private static FileOperationResult RequireTrackedCompletion(
        FileOperationResult result,
        int remainingCount,
        int requestedCount)
    {
        // 成功結果なのに項目別完了通知が揃わない場合は、推測で履歴状態を進めない。
        // 0 は「追跡すべき項目がない」ため成功のままにする。
        return result.IsSuccess && requestedCount > 0 && remainingCount > 0
            ? new FileOperationResult(FileOperationOutcome.Failed, 0)
            : result;
    }
}
