using Kiriha.Models;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>届かない・認証を拒否する共有での削除と履歴。属性の取得を差し替え、Shell の画面は出さない。</summary>
[Collection(NetworkAuthenticationCollection.Name)]
public sealed class ShareDenialDeletionTests : IDisposable
{
    private readonly Func<string, FileAttributes> _originalReadAttributes = NetworkAuthenticationError.ReadAttributes;

    private readonly string _host = $"kiriha-{Guid.NewGuid():N}.invalid";
    private int _attempts;

    public void Dispose() => NetworkAuthenticationError.ReadAttributes = _originalReadAttributes;

    private string[] Targets => [.. new[] { "a.txt", "b.txt", "c.txt" }.Select(name => $@"\\{_host}\share\{name}")];

    private void FakeShare(Func<int, FileAttributes> answer)
        => NetworkAuthenticationError.ReadAttributes = path => path.Contains(_host, StringComparison.Ordinal)
            ? answer(Interlocked.Increment(ref _attempts))
            : _originalReadAttributes(path);

    private static FileAttributes LogonFailure() => throw new IOException("認証の拒否", unchecked((int)0x8007052E));

    private static FileOperationResult Failed(int code) => new(FileOperationOutcome.Failed, code);

    [Fact]
    public async Task 確認できない項目は残っているとみなして削除を続行すること()
    {
        FakeShare(_ => throw new UnauthorizedAccessException());
        var retried = new List<string>();

        var result = await DeleteWorkflow.ContinueDeleteWithShellUiAsync(
            [.. Targets], permanent: false, [], Failed(5),
            (paths, _, _) => { retried.AddRange(paths); return Failed(5); });

        Assert.Equal(Targets, retried);
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task 認証が拒否される共有の削除は一度の確認で止めること()
    {
        FakeShare(_ => LogonFailure());
        var passes = 0;

        var (result, _) = await DeleteWorkflow.DeleteWithPermanentFallbackAsync(
            [.. Targets], permanent: false, [],
            firstPass: (_, _, _) => { passes++; return Failed(5); },
            retryDelete: (_, _, _) => { passes++; return Failed(5); });

        Assert.Equal(1326, result.NativeErrorCode);
        Assert.False(result.IsSuccess);
        Assert.Equal(1, _attempts);
        Assert.Equal(0, passes);
    }

    [Fact]
    public async Task 削除の途中で認証が拒否されたら残りの項目を試さないこと()
    {
        FakeShare(attempt => attempt == 1 ? FileAttributes.Normal : LogonFailure());
        var retries = 0;

        var (result, _) = await DeleteWorkflow.DeleteWithPermanentFallbackAsync(
            [.. Targets], permanent: false, [],
            firstPass: (_, _, _) => Failed(5),
            retryDelete: (_, _, _) => { retries++; return Failed(5); });

        Assert.False(result.IsSuccess);
        Assert.Equal(2, _attempts);
        Assert.Equal(0, retries);
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData(@"d.\a.txt")]
    public void 項目の解決で認証が拒否されたら飛ばさず控えて止めること(string name)
    {
        var path = $@"\\{_host}\share\{name}";
        var skipped = new List<string>();

        Assert.ThrowsAny<IOException>(() => FileOperationService.ResolveOrSkip(
            path, _ => throw new IOException("認証の拒否", unchecked((int)0x8007052E)), skipped));

        Assert.Empty(skipped);
        Assert.True(NetworkAuthenticationError.HasRecentAccessDenial(path));
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(53, false)]
    [InlineData(1326, false)]
    public void 共有のルートが読めなくてもアクセス拒否なら届いたとみなすこと(int rootError, bool expected)
    {
        var root = $@"\\{_host}\share\";
        NetworkAuthenticationError.ReadAttributes = path =>
        {
            if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            {
                throw rootError == 5
                    ? new UnauthorizedAccessException()
                    : new IOException("届かない", unchecked((int)0x80070000) | rootError);
            }

            return path.Contains(_host, StringComparison.Ordinal)
                ? throw new FileNotFoundException()
                : _originalReadAttributes(path);
        };

        Assert.Equal(expected, FileHistoryExecutor.IsConfirmedAbsent(Targets[0]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 同名の項目を調べる前に共有の認証を一度だけ確かめること(bool move)
    {
        FakeShare(_ => LogonFailure());
        using var temp = new TempDirectory("share-copy");

        var result = FileOperationService.CopyOrMove(
            [$@"\\{_host}\share\a\same", $@"\\{_host}\share\b\same"], temp.Root, move);

        Assert.Equal(1326, result.NativeErrorCode);
        Assert.Equal(1, _attempts);
    }

    [Fact]
    public void 改名の前に共有の認証を一度だけ確かめること()
    {
        FakeShare(_ => LogonFailure());

        var result = FileOperationService.Rename($@"\\{_host}\share\memo.txt", $@"\\{_host}\share\MEMO.txt");

        Assert.Equal(1326, result.NativeErrorCode);
        Assert.Equal(1, _attempts);
    }

    [Fact]
    public void 宛先の認証の拒否は控えること()
    {
        FakeShare(_ => LogonFailure());
        using var temp = new TempDirectory("share-destination");
        var destination = $@"\\{_host}\share\dest";

        var result = FileOperationService.CopyOrMove([temp.CreateFile("a.txt")], destination, move: false);

        Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
        Assert.Equal(1326, result.NativeErrorCode);
        Assert.True(NetworkAuthenticationError.HasRecentDenial(destination));
        Assert.Equal(1, _attempts);
    }

    [Fact]
    public async Task 同じ戻し先のフォルダーは一度だけ確かめること()
    {
        using var temp = new TempDirectory("history-parent");
        var parent = temp.CreateSubDirectory("back");
        var checks = 0;
        NetworkAuthenticationError.ReadAttributes = path =>
        {
            if (string.Equals(path, parent, StringComparison.Ordinal)) Interlocked.Increment(ref checks);
            return _originalReadAttributes(path);
        };
        var entry = FileHistoryEntry.Moved(
        [
            .. new[] { "a.txt", "b.txt" }.Select(name =>
                new FileOperationTransfer(Path.Combine(parent, name), temp.CreateFile(name))),
        ]);

        var execution = await FileHistoryExecutor.ExecuteAsync(entry, undo: true);

        Assert.Equal(2, execution.CompletedCount);
        Assert.Equal(1, checks);
    }

    [Fact]
    public async Task 戻し先の確認がWin32の認証拒否でも履歴を失わないこと()
    {
        using var temp = new TempDirectory("history-denied");
        temp.CreateFile("after.txt");
        var parent = temp.CreateSubDirectory("linked");
        NetworkAuthenticationError.ReadAttributes = path => string.Equals(path, parent, StringComparison.OrdinalIgnoreCase)
            ? throw new System.ComponentModel.Win32Exception(1326)
            : _originalReadAttributes(path);
        var entry = FileHistoryEntry.Moved(
            [new FileOperationTransfer(Path.Combine(parent, "before.txt"), temp.Combine("after.txt"))]);

        var execution = await FileHistoryExecutor.ExecuteAsync(entry, undo: true);

        Assert.Equal(1326, execution.OperationResult.NativeErrorCode);
        Assert.Same(entry, execution.Remaining);
    }

    [Fact]
    public async Task 履歴の実行中に例外が出たら元の履歴を戻すこと()
    {
        using var temp = new TempDirectory("history-throw");
        var source = temp.CreateFile("after.txt");
        NetworkAuthenticationError.ReadAttributes = path => path.EndsWith("after.txt", StringComparison.OrdinalIgnoreCase)
            ? throw new InvalidOperationException("想定外")
            : _originalReadAttributes(path);
        FileUndoService.ClearForTests();
        FileUndoService.RecordMoved([new FileOperationTransfer(temp.Combine("before.txt"), source)]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => FileHistoryExecutor.RunLatestAsync(undo: true));

        Assert.True(FileUndoService.CanUndo);
        FileUndoService.ClearForTests();
    }

    [Theory]
    [InlineData((int)FileHistoryOperationKind.Deleted)]
    [InlineData((int)FileHistoryOperationKind.Created)]
    [InlineData((int)FileHistoryOperationKind.Moved)]
    public async Task 認証が拒否される共有の履歴は一度の確認で止めて残すこと(int kind)
    {
        FakeShare(_ => LogonFailure());
        var entry = (FileHistoryOperationKind)kind switch
        {
            FileHistoryOperationKind.Deleted => FileHistoryEntry.Deleted(
                [.. Targets.Select(path => new RecycledItem(path, path + ".recycled"))]),
            FileHistoryOperationKind.Created => FileHistoryEntry.Created(Targets),
            _ => FileHistoryEntry.Moved([.. Targets.Select(path => new FileOperationTransfer(path, path + ".moved"))]),
        };

        var execution = await FileHistoryExecutor.ExecuteAsync(entry, undo: true);

        Assert.Equal(1326, execution.OperationResult.NativeErrorCode);
        Assert.Same(entry, execution.Remaining);
        Assert.Null(execution.Counterpart);
        Assert.Equal(1, _attempts);
    }
}
