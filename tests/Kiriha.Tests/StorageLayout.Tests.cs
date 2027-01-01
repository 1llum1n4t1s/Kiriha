using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class StorageLayoutTests
{
    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void 旧インストールの退避直後の中断から再開する()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(StorageLayout.Staging(temp.Root), "current"));
        File.WriteAllText(Path.Combine(StorageLayout.Staging(temp.Root), "current", "Kiriha.exe"), "app");
        StorageLayout.RelocateInstall(temp.Root);
        StorageLayout.RelocateInstall(temp.Root);
        Assert.Equal("app", File.ReadAllText(Path.Combine(StorageLayout.App(temp.Root), "current", "Kiriha.exe")));
        Assert.False(Directory.Exists(StorageLayout.Staging(temp.Root)));
    }

    [Theory]
    [InlineData("App")]
    [InlineData("UserData")]
    [InlineData("SetupData")]
    public void 旧インストールに新保存先があれば移動せず停止する(string existing)
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(StorageLayout.Root(temp.Root), existing));
        File.WriteAllText(Path.Combine(StorageLayout.Root(temp.Root), "Update.exe"), "updater");
        var error = Assert.Throws<IOException>(() => StorageLayout.RelocateInstall(temp.Root));
        Assert.Equal("旧インストール先に新保存先または移行中のデータが存在します。", error.Message);
        Assert.True(File.Exists(Path.Combine(StorageLayout.Root(temp.Root), "Update.exe")));
    }

    [Fact]
    public void 旧インストールに移行中のデータがあれば移動せず停止する()
    {
        using var temp = new TempDirectory();
        Write(Path.Combine(StorageLayout.Root(temp.Root), "Update.exe"), "updater");
        Write(Path.Combine(StorageLayout.Staging(temp.Root), "old.txt"), "old");
        Assert.Throws<IOException>(() => StorageLayout.RelocateInstall(temp.Root));
        Assert.Equal("updater", File.ReadAllText(Path.Combine(StorageLayout.Root(temp.Root), "Update.exe")));
    }

    [Fact]
    public void 旧インストールも移行中のデータも無ければ何も作らない()
    {
        using var temp = new TempDirectory();
        StorageLayout.RelocateInstall(temp.Root);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Root));
    }

    [Fact]
    public void 移行中の保存先がファイルなら停止する()
    {
        using var temp = new TempDirectory();
        Write(StorageLayout.Staging(temp.Root), "file");
        var error = Assert.Throws<IOException>(() => StorageLayout.RelocateInstall(temp.Root));
        Assert.Equal("移行中の保存先がフォルダーではありません。", error.Message);
    }

    [Fact]
    public void 移動中と移動先の両方が存在すれば保持して停止する()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(StorageLayout.Staging(temp.Root));
        Directory.CreateDirectory(StorageLayout.App(temp.Root));
        File.WriteAllText(Path.Combine(StorageLayout.Staging(temp.Root), "old.txt"), "old");
        File.WriteAllText(Path.Combine(StorageLayout.App(temp.Root), "new.txt"), "new");
        Assert.Throws<IOException>(() => StorageLayout.RelocateInstall(temp.Root));
        Assert.Equal("old", File.ReadAllText(Path.Combine(StorageLayout.Staging(temp.Root), "old.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(StorageLayout.App(temp.Root), "new.txt")));
    }

    [Fact]
    public void 移動中に親フォルダーへ別のデータが作られていれば移動せず停止する()
    {
        using var temp = new TempDirectory();
        Write(Path.Combine(StorageLayout.Staging(temp.Root), "old.txt"), "old");
        Write(Path.Combine(StorageLayout.Root(temp.Root), "other.txt"), "other");
        var error = Assert.Throws<IOException>(() => StorageLayout.RelocateInstall(temp.Root));
        Assert.Equal("インストール移行中に親フォルダーへ別のデータが作成されました。", error.Message);
        Assert.Equal("old", File.ReadAllText(Path.Combine(StorageLayout.Staging(temp.Root), "old.txt")));
    }

    [Fact]
    public void インストール配下のリンクを移動せず隣接データを保護する()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(StorageLayout.Root(temp.Root));
        var neighbor = Path.Combine(temp.Root, "neighbor");
        Directory.CreateDirectory(neighbor);
        File.WriteAllText(Path.Combine(neighbor, "safe.txt"), "safe");
        File.WriteAllText(Path.Combine(StorageLayout.Root(temp.Root), "Update.exe"), "updater");
        TestJunction.Create(Path.Combine(StorageLayout.Root(temp.Root), "linked"), neighbor);
        Assert.Throws<IOException>(() => StorageLayout.RelocateInstall(temp.Root));
        Assert.Equal("safe", File.ReadAllText(Path.Combine(neighbor, "safe.txt")));
        Assert.True(File.Exists(Path.Combine(StorageLayout.Root(temp.Root), "Update.exe")));
        Assert.False(Directory.Exists(StorageLayout.App(temp.Root)));
    }

    [Fact]
    public void 祖先がリンクの保存先は渡した文言で拒否する()
    {
        using var temp = new TempDirectory();
        var target = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(Path.Combine(target, "child"));
        var link = Path.Combine(temp.Root, "linked");
        TestJunction.Create(link, target);
        var error = Assert.Throws<IOException>(() => StorageLayout.EnsureNoLink(Path.Combine(link, "child"), "検査用の文言"));
        Assert.Equal($"検査用の文言: {link}", error.Message);
    }

    [Fact]
    public void 存在しない子孫は例外にしない()
    {
        using var temp = new TempDirectory();
        var missing = Path.Combine(temp.Root, "missing", "child");
        Assert.Null(Record.Exception(() => StorageLayout.EnsureNoLink(missing, "検査用の文言")));
    }

    [Fact]
    public void 相対パスの保存先は拒否する()
    {
        var error = Assert.Throws<IOException>(() => StorageLayout.EnsureSafePath(@"relative\path"));
        Assert.Equal("保存先には絶対パスが必要です。", error.Message);
    }

    [Fact]
    public void 祖先がリンクの保存先は拒否する()
    {
        using var temp = new TempDirectory();
        var target = Path.Combine(temp.Root, "target");
        Directory.CreateDirectory(Path.Combine(target, "child"));
        var link = Path.Combine(temp.Root, "linked");
        TestJunction.Create(link, target);
        var error = Assert.Throws<IOException>(() => StorageLayout.EnsureSafePath(Path.Combine(link, "child")));
        Assert.Equal($"リンクを経由する保存先は使用できません: {link}", error.Message);
    }

    [Fact]
    public void 存在しない保存先は拒否しない()
    {
        using var temp = new TempDirectory();
        Assert.Null(Record.Exception(() => StorageLayout.EnsureSafePath(Path.Combine(temp.Root, "missing", "child"))));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void 移行済みの保全先があればアプリの場所だけで旧配置とみなさない(bool migrated, bool expected)
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(StorageLayout.App(temp.Root));
        if (migrated) Directory.CreateDirectory(Path.Combine(StorageLayout.Root(temp.Root), "SetupData"));
        Assert.Equal(expected, StorageLayout.UsesLegacyStorage(temp.Root));
    }

    [Fact]
    public void 新旧の保全先が並ぶ状態では旧配置のまま起動しSetupと自動移行は何も変えずに止まる()
    {
        using var temp = new TempDirectory();
        var app = StorageLayout.App(temp.Root);
        var nested = Directory.CreateDirectory(Path.Combine(StorageLayout.Root(temp.Root), "SetupData")).FullName;
        var flat = Directory.CreateDirectory(Path.Combine(temp.Root, "Kiriha.SetupData")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(temp.Root, "Kiriha.UserData")).FullName;
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "Update.exe"), "");
        File.WriteAllText(Path.Combine(data, "settings.json"), "current");

        SetupUserDataBackup.Initialize(temp.Root);
        Assert.Equal(data, StorageLayout.Data(temp.Root));
        Assert.False(AutomaticStorageMigration.IsRequired(temp.Root, Path.Combine(app, "current", "Kiriha.exe")));
        Assert.Throws<IOException>(() => SetupUserDataBackup.Prepare(temp.Root));

        Assert.Equal("current", File.ReadAllText(Path.Combine(data, "settings.json")));
        Assert.Empty(Directory.GetFiles(nested));
        Assert.DoesNotContain(Directory.GetFiles(flat), path => path.EndsWith("pending.txt", StringComparison.Ordinal));
        Assert.True(StorageLayout.UsesLegacyStorage(temp.Root));
    }
}
