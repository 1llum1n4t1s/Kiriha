using System.Diagnostics;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// <see cref="ProcessLockService"/>（Restart Manager による使用元の検出と、確認済みロック元の終了）。
/// ファイルを掴む側は <see cref="FileLockHolder"/> の独立プロセスで、固定時間の待ちは使わない。
/// </summary>
public sealed class ProcessLockServiceTests
{
    public sealed class ExpandToFiles
    {
        [Fact]
        public void AFolderIsExpandedToItsFilesRecursively()
        {
            using var temp = new TempDirectory("expand-recursive");
            var folder = temp.CreateSubDirectory("tree");
            var nested = Path.Combine(folder, "sub");
            Directory.CreateDirectory(nested);
            var top = Path.Combine(folder, "top.txt");
            var deep = Path.Combine(nested, "deep.txt");
            File.WriteAllText(top, "x");
            File.WriteAllText(deep, "x");

            var files = ProcessLockService.ExpandToFiles([folder], maxFolderFiles: 100);

            Assert.Equal(
                new[] { top, deep }.Order(StringComparer.OrdinalIgnoreCase),
                files.Order(StringComparer.OrdinalIgnoreCase));
        }

        [Fact]
        public void ThePathsOfFilesAreKeptAsGivenAndDeduplicated()
        {
            using var temp = new TempDirectory("expand-files");
            var single = temp.CreateFile("single.txt");
            var missing = temp.Combine("missing.txt");

            var files = ProcessLockService.ExpandToFiles([single, missing, single.ToUpperInvariant()], maxFolderFiles: 100);

            Assert.Equal([single, missing], files);
        }

        [Fact]
        public void ExpansionStopsAtTheLimitButFilesGivenDirectlyAreAlwaysKept()
        {
            using var temp = new TempDirectory("expand-limit");
            var folder = temp.CreateSubDirectory("tree");
            for (var i = 0; i < 5; i++)
            {
                File.WriteAllText(Path.Combine(folder, $"f{i}.txt"), "x");
            }

            var single = temp.CreateFile("single.txt");

            var files = ProcessLockService.ExpandToFiles([folder, single], maxFolderFiles: 2);

            Assert.Equal(3, files.Count);
            Assert.Contains(single, files);
        }

        [Fact]
        public void AJunctionInsideAFolderIsNotFollowed()
        {
            // 削除対象の外を指すジャンクション。展開がこの先へ潜ると、対象外のファイルを使っている
            // プロセスまで終了候補に挙がってしまう。
            using var temp = new TempDirectory("expand-junction-inside");
            var folder = temp.CreateSubDirectory("tree");
            var inside = Path.Combine(folder, "inside.txt");
            File.WriteAllText(inside, "x");
            var outside = temp.CreateSubDirectory("outside");
            File.WriteAllText(Path.Combine(outside, "outside.txt"), "x");
            TestJunction.Create(Path.Combine(folder, "link"), outside);

            var files = ProcessLockService.ExpandToFiles([folder], maxFolderFiles: 100);

            Assert.Equal([inside], files);
        }

        [Fact]
        public void AJunctionGivenAsTheFolderItselfIsNotExpanded()
        {
            using var temp = new TempDirectory("expand-junction-root");
            var outside = temp.CreateSubDirectory("outside");
            File.WriteAllText(Path.Combine(outside, "outside.txt"), "x");
            var junction = temp.Combine("link");
            TestJunction.Create(junction, outside);

            var files = ProcessLockService.ExpandToFiles([junction], maxFolderFiles: 100);

            Assert.Empty(files);
        }
    }

    public sealed class GetLockingProcesses
    {
        [Fact]
        public void AFileHeldByAnotherProcessReportsThatProcess()
        {
            using var temp = new TempDirectory("lock-held");
            var path = temp.CreateFile("locked.txt");
            using var helper = FileLockHolder.Start(path);

            var processes = ProcessLockService.GetLockingProcesses([path]);

            var found = Assert.Single(processes, process => process.ProcessId == helper.Id);
            Assert.Equal(helper.Process.StartTime.ToUniversalTime(), found.StartTimeUtc);
        }

        [Fact]
        public void AFileNobodyHoldsReportsNothing()
        {
            using var temp = new TempDirectory("lock-free");

            var processes = ProcessLockService.GetLockingProcesses([temp.CreateFile("free.txt")]);

            Assert.Empty(processes);
        }

        [Fact]
        public void TheCurrentProcessIsNeverReported()
        {
            using var temp = new TempDirectory("lock-self");
            var path = temp.CreateFile("self.txt");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            var processes = ProcessLockService.GetLockingProcesses([path]);

            Assert.Empty(processes);
        }

