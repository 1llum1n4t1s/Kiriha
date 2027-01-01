using System.ComponentModel;
using System.Diagnostics;

namespace Kiriha.Services;

internal static class DeleteWorkflow
{
    internal static event Func<IReadOnlyList<LockingProcessInfo>, Task<bool>>? DeleteLockedByProcessRequested;

    internal static event Func<string, Task>? DeleteFailureReported;

    internal static event Func<string, Task<bool>>? PermanentDeleteRequested;

    internal static string FormatOpError(int code)
    {
        var shown = FileOperationService.FormatHResult(code);
        var desc = FileOperationService.DescribeError(code);
        return desc.Length > 0
            ? LocalizationService.Text("Text.Error.CodeWithDesc", shown, desc)
            : LocalizationService.Text("Text.Error.Code", shown);
    }

    internal static async Task ReportDeleteFailureAsync(IReadOnlyList<string> targets, FileOperationResult result)
    {
        if (result.IsSuccess || result.IsCancelled || result.ShellShowedErrorUi
            || DeleteFailureReported is not { } handler)
        {
            return;
        }

        IReadOnlyList<string> failedPaths = result.ItemFailurePaths is { Count: > 0 } items
            ? items
            : result.FailedPath is { Length: > 0 } failedPath ? [failedPath] : targets;
        var subject = failedPaths.Count == 0 ? string.Empty : DescribeDeleteSubject(failedPaths);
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

    internal static async Task<(FileOperationResult Result, int PermanentlyDeleted)> DeleteWithPermanentFallbackAsync(
        List<string> targets,
        bool permanent,
        List<RecycledItem> recycled,
        Func<string, Task<bool>>? confirm = null,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? firstPass = null,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete = null,
        Func<string, bool>? isProtected = null)
    {
        if (await Task.Run(() => FileOperationService.CheckShareAuthentication(targets)) is { } denied)
        {
            return (denied, 0);
        }

        var scan = await Task.Run(() => ExtendedPathDeleter.FindNulLeaves(targets));
        if (scan.LimitReached)
        {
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
                return (new FileOperationResult(FileOperationOutcome.Failed, PermanentDeleteFlow.NulNotDeletedCode, candidates[0]), 0);
            }

            var outcome = await DeleteNulLeavesAsync(candidates, guard);
            deleted = outcome.Deleted;
            failures.AddRange(outcome.Failures);
            failedNuls = [.. blocked, .. outcome.StillThere];
        }

        var rest = await ExistingPathsAsync(PermanentDeleteFlow.TargetsForShell(targets, failedNuls));
        var conventional = rest.Count > 0
            ? await DeleteConventionallyAsync(rest, permanent, recycled, firstPass, retryDelete)
            : null;
        FileOperationResult? nulFailure = failedNuls.Count == 0
            ? null
            : DescribeNulFailure(failures, failedNuls);
        return (PermanentDeleteFlow.Combine(conventional, nulFailure), deleted);
    }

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

        var failure = pass.First.IsSuccess
            ? new FileOperationResult(FileOperationOutcome.Failed, PermanentDeleteFlow.RemainedAfterSuccessCode, pass.Remaining[0])
            : pass.First;
        var result = await ContinueConventionalDeleteAsync(pass.Remaining, permanent, recycled, failure, retryDelete);
        return result.IsCancelled ? cancelled : result;
    }

    private sealed record FirstPass(FileOperationResult First, List<string> Remaining, FirstPassKind Kind);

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

    private static bool StillExists(string path)
        => NetworkAuthenticationError.GetAccessRoot(path) is null
            ? ExtendedPathDeleter.Exists(path)
            : !FileHistoryExecutor.IsConfirmedAbsent(path);

    private static bool IsAuthenticationDenial(int code)
        => NetworkAuthenticationError.GetCode(new Win32Exception(code)) is not null;

    private enum NulConfirmation
    {
        Approved,
        Declined,
        Unavailable,
    }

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

    private static string DescribeNulDeletion(int count, NulContents contents)
        => contents.Directories == 0
            ? LocalizationService.Text("Text.Op.PermanentDeleteMessage", count)
            : LocalizationService.Text(
                contents.LimitReached ? "Text.Op.PermanentDeleteMessageFoldersAtLeast" : "Text.Op.PermanentDeleteMessageFolders",
                count,
                contents.Directories,
                contents.Items);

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
            return new FileOperationResult(FileOperationOutcome.Cancelled, 0);
        }

        await ProcessLockService.TerminateLockingProcessesAsync(lockingProcesses);

        var retryWindow = Stopwatch.StartNew();
        var retryLimit = TimeSpan.FromSeconds(1);
        while (true)
        {
            var remaining = await ExistingPathsAsync(targets);
            if (remaining.Count == 0)
            {
                return new FileOperationResult(FileOperationOutcome.Success, 0);
            }

            if (remaining.Any(NetworkAuthenticationError.HasRecentAccessDenial))
            {
                return failure;
            }

            try
            {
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
                var code = FileOperationService.ToErrorCode(ex.HResult);
                if (!FileOperationService.IsSharingViolation(code) || retryWindow.Elapsed >= retryLimit)
                {
                    return new FileOperationResult(FileOperationOutcome.Failed, code);
                }
            }

            await Task.Delay(25);
        }
    }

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

        var remaining = await ExistingPathsAsync(targets);
        if (remaining.Count == 0)
        {
            return new FileOperationResult(FileOperationOutcome.Success, 0);
        }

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
            Logger.LogException("削除の続行を開始できませんでした", ex);
            return failure;
        }
    }
}
