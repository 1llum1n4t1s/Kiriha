using System.Diagnostics;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

public sealed class ProcessLockSafetyTests
{
    [Theory]
    [InlineData((int)RestartManagerApplicationType.MainWindow, true)]
    [InlineData((int)RestartManagerApplicationType.OtherWindow, true)]
    [InlineData((int)RestartManagerApplicationType.Console, true)]
    [InlineData((int)RestartManagerApplicationType.Unknown, false)]
    [InlineData((int)RestartManagerApplicationType.Service, false)]
    [InlineData((int)RestartManagerApplicationType.Explorer, false)]
    [InlineData((int)RestartManagerApplicationType.Critical, false)]
    [InlineData(42, false)]
    public void 対話型アプリ以外は終了対象にしないこと(int applicationType, bool expected)
        => Assert.Equal(
            expected,
            ProcessLockService.CanTerminate((RestartManagerApplicationType)applicationType));

    [Theory]
    [InlineData("explorer")]
    [InlineData("SVCHOST")]
    [InlineData("csrss")]
    [InlineData("dwm")]
    [InlineData("lsass")]
    [InlineData("MsMpEng")]
    [InlineData("SearchIndexer")]
    public void OSの重要プロセス名は大文字小文字に関係なく保護すること(string processName)
        => Assert.True(ProcessLockService.IsProtectedProcessName(processName));

    [Fact]
    public void 通常の利用者アプリ名は保護プロセス扱いしないこと()
        => Assert.False(ProcessLockService.IsProtectedProcessName("notepad"));

    [Theory]
    [InlineData(32, true)]
    [InlineData(33, true)]
    [InlineData(unchecked((int)0x80270027), true)]
    [InlineData(unchecked((int)0x80270028), true)]
    [InlineData(5, false)]
    [InlineData(unchecked((int)0x80270021), false)]
    [InlineData(unchecked((int)0x80270022), false)]
    [InlineData(unchecked((int)0x80270029), false)]
    public void Win32とCopyEngineの共有違反だけを再試行対象にすること(int code, bool expected)
        => Assert.Equal(expected, FileOperationService.IsSharingViolation(code));

    [Fact]
    public void 項目別の共有違反は中断フラグより優先して失敗として返す()
    {
        var sink = new FileOperationTrackingSink();
        sink.PostDeleteItem(
            flags: 0,
            item: null!,
            deleteResult: unchecked((int)0x80270028),
            newlyCreated: null);

        var result = FileOperationService.ClassifyCompletion(
            performOperationsResult: 0,
            getAnyOperationsAbortedResult: 0,
            aborted: true,
            itemFailureHResult: sink.FirstFailureHResult);

        Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
        Assert.Equal(unchecked((int)0x80270028), result.NativeErrorCode);
        Assert.True(FileOperationService.IsSharingViolation(result.NativeErrorCode));
    }

    [Fact]
    public void 項目別失敗が無い中断だけはキャンセルとして返す()
    {
        var result = FileOperationService.ClassifyCompletion(
            performOperationsResult: 0,
            getAnyOperationsAbortedResult: 0,
            aborted: true,
            itemFailureHResult: null);

        Assert.Equal(FileOperationOutcome.Cancelled, result.Outcome);
    }

