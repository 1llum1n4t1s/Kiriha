using System.Runtime.InteropServices;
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
    public void NormalizeMenuBitmapAlpha_乗算済みの画素列は二重に掛けない()
    {
        byte[] buffer = [50, 100, 25, 128, 128, 128, 128, 128, 10, 20, 30, 255, 0, 0, 0, 0];
        byte[] expected = [.. buffer];

        ShellMenuSession.NormalizeMenuBitmapAlpha(buffer);

        Assert.Equal(expected, buffer);
    }

    [Fact]
    public void NormalizeMenuBitmapAlpha_空の画素列でも例外にしない()
    {
        var buffer = Array.Empty<byte>();

        ShellMenuSession.NormalizeMenuBitmapAlpha(buffer);

        Assert.Empty(buffer);
    }

    [Fact]
    public void WaitUnlessGivenUp_一度時間切れになったら以後は待たない()
    {
        using var completed = new ManualResetEventSlim(initialState: false);
        var givenUp = 0;
        Assert.False(ShellMenuSession.WaitUnlessGivenUp(completed, TimeSpan.FromMilliseconds(1), ref givenUp));

        completed.Set();

        Assert.False(ShellMenuSession.WaitUnlessGivenUp(completed, TimeSpan.Zero, ref givenUp));
    }

    [Fact]
    public void CreateInstalledFont_無い書体は飛ばして次の書体を使いどれも無ければ作らない()
    {
        var hdc = CreateCompatibleDC(0);
        nint font = 0;
        try
        {
            Assert.Equal(0, ShellContextMenuService.CreateInstalledFont(hdc, 16, "Kiriha 無い書体"));

            font = ShellContextMenuService.CreateInstalledFont(hdc, 16, "Kiriha 無い書体", "Arial");

            Assert.NotEqual(0, font);
            var face = new char[32];
            var previous = SelectObject(hdc, font);
            GetTextFace(hdc, face.Length, face);
            SelectObject(hdc, previous);
            Assert.Equal("Arial", new string(face).TrimEnd('\0'));
        }
        finally
        {
            if (font != 0) DeleteObject(font);
            DeleteDC(hdc);
        }
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint obj);

    [DllImport("gdi32.dll", EntryPoint = "GetTextFaceW", CharSet = CharSet.Unicode)]
    private static extern int GetTextFace(nint hdc, int count, [Out] char[] name);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);
}
