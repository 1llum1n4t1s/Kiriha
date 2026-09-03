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

    [Fact]
    public async Task CopyEngineの移動先共有違反でもロック元を終了して削除を再試行すること()
    {
        using var temp = new TempDirectory("locked-delete");
        var lockedPath = temp.CreateFile("locked.txt");
        var readyPath = temp.Combine("ready.txt");
        var windowsPowerShell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        var startInfo = new ProcessStartInfo(windowsPowerShell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment["KIRIHA_LOCK_PATH"] = lockedPath;
        startInfo.Environment["KIRIHA_LOCK_READY"] = readyPath;
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        // 対応OSに標準搭載された Windows PowerShell を、ファイルを保持する独立プロセスとして使う。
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
