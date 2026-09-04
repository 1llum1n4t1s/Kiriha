using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>Explorer からファイルを指定して開いた直後のナビゲーション契約。</summary>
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
