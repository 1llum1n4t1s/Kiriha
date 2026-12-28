using System.ComponentModel;
using System.Diagnostics;

namespace Kiriha.Services;

/// <summary>
/// タブの状態に依存しない削除の流れ（Shell の削除・名前が NUL の項目の完全削除・ロック元プロセスを閉じる確認・
/// 標準 UI での続行・失敗ダイアログ）。ファイル一覧の削除（<c>TabViewModel</c>）・統一メニューの削除
/// （<c>MainWindow.PathOperations</c>）・画像 / 動画ビューアーの削除が共有する。
/// 利用者への確認は、MainWindow が購読する static イベントで受ける。
/// </summary>
internal static class DeleteWorkflow
{
    /// <summary>削除が使用中エラー（共有違反 / ロック違反）で失敗したとき、ロック中プロセスを閉じて
    /// 削除を続行してよいかの確認要求（購読者は MainWindow 1 つ）。確認ダイアログの結果を非同期で
    /// 待つ必要があるため、戻り値付きの Func にしている。
    /// 購読者がいない場合（?.Invoke が null）は呼び出し元が従来通りのエラー表示にフォールバックする。
    /// ハンドラーはタブに紐づく情報を使わない（確認メッセージはロック中プロセス名だけで組み立つ）。</summary>
    internal static event Func<IReadOnlyList<LockingProcessInfo>, Task<bool>>? DeleteLockedByProcessRequested;

    /// <summary>削除の最終結果が失敗で、シェルもエラー UI を出していないとき、利用者へ失敗を知らせる要求
    /// （購読者は MainWindow 1 つ）。引数は表示用のメッセージ全文（対象名とエラーの説明を含む）。
    /// ステータスバーは設定タブ選択中などで見えないことがあるため、ウィンドウ単位のダイアログで伝える。
    /// ダイアログを閉じるまで待つ。購読者がいなければ何もしない（ステータスバーの表示だけが残る）。</summary>
    internal static event Func<string, Task>? DeleteFailureReported;

    /// <summary>Shell で削除できない、名前が NUL の項目を、元に戻せない完全削除（Win32）へ進めてよいかの確認要求
    /// （購読者は MainWindow 1 つ）。Shell へ渡す前に呼ぶ。引数は確認メッセージ全文。購読者が「完全に削除」を選んだときだけ
    /// true を返す（既定はキャンセル）。購読者がいなければ確認できないので、何も消さず Shell にも渡さず、
    /// 失敗（<see cref="PermanentDeleteFlow.NulNotDeletedCode"/>）として返す。</summary>
    internal static event Func<string, Task<bool>>? PermanentDeleteRequested;

    /// <summary>ファイル操作エラーを「エラー 206: パスが長すぎます」の形式に整形する（説明が無いコードは生数値のみ）。</summary>
    internal static string FormatOpError(int code)
    {
        // HRESULT（負の値）は 10 進だと -2144927705 のようになり調べられないため 16 進で出す
        var shown = FileOperationService.FormatHResult(code);
        var desc = FileOperationService.DescribeError(code);
        return desc.Length > 0
            ? LocalizationService.Text("Text.Error.CodeWithDesc", shown, desc)
            : LocalizationService.Text("Text.Error.Code", shown);
    }

