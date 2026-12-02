using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>シェルメニューの表示名の整形と、メニュー画像のアルファ補正（COM・HMENU に触れない判断部分）。</summary>
public sealed class ShellMenuSessionTests
{
    [Theory]
    [InlineData("&Open", "Open")]
    [InlineData("Copy && Paste", "Copy & Paste")]
    [InlineData("A&&&B", "A&B")]
    [InlineData("Trail&", "Trail")]
    [InlineData("プログラムから開く(&H)", "プログラムから開く")]
    [InlineData("開く（&H）", "開く")]
    [InlineData("Open ( &H )", "Open")]
    [InlineData("&Open(&H)", "Open")]
    [InlineData("  Plain  ", "Plain")]
    [InlineData("開く（＆H）", "開く（＆H）")]
    [InlineData("", "")]
    public void StripMnemonic_表示名からニーモニックを取り除く(string raw, string expected)
        => Assert.Equal(expected, ShellMenuSession.StripMnemonic(raw));

    [Fact]
    public void NormalizeMenuBitmapAlpha_アルファが全て0なら全画素を不透明にして色を保つ()
    {
        byte[] buffer = [10, 20, 30, 0, 40, 50, 60, 0];

        ShellMenuSession.NormalizeMenuBitmapAlpha(buffer);

        Assert.Equal(new byte[] { 10, 20, 30, 255, 40, 50, 60, 255 }, buffer);
    }

    [Fact]
    public void NormalizeMenuBitmapAlpha_アルファ付きなら色を乗算済みにして255の画素は変えない()
    {
        byte[] buffer = [100, 200, 50, 128, 10, 20, 30, 255, 9, 9, 9, 0];

        ShellMenuSession.NormalizeMenuBitmapAlpha(buffer);

        Assert.Equal(new byte[] { 50, 100, 25, 128, 10, 20, 30, 255, 0, 0, 0, 0 }, buffer);
    }

    [Fact]
    public void NormalizeMenuBitmapAlpha_空の画素列でも例外にしない()
    {
        var buffer = Array.Empty<byte>();

        ShellMenuSession.NormalizeMenuBitmapAlpha(buffer);

        Assert.Empty(buffer);
    }
}
