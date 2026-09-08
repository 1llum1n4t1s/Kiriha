using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class DisplayRefreshTests
{
    [Fact]
    public async Task 手動更新は変化のない行の画像キャッシュも破棄し選択と履歴を保つ()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("display-refresh");
        var first = temp.CreateFile("first.txt", 12);
        temp.CreateFile("second.txt", 12);
        var tab = new TabViewModel(temp.Root, new ShellOptions());
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false);
            var previous = tab.Entries.ToArray();
            foreach (var entry in previous) entry.MarkThumbnailFinal();
            tab.SetSelection(previous);
            tab.SelectedEntry = previous.Single(entry => entry.FullPath == first);
            var history = tab.BackHistory.ToArray();

            await tab.RefreshCommand.ExecuteAsync(null);

            Assert.Equal(previous.Length, tab.Entries.Count);
            foreach (var entry in tab.Entries)
            {
                Assert.DoesNotContain(entry, previous);
                Assert.False(entry.IsThumbnailFinal);
            }
            Assert.Equal(first, tab.SelectedEntry?.FullPath);
            Assert.Equal(previous.Select(entry => entry.FullPath).Order(),
                tab.Selection.Select(entry => entry.FullPath).Order());
            Assert.Equal(history, tab.BackHistory);
            Assert.Equal(temp.Root, tab.CurrentPath);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 自動の読み直しは変化のない行と画像の完了状態を再利用する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("light-refresh");
        temp.CreateFile("unchanged.txt", 12);
        var tab = new TabViewModel(temp.Root, new ShellOptions());
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false);
            var previous = Assert.Single(tab.Entries);
            previous.MarkThumbnailFinal();

            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Same(previous, Assert.Single(tab.Entries));
            Assert.True(previous.IsThumbnailFinal);
        }
        finally { tab.Detach(); }
    }
}