    /// <summary>削除が最終的に失敗し、シェルもエラー UI を出していないときだけ、失敗をダイアログで知らせる。
    /// 取消（Cancelled）・成功・シェルが理由を表示済みの失敗では出さない（Explorer と同じく二重に出さない）。
    /// 履歴のやり直し経由の削除は独自の失敗表示があるので呼ばない。</summary>
    internal static async Task ReportDeleteFailureAsync(IReadOnlyList<string> targets, FileOperationResult result)
    {
        if (result.IsSuccess || result.IsCancelled || result.ShellShowedErrorUi
            || DeleteFailureReported is not { } handler)
        {
            return;
        }

        // 対象名は、失敗したパス（項目別の失敗、無ければ FailedPath）から作る。選んだ対象の先頭とは限らないため。
        IReadOnlyList<string> failedPaths = result.ItemFailurePaths is { Count: > 0 } items
            ? items
            : result.FailedPath is { Length: > 0 } failedPath ? [failedPath] : targets;
        var subject = failedPaths.Count == 0 ? string.Empty : DescribeDeleteSubject(failedPaths);
        // 完全削除で消せなかった項目があるときは、残ったパスと項目別のエラーを出す。
        var message = result.FailureDetail is { Length: > 0 } detail
            ? LocalizationService.Text("Text.Op.PermanentDeleteFailedMessage", detail)
            : LocalizationService.Text("Text.Op.DeleteFailedMessage", subject, FormatOpError(result.NativeErrorCode));
        try
        {
            await handler(message);
        }
        catch (Exception ex)
        {
            Logger.LogException("削除失敗の通知ダイアログを表示できませんでした", ex);
        }
    }

    /// <summary>通知に書く対象。1 件なら項目名（ドライブ直下などで名前が空ならパス）、複数なら先頭の名前に残り件数を添える。</summary>
    private static string DisplayNameOf(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\', '/'));
        return name.Length == 0 ? path : name;
    }

    private static string DescribeDeleteSubject(IReadOnlyList<string> targets)
    {
        var name = DisplayNameOf(targets[0]);
        return targets.Count == 1
            ? name
            : LocalizationService.Text("Text.Op.DeleteSubjectWithMore", name, targets.Count - 1);
    }

