using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class SteamScreenshotExplorerBridgeTests
{
    [Theory]
    [InlineData(@"C:\Program Files (x86)\Steam\userdata\123456789\760\remote\251570\screenshots")]
    [InlineData(@"D:\Games\Renamed Client\USERDATA\1\760\REMOTE\999999\SCREENSHOTS\")]
    [InlineData(@"\\server\games\client\userdata\42\760\remote\10\screenshots")]
    public void Steamのuserdata配下にあるスクリーンショットフォルダーを認識する(string path)
        => Assert.True(SteamScreenshotExplorerBridge.IsSteamScreenshotPath(path));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"userdata\1\760\remote\2\screenshots")]
    [InlineData(@"C:\Steam\userdata\abc\760\remote\2\screenshots")]
    [InlineData(@"C:\Steam\userdata\1\760\remote\game-id\screenshots")]
    [InlineData(@"C:\Steam\userdata\1\761\remote\2\screenshots")]
    [InlineData(@"C:\Steam\userdata\1\760\remote\2\screenshots\thumbnails")]
    [InlineData(@"C:\Steam\other\userdata\1\760\remote\2\screenshots.txt")]
    [InlineData(@"C:\Steam\userdata\１２３\760\remote\2\screenshots")]
    public void Steam固有構造と一致しないパスを拒否する(string? path)
        => Assert.False(SteamScreenshotExplorerBridge.IsSteamScreenshotPath(path));

    [Fact]
    public void Variantは64bitのVARIANTと同じ24バイト()
    {
        var variant = typeof(SteamScreenshotExplorerBridge)
            .GetNestedType("Variant", System.Reflection.BindingFlags.NonPublic)!;

        Assert.Equal(24, System.Runtime.InteropServices.Marshal.SizeOf(variant));
    }

    [Fact]
    public void ドット区間で構造を偽装したパスを正規化して拒否する()
        => Assert.False(SteamScreenshotExplorerBridge.IsSteamScreenshotPath(
            @"C:\Steam\userdata\1\760\remote\2\screenshots\..\not-screenshots"));
}