    [Fact]
    public void HRESULT形式の共有違反もWin32エラーへ正規化する()
        => Assert.Equal(32, FileOperationService.ToErrorCode(unchecked((int)0x80070020)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 削除は使用中エラーを返しながら必要な権限確認を許可する(bool permanent)
    {
        var flags = FileOperationService.GetDeleteOperationFlags(permanent);
        Assert.NotEqual(0u, flags & 0x00040000); // FOFX_SHOWELEVATIONPROMPT
        Assert.NotEqual(0u, flags & 0x00100000); // FOFX_EARLYFAILURE
        Assert.NotEqual(0u, flags & 0x00000400); // FOF_NOERRORUI
        Assert.Equal(permanent ? 0u : 0x00080040u, flags & 0x00080040u); // ごみ箱と Undo
        Assert.Equal(0u, flags & 0x10000010u); // 昇格の確認と削除の確認を省略しない
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 削除の続行はシェル標準のエラーUIを出し最初の失敗で打ち切らない(bool permanent)
    {
        var flags = FileOperationService.GetInteractiveDeleteOperationFlags(permanent);
        Assert.NotEqual(0u, flags & 0x00040000); // FOFX_SHOWELEVATIONPROMPT
        Assert.Equal(0u, flags & 0x00100000); // FOFX_EARLYFAILURE を外す
        Assert.Equal(0u, flags & 0x00000400); // FOF_NOERRORUI を外す
        Assert.Equal(permanent ? 0u : 0x00080040u, flags & 0x00080040u); // ごみ箱と Undo は 1 回目と同じ
        Assert.Equal(0u, flags & 0x10000010u); // 昇格の確認と削除の確認を省略しない
        Assert.Equal(0u, flags & 0x00000004u); // 進捗 UI を隠さない（FOF_SILENT なし）
    }

    [Theory]
    [InlineData((int)FileOperationOutcome.Failed, 2, true)] // パスが見つからない
    [InlineData((int)FileOperationOutcome.Failed, unchecked((int)0x80270002), true)] // 管理者権限が必要
    [InlineData((int)FileOperationOutcome.Failed, 5, true)] // アクセス拒否
    [InlineData((int)FileOperationOutcome.Failed, 32, false)] // 共有違反はロック解除フローの担当
    [InlineData((int)FileOperationOutcome.Failed, unchecked((int)0x80270027), false)]
    [InlineData((int)FileOperationOutcome.Cancelled, 0, false)]
    [InlineData((int)FileOperationOutcome.Success, 0, false)]
    public void 使用中以外の削除失敗だけを標準UIでの続行対象にする(int outcome, int code, bool expected)
        => Assert.Equal(
            expected,
            FileOperationService.ShouldContinueDeleteWithShellUi(
                new FileOperationResult((FileOperationOutcome)outcome, code)));

    [Fact]
    public void ファイル操作は開始ごとに通し番号を進める()
    {
        // 失敗する操作でも開始時点で番号が進むこと（エラー表示より新しい操作の判定に使う）。
        using var temp = new TempDirectory("operation-sequence");
        var before = FileOperationService.OperationSequence;
        var result = FileOperationService.DeleteToRecycleBin([temp.Combine("missing.txt")], permanent: true);

        Assert.False(result.IsSuccess);
        Assert.True(FileOperationService.OperationSequence > before);
    }

    [Fact]
    public async Task 削除の続行は残っている対象だけを渡し結果を返す()
    {
        using var temp = new TempDirectory("delete-continue");
        var remainingFile = temp.CreateFile("remaining.txt");
        var remainingDirectory = temp.CreateSubDirectory("remaining-dir");
        var vanished = temp.Combine("already-deleted.txt");

        IReadOnlyList<string>? passed = null;
        var passedPermanent = false;
        var result = await TabViewModel.ContinueDeleteWithShellUiAsync(
            [vanished, remainingFile, remainingDirectory],
            permanent: true,
            [],
            new FileOperationResult(FileOperationOutcome.Failed, unchecked((int)0x80270002)),
            (paths, permanent, _) =>
            {
                passed = paths;
                passedPermanent = permanent;
                return new FileOperationResult(FileOperationOutcome.Success, 0);
            });

        Assert.True(result.IsSuccess);
        Assert.Equal([remainingFile, remainingDirectory], passed);
        Assert.True(passedPermanent);
    }

    [Fact]
    public async Task 対象がすべて消えていれば続行せず成功として返す()
    {
        using var temp = new TempDirectory("delete-continue-gone");
        var called = false;
        var result = await TabViewModel.ContinueDeleteWithShellUiAsync(
            [temp.Combine("gone-1"), temp.Combine("gone-2")],
            permanent: false,
            [],
            new FileOperationResult(FileOperationOutcome.Failed, 2),
            (_, _, _) =>
            {
                called = true;
                return new FileOperationResult(FileOperationOutcome.Failed, 2);
            });

        Assert.True(result.IsSuccess);
        Assert.False(called);
    }

    [Theory]
    [InlineData((int)FileOperationOutcome.Failed, 32)]
    [InlineData((int)FileOperationOutcome.Cancelled, 0)]
    public async Task 使用中エラーと取消は続行せずそのまま返す(int outcome, int code)
    {
        using var temp = new TempDirectory("delete-continue-skip");
        var file = temp.CreateFile("locked.txt");
        var failure = new FileOperationResult((FileOperationOutcome)outcome, code);
        var called = false;
        var result = await TabViewModel.ContinueDeleteWithShellUiAsync(
            [file],
            permanent: false,
            [],
            failure,
            (_, _, _) =>
            {
                called = true;
                return new FileOperationResult(FileOperationOutcome.Success, 0);
            });

        Assert.Equal(failure, result);
        Assert.False(called);
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData(unchecked((int)0x80270021))]
    [InlineData(unchecked((int)0x80270022))]
    public void CopyEngineのアクセス拒否は説明付きの失敗として返す(int hr)
    {
        var result = FileOperationService.ClassifyCompletion(0, 0, true, hr);
        Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
        Assert.Equal(hr, result.NativeErrorCode);
        Assert.Equal(FileOperationService.DescribeError(5), FileOperationService.DescribeError(hr));
        Assert.NotEmpty(FileOperationService.DescribeError(hr));
    }

    [Fact]
    public async Task CopyEngineの移動先共有違反でもロック元を終了して削除を再試行すること()
    {
        using var temp = new TempDirectory("locked-delete");
        var lockedPath = temp.CreateFile("locked.txt");
        var readyPath = temp.Combine("ready.txt");
        var startInfo = new ProcessStartInfo("pwsh.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment["KIRIHA_LOCK_PATH"] = lockedPath;
        startInfo.Environment["KIRIHA_LOCK_READY"] = readyPath;
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        // PowerShell を、ファイルを保持する独立プロセスとして使う。
        startInfo.ArgumentList.Add(
            "$s=[IO.File]::Open($env:KIRIHA_LOCK_PATH,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None);" +
            "try{[IO.File]::WriteAllText($env:KIRIHA_LOCK_READY,'ready');Start-Sleep -Seconds 30}finally{$s.Dispose()}");

        using var helper = Process.Start(startInfo) ?? throw new InvalidOperationException("ロック用プロセスを起動できませんでした。");
        Func<TabViewModel?, IReadOnlyList<LockingProcessInfo>, Task<bool>>? handler = null;
        try
        {
            Assert.True(
                SpinWait.SpinUntil(() => File.Exists(readyPath), TimeSpan.FromSeconds(5)),
                "ロック用プロセスが準備完了になりませんでした。");

            var confirmationRequested = false;
            handler = (_, processes) =>
            {
                confirmationRequested = processes.Any(process => process.ProcessId == helper.Id);
                return Task.FromResult(true);
            };
            TabViewModel.DeleteLockedByProcessRequested += handler;

            var retryDeleteCalled = false;
            var result = await TabViewModel.RetryAfterClosingLockingProcessesAsync(
                owner: null,
                [lockedPath],
                permanent: true,
                [],
                new FileOperationResult(
                    FileOperationOutcome.Failed,
                    unchecked((int)0x80270028)),
                retryDelete: (sources, deletePermanently, _) =>
                {
                    Assert.True(deletePermanently);
                    File.Delete(Assert.Single(sources));
                    retryDeleteCalled = true;
                    return new FileOperationResult(FileOperationOutcome.Success, 0);
                });

            Assert.True(confirmationRequested);
            Assert.True(retryDeleteCalled);
            Assert.True(result.IsSuccess);
            Assert.True(helper.HasExited);
            Assert.False(File.Exists(lockedPath));
        }
        finally
        {
            if (handler is not null)
            {
                TabViewModel.DeleteLockedByProcessRequested -= handler;
            }

            if (!helper.HasExited)
            {
                helper.Kill();
                helper.WaitForExit(5_000);
            }
        }
    }
}