    /// <summary>
    /// ごみ箱（または完全）削除の全体の流れ。
    /// (1) Shell へ渡す前に、選んだ対象それぞれを上限つき（全対象で共有）の <c>\\?\</c> 列挙で調べ、葉の名前が NUL の項目の
    /// パスをすべて集める（<see cref="ExtendedPathDeleter.FindNulLeaves"/>。Shell で失敗するのは葉が NUL の項目だけ）。
    /// (2) NUL が無ければ、従来の流れ（<see cref="DeleteConventionallyAsync"/>。ごみ箱への削除・ロック元を閉じる確認・
    /// 標準 UI での続行・失敗ダイアログ）をそのまま通し、完全削除は提案しない。上限を超えた先の NUL を見つけ損ねた場合も
    /// ここへ来て、Shell の失敗として扱う。
    /// (3) NUL が見つかったら、Shell へ渡す前に Kiriha の確認ダイアログ（既定はキャンセル）で NUL の項目の一覧を示す。
    /// NUL がディレクトリなら、中身も一緒に完全削除されるので、その旨と中身の件数（上限つき。超えたら「〜件以上」）も示す。
    /// 拒否なら全体を取消にして何も消さず、Shell にも渡さない。承認なら NUL の項目だけを <see cref="ExtendedPathDeleter"/> で
    /// 完全削除し（保護された場所の NUL は除いて失敗として扱う）、そのあと選んだ対象のうち残っているものを従来の流れへ渡す
    /// （完全削除できなかった NUL を含む対象は Shell へ渡さず失敗として報告する）。
    /// 完全削除は Undo の履歴に積まない（ごみ箱を経由しない。ごみ箱へ送れた分は <paramref name="recycled"/> に入る）。
    /// どの経路でも、利用者が Shell の確認か Kiriha の確認に答える前に、ごみ箱を通らない削除は起きない。
    /// 戻り値の Result は最終結果（拒否は Cancelled で失敗ダイアログを重ねない。NUL が残れば Failed で
    /// <see cref="FileOperationResult.FailureDetail"/> に項目別のエラー。承認後に Shell の確認が取消になっても、
    /// 保護された NUL などの失敗があれば取消ではなく Failed）。PermanentlyDeleted は完全削除した件数で、
    /// 結果が取消・失敗でも消えた分を数える（呼び出し側がステータスに出す）。
    /// 一覧の削除・統一メニューの削除の両方から呼ぶため static で共有する。
    /// <paramref name="confirm"/>（既定は <see cref="PermanentDeleteRequested"/>）、<paramref name="firstPass"/>・
    /// <paramref name="retryDelete"/>・<paramref name="isProtected"/> は、テストが Shell の UI を出さずに、
    /// また実在の重要な場所へ触れずに流れを検証するための差し替え口。
    /// </summary>
    internal static async Task<(FileOperationResult Result, int PermanentlyDeleted)> DeleteWithPermanentFallbackAsync(
        List<string> targets,
        bool permanent,
        List<RecycledItem> recycled,
        Func<string, Task<bool>>? confirm = null,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? firstPass = null,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete = null,
        Func<string, bool>? isProtected = null)
    {
        // 認証が拒否される共有は、事前の列挙を含めて何も試さない。
        if (await Task.Run(() => FileOperationService.CheckShareAuthentication(targets)) is { } denied)
        {
            return (denied, 0);
        }

        var scan = await Task.Run(() => ExtendedPathDeleter.FindNulLeaves(targets));
        if (scan.LimitReached)
        {
            // NUL の有無にかかわらず残す。NUL が見つかった場合も、上限より先の NUL は見つかっていない。
            Logger.Log("NUL の事前の列挙が上限に達しました。上限より先の NUL は Shell の失敗として扱います", LogLevel.Warning);
        }

        if (scan.Paths.Count == 0)
        {
            var plain = await DeleteConventionallyAsync(targets, permanent, recycled, firstPass, retryDelete);
            return (PermanentDeleteFlow.Combine(plain, null), 0);
        }

        var guard = isProtected ?? ExtendedPathDeleter.IsProtected;
        var blocked = scan.Paths.Where(guard).ToList();
        var candidates = scan.Paths.Except(blocked).ToList();
        var failures = blocked
            .Select(path => new ExtendedDeleteFailure(path, ExtendedPathDeleter.ProtectedErrorCode))
            .ToList();
        var failedNuls = blocked;
        var deleted = 0;
        if (candidates.Count > 0)
        {
            var answer = await ConfirmNulDeletionAsync(candidates, confirm ?? PermanentDeleteRequested);
            if (answer == NulConfirmation.Declined)
            {
                return (new FileOperationResult(FileOperationOutcome.Cancelled, 0), 0);
            }

            if (answer == NulConfirmation.Unavailable)
            {
                // 確認先が無い・確認が失敗したときは、何も消さず（Shell にも渡さず）失敗として返す。
                return (new FileOperationResult(FileOperationOutcome.Failed, PermanentDeleteFlow.NulNotDeletedCode, candidates[0]), 0);
            }

            var outcome = await DeleteNulLeavesAsync(candidates, guard);
            deleted = outcome.Deleted;
            failures.AddRange(outcome.Failures);
            failedNuls = [.. blocked, .. outcome.StillThere];
        }

        // NUL を消した後、選んだ対象のうち残っているものを従来の流れ（ごみ箱・確認つき）へ渡す。
        var rest = await ExistingPathsAsync(PermanentDeleteFlow.TargetsForShell(targets, failedNuls));
        var conventional = rest.Count > 0
            ? await DeleteConventionallyAsync(rest, permanent, recycled, firstPass, retryDelete)
            : null;
        FileOperationResult? nulFailure = failedNuls.Count == 0
            ? null
            : DescribeNulFailure(failures, failedNuls);
        return (PermanentDeleteFlow.Combine(conventional, nulFailure), deleted);
    }

    /// <summary>NUL の完全削除の失敗を、残ったパスと項目別のエラーを持つ失敗の結果にする。</summary>
    private static FileOperationResult DescribeNulFailure(List<ExtendedDeleteFailure> failures, List<string> failedNuls)
    {
        var detail = failures.Count == 0
            ? null
            : PermanentDeleteFlow.FormatFailureDetail(
                failures,
                FormatOpError,
                count => LocalizationService.Text("Text.Op.PermanentDeleteMore", count));
        var code = failures.Count > 0 ? failures[0].Win32Error : PermanentDeleteFlow.NulNotDeletedCode;
        return new FileOperationResult(FileOperationOutcome.Failed, code, failedNuls[0], FailureDetail: detail);
    }

