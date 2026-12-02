using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// <see cref="UserDataMigration"/> の公開入口（Migrate / MigrateAll / MigrateInstallState）から、
/// 内部の列挙・コピー・公開の各段階を確かめる。すべて一時ディレクトリの中で行い、実データには触れない。
/// </summary>
public sealed class UserDataMigrationTests
{
    private static string Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>配下の全ファイルを、大文字小文字を区別せず並べた相対パスで返す。</summary>
    private static string[] Files(string root)
        => Sorted(Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(root, path))
            : []);

    private static string[] Sorted(IEnumerable<string> names)
        => names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

    [Fact]
    public void 既知の状態ファイルと破損退避とログだけを移す()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("legacy");
        var destination = temp.Combine("data");
        foreach (var name in new[]
                 {
                     "settings.json", "settings.json.bak", "FOLDER-VIEWS.JSON", "license.json.bak", "trial.dat",
                     "settings-abc.corrupt.json", "license-1.corrupt.json",
                     "other.txt", "settings-x.json", "model.bin", @"cache\c.bin",
                     @"logs\a.log", @"logs\sub\b.log",
                 })
            Write(source, name, name);

        UserDataMigration.Migrate(source, destination);

        Assert.Equal(Sorted(["settings.json", "settings.json.bak", "FOLDER-VIEWS.JSON", "license.json.bak", "trial.dat",
            "settings-abc.corrupt.json", "license-1.corrupt.json", @"logs\a.log", @"logs\sub\b.log"]), Files(destination));
    }

    [Fact]
    public void 移した内容は原本と同じで原本は残る()
    {
        using var temp = new TempDirectory();
        Write(temp.Combine("legacy"), "settings.json", "原本");

        UserDataMigration.Migrate(temp.Combine("legacy"), temp.Combine("data"));

        Assert.Equal(["原本", "原本"], [File.ReadAllText(temp.Combine(@"data\settings.json")), File.ReadAllText(temp.Combine(@"legacy\settings.json"))]);
    }

    [Fact]
    public void 移行先に既にあるファイルは上書きせず不足分だけを補う()
    {
        using var temp = new TempDirectory();
        Write(temp.Combine("legacy"), "settings.json", "old");
        Write(temp.Combine("legacy"), "license.json", "license");
        Write(temp.Combine("data"), "settings.json", "new");

        UserDataMigration.Migrate(temp.Combine("legacy"), temp.Combine("data"));

        Assert.Equal(["new", "license"], [File.ReadAllText(temp.Combine(@"data\settings.json")), File.ReadAllText(temp.Combine(@"data\license.json"))]);
    }

    [Fact]
    public void 二度目の呼び出しは移行済みのファイルを変えず一時ファイルも残さない()
    {
        using var temp = new TempDirectory();
        Write(temp.Combine("legacy"), "settings.json", "old");
        UserDataMigration.Migrate(temp.Combine("legacy"), temp.Combine("data"));
        File.WriteAllText(temp.Combine(@"data\settings.json"), "edited");

        UserDataMigration.Migrate(temp.Combine("legacy"), temp.Combine("data"));

        Assert.Equal("edited|settings.json",
            File.ReadAllText(temp.Combine(@"data\settings.json")) + "|" + string.Join(",", Files(temp.Combine("data"))));
    }

    [Fact]
    public void 移行元が無ければ移行先のフォルダーだけを作る()
    {
        using var temp = new TempDirectory();

        UserDataMigration.Migrate(temp.Combine("missing"), temp.Combine("data"));

        Assert.Equal((true, 0), (Directory.Exists(temp.Combine("data")), Files(temp.Combine("data")).Length));
    }

    [Fact]
    public void 移行元がフォルダーでなければ何も移さず停止する()
    {
        using var temp = new TempDirectory();
        Write(temp.Root, "legacy", "file");

        var error = Assert.Throws<IOException>(() => UserDataMigration.Migrate(temp.Combine("legacy"), temp.Combine("data")));

        Assert.Equal(("旧データの保存先がフォルダーではありません。", 0), (error.Message, Files(temp.Combine("data")).Length));
    }

    [Theory]
    [InlineData("legacy", @"C:\Kiriha.Tests.Data")]
    [InlineData(@"C:\Kiriha.Tests.Legacy", "data")]
    public void 相対パスは受け付けない(string legacy, string data)
    {
        var error = Assert.Throws<ArgumentException>(() => UserDataMigration.Migrate(legacy, data));

        Assert.Equal("ユーザーデータの移行には絶対パスが必要です。", error.Message);
    }

    [Theory]
    [InlineData(@"same", @"same")]
    [InlineData(@"legacy", @"legacy\data")]
    [InlineData(@"legacy\data", @"legacy")]
    public void 同じ場所や入れ子の保存先は停止する(string legacy, string data)
    {
        using var temp = new TempDirectory();
        Write(temp.Combine(legacy), "settings.json", "old");

        var error = Assert.Throws<IOException>(() => UserDataMigration.Migrate(temp.Combine(legacy), temp.Combine(data)));

        Assert.Equal("旧データと新データの保存先が同じ、または入れ子になっています。", error.Message);
    }

    [Fact]
    public void インストール状態の移行は移行元の中の移行先を許す()
    {
        using var temp = new TempDirectory();
        Write(temp.Combine("install"), "settings.json", "state");

        UserDataMigration.MigrateInstallState(temp.Combine("install"), temp.Combine(@"install\UserData"));

        Assert.Equal(["settings.json"], Files(temp.Combine(@"install\UserData")));
    }

    [Fact]
    public void インストール状態の移行でも移行先の中の移行元は停止する()
    {
        using var temp = new TempDirectory();
        Write(temp.Combine(@"data\install"), "settings.json", "state");

        Assert.Throws<IOException>(() => UserDataMigration.MigrateInstallState(temp.Combine(@"data\install"), temp.Combine("data")));
    }

    [Fact]
    public void 移行元の状態ファイルがフォルダーなら何も移さず停止する()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine(@"legacy\settings.json"));
        Write(temp.Combine("legacy"), "license.json", "license");

        var error = Assert.Throws<IOException>(() => UserDataMigration.Migrate(temp.Combine("legacy"), temp.Combine("data")));

        Assert.Equal(($"旧データファイルがフォルダーになっています: {temp.Combine(@"legacy\settings.json")}", 0),
            (error.Message, Files(temp.Combine("data")).Length));
    }

    [Fact]
    public void 旧ログの保存先がファイルなら停止する()
    {
        using var temp = new TempDirectory();
        Write(temp.Combine("legacy"), "logs", "file");

        var error = Assert.Throws<IOException>(() => UserDataMigration.Migrate(temp.Combine("legacy"), temp.Combine("data")));

        Assert.Equal("旧ログの保存先がフォルダーではありません。", error.Message);
    }

    [Fact]
    public void 移行先に同名のフォルダーがあれば他のファイルも移さず停止する()
    {
        using var temp = new TempDirectory();
        Write(temp.Combine("legacy"), "settings.json", "old");
        Write(temp.Combine("legacy"), "license.json", "license");
        Directory.CreateDirectory(temp.Combine(@"data\settings.json"));

        var error = Assert.Throws<IOException>(() => UserDataMigration.Migrate(temp.Combine("legacy"), temp.Combine("data")));

        Assert.Equal(($"データファイルの移行先にフォルダーがあります: {temp.Combine(@"data\settings.json")}", 0),
            (error.Message, Files(temp.Combine("data")).Length));
    }

    [Fact]
    public void 移行元の一つが他で開かれていれば何も公開せず一時ファイルも残さない()
    {
        using var temp = new TempDirectory();
        Write(temp.Combine("legacy"), "license.json", "license");
        var locked = Write(temp.Combine("legacy"), "settings.json", "settings");
        using var holder = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Throws<IOException>(() => UserDataMigration.Migrate(temp.Combine("legacy"), temp.Combine("data")));

        Assert.Empty(Files(temp.Combine("data")));
    }

    [Fact]
    public void 全ファイルの移行は入れ子の全ファイルを移す()
    {
        using var temp = new TempDirectory();
        foreach (var name in new[] { "a.txt", @"sub\b.bin", @"sub\deep\c.dat" })
            Write(temp.Combine("legacy"), name, name);

        UserDataMigration.MigrateAll(temp.Combine("legacy"), temp.Combine("data"));

        Assert.Equal(Sorted(["a.txt", @"sub\b.bin", @"sub\deep\c.dat"]), Files(temp.Combine("data")));
    }

    [Fact]
    public void 全ファイルの移行は移行元の中のリンクを辿らず何も移さず停止する()
    {
        using var temp = new TempDirectory();
        Write(temp.Combine("legacy"), "a.txt", "a");
        Write(temp.Combine("target"), "untouched.txt", "safe");
        TestJunction.Create(temp.Combine(@"legacy\linked"), temp.Combine("target"));

        Assert.Throws<IOException>(() => UserDataMigration.MigrateAll(temp.Combine("legacy"), temp.Combine("data")));

        Assert.Equal((0, "safe"), (Files(temp.Combine("data")).Length, File.ReadAllText(temp.Combine(@"target\untouched.txt"))));
    }

    [Fact]
    public void 移行先の祖先がリンクなら何も書かず停止する()
    {
        using var temp = new TempDirectory();
        Write(temp.Combine("legacy"), "settings.json", "old");
        Directory.CreateDirectory(temp.Combine("target"));
        TestJunction.Create(temp.Combine("linked"), temp.Combine("target"));

        Assert.Throws<IOException>(() => UserDataMigration.Migrate(temp.Combine("legacy"), temp.Combine(@"linked\data")));

        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Combine("target")));
    }
}
