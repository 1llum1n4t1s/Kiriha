using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

// TabViewModel のナビゲーションはボリューム単位の共有フォルダー監視（DirectoryChangeSource）を購読する。
// DirectoryObservationRecoveryTests がその共有ウォッチャーを止めて再列挙回数を厳密に数えるため、同じコレクションで直列化する。
/// <summary>Explorer からファイルを指定して開いた直後のナビゲーション契約。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class ShellFileNavigationTests
{
    [Fact]
    public async Task ファイル指定の初期読み込み中に上へ移動しても表示フォルダーの親へ移動する()
    {
        using var temp = new TempDirectory("shell-file-navigation");
        var child = temp.CreateSubDirectory("child");
        var file = Path.Combine(child, "target.exe");
        await File.WriteAllBytesAsync(file, []);
        var tab = new TabViewModel(file, new ShellOptions());

        try
        {
            await tab.GoUpCommand.ExecuteAsync(null);

            Assert.Equal(temp.Root, tab.CurrentPath, WindowsPathIdentity.Instance);
            Assert.Equal(child, tab.SelectedEntry?.FullPath, WindowsPathIdentity.Instance);
        }
        finally
        {
            tab.Detach();
        }
    }
}