    /// <summary>
    /// 従来の通常削除の流れ。Shell の 1 回目（確認つきのフラグ）の後、取消なら取消、全部消えていれば null（成功）、
    /// 残っていればロック元を閉じる確認と標準 UI での続行を通した結果を返す。
    /// </summary>
    private static async Task<FileOperationResult?> DeleteConventionallyAsync(
        IReadOnlyList<string> paths,
        bool permanent,
        List<RecycledItem> recycled,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? firstPass,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete)
    {
        var pass = await RunFirstPassAsync(paths, permanent, recycled, firstPass);
        if (pass.Kind == FirstPassKind.Finished)
        {
            return null;
        }

        var cancelled = new FileOperationResult(FileOperationOutcome.Cancelled, 0);
        if (pass.Kind == FirstPassKind.Cancelled)
        {
            return cancelled;
        }

        // 成功を返した結果は続行の対象にならないため、残ったことを失敗として渡す。
        var failure = pass.First.IsSuccess
            ? new FileOperationResult(FileOperationOutcome.Failed, PermanentDeleteFlow.RemainedAfterSuccessCode, pass.Remaining[0])
            : pass.First;
        var result = await ContinueConventionalDeleteAsync(pass.Remaining, permanent, recycled, failure, retryDelete);
        return result.IsCancelled ? cancelled : result;
    }

    /// <summary>1 回の通常削除の結果。<paramref name="Remaining"/> は依頼した対象のうち残っているもの。</summary>
    private sealed record FirstPass(FileOperationResult First, List<string> Remaining, FirstPassKind Kind);

    /// <summary>従来の通常削除（確認つきのフラグ）を 1 回にまとめて行い、結果を分類する。</summary>
    private static async Task<FirstPass> RunFirstPassAsync(
        IReadOnlyList<string> paths,
        bool permanent,
        List<RecycledItem> recycled,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? firstPass)
    {
        var first = await Task.Run(() => firstPass is null
            ? FileOperationService.DeleteToRecycleBin(paths, permanent, recycled)
            : firstPass(paths, permanent, recycled));
        if (first.FailedPath is { } failedPath && IsAuthenticationDenial(first.NativeErrorCode))
        {
            NetworkAuthenticationError.RecordAccessDenial(failedPath, new Win32Exception(first.NativeErrorCode));
        }

        var remaining = await ExistingPathsAsync(paths);
        return new FirstPass(first, remaining, PermanentDeleteFlow.Classify(first, remaining));
    }

    /// <summary>従来の流れ: ロック元を閉じる確認（共有違反のとき）の後、まだ失敗なら標準 UI で続行する。</summary>
    private static async Task<FileOperationResult> ContinueConventionalDeleteAsync(
        List<string> targets,
        bool permanent,
        List<RecycledItem> recycled,
        FileOperationResult failure,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete)
    {
        var result = await RetryAfterClosingLockingProcessesAsync(targets, permanent, recycled, failure, retryDelete);
        return await ContinueDeleteWithShellUiAsync(targets, permanent, recycled, result, retryDelete);
    }

    private static Task<List<string>> ExistingPathsAsync(IReadOnlyList<string> paths)
        => Task.Run(() => paths.Where(StillExists).ToList());

    /// <summary>削除の後も残っているか。確認できないものは残っているとみなす。
    /// 認証が拒否された共有は、残りの項目を試さない。</summary>
    private static bool StillExists(string path)
        => NetworkAuthenticationError.GetAccessRoot(path) is null
            ? ExtendedPathDeleter.Exists(path)
            : !FileHistoryExecutor.IsConfirmedAbsent(path);

    private static bool IsAuthenticationDenial(int code)
        => NetworkAuthenticationError.GetCode(new Win32Exception(code)) is not null;

    /// <summary>NUL の項目の完全削除の確認の答え。<see cref="Unavailable"/> は確認先が無い・確認が失敗した（拒否とは別）。</summary>
    private enum NulConfirmation
    {
        Approved,
        Declined,
        Unavailable,
    }

