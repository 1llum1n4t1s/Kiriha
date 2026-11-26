using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// 右ボタンドラッグの「ショートカットをここに作成」で作る .lnk のファイル名規則。
/// エクスプローラーと同じく「元の名前 - ショートカット.lnk」、重複時は「 (2)」を足す。
/// </summary>
public class ShellLinkTests
{
    [Fact]
    public void 作成したフォルダーショートカットのリンク先を解決できる()
    {
        using var temp = new TempDirectory("shell-link-resolve");
        var target = temp.CreateSubDirectory("target");
        var shortcuts = temp.CreateSubDirectory("shortcuts");

        var result = ShellLinkService.Create([target], shortcuts);
        var shortcut = Assert.Single(Directory.EnumerateFiles(shortcuts, "*.lnk"));

        Assert.True(result.IsSuccess);
        Assert.True(ShellLinkService.TryResolveTarget(shortcut, out var resolved));
        Assert.True(WindowsPathIdentity.Instance.Equals(target, resolved));
    }

    [Fact]
    public void 既存のショートカットは元の名前と内容を保って複製する()
    {
        using var temp = new TempDirectory("shell-link-clone");
        var target = temp.CreateFile("application.exe");
        var sourceDirectory = temp.CreateSubDirectory("source");
        var destination = temp.CreateSubDirectory("destination");
        Assert.True(ShellLinkService.Create([target], sourceDirectory).IsSuccess);
        var source = Assert.Single(Directory.EnumerateFiles(sourceDirectory, "*.lnk"));
        var sourceBytes = File.ReadAllBytes(source);
        var created = new List<string>();

        Assert.True(ShellLinkService.Create([source], destination, created).IsSuccess);
        var copy = Assert.Single(created);
        Assert.Equal(Path.GetFileName(source), Path.GetFileName(copy));
        Assert.Equal(sourceBytes, File.ReadAllBytes(copy));
        Assert.Equal(sourceBytes, File.ReadAllBytes(source));
        Assert.True(ShellLinkService.TryResolveTarget(copy, out var resolved));
        Assert.True(WindowsPathIdentity.Instance.Equals(target, resolved));

        var second = new List<string>();
        Assert.True(ShellLinkService.Create([source], destination, second).IsSuccess);
        Assert.Equal(Path.GetFileNameWithoutExtension(source) + " (2).lnk", Path.GetFileName(Assert.Single(second)));
        Assert.Equal(sourceBytes, File.ReadAllBytes(copy));
    }
}
