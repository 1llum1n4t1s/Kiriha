using System.Diagnostics;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>PATH と PATHEXT は引数で渡し、プロセス全体の環境変数には触れない。</summary>
public sealed class TrustedProcessLauncherResolveExecutableTests
{
    [Theory]
    [InlineData("cmd.exe")]
    [InlineData("CMD.EXE")]
    public void 既知の実行ファイル名はシステムフォルダーの固定パスになる(string fileName)
    {
        var resolved = TrustedProcessLauncher.ResolveExecutable(fileName, "", null);

        Assert.Equal(Path.Combine(Environment.SystemDirectory, "cmd.exe"), resolved);
    }

    [Fact]
    public void 既知の実行ファイル名はPATH先頭の同名ファイルへ落とさない()
    {
        using var temp = new TempDirectory("trusted-known");
        var fake = temp.CreateFile("wt.exe");
        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");

        var error = Record.Exception(() => TrustedProcessLauncher.ResolveExecutable("wt.exe", temp.Root, null));

        // 未インストールなら例外、導入済みなら固定パス。どちらでも PATH 上の偽物は採用されない。
        Assert.True(
            error is FileNotFoundException || (error is null && File.Exists(installed)),
            $"fake={fake}, error={error}");
    }

    [Fact]
    public void 絶対パスで実在するファイルはそのまま完全パスで返す()
    {
        using var temp = new TempDirectory("trusted-rooted");
        var file = temp.CreateFile("tool.exe");

        Assert.Equal(file, TrustedProcessLauncher.ResolveExecutable(file, "", null));
    }

    [Fact]
    public void 拡張子付きの名前はPATHEXTを足さずにPATHから探す()
    {
        using var temp = new TempDirectory("trusted-ext");
        var expected = temp.CreateFile("tool.cmd");
        temp.CreateFile("tool.cmd.exe");

        Assert.Equal(expected, TrustedProcessLauncher.ResolveExecutable("tool.cmd", temp.Root, ".EXE"));
    }

    [Fact]
    public void 拡張子の無い名前はPATHEXTの順に試す()
    {
        using var temp = new TempDirectory("trusted-pathext");
        temp.CreateFile("tool.exe");
        var expected = temp.CreateFile("tool.cmd");

        Assert.Equal(expected, TrustedProcessLauncher.ResolveExecutable("tool", temp.Root, ".bat;.cmd;.exe"));
    }

    [Fact]
    public void PATHEXTが未設定なら既定のEXEとCMDとBATで探す()
    {
        using var temp = new TempDirectory("trusted-default-ext");
        temp.CreateFile("tool.bat");

        // 既定の拡張子一覧は大文字なので、返る名前も大文字の拡張子になる。
        Assert.Equal(temp.Combine("tool.BAT"), TrustedProcessLauncher.ResolveExecutable("tool", temp.Root, null));
    }

    [Fact]
    public void PATHの前にあるフォルダーを優先する()
    {
        using var temp = new TempDirectory("trusted-order");
        var first = temp.CreateSubDirectory("first");
        var second = temp.CreateSubDirectory("second");
        var expected = Path.Combine(first, "tool.exe");
        File.WriteAllBytes(expected, []);
        File.WriteAllBytes(Path.Combine(second, "tool.exe"), []);

        var path = string.Join(Path.PathSeparator, first, second);

        Assert.Equal(expected, TrustedProcessLauncher.ResolveExecutable("tool.exe", path, null));
    }

    [Fact]
    public void PATHの要素の前後の空白と二重引用符を取り除いて探す()
    {
        using var temp = new TempDirectory("trusted-quote");
        var expected = temp.CreateFile("tool.exe");

        var path = $" \"{temp.Root}\" ";

        Assert.Equal(expected, TrustedProcessLauncher.ResolveExecutable("tool.exe", path, null));
    }

    [Fact]
    public void PATHに無い名前はFileNotFoundExceptionになる()
    {
        using var temp = new TempDirectory("trusted-missing");

        var error = Assert.Throws<FileNotFoundException>(
            () => TrustedProcessLauncher.ResolveExecutable("absent.exe", temp.Root, null));

        Assert.Equal("実行ファイルが見つかりません: absent.exe", error.Message);
    }

    [Fact]
    public void PATHが未設定なら見つからない()
    {
        Assert.Throws<FileNotFoundException>(
            () => TrustedProcessLauncher.ResolveExecutable("absent.exe", null, null));
    }

