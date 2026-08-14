using Avalonia.Controls;
using Kiriha.Views;
using Xunit;

namespace Kiriha.Tests;

/// <summary>自前描画するウィンドウキャプションの状態表示。</summary>
public class WindowCaptionTests
{
    [Theory]
    [InlineData(WindowState.Normal, "\uE922")]
    [InlineData(WindowState.Maximized, "\uE923")]
    [InlineData(WindowState.Minimized, "\uE922")]
    public void ウィンドウ状態に対応する最大化または復元グリフを返すこと(WindowState state, string expected)
        => Assert.Equal(expected, MainWindow.GetMaximizeRestoreGlyph(state));
}
