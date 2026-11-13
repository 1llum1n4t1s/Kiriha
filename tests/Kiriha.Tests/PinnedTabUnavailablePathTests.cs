using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

// TabViewModel のナビゲーションはボリューム単位の共有フォルダー監視（DirectoryChangeSource）を購読する。
// DirectoryObservationRecoveryTests がその共有ウォッチャーを止めて再列挙回数を厳密に数えるため、同じコレクションで直列化する。
[Collection(AppStorageCollection.Name)]
public sealed class PinnedTabUnavailablePathTests
{
    [Fact]
    public void 起動時に利用できない固定タブは元のパスを保持すること()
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
            Assert.True(
                SpinWait.SpinUntil(() => !string.IsNullOrEmpty(tab.StatusText), TimeSpan.FromSeconds(5)),
                "固定タブの読み込み失敗が完了しませんでした。");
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
            Assert.True(
                SpinWait.SpinUntil(() => tab.Entries.Count == 1, TimeSpan.FromSeconds(5)),
                "固定タブの初回一覧が読み込まれませんでした。");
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

            Assert.True(
                SpinWait.SpinUntil(
                    () => tab.Entries is [{ Name: "new.txt" }],
                    TimeSpan.FromSeconds(5)),
                "再接続後の一覧が復旧しませんでした。");
            Assert.True(tab.CanCreateNew);
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void 起動時に利用できない通常タブは従来どおりPCへ移動すること()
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
            Assert.True(
                SpinWait.SpinUntil(
                    () => tab.CurrentPath == FileSystemService.ComputerPath,
                    TimeSpan.FromSeconds(5)),
                "通常タブが PC へフォールバックしませんでした。");
            Assert.False(tab.IsPinned);
        }
        finally
        {
            tab.Detach();
        }
    }
}