    /// <summary>NUL の項目の件数とパスを示して、完全削除してよいか確認する（Shell には何も渡していない時点）。</summary>
    private static async Task<NulConfirmation> ConfirmNulDeletionAsync(List<string> candidates, Func<string, Task<bool>>? confirm)
    {
        if (confirm is null)
        {
            Logger.Log($"NUL の完全削除の確認先が無いため、{candidates.Count}件は削除しません", LogLevel.Warning);
            return NulConfirmation.Unavailable;
        }

        Logger.Log($"名前が NUL の項目の完全削除を確認します: {candidates.Count}件", LogLevel.Info);
        var contents = await Task.Run(() => ExtendedPathDeleter.CountNulContents(candidates));
        var message = DescribeNulDeletion(candidates.Count, contents)
            + PermanentDeleteFlow.FormatCandidateList(
                candidates,
                count => LocalizationService.Text("Text.Op.PermanentDeleteMore", count));
        try
        {
            if (await confirm(message))
            {
                return NulConfirmation.Approved;
            }
        }
        catch (Exception ex)
        {
            Logger.LogException("完全削除の確認ダイアログを表示できませんでした", ex);
            return NulConfirmation.Unavailable;
        }

        Logger.Log("完全削除は利用者が取り消しました", LogLevel.Info);
        return NulConfirmation.Declined;
    }

    /// <summary>確認の本文。NUL のディレクトリがあるときは、フォルダーも中身も一緒に完全削除されること
    /// （上限を超えたときは「〜件以上」）を含む別の本文を使う。無ければ件数だけの本文。</summary>
    private static string DescribeNulDeletion(int count, NulContents contents)
        => contents.Directories == 0
            ? LocalizationService.Text("Text.Op.PermanentDeleteMessage", count)
            : LocalizationService.Text(
                contents.LimitReached ? "Text.Op.PermanentDeleteMessageFoldersAtLeast" : "Text.Op.PermanentDeleteMessageFolders",
                count,
                contents.Directories,
                contents.Items);

    /// <summary>NUL の項目だけを <see cref="ExtendedPathDeleter"/> で完全削除する。消えなかった項目と失敗を返す。</summary>
    private static async Task<(int Deleted, List<string> StillThere, IReadOnlyList<ExtendedDeleteFailure> Failures)> DeleteNulLeavesAsync(
        List<string> candidates,
        Func<string, bool> guard)
    {
        Logger.Log($"完全削除を開始します: {candidates.Count}件", LogLevel.Info);
        var deletion = await Task.Run(() => ExtendedPathDeleter.DeleteAll(candidates, guard));
        var stillThere = await ExistingPathsAsync(candidates);
        foreach (var failure in deletion.Failures)
        {
            Logger.Log($"完全削除できませんでした: {failure.Path}, win32={failure.Win32Error}", LogLevel.Warning);
        }

        var deleted = candidates.Count - stillThere.Count;
        Logger.Log(
            $"完全削除の結果: 削除={deleted}件, 残り={stillThere.Count}件, 失敗項目={deletion.Failures.Count}件",
            LogLevel.Info);
        return (deleted, stillThere, deletion.Failures);
    }