    [Fact]
    public void 存在しない絶対パスはPATH探索にも落ちず見つからない()
    {
        using var temp = new TempDirectory("trusted-rooted-missing");

        Assert.Throws<FileNotFoundException>(
            () => TrustedProcessLauncher.ResolveExecutable(temp.Combine("absent.exe"), temp.Root, null));
    }
}

public sealed class TrustedProcessLauncherCreateStartInfoTests
{
    [Theory]
    [InlineData("a&b")]
    [InlineData("a|b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    public void バッチファイルにcmdのメタ文字を含む引数は渡さない(string argument)
    {
        using var temp = new TempDirectory("start-batch");
        var batch = temp.CreateFile("run.cmd");

        var error = Assert.Throws<InvalidOperationException>(
            () => TrustedProcessLauncher.CreateStartInfo(batch, [argument], temp.Root, false, false));

        Assert.Equal($"安全でない文字を含む引数のため、バッチファイルの起動を中止しました: {batch}", error.Message);
    }

    [Fact]
    public void 拡張子が大文字のBATでもメタ文字を拒否する()
    {
        using var temp = new TempDirectory("start-bat-upper");
        var batch = temp.CreateFile("RUN.BAT");

        Assert.Throws<InvalidOperationException>(
            () => TrustedProcessLauncher.CreateStartInfo(batch, ["a&b"], temp.Root, false, false));
    }

    [Fact]
    public void バッチファイルでもメタ文字の無い引数は渡せる()
    {
        using var temp = new TempDirectory("start-batch-safe");
        var batch = temp.CreateFile("run.cmd");

        var info = TrustedProcessLauncher.CreateStartInfo(batch, ["a b", "c"], temp.Root, false, false);

        Assert.Equal(["a b", "c"], info.ArgumentList);
    }

    [Fact]
    public void バッチファイル以外ではメタ文字を含む引数もそのまま渡す()
    {
        using var temp = new TempDirectory("start-exe");
        var exe = temp.CreateFile("tool.exe");

        var info = TrustedProcessLauncher.CreateStartInfo(exe, ["a&b"], temp.Root, false, false);

        Assert.Equal(["a&b"], info.ArgumentList);
    }

    [Theory]
    [InlineData(@"C:\a,b", "\"C:\\a,b\"")]
    [InlineData(@"C:\a=b", "\"C:\\a=b\"")]
    [InlineData(@"C:\a,b\", "\"C:\\a,b\\\\\"")]
    public void explorerには区切り文字を含むパスを引用符で囲んで渡す(string path, string expected)
    {
        var info = TrustedProcessLauncher.CreateStartInfo("explorer.exe", [path], @"C:\", false, false);

        Assert.Equal((expected, 0), (info.Arguments, info.ArgumentList.Count));
    }

    [Fact]
    public void explorerでも区切り文字の無いパスはそのまま渡す()
    {
        var info = TrustedProcessLauncher.CreateStartInfo("explorer.exe", [@"C:\a b,c"], @"C:\", false, false);

        Assert.Equal([@"C:\a b,c"], info.ArgumentList);
    }

    [Fact]
    public void explorerへ引用符を含む引数は渡さない()
    {
        Assert.Throws<InvalidOperationException>(
            () => TrustedProcessLauncher.CreateStartInfo("explorer.exe", ["a,\"b"], @"C:\", false, false));
    }

    [Fact]
    public void 通常の起動は解決済みパスと作業フォルダーを使い窓を隠さない()
    {
        using var temp = new TempDirectory("start-normal");
        var exe = temp.CreateFile("tool.exe");

        var info = TrustedProcessLauncher.CreateStartInfo(exe, [], temp.Root, false, false);

        Assert.Equal((exe, temp.Root, true, string.Empty, ProcessWindowStyle.Normal),
            (info.FileName, info.WorkingDirectory, info.UseShellExecute, info.Verb, info.WindowStyle));
    }

    [Fact]
    public void 管理者指定ではrunasのverbを付ける()
    {
        using var temp = new TempDirectory("start-admin");
        var exe = temp.CreateFile("tool.exe");

        var info = TrustedProcessLauncher.CreateStartInfo(exe, [], temp.Root, true, false);

        Assert.Equal("runas", info.Verb);
    }

    [Fact]
    public void 窓を出さない指定ではHiddenにする()
    {
        using var temp = new TempDirectory("start-hidden");
        var exe = temp.CreateFile("tool.exe");

        var info = TrustedProcessLauncher.CreateStartInfo(exe, [], temp.Root, false, true);

        Assert.Equal(ProcessWindowStyle.Hidden, info.WindowStyle);
    }
}
