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
            item: 0,
            deleteResult: unchecked((int)0x80270028),
            newlyCreated: 0);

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
    // 共有違反も、ロック解除フローを通した後にまだ失敗なら Explorer と同じ「使用中」ダイアログへ回す。
    // ロック元の確認で拒否された場合は Cancelled になっているため続行しない。
    [InlineData((int)FileOperationOutcome.Failed, 32, true)]
    [InlineData((int)FileOperationOutcome.Failed, unchecked((int)0x80270027), true)]
    [InlineData((int)FileOperationOutcome.Cancelled, 0, false)]
    [InlineData((int)FileOperationOutcome.Success, 0, false)]
    public void 失敗した削除だけを標準UIでの続行対象にする(int outcome, int code, bool expected)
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

    [Fact]
    public async Task ロック解除フロー後も使用中なら標準UIで続行する()
    {
        // 終了を提案できるロック元が見つからなかった（ウィンドウを持たない子プロセス等）場合の契約。
        // 以前はここで何も表示せずステータスバーだけになっていた。
        using var temp = new TempDirectory("delete-continue-locked");
        var file = temp.CreateFile("locked.txt");
        var called = false;
        var result = await TabViewModel.ContinueDeleteWithShellUiAsync(
            [file],
            permanent: false,
            [],
            new FileOperationResult(FileOperationOutcome.Failed, unchecked((int)0x80270027)),
            (paths, _, _) =>
            {
                called = true;
                Assert.Equal([file], paths);
                return new FileOperationResult(FileOperationOutcome.Cancelled, 0);
            });

        Assert.True(called);
        Assert.True(result.IsCancelled);
    }

    [Fact]
    public async Task 取消は続行せずそのまま返す()
    {
        using var temp = new TempDirectory("delete-continue-skip");
        var file = temp.CreateFile("locked.txt");
        var failure = new FileOperationResult(FileOperationOutcome.Cancelled, 0);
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
        // PowerShell を、ファイルを保持する独立プロセスとして使う（準備完了まで待ち、Dispose で確実に止める）。
        using var helper = FileLockHolder.Start(lockedPath);
        Func<TabViewModel?, IReadOnlyList<LockingProcessInfo>, Task<bool>>? handler = null;
        try
        {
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
        }
    }

    [Fact]
    public async Task フォルダー削除では配下の失敗ファイルからロック元を見つけて確認する()
    {
        // Restart Manager はフォルダーのパスでは使用元を返さない。IFileOperation が報告した
        // 配下の失敗ファイルで問い合わせ、確認ダイアログへ到達できること。
        using var temp = new TempDirectory("locked-folder-delete");
        var folder = temp.CreateSubDirectory("app");
        var lockedPath = Path.Combine(folder, "locked.txt");
        File.WriteAllText(lockedPath, "locked");
        // PowerShell を、ファイルを保持する独立プロセスとして使う（準備完了まで待ち、Dispose で確実に止める）。
        using var helper = FileLockHolder.Start(lockedPath);
        Func<TabViewModel?, IReadOnlyList<LockingProcessInfo>, Task<bool>>? handler = null;
        try
        {
            var confirmationRequested = false;
            handler = (_, processes) =>
            {
                confirmationRequested |= processes.Any(process => process.ProcessId == helper.Id);
                return Task.FromResult(true);
            };
            TabViewModel.DeleteLockedByProcessRequested += handler;

            IReadOnlyList<string>? retried = null;
            var result = await TabViewModel.RetryAfterClosingLockingProcessesAsync(
                owner: null,
                [folder],
                permanent: true,
                [],
                new FileOperationResult(FileOperationOutcome.Failed, unchecked((int)0x80270027), lockedPath),
                retryDelete: (sources, _, _) =>
                {
                    retried = sources;
                    Directory.Delete(Assert.Single(sources), recursive: true);
                    return new FileOperationResult(FileOperationOutcome.Success, 0);
                });

            Assert.True(confirmationRequested);
            Assert.True(result.IsSuccess);
            // 再試行は選択したフォルダーそのものに対して行う（配下のファイルだけを消さない）。
            Assert.Equal([folder], retried);
            Assert.True(helper.HasExited);
            Assert.False(Directory.Exists(folder));
        }
        finally
        {
            if (handler is not null)
            {
                TabViewModel.DeleteLockedByProcessRequested -= handler;
            }
        }
    }

    [Fact]
    public void 実際のフォルダー削除は配下の使用中ファイルを失敗元として返しロック元を検出できる()
    {
        // 上のテストは FailedPath を手で組み立てている。ここでは実際の IFileOperation と進捗シンク
        // （借用ポインターの RCW 化を含む）から、使用中ファイルの実パスと共有違反コードが届き、
        // それを Restart Manager の問い合わせに使えることを固定する。
        // 完全削除はシェルの確認ダイアログ（FOF_NOCONFIRMATION なし）で待ち続けるため、ごみ箱経路を使う。
        // 中のファイルが使用中のフォルダーはごみ箱へ移動できないので、ごみ箱には何も入らない。
        using var temp = new TempDirectory("locked-folder-real");
        var folder = temp.CreateSubDirectory("app");
        var lockedPath = Path.Combine(folder, "locked.txt");
        File.WriteAllText(lockedPath, "locked");

        using var helper = FileLockHolder.Start(lockedPath);
        var recycled = new List<RecycledItem>();
        var result = FileOperationService.DeleteToRecycleBin([folder], permanent: false, recycled);
        Assert.Empty(recycled);

        Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
        Assert.True(FileOperationService.IsSharingViolation(result.NativeErrorCode), $"code={result.NativeErrorCode}");
        // ごみ箱が使えるドライブではフォルダー単位で失敗するため失敗元はフォルダー自身、ごみ箱が使えない
        // ドライブではファイル単位で失敗するため使用中ファイルになる。どちらでも削除対象の範囲内であること。
        Assert.NotNull(result.FailedPath);
        Assert.True(
            WindowsPathIdentity.Instance.Equals(lockedPath, result.FailedPath)
                || WindowsPathIdentity.Instance.Equals(folder, result.FailedPath),
            result.FailedPath);
        Assert.True(File.Exists(lockedPath));

        // 呼び出し側と同じく選択パスと失敗元を渡すと、フォルダーは配下のファイルへ展開されてロック元が見つかる。
        var processes = ProcessLockService.GetLockingProcesses([folder, result.FailedPath!]);
        Assert.Contains(processes, process => process.ProcessId == helper.Process.Id);
    }

    [Fact]
    public void フォルダーの展開は上限で打ち切り再解析ポイントの先へ潜らず指定ファイルは常に含める()
    {
        using var temp = new TempDirectory("expand-files");
        var folder = temp.CreateSubDirectory("tree");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        for (var i = 0; i < 5; i++)
        {
            File.WriteAllText(Path.Combine(folder, "sub", $"f{i}.txt"), "x");
        }

        // 削除対象の外を指すジャンクション。展開がこの先へ潜ると、対象外のファイルを使っている
        // プロセスまで終了候補に挙がってしまう。
        var outside = temp.CreateSubDirectory("outside");
        File.WriteAllText(Path.Combine(outside, "outside.txt"), "x");
        var junction = Path.Combine(folder, "link");
        TestJunction.Create(junction, outside);
        var single = temp.CreateFile("single.txt");

        var all = ProcessLockService.ExpandToFiles([folder, single], maxFolderFiles: 100);
        Assert.Equal(6, all.Count);
        Assert.Contains(single, all);
        Assert.DoesNotContain(all, path => path.Contains("outside.txt", StringComparison.OrdinalIgnoreCase));

        var capped = ProcessLockService.ExpandToFiles([folder, single], maxFolderFiles: 2);
        Assert.Equal(3, capped.Count);
        Assert.Contains(single, capped);
    }

    [Fact]
    public async Task ロック元が見つからなければ失敗をそのまま返し標準UIの続行へ回す()
    {
        // 誰も掴んでいないファイルなら Restart Manager は 0 件を返す。確認も再試行もせず、
        // 失敗のまま返すことで呼び出し側が Explorer と同じ「使用中」ダイアログへ進める。
        using var temp = new TempDirectory("locked-delete-none");
        var path = temp.CreateFile("not-locked.txt");
        var failure = new FileOperationResult(FileOperationOutcome.Failed, unchecked((int)0x80270027));
        var retryDeleteCalled = false;

        var result = await TabViewModel.RetryAfterClosingLockingProcessesAsync(
            owner: null,
            [path],
            permanent: false,
            [],
            failure,
            retryDelete: (_, _, _) =>
            {
                retryDeleteCalled = true;
                return new FileOperationResult(FileOperationOutcome.Success, 0);
            });

        Assert.Equal(failure, result);
        Assert.False(retryDeleteCalled);
        Assert.True(FileOperationService.ShouldContinueDeleteWithShellUi(result));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task ロック元の終了を拒否したら取消として返し標準UIを重ねない()
    {
        using var temp = new TempDirectory("locked-delete-declined");
        var lockedPath = temp.CreateFile("locked.txt");
        // PowerShell を、ファイルを保持する独立プロセスとして使う（準備完了まで待ち、Dispose で確実に止める）。
        using var helper = FileLockHolder.Start(lockedPath);
        Func<TabViewModel?, IReadOnlyList<LockingProcessInfo>, Task<bool>>? handler = null;
        try
        {
            var confirmationRequested = false;
            handler = (_, processes) =>
            {
                confirmationRequested |= processes.Any(process => process.ProcessId == helper.Id);
                return Task.FromResult(false);
            };
            TabViewModel.DeleteLockedByProcessRequested += handler;

            var retryDeleteCalled = false;
            var result = await TabViewModel.RetryAfterClosingLockingProcessesAsync(
                owner: null,
                [lockedPath],
                permanent: false,
                [],
                new FileOperationResult(FileOperationOutcome.Failed, unchecked((int)0x80270027)),
                retryDelete: (_, _, _) =>
                {
                    retryDeleteCalled = true;
                    return new FileOperationResult(FileOperationOutcome.Success, 0);
                });

            Assert.True(confirmationRequested);
            Assert.False(retryDeleteCalled);
            Assert.True(result.IsCancelled);
            Assert.False(FileOperationService.ShouldContinueDeleteWithShellUi(result));
            Assert.False(helper.HasExited);
            Assert.True(File.Exists(lockedPath));
        }
        finally
        {
            if (handler is not null)
            {
                TabViewModel.DeleteLockedByProcessRequested -= handler;
            }
        }
    }
}