    /// <summary>共有違反（Win32 の ERROR_SHARING_VIOLATION=32 / ERROR_LOCK_VIOLATION=33、または
    /// FOF_NOERRORUI 指定時に IFileOperation が返す COPYENGINE 固有の共有違反 HRESULT）で
    /// 削除が失敗したときだけの追加処理。Restart Manager でロック中プロセスを調べ、見つかれば
    /// <see cref="DeleteLockedByProcessRequested"/> で確認したうえで終了し、削除を再試行する。
    /// 確認で拒否された場合は取消（Cancelled）を返す。それ以外のエラーコード・購読者なし・終了を提案できる
    /// ロック中プロセスなし（ウィンドウを持たない子プロセス等は Restart Manager の分類で対象外になる）の場合は
    /// <paramref name="failure"/> をそのまま返し、呼び出し側の <see cref="ContinueDeleteWithShellUiAsync"/> が
    /// エクスプローラーと同じシェル標準の「使用中」ダイアログで再試行 / キャンセルを利用者に委ねる。
    ///
    /// COPYENGINE_E_SHARING_VIOLATION_SRC / DEST (0x80270027 / 0x80270028) は
    /// FileOperationService が
    /// FOFX_EARLYFAILURE | FOF_NOERRORUI を指定しているため、シェル標準の「使用中のファイル」
    /// 再試行ダイアログは出ず、PerformOperations はこの HRESULT をそのまま返す
    /// （ToErrorCode は HRESULT_FROM_WIN32 形式 0x8007xxxx だけを Win32 番号へ戻すため、
    /// このコピーエンジン固有コードは変換されずそのまま NativeErrorCode に載る）。
    ///
    /// ファイル一覧の削除だけでなく、統一メニュー経由（ツリー / お気に入り / 一覧の右クリック削除）の
    /// <c>MainWindow.PathOperations.DeletePathsAsync</c> からも呼ばれる共通処理。
    /// 削除の入口が増えてもロック解除フローが漏れないよう static で共有する。</summary>
    internal static async Task<FileOperationResult> RetryAfterClosingLockingProcessesAsync(
        List<string> targets,
        bool permanent,
        List<RecycledItem> recycled,
        FileOperationResult failure,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete = null)
    {
        if (!FileOperationService.IsSharingViolation(failure.NativeErrorCode))
        {
            return failure;
        }

        // 選択したパスに加え、実際に使用中で失敗した項目でも問い合わせる。フォルダーを削除したときは
        // 配下の実行中 exe などが失敗元になるが、Restart Manager はフォルダーのパスでは使用元を 0 件で返す。
        var lookupPaths = targets.ToList();
        if (failure.FailedPath is { Length: > 0 } failedPath
            && !lookupPaths.Contains(failedPath, WindowsPathIdentity.Instance))
        {
            lookupPaths.Add(failedPath);
        }

        var lockingProcesses = await Task.Run(() => ProcessLockService.GetLockingProcesses(lookupPaths));
        if (lockingProcesses.Count == 0 || DeleteLockedByProcessRequested is not { } handler)
        {
            return failure;
        }

        if (!await handler(lockingProcesses))
        {
            // ロック元を名指しした確認で利用者が「閉じない」を選んだ。エクスプローラーの「使用中」ダイアログで
            // キャンセルした場合と同じく取消として扱い、続けてシェルの使用中ダイアログを重ねて出さない。
            return new FileOperationResult(FileOperationOutcome.Cancelled, 0);
        }

        await ProcessLockService.TerminateLockingProcessesAsync(lockingProcesses);

        // 再試行は「まだ残っているパス」だけにする。FOFX_EARLYFAILURE の中断までに消えた項目を
        // そのまま渡すと、FileOperationService が IShellItem を作る時点で ERROR_FILE_NOT_FOUND を投げ、
        // キューを積み切る前に失敗する ―― つまりロックを解除した本命のファイルへ到達しないまま
        // 再試行全体が無駄になる（消えた項目が先頭に並んでいるケースで必ず起きる）。
        // 終了通知後も Windows がファイルハンドルを数百 ms 保持する場合がある。
        // 固定待ちにせず、共有違反が実際に続く間だけ、残存パスを再評価して有限再試行する。
        var retryWindow = Stopwatch.StartNew();
        var retryLimit = TimeSpan.FromSeconds(1);
        while (true)
        {
            var remaining = await ExistingPathsAsync(targets);
            if (remaining.Count == 0)
            {
                // 結果的に全部消えている。呼び出し側が部分成功分の後始末（Undo 登録・一覧更新）へ
                // 進めるよう成功として返す。
                return new FileOperationResult(FileOperationOutcome.Success, 0);
            }

            if (remaining.Any(NetworkAuthenticationError.HasRecentAccessDenial))
            {
                return failure;
            }

            try
            {
                // 通常経路は Shell の IFileOperation を使う。テストでは確認ダイアログやごみ箱を開かず、
                // ロック解除後に再試行へ到達した契約だけを実ファイルで検証できるよう処理を差し替える。
                var retryResult = await Task.Run(() => retryDelete is null
                    ? FileOperationService.DeleteToRecycleBin(remaining, permanent, recycled)
                    : retryDelete(remaining, permanent, recycled));
                if (!FileOperationService.IsSharingViolation(retryResult.NativeErrorCode)
                    || retryWindow.Elapsed >= retryLimit)
                {
                    return retryResult;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 例外のまま上げると呼び出し側の削除処理ごと落ち、部分的にごみ箱へ入った分の Undo 登録と
                // 一覧の再読み込みも飛ぶ。共有違反が上限内なら待って再試行し、それ以外（残存確認の後に対象が
                // 消えた等）や上限到達では失敗として返し、ContinueDeleteWithShellUiAsync が残存を再評価して
                // シェル標準のダイアログへ判断を委ねる。
                // HRESULT_FROM_WIN32 形式だけを Win32 番号へ戻す（汎用 IOException の 0x80131620 等を
                // 下位16ビットだけ切り出すと無意味な番号を表示してしまうため）。
                var code = FileOperationService.ToErrorCode(ex.HResult);
                if (!FileOperationService.IsSharingViolation(code) || retryWindow.Elapsed >= retryLimit)
                {
                    return new FileOperationResult(FileOperationOutcome.Failed, code);
                }
            }

            await Task.Delay(25);
        }
    }

    /// <summary>
    /// 黙って試した削除（とロック解除の再試行）が失敗で止まったとき、まだ残っている対象だけを
    /// シェル標準 UI 付きで削除し直す。管理者権限が必要な項目・途中で消えたパス・独自フローで扱えなかった
    /// 使用中ファイルなどで、何も表示されないまま最初の 1 件で全体が打ち切られるのを防ぎ、
    /// エクスプローラーと同じダイアログ（使用中なら「再試行 / キャンセル」）で続行可否を利用者に委ねる。
    /// 一覧の削除・統一メニューの削除・履歴（やり直し）の削除の全入口から呼ぶため static で共有する。
    /// <paramref name="retryDelete"/> はテストでシェル UI を開かずに続行経路を検証するための差し替え口。
    /// </summary>
    internal static async Task<FileOperationResult> ContinueDeleteWithShellUiAsync(
        List<string> targets,
        bool permanent,
        List<RecycledItem> recycled,
        FileOperationResult failure,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete = null)
    {
        if (!FileOperationService.ShouldContinueDeleteWithShellUi(failure))
        {
            return failure;
        }

        // 1 回目で消えた項目を渡すと IShellItem の生成で ERROR_FILE_NOT_FOUND になり、残りへ到達できない。
        // リンク切れのジャンクションも Directory.Exists は true を返すため、残ったリンク自体は対象に残る。
        var remaining = await ExistingPathsAsync(targets);
        if (remaining.Count == 0)
        {
            // 選択した項目はすべて消えている。止まった原因は配下の既に無いパス等で、結果的に削除は完了している。
            return new FileOperationResult(FileOperationOutcome.Success, 0);
        }

        // 認証が拒否された共有へは、標準 UI でも試し直さない。
        if (IsAuthenticationDenial(failure.NativeErrorCode) || remaining.Any(NetworkAuthenticationError.HasRecentAccessDenial))
        {
            return failure;
        }

        Logger.Log(
            $"削除を標準UIで続行します: 1回目code={failure.NativeErrorCode}（{FileOperationService.DescribeError(failure.NativeErrorCode)}）, 残り={remaining.Count}件",
            LogLevel.Info);
        try
        {
            return await Task.Run(() => retryDelete is null
                ? FileOperationService.DeleteToRecycleBin(remaining, permanent, recycled, showErrorUi: true)
                : retryDelete(remaining, permanent, recycled));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 列挙後に消えた等で IShellItem を作れない場合も、1 回目の失敗を表示へ戻す。
            Logger.LogException("削除の続行を開始できませんでした", ex);
            return failure;
        }
    }
}
