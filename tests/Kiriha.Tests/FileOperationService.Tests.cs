using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class FileOperationServiceTests
{
    private const int CoprocErrorCancelled = unchecked((int)0x80270000);
    private const int SharingViolationDestination = unchecked((int)0x80270028);

    public sealed class ClassifyCompletion
    {
        [Fact]
        public void AnItemSharingViolationBeatsTheAbortedFlag()
        {
            var result = FileOperationService.ClassifyCompletion(0, 0, aborted: true, SharingViolationDestination);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Failed, SharingViolationDestination), result);
        }

        [Fact]
        public void AnItemCancellationIsCancelled()
        {
            var result = FileOperationService.ClassifyCompletion(0, 0, aborted: false, CoprocErrorCancelled);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Cancelled, 0), result);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AWin32CancellationIsCancelled(bool itemFailure)
        {
            const int Cancelled = unchecked((int)0x800704C7);

            var result = FileOperationService.ClassifyCompletion(
                itemFailure ? 0 : Cancelled, 0, aborted: false, itemFailure ? Cancelled : null);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Cancelled, 0), result);
        }

        [Fact]
        public void ACancelledPerformWithoutItemFailuresIsCancelled()
        {
            var result = FileOperationService.ClassifyCompletion(CoprocErrorCancelled, 0, aborted: false, null);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Cancelled, 0), result);
        }

        [Fact]
        public void AFailedPerformWithAWin32HResultReportsTheWin32Code()
        {
            var result = FileOperationService.ClassifyCompletion(unchecked((int)0x80070005), 0, aborted: false, null);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Failed, 5), result);
        }

        [Fact]
        public void AFailedPerformWithACopyEngineHResultKeepsTheHResult()
        {
            var result = FileOperationService.ClassifyCompletion(SharingViolationDestination, 0, aborted: false, null);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Failed, SharingViolationDestination), result);
        }

        [Fact]
        public void AFailureToReadTheAbortedFlagIsFailed()
        {
            var result = FileOperationService.ClassifyCompletion(0, unchecked((int)0x80004005), aborted: false, null);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Failed, unchecked((int)0x80004005)), result);
        }

        [Fact]
        public void AnAbortWithoutItemFailuresIsCancelled()
        {
            var result = FileOperationService.ClassifyCompletion(0, 0, aborted: true, null);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Cancelled, 0), result);
        }

        [Fact]
        public void ACleanRunIsSuccess()
        {
            var result = FileOperationService.ClassifyCompletion(0, 0, aborted: false, null);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Success, 0), result);
        }
    }

    public sealed class DescribeError
    {
        [Theory]
        [InlineData(32, "他のプロセスが使用中です")]
        [InlineData(33, "他のプロセスが使用中です")]
        [InlineData(unchecked((int)0x80270027), "他のプロセスが使用中です")]
        [InlineData(unchecked((int)0x80270028), "他のプロセスが使用中です")]
        [InlineData(740, "この操作には管理者の権限が必要です")]
        [InlineData(unchecked((int)0x80270002), "この操作には管理者の権限が必要です")]
        [InlineData(1, "この項目または場所では、この操作を実行できません。")]
        [InlineData(unchecked((int)0x80070001), "この項目または場所では、この操作を実行できません。")]
        [InlineData(2, "パスが見つかりません")]
        [InlineData(3, "パスが見つかりません")]
        [InlineData(5, "アクセスが拒否されました")]
        [InlineData(unchecked((int)0x80270021), "アクセスが拒否されました")]
        [InlineData(unchecked((int)0x80270022), "アクセスが拒否されました")]
        [InlineData(19, "書き込み禁止です")]
        [InlineData(80, "同じ名前のファイルが既に存在します")]
        [InlineData(112, "ディスクの空き領域が不足しています")]
        [InlineData(123, "ファイル名に使えない文字が含まれています")]
        [InlineData(206, "パスが長すぎます")]
        public void AKnownCodeReadsAsItsJapaneseExplanation(int code, string expected)
        {
            Assert.Equal(expected, FileOperationService.DescribeError(code));
        }

        [Fact]
        public void AnUnknownCodeReadsAsEmpty()
        {
            Assert.Equal(string.Empty, FileOperationService.DescribeError(9999));
        }
    }

    public sealed class OperationSequence
    {
        [Fact]
        public void AdvancesOnEveryStartEvenWhenTheOperationFails()
        {
            using var temp = new TempDirectory("operation-sequence");
            var before = FileOperationService.OperationSequence;

            var result = FileOperationService.DeleteToRecycleBin([temp.Combine("missing.txt")], permanent: true);

            Assert.False(result.IsSuccess);
            Assert.True(FileOperationService.OperationSequence > before);
        }
    }

    public sealed class Rename
    {
        [Fact]
        public void ASimpleRename()
        {
            using var temp = new TempDirectory("rename");
            var source = temp.CreateFile("before.txt", size: 3);
            var target = temp.Combine("after.txt");
            var renamed = new List<FileOperationTransfer>();

            var result = FileOperationService.Rename(source, target, renamed);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Success, 0), result);
            Assert.False(File.Exists(source));
            Assert.Equal(3, new FileInfo(target).Length);
            Assert.Equal([new FileOperationTransfer(source, target)], renamed);
        }

        [Fact]
        public void AMissingSource()
        {
            using var temp = new TempDirectory("rename-missing");
            var source = temp.Combine("missing.txt");
            var renamed = new List<FileOperationTransfer>();

            var result = FileOperationService.Rename(source, temp.Combine("after.txt"), renamed);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Failed, 2), result);
            Assert.Empty(renamed);
            Assert.False(File.Exists(temp.Combine("after.txt")));
        }
    }

    public sealed class MoveToPaths
    {
        [Fact]
        public void ATransferInTheSameFolderIsARename()
        {
            using var temp = new TempDirectory("move-to-paths-rename");
            var source = temp.CreateFile("before.txt");
            var target = temp.Combine("after.txt");
            var completed = new List<FileOperationTransfer>();

            var result = FileOperationService.MoveToPaths([new FileOperationTransfer(source, target)], completed);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Success, 0), result);
            Assert.False(File.Exists(source));
            Assert.True(File.Exists(target));
            Assert.Equal([new FileOperationTransfer(source, target)], completed);
        }

        [Fact]
        public void ATransferToAnotherFolderIsAMove()
        {
            using var temp = new TempDirectory("move-to-paths-move");
            var source = temp.CreateFile("before.txt");
            var folder = temp.CreateSubDirectory("dest");
            var target = Path.Combine(folder, "after.txt");
            var completed = new List<FileOperationTransfer>();

            var result = FileOperationService.MoveToPaths([new FileOperationTransfer(source, target)], completed);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Success, 0), result);
            Assert.False(File.Exists(source));
            Assert.True(File.Exists(target));
            Assert.Equal([new FileOperationTransfer(source, target)], completed);
        }

        [Fact]
        public void SeveralTransfersIntoTheSameFolderAreAllMoved()
        {
            using var temp = new TempDirectory("move-to-paths-same-folder");
            var folder = temp.CreateSubDirectory("dest");
            var transfers = new[] { "a.txt", "b.txt" }
                .Select(name => new FileOperationTransfer(temp.CreateFile(name), Path.Combine(folder, name)))
                .ToArray();
            var completed = new List<FileOperationTransfer>();

            var result = FileOperationService.MoveToPaths(transfers, completed);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Success, 0), result);
            Assert.Equal(transfers, completed);
        }

        [Fact]
        public void ADestinationWithoutAFolderIsRejectedAsAnInvalidArgument()
        {
            using var temp = new TempDirectory("move-to-paths-invalid");
            var source = temp.CreateFile("before.txt");
            var completed = new List<FileOperationTransfer>();

            var result = FileOperationService.MoveToPaths([new FileOperationTransfer(source, "bare.txt")], completed);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Failed, 87), result);
            Assert.True(File.Exists(source));
            Assert.Empty(completed);
        }

        [Fact]
        public void AMissingSecondSourceLeavesTheFirstItemUntouched()
        {
            using var temp = new TempDirectory("move-to-paths-missing");
            var first = temp.CreateFile("first.txt");
            var completed = new List<FileOperationTransfer>();

            var result = FileOperationService.MoveToPaths(
                [
                    new FileOperationTransfer(first, temp.Combine("first-renamed.txt")),
                    new FileOperationTransfer(temp.Combine("missing.txt"), temp.Combine("missing-renamed.txt")),
                ],
                completed);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Failed, 2), result);
            Assert.True(File.Exists(first));
            Assert.False(File.Exists(temp.Combine("first-renamed.txt")));
            Assert.Empty(completed);
        }
    }

    [Collection(AppStorageCollection.Name)]
    public sealed class CopyOrMove
    {
        [Fact]
        public void ACopy()
        {
            using var temp = new TempDirectory("copy");
            var source = temp.CreateFile("a.txt", size: 2);
            var folder = temp.CreateSubDirectory("dest");
            var completed = new List<FileOperationTransfer>();

            var result = FileOperationService.CopyOrMove([source], folder, move: false, completed: completed);

            var copy = Path.Combine(folder, "a.txt");
            Assert.Equal(new FileOperationResult(FileOperationOutcome.Success, 0), result);
            Assert.True(File.Exists(source));
            Assert.Equal(2, new FileInfo(copy).Length);
            Assert.Equal([new FileOperationTransfer(source, copy)], completed);
        }

        [Fact]
        public void AMove()
        {
            using var temp = new TempDirectory("move");
            var source = temp.CreateFile("a.txt", size: 2);
            var folder = temp.CreateSubDirectory("dest");
            var completed = new List<FileOperationTransfer>();

            var result = FileOperationService.CopyOrMove([source], folder, move: true, completed: completed);

            var moved = Path.Combine(folder, "a.txt");
            Assert.Equal(new FileOperationResult(FileOperationOutcome.Success, 0), result);
            Assert.False(File.Exists(source));
            Assert.Equal(2, new FileInfo(moved).Length);
            Assert.Equal([new FileOperationTransfer(source, moved)], completed);
        }

        [Fact]
        public void AMissingSource()
        {
            using var temp = new TempDirectory("copy-missing");
            var folder = temp.CreateSubDirectory("dest");
            var completed = new List<FileOperationTransfer>();

            var result = FileOperationService.CopyOrMove([temp.Combine("missing.txt")], folder, move: false, completed: completed);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Failed, 2), result);
            Assert.Empty(Directory.GetFileSystemEntries(folder));
            Assert.Empty(completed);
        }

        [Theory]
        [InlineData(false, "missing.txt")]
        [InlineData(true, "missing.txt")]
        [InlineData(false, @"no-folder\missing.txt")]
        [InlineData(true, @"no-folder\missing.txt")]
        public void AMissingItemAmongOthersDoesNotStopTheRest(bool move, string missingName)
        {
            using var temp = new TempDirectory("copy-partly-missing");
            var first = temp.CreateFile("a.txt");
            var second = temp.CreateFile("b.txt");
            var missing = temp.Combine(missingName);
            var folder = temp.CreateSubDirectory("dest");
            var completed = new List<FileOperationTransfer>();

            var result = FileOperationService.CopyOrMove([first, missing, second], folder, move, completed: completed);

            Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
            Assert.Equal(2, result.NativeErrorCode);
            Assert.Equal(missing, result.FailedPath);
            Assert.Equal([missing], result.ItemFailurePaths);
            Assert.True(File.Exists(Path.Combine(folder, "a.txt")));
            Assert.True(File.Exists(Path.Combine(folder, "b.txt")));
            Assert.Equal(!move, File.Exists(first));
            Assert.Equal(
                [new(first, Path.Combine(folder, "a.txt")), new FileOperationTransfer(second, Path.Combine(folder, "b.txt"))],
                completed);
        }
    }

    public sealed class MixedSkippedItems
    {
        [Fact]
        public void 名前を指せない項目と無い項目が混ざると両方を返して残りを実行する()
        {
            using var temp = new TempDirectory("copy-mixed-skip");
            var first = temp.CreateFile("a.txt");
            var missing = temp.Combine("missing.txt");
            var ambiguous = @"\\?\" + temp.Combine("dot.");
            File.WriteAllText(ambiguous, "x");
            try
            {
                var folder = temp.CreateSubDirectory("dest");

                var result = FileOperationService.CopyOrMove([first, missing, temp.Combine("dot.")], folder, move: false);

                Assert.Equal(123, result.NativeErrorCode);
                Assert.Equal([temp.Combine("dot."), missing], result.ItemFailurePaths!.Order(StringComparer.Ordinal));
                Assert.True(File.Exists(Path.Combine(folder, "a.txt")));
            }
            finally { File.Delete(ambiguous); }
        }
    }

    public sealed class RecycleBinRoundTrip
    {
        [Fact]
        public void ARecycledFileComesBackToItsOriginalPath()
        {
            using var temp = new TempDirectory("recycle-restore");
            var path = temp.CreateFile("recycled.txt", size: 4);
            var recycled = new List<RecycledItem>();

            var deleted = FileOperationService.Delete([path], SilentShellFlags.For(permanent: false), "削除", recycled);
            Assert.Equal(new FileOperationResult(FileOperationOutcome.Success, 0), deleted);
            Assert.False(File.Exists(path));
            Assert.SkipWhen(recycled.Count == 0, "この環境ではごみ箱へ入らず完全削除された（ごみ箱が無効）。");
            var item = Assert.Single(recycled);
            Assert.Equal(path, item.OriginalPath);

            var restored = new List<FileOperationTransfer>();
            var result = FileOperationService.RestoreFromRecycleBin(recycled, restored);

            Assert.Equal(new FileOperationResult(FileOperationOutcome.Success, 0), result);
            Assert.Equal(4, new FileInfo(path).Length);
            Assert.Equal([new FileOperationTransfer(item.RecycledParsingName, path)], restored);
        }

        [Fact]
        public void AnEntryWithoutAFolderQueuesNothingAndFailsTheEmptyOperation()
        {
            var restored = new List<FileOperationTransfer>();

            var result = FileOperationService.RestoreFromRecycleBin([new RecycledItem("bare.txt", "unused")], restored);

            Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
            Assert.Empty(restored);
        }
    }

    [Fact]
    public Task 末尾に区切りが付いた元フォルダーを既存のフォルダーへ結合しても履歴に入れない() => UiThread.Instance.Run(() =>
    {
        using var temp = new TempDirectory("trailing-merge");
        var source = temp.CreateSubDirectory("item");
        var destination = temp.CreateSubDirectory("dest");
        Directory.CreateDirectory(Path.Combine(destination, "item"));
        var completed = new List<FileOperationTransfer>();

        var result = FileOperationService.CopyOrMove(
            [source + Path.DirectorySeparatorChar], destination, move: false, completed: completed);

        Assert.True(result.IsSuccess);
        Assert.False(Assert.Single(completed).Undoable);
        return Task.CompletedTask;
    });
}
