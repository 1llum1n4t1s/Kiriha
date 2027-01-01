using System.ComponentModel;
using System.Text;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class TerminalLauncherTryOpenTests
{
    private const int ErrorCancelled = 1223;

    private sealed record Launch(string FileName, string Arguments, string WorkingDirectory, bool RunAsAdmin);

    private static (List<Launch> Launches, Action<string, IEnumerable<string>, string, bool> Start) Recorder(
        params Exception?[] failures)
    {
        var launches = new List<Launch>();
        void Start(string fileName, IEnumerable<string> arguments, string workingDirectory, bool admin)
        {
            var failure = launches.Count < failures.Length ? failures[launches.Count] : null;
            launches.Add(new Launch(fileName, string.Join("\n", arguments), workingDirectory, admin));
            if (failure is not null)
            {
                throw failure;
            }
        }

        return (launches, Start);
    }

    [Fact]
    public void 空のパスでは何も起動せず成功扱いにする()
    {
        var (launches, start) = Recorder();

        var message = TerminalLauncher.TryOpen(FileSystemService.ComputerPath, false, start);

        Assert.Null(message);
        Assert.Empty(launches);
    }

    [Fact]
    public void WindowsTerminalを開始ディレクトリ付きで起動する()
    {
        var (launches, start) = Recorder();

        var message = TerminalLauncher.TryOpen(@"C:\work", false, start);

        Assert.Null(message);
        Assert.Equal([new Launch("wt.exe", "-d\nC:\\work", @"C:\work", false)], launches);
    }

    [Theory]
    [InlineData(@"C:\a;calc;b", @"C:\a\;calc\;b")]
    [InlineData(@"C:\;a", @"C:\\;a")]
    public void WindowsTerminalに渡すパスの区切り文字をコマンドの区切りにしないこと(string folder, string argument)
    {
        var (launches, start) = Recorder();

        TerminalLauncher.TryOpen(folder, false, start);

        Assert.Equal([new Launch("wt.exe", "-d\n" + argument, folder, false)], launches);
    }

    [Fact]
    public void 管理者指定をWindowsTerminalの起動へ渡す()
    {
        var (launches, start) = Recorder();

        TerminalLauncher.TryOpen(@"C:\work", true, start);

        Assert.Equal([new Launch("wt.exe", "-d\nC:\\work", @"C:\work", true)], launches);
    }

    [Fact]
    public void 昇格を断られたらcmdへ落とさず成功扱いにする()
    {
        var (launches, start) = Recorder(new Win32Exception(ErrorCancelled));

        var message = TerminalLauncher.TryOpen(@"C:\work", true, start);

        Assert.Null(message);
        Assert.Equal(["wt.exe"], launches.Select(l => l.FileName));
    }

    [Fact]
    public void WindowsTerminalを起動できなければcmdで開く()
    {
        var (launches, start) = Recorder(new FileNotFoundException("wt なし"));

        var message = TerminalLauncher.TryOpen(@"C:\work", false, start);

        Assert.Null(message);
        Assert.Equal(
            [
                new Launch("wt.exe", "-d\nC:\\work", @"C:\work", false),
                new Launch("cmd.exe", string.Empty, @"C:\work", false),
            ],
            launches);
    }

    [Fact]
    public void 管理者でWindowsTerminalが無ければ移動コマンドで開く()
    {
        var (launches, start) = Recorder(new FileNotFoundException("wt なし"));

        var message = TerminalLauncher.TryOpen(@"C:\work", true, start);

        Assert.Null(message);
        var fallback = launches[1];
        Assert.Equal("powershell.exe", fallback.FileName);
        var encoded = fallback.Arguments.Split('\n')[^1];
        Assert.Equal(
            @"Set-Location -LiteralPath 'C:\work'",
            System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(encoded)));
    }

    [Fact]
    public void ErrorCancelled以外のWin32例外は代替シェルへ落とす()
    {
        var (launches, start) = Recorder(new Win32Exception(5));

        var message = TerminalLauncher.TryOpen(@"C:\work", false, start);

        Assert.Null(message);
        Assert.Equal(["wt.exe", "cmd.exe"], launches.Select(l => l.FileName));
    }

    [Fact]
    public void UNCパスはPowerShellのEncodedCommandで開き単一引用符を二重にする()
    {
        var (launches, start) = Recorder(new FileNotFoundException("wt なし"));

        var message = TerminalLauncher.TryOpen(@"\\server\it's", false, start);

        var command = @"Set-Location -LiteralPath '\\server\it''s'";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        Assert.Null(message);
        Assert.Equal(
            new Launch(
                "powershell.exe",
                $"-NoLogo\n-NoProfile\n-NoExit\n-EncodedCommand\n{encoded}",
                Environment.SystemDirectory,
                false),
            launches[1]);
    }

    [Fact]
    public void 代替シェルの昇格を断られたら成功扱いにする()
    {
        var (_, start) = Recorder(new FileNotFoundException("wt なし"), new Win32Exception(ErrorCancelled));

        Assert.Null(TerminalLauncher.TryOpen(@"C:\work", true, start));
    }

    [Fact]
    public void 代替シェルも起動できなければ画面に出す文言を返す()
    {
        var (_, start) = Recorder(new FileNotFoundException("wt なし"), new InvalidOperationException("cmd 失敗"));

        Assert.Equal("cmd 失敗", TerminalLauncher.TryOpen(@"C:\work", false, start));
    }
}
