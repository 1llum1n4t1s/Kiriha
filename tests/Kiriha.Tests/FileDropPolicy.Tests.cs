using Avalonia.Input;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class FileDropPolicyTests
{
    [Theory]
    [InlineData(DragDropEffects.Move, DragDropEffects.Link, DragDropEffects.Link)]
    [InlineData(DragDropEffects.Copy, DragDropEffects.Link, DragDropEffects.Link)]
    [InlineData(DragDropEffects.Move, DragDropEffects.Copy, DragDropEffects.Copy)]
    [InlineData(DragDropEffects.Copy, DragDropEffects.Move, DragDropEffects.Move)]
    [InlineData(DragDropEffects.Move, DragDropEffects.None, DragDropEffects.None)]
    [InlineData(DragDropEffects.Move, FileDropPolicy.AllEffects, DragDropEffects.Move)]
    [InlineData(DragDropEffects.Copy, FileDropPolicy.AllEffects, DragDropEffects.Copy)]
    public void ドラッグ元が許可する操作だけを返す(
        DragDropEffects defaultEffect, DragDropEffects allowed, DragDropEffects expected)
        => Assert.Equal(expected, FileDropPolicy.Resolve(KeyModifiers.None, defaultEffect, allowed));

    [Theory]
    [InlineData(KeyModifiers.Control, DragDropEffects.Copy)]
    [InlineData(KeyModifiers.Shift, DragDropEffects.Move)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Shift, DragDropEffects.Link)]
    [InlineData(KeyModifiers.Alt, DragDropEffects.Link)]
    public void 明示した操作は元の希望より優先し禁止時には実行しない(
        KeyModifiers modifiers, DragDropEffects expected)
    {
        Assert.Equal(expected, FileDropPolicy.Resolve(
            modifiers, DragDropEffects.Move, FileDropPolicy.AllEffects, DragDropEffects.Link));
        Assert.Equal(DragDropEffects.None, FileDropPolicy.Resolve(
            modifiers, DragDropEffects.Move, FileDropPolicy.AllEffects & ~expected));
    }

    [Fact]
    public void ショートカット作成の希望は同じドライブの移動より優先する()
        => Assert.Equal(DragDropEffects.Link, FileDropPolicy.Resolve(
            KeyModifiers.None, DragDropEffects.Move, FileDropPolicy.AllEffects, DragDropEffects.Link));

    [Fact]
    public void 許可されていない希望は使わない()
        => Assert.Equal(DragDropEffects.Copy, FileDropPolicy.Resolve(
            KeyModifiers.None, DragDropEffects.Move, DragDropEffects.Copy, DragDropEffects.Link));

    [Theory]
    [InlineData(DragDropEffects.Move, false, DragDropEffects.None)]
    [InlineData(DragDropEffects.Move, true, DragDropEffects.Move)]
    [InlineData(DragDropEffects.Copy, false, DragDropEffects.Copy)]
    [InlineData(DragDropEffects.Link, false, DragDropEffects.Link)]
    [InlineData(DragDropEffects.None, false, DragDropEffects.None)]
    public void 自分で移動した項目は他のアプリへ移動と伝えない(DragDropEffects executed, bool ownDrag, DragDropEffects expected)
        => Assert.Equal(expected, FileDropPolicy.GetReportedEffect(executed, FileDropPolicy.AllEffects, ownDrag));
}
