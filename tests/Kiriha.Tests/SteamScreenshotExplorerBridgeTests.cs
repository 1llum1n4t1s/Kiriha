using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class SteamScreenshotExplorerBridgeTests
{
    [Theory]
    [InlineData("steam.exe")]
    [InlineData("STEAM.EXE")]
    [InlineData("steamwebhelper.exe")]
    [InlineData("SteamWebHelper.Exe")]
    public void Steam本体とWebUIだけをExplorer起動元として許可する(string processName)
        => Assert.True(SteamScreenshotExplorerBridge.IsSteamForegroundProcess(processName));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("steam")]
    [InlineData("steamwebhelper")]
    [InlineData("steam-helper.exe")]
    [InlineData("notsteam.exe")]
    [InlineData("steam.exe.bak")]
    [InlineData(" steam.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steam.exe")]
    public void Steam以外のプロセスをExplorer起動元として拒否する(string? processName)
        => Assert.False(SteamScreenshotExplorerBridge.IsSteamForegroundProcess(processName));

    [Theory]
    [InlineData(10_000, 5_000, true)]
    [InlineData(10_000, 9_999, true)]
    [InlineData(10_000, 10_000, true)]
    [InlineData(10_000, 10_001, false)]
    [InlineData(0, 0, false)]
    [InlineData(0, -1, false)]
    [InlineData(-1, -2, false)]
    public void Steam起点のprobe期限内だけ再試行を許可する(
        long deadlineMilliseconds,
        long nowMilliseconds,
        bool expected)
        => Assert.Equal(
            expected,
            SteamScreenshotExplorerBridge.IsSteamProbeActive(deadlineMilliseconds, nowMilliseconds));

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
    public void ドット区間で構造を偽装したパスを正規化して拒否する()
        => Assert.False(SteamScreenshotExplorerBridge.IsSteamScreenshotPath(
            @"C:\Steam\userdata\1\760\remote\2\screenshots\..\not-screenshots"));

    [Theory]
    [InlineData("file:///C:/Program%20Files%20(x86)/Steam/userdata/123/760/remote/456/screenshots", @"C:\Program Files (x86)\Steam\userdata\123\760\remote\456\screenshots")]
    [InlineData("file:///D:/ゲーム/Steam/userdata/1/760/remote/2/screenshots", @"D:\ゲーム\Steam\userdata\1\760\remote\2\screenshots")]
    [InlineData("file://server/share/Steam/userdata/1/760/remote/2/screenshots", @"\\server\share\Steam\userdata\1\760\remote\2\screenshots")]
    public void FileURLをWindowsパスへ変換する(string locationUrl, string expected)
    {
        Assert.True(SteamScreenshotExplorerBridge.TryConvertLocationUrlToPath(locationUrl, out var path));
        Assert.Equal(expected, path, ignoreCase: true);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com/screenshots")]
    [InlineData("shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}")]
    [InlineData("file:///C:/Steam/userdata/1/760/remote/2/screenshots?tab=1")]
    [InlineData("file:///C:/Steam/userdata/1/760/remote/2/screenshots#selection")]
    [InlineData("not a URL")]
    public void ローカルフォルダーを表さないLocationURLを拒否する(string? locationUrl)
    {
        Assert.False(SteamScreenshotExplorerBridge.TryConvertLocationUrlToPath(locationUrl, out var path));
        Assert.Empty(path);
    }
}
