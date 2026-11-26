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

    [Theory]
    [InlineData(0x0117u)]
    [InlineData(0x002Bu)]
    [InlineData(0x002Cu)]
    [InlineData(0x0120u)]
    public void ContextMenu3へ通知して戻り値とパラメーターを保持する(uint message)
    {
        var menu = new Menu3();
        Assert.True(ShellMenuMessageHook.TryHandleMessage(menu, message, 0, 0x1234, out var result));
        Assert.Equal((nint)0x20005, result);
        Assert.Equal((message, (nint)0, (nint)0x1234), menu.LastMessage);
        Assert.Equal(1, menu.Calls3);
        Assert.Equal(0, menu.Calls2);
    }

    [Theory]
    [InlineData(0x0117u, 0)]
    [InlineData(0x002Bu, 1)]
    [InlineData(0x002Cu, 1)]
    public void ContextMenu2のみでも初期化と描画に応答する(uint message, int expected)
    {
        var menu = new Menu2();
        Assert.True(ShellMenuMessageHook.TryHandleMessage(menu, message, 0, 123, out var result));
        Assert.Equal((nint)expected, result);
        Assert.Equal(1, menu.Calls2);
    }

    [Fact]
    public void 初期化通知のHMENUをそのまま渡す()
    {
        var menu = new Menu3();
        Assert.True(ShellMenuMessageHook.TryHandleMessage(menu, 0x0117, 0x5678, 3, out _));
        Assert.Equal((0x0117u, (nint)0x5678, (nint)3), menu.LastMessage);
    }

    [Theory]
    [InlineData(0x000Fu, 0)] // WM_PAINT
    [InlineData(0x0111u, 0)] // WM_COMMAND
    [InlineData(0x002Bu, 42)] // メニューではなくコントロール
    [InlineData(0x002Cu, 42)]
    public void 無関係な通知は拡張に渡さない(uint message, int wParam)
    {
        var menu = new Menu3();
        Assert.False(ShellMenuMessageHook.TryHandleMessage(menu, message, wParam, 0, out _));
        Assert.Equal(0, menu.Calls3);
        Assert.Equal(0, menu.Calls2);
    }

    [Fact]
    public void ContextMenu2へMENUCHARを転送しない()
    {
        var menu = new Menu2();
        Assert.False(ShellMenuMessageHook.TryHandleMessage(menu, 0x0120, 0, 0, out _));
        Assert.Equal(0, menu.Calls2);
    }

    [Theory]
    [InlineData(1)] // S_FALSE は処理済みではない
    [InlineData(unchecked((int)0x80004001))] // E_NOTIMPL
    public void 拡張が未処理を返したら標準処理へ戻す(int hresult)
    {
        Assert.False(ShellMenuMessageHook.TryHandleMessage(new Menu3 { HResult = hresult }, 0x0117, 0, 0, out _));
        Assert.False(ShellMenuMessageHook.TryHandleMessage(new Menu2 { HResult = hresult }, 0x0117, 0, 0, out _));
    }

    [Fact]
    public void 拡張側の例外をネイティブコールバックへ漏らさない()
        => Assert.False(ShellMenuMessageHook.TryHandleMessage(new Menu3 { ThrowOnMessage = true }, 0x0117, 0, 0, out _));

    private class Menu2 : IContextMenu2
    {
        public int HResult { get; init; }
        public int Calls2 { get; private set; }
        public (uint Message, nint WParam, nint LParam) LastMessage { get; protected set; }
        public int QueryContextMenu(nint hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint flags) => 0;
        public int InvokeCommand(nint info) => 0;
        public int GetCommandString(nuint id, uint type, nint reserved, nint name, uint count) => 0;
        public int HandleMenuMsg(uint message, nint wParam, nint lParam)
        {
            Calls2++;
            LastMessage = (message, wParam, lParam);
            return HResult;
        }
    }

    private sealed class Menu3 : Menu2, IContextMenu3
    {
        public int Calls3 { get; private set; }
        public bool ThrowOnMessage { get; init; }
        public int HandleMenuMsg2(uint message, nint wParam, nint lParam, out nint result)
        {
            if (ThrowOnMessage)
            {
                throw new InvalidOperationException("テスト用のシェル拡張エラー");
            }

            Calls3++;
            LastMessage = (message, wParam, lParam);
            result = 0x20005;
            return HResult;
        }
    }
}
