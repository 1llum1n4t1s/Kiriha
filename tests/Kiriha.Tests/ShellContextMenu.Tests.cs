using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class ShellContextMenuTests
{
    [Fact]
    public void 背景メニューは空または複数パスを項目メニューへ読み替えない()
    {
        Assert.Null(ShellMenuSession.Create(0, [], false, false, isBackground: true));
        Assert.Null(ShellMenuSession.Create(0, [@"C:\a", @"C:\b"], false, false, isBackground: true));
        Assert.False(ShellContextMenuService.Show(0, [@"C:\a", @"C:\b"], 0, 0,
            onShellCommandInvoked: null, extendedVerbs: false, tryHandleShellCommand: null, isBackground: true));
        Assert.False(ShellContextMenuService.TryBindContextMenu(0, [], true, out var folder, out var menu, out var children));
        Assert.Null(folder);
        Assert.Null(menu);
        Assert.Empty(children);
    }
}
