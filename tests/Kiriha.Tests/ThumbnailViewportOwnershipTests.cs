using System.Collections;
using System.Reflection;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class ThumbnailViewportOwnershipTests
{
    [Fact]
    public async Task 表示中の行は所有者の再登録と共有と再利用後も最後の所有者まで保護される()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("thumbnail-viewport-owners");
        temp.CreateFile("first.png");
        temp.CreateFile("second.png");
        var otherDirectory = temp.CreateSubDirectory("other");
        var tab = new TabViewModel(temp.Root, new ShellOptions());
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false);
            var first = tab.Entries.Single(entry => entry.Name == "first.png");
            var second = tab.Entries.Single(entry => entry.Name == "second.png");
            var ownerA = new object();
            var ownerB = new object();

            tab.SetThumbnailViewport(ownerA, first, true);
            tab.SetThumbnailViewport(ownerA, first, true);
            tab.SetThumbnailViewport(ownerB, first, true);
            tab.ClearThumbnailViewport(ownerA);
            Assert.True(IsVisibleToThumbnailWorker(tab, first));

            tab.SetThumbnailViewport(ownerB, second, true);
            Assert.False(IsVisibleToThumbnailWorker(tab, first));
            Assert.True(IsVisibleToThumbnailWorker(tab, second));

            tab.SetThumbnailViewport(ownerA, second, true);
            tab.ClearThumbnailViewport(ownerB);
            Assert.True(IsVisibleToThumbnailWorker(tab, second));
            tab.ClearThumbnailViewport(ownerA);
            Assert.False(IsVisibleToThumbnailWorker(tab, second));

            tab.SetThumbnailViewport(ownerA, first, true);
            await tab.NavigateToAsync(otherDirectory, record: false);
            Assert.False(IsVisibleToThumbnailWorker(tab, first));
            tab.SetThumbnailViewport(ownerA, first, true);
            Assert.False(IsVisibleToThumbnailWorker(tab, first));
        }
        finally { tab.Detach(); }
    }

    // ワーカーが利用する可視集合を観測し、参照数の実装自体には依存しない。
    private static bool IsVisibleToThumbnailWorker(TabViewModel tab, FileSystemEntry entry)
    {
        var field = typeof(TabViewModel).GetField("_thumbnailVisibleEntries", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return ((IDictionary)field.GetValue(tab)!).Contains(entry);
    }
}
