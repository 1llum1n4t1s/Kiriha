using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class PinnedTabUnavailablePathTests
{
    [Fact]
    public async Task 起動時に利用できない固定タブは元のパスを保持すること()
    {
        using var temp = new TempDirectory("pinned-unavailable");
        var missingPath = temp.Combine("Google Drive");
        var tab = new TabViewModel(
            missingPath,
            new ShellOptions(),
            folderViewSettings: null,
            initialViewSettings: null,
            initiallyPinned: true);

        try
        {
            await TestWait.WaitUntilAsync(() => !string.IsNullOrEmpty(tab.StatusText), "固定タブの読み込み失敗の完了");
            Assert.True(tab.IsPinned);
            Assert.Equal(missingPath, tab.CurrentPath);
            Assert.Equal(missingPath, tab.PathText);
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public async Task 利用不能になった固定タブは古い一覧を消して再接続時に復旧すること()
    {
        using var temp = new TempDirectory("pinned-reconnect");
        var targetPath = temp.CreateSubDirectory("Network Drive");
        File.WriteAllText(Path.Combine(targetPath, "old.txt"), "old");
        var tab = new TabViewModel(
            targetPath,
            new ShellOptions(),
            folderViewSettings: null,
            initialViewSettings: null,
            initiallyPinned: true);

        try
        {
            await TestWait.WaitUntilAsync(() => tab.Entries.Count == 1, "固定タブの初回一覧の読み込み");
            tab.SetSelection([tab.Entries[0]]);

            Directory.Delete(targetPath, recursive: true);
            await tab.NavigateToAsync(targetPath, record: false);

            Assert.Equal(targetPath, tab.CurrentPath);
            Assert.Empty(tab.Entries);
            Assert.False(tab.DeleteCommand.CanExecute(null));
            Assert.False(tab.CanCreateNew);

            Directory.CreateDirectory(targetPath);
            File.WriteAllText(Path.Combine(targetPath, "new.txt"), "new");
            tab.EnsureCurrentPathAvailable();

            await TestWait.WaitUntilAsync(
                () => tab.Entries is [{ Name: "new.txt" }] && tab.CanCreateNew,
                "再接続後の一覧の復旧");
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public async Task 起動時に利用できない通常タブは従来どおりPCへ移動すること()
    {
        using var temp = new TempDirectory("normal-unavailable");
        var missingPath = temp.Combine("Network Drive");
        var tab = new TabViewModel(
            missingPath,
            new ShellOptions(),
            folderViewSettings: null,
            initialViewSettings: null);

        try
        {
            await TestWait.WaitUntilAsync(
                () => tab.CurrentPath == FileSystemService.ComputerPath,
                "通常タブの PC へのフォールバック");
            Assert.False(tab.IsPinned);
        }
        finally
        {
            tab.Detach();
        }
    }
}
