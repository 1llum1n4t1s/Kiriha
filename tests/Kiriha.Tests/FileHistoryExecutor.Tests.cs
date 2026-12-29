using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>履歴の実行で、消えた項目が残りの項目を止めないことを一時フォルダーで確かめる。</summary>
public sealed class FileHistoryExecutorTests : IDisposable
{
    private readonly TempDirectory _temp = new("history-executor");

    public void Dispose() => _temp.Dispose();

    private FileOperationTransfer Transfer(string from, string to) => new(_temp.Combine(from), _temp.Combine(to));

    [Fact]
    public async Task 消えた項目を除いて残りを移動し除いた項目は履歴へ戻さないこと()
    {
        _temp.CreateFile("after.txt");
        var entry = FileHistoryEntry.Moved([Transfer("before.txt", "after.txt"), Transfer("gone.txt", "missing.txt")]);

        var execution = await FileHistoryExecutor.ExecuteAsync(entry, undo: true);

        Assert.True(File.Exists(_temp.Combine("before.txt")));
        Assert.Equal(1, execution.CompletedCount);
        Assert.Null(execution.Remaining);
        Assert.Equal([Transfer("before.txt", "after.txt")], execution.Counterpart!.Transfers);
        Assert.Equal(2, execution.OperationResult.NativeErrorCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 全件が消えていたら失敗を返して履歴から外すこと(bool recycled)
    {
        var entry = recycled
            ? FileHistoryEntry.Deleted([new RecycledItem(_temp.Combine("a.txt"), _temp.Combine("no-such-item"))])
            : FileHistoryEntry.Moved([Transfer("a.txt", "b.txt")]);

        var execution = await FileHistoryExecutor.ExecuteAsync(entry, undo: true);

        Assert.False(execution.OperationResult.IsSuccess);
        Assert.Equal(2, execution.OperationResult.NativeErrorCode);
        Assert.Null(execution.Remaining);
        Assert.Null(execution.Counterpart);
    }

    [Fact]
    public async Task 末尾が空白のフォルダーの中の改名を元に戻せること()
    {
        var folder = _temp.Combine("d ");
        Directory.CreateDirectory(@"\\?\" + folder);
        File.WriteAllText(@"\\?\" + folder + @"\f", "中身");
        try
        {
            var renamed = new List<FileOperationTransfer>();
            Assert.True(FileOperationService.Rename(folder + @"\f", folder + @"\g", renamed).IsSuccess);

            var execution = await FileHistoryExecutor.ExecuteAsync(FileHistoryEntry.Moved(renamed), undo: true);

            Assert.True(execution.OperationResult.IsSuccess, $"{execution.OperationResult}");
            Assert.Null(execution.Remaining);
            Assert.Equal("中身", File.ReadAllText(@"\\?\" + folder + @"\f"));
        }
        finally
        {
            Directory.Delete(@"\\?\" + folder, recursive: true);
        }
    }

    [Fact]
    public async Task 大文字と小文字だけの改名を元に戻してやり直せること()
    {
        var source = _temp.CreateFile("memo.txt");
        var renamed = new List<FileOperationTransfer>();
        Assert.True(FileOperationService.Rename(source, _temp.Combine("MEMO.txt"), renamed).IsSuccess);

        var undone = await FileHistoryExecutor.ExecuteAsync(FileHistoryEntry.Moved(renamed), undo: true);

        Assert.True(undone.OperationResult.IsSuccess, $"{undone.OperationResult}");
        Assert.Equal("memo.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(_temp.Root))));

        var redone = await FileHistoryExecutor.ExecuteAsync(undone.Counterpart!, undo: false);

        Assert.True(redone.OperationResult.IsSuccess, $"{redone.OperationResult}");
        Assert.Equal("MEMO.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(_temp.Root))));
    }

    [Fact]
    public async Task 戻し先のフォルダーが無い項目は残して他を移動すること()
    {
        _temp.CreateFile("after.txt");
        _temp.CreateFile("moved.txt");
        var blocked = Transfer(@"no-folder\x.txt", "moved.txt");
        var entry = FileHistoryEntry.Moved([Transfer("before.txt", "after.txt"), blocked]);

        var execution = await FileHistoryExecutor.ExecuteAsync(entry, undo: true);

        Assert.True(File.Exists(_temp.Combine("before.txt")));
        Assert.True(File.Exists(_temp.Combine("moved.txt")));
        Assert.Equal([blocked], execution.Remaining!.Transfers);
        Assert.Equal(3, execution.OperationResult.NativeErrorCode);
    }
}