        [Fact]
        public void AnEmptyListReportsNothing()
        {
            Assert.Empty(ProcessLockService.GetLockingProcesses([]));
        }

        [Fact]
        public void AFailureInsideTheLookupReportsNothingInsteadOfThrowing()
        {
            // 呼び出し元の削除失敗フローを壊さないため、検出の失敗は例外にせず空で返す。
            Assert.Empty(ProcessLockService.GetLockingProcesses(null!));
        }
    }

    public sealed class TerminateLockingProcessesAsync
    {
        [Fact]
        public async Task AConfirmedProcessIsKilledAndAwaited()
        {
            using var temp = new TempDirectory("terminate-confirmed");
            using var helper = FileLockHolder.Start(temp.CreateFile("locked.txt"));

            await ProcessLockService.TerminateLockingProcessesAsync([InfoOf(helper.Process)]);

            Assert.True(helper.HasExited);
        }

        [Fact]
        public async Task AProcessWhoseStartTimeDiffersIsLeftAlone()
        {
            // 確認ダイアログの間に PID が別プロセスへ再利用された場合を、開始時刻の不一致で見分ける。
            using var temp = new TempDirectory("terminate-reused");
            using var helper = FileLockHolder.Start(temp.CreateFile("locked.txt"));
            var info = InfoOf(helper.Process) with { StartTimeUtc = helper.Process.StartTime.ToUniversalTime().AddSeconds(1) };

            await ProcessLockService.TerminateLockingProcessesAsync([info]);

            Assert.False(helper.HasExited);
        }

        [Fact]
        public async Task AProtectedProcessNameIsLeftAlone()
        {
            using var temp = new TempDirectory("terminate-protected");
            var impostor = temp.Combine("dwm.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), impostor);
            var start = new ProcessStartInfo(impostor) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("-n");
            start.ArgumentList.Add("60");
            start.ArgumentList.Add("127.0.0.1");
            using var process = Process.Start(start)!;
            try
            {
                await ProcessLockService.TerminateLockingProcessesAsync([InfoOf(process)]);

                Assert.False(process.HasExited);
            }
            finally
            {
                process.Kill();
                process.WaitForExit();
            }
        }

        [Fact]
        public async Task AnAlreadyGoneProcessDoesNotStopTheRest()
        {
            using var temp = new TempDirectory("terminate-gone");
            using var helper = FileLockHolder.Start(temp.CreateFile("locked.txt"));
            var gone = new LockingProcessInfo("gone", int.MaxValue, DateTime.UtcNow);

            await ProcessLockService.TerminateLockingProcessesAsync([gone, InfoOf(helper.Process)]);

            Assert.True(helper.HasExited);
        }

        private static LockingProcessInfo InfoOf(Process process)
            => new(process.ProcessName, process.Id, process.StartTime.ToUniversalTime());
    }

    public sealed class DeleteFailureFlow
    {
        [Fact]
        public async Task CopyEngineDestinationSharingViolationStillClosesTheLockerAndRetriesTheDelete()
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
        public async Task AFolderDeleteFindsTheLockerFromTheFailedFileUnderIt()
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
        public void ARealFolderDeleteReportsTheLockedFileAndTheLockerIsFound()
        {
            // 上のテストは FailedPath を手で組み立てている。ここでは実際の IFileOperation と進捗シンク
            // （借用ポインターの RCW 化を含む）から、使用中ファイルの実パスと共有違反コードが届き、
            // それを Restart Manager の問い合わせに使えることを固定する。
            // ごみ箱が無効なドライブでは、ごみ箱経路でもシェルが完全削除の確認を出して待ち続ける。
            // そのため確認・進捗・昇格の UI を出さないフラグ（SilentShellFlags）を、テストの呼び出しにだけ使う。
            // 中のファイルが使用中のフォルダーは削除できないので、ごみ箱には何も入らない。
            using var temp = new TempDirectory("locked-folder-real");
            var folder = temp.CreateSubDirectory("app");
            var lockedPath = Path.Combine(folder, "locked.txt");
            File.WriteAllText(lockedPath, "locked");

            using var helper = FileLockHolder.Start(lockedPath);
            var recycled = new List<RecycledItem>();
            var result = FileOperationService.Delete(
                [folder],
                SilentShellFlags.For(permanent: false),
                "削除",
                recycled);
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
        public async Task WithoutALockerTheFailureIsReturnedAsIsForTheShellDialog()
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
        public async Task DecliningToCloseTheLockerCancelsWithoutAnotherShellDialog()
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
}
