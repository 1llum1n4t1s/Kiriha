using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class StorageLayoutTests
{
    [Fact]
    public void 新規保存先は共通の親配下で分離される()
    {
        using var temp = new TempDirectory();
        Assert.Equal(Path.Combine(temp.Root, "Kiriha", "App"), StorageLayout.App(temp.Root));
        Assert.Equal(Path.Combine(temp.Root, "Kiriha", "UserData"), UserDataMigration.GetDataDirectory(temp.Root));
        SetupUserDataBackup.Initialize(temp.Root);
        Assert.True(Directory.Exists(Path.Combine(temp.Root, "Kiriha", "SetupData")));
        Assert.False(Directory.Exists(Path.Combine(temp.Root, "Kiriha.SetupData")));
    }

    [Fact]
    public void 外側データ全体と保全記録を統合しリセット後は再導入しない()
    {
        using var temp = new TempDirectory();
        var data = Path.Combine(temp.Root, "Kiriha.UserData");
        var backup = Path.Combine(temp.Root, "Kiriha.SetupData");
        var identity = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(data, "ml-super-resolution"));
        Directory.CreateDirectory(Path.Combine(backup, identity));
        File.WriteAllText(Path.Combine(data, "settings.json"), "settings");
        File.WriteAllText(Path.Combine(data, "ml-super-resolution", "model.bin"), "model");
        File.WriteAllText(Path.Combine(backup, identity, "license.json"), "license");
        File.WriteAllText(Path.Combine(backup, "pending.txt"), identity);
        SetupUserDataBackup.Initialize(temp.Root);
        Assert.False(Directory.Exists(data));
        Assert.False(Directory.Exists(backup));
        var nested = StorageLayout.Data(temp.Root);
        Assert.Equal("settings", File.ReadAllText(Path.Combine(nested, "settings.json")));
        Assert.Equal("model", File.ReadAllText(Path.Combine(nested, "ml-super-resolution", "model.bin")));
        Assert.Equal("license", File.ReadAllText(Path.Combine(nested, "license.json")));
        File.Delete(Path.Combine(nested, "license.json"));
        SetupUserDataBackup.Initialize(temp.Root);
        Assert.False(File.Exists(Path.Combine(nested, "license.json")));
    }

    [Fact]
    public void 外側データの衝突を全体保全し不足分だけを補完する()
    {
        using var temp = new TempDirectory();
        var old = Path.Combine(temp.Root, "Kiriha.UserData");
        var data = StorageLayout.Data(temp.Root);
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(old, "settings.json"), "old");
        File.WriteAllText(Path.Combine(old, "model.bin"), "model");
        File.WriteAllText(Path.Combine(data, "settings.json"), "new");
        SetupUserDataBackup.Initialize(temp.Root);
        Assert.Equal("new", File.ReadAllText(Path.Combine(data, "settings.json")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(StorageLayout.Backup(temp.Root), "relocated-flat-user-data", "settings.json")));
        Assert.Equal("model", File.ReadAllText(Path.Combine(data, "model.bin")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("flat")]
    [InlineData("kagayoi")]
    public void 外側の現行データを古いKagayoiデータより優先して保全記録も引き継ぐ(string? backupSource)
    {
        using var temp = new TempDirectory();
        var old = Path.Combine(temp.Root, "Kagayoi", "Kiriha");
        var flat = Path.Combine(temp.Root, "Kiriha.UserData");
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(flat);
        File.WriteAllText(Path.Combine(old, "settings.json"), "stale");
        File.WriteAllText(Path.Combine(old, "old-only.bin"), "rescued");
        File.WriteAllText(Path.Combine(flat, "settings.json"), "current");
        var identity = Guid.NewGuid().ToString("N");
        if (backupSource is not null)
        {
            var backup = backupSource == "flat" ? Path.Combine(temp.Root, "Kiriha.SetupData")
                : Path.Combine(temp.Root, "Kagayoi", "Kiriha.SetupData");
            Directory.CreateDirectory(Path.Combine(backup, identity));
            File.WriteAllText(Path.Combine(backup, identity, "license.json"), "license");
            File.WriteAllText(Path.Combine(backup, "pending.txt"), identity);
        }

        SetupUserDataBackup.Initialize(temp.Root);
        SetupUserDataBackup.Initialize(temp.Root);

        var data = StorageLayout.Data(temp.Root);
        Assert.Equal("current", File.ReadAllText(Path.Combine(data, "settings.json")));
        Assert.Equal("rescued", File.ReadAllText(Path.Combine(data, "old-only.bin")));
        Assert.Equal("stale", File.ReadAllText(Path.Combine(StorageLayout.Backup(temp.Root), "relocated-user-data", "settings.json")));
        Assert.False(Directory.Exists(old));
        Assert.False(Directory.Exists(flat));
        if (backupSource is not null)
        {
            Assert.Equal("license", File.ReadAllText(Path.Combine(data, "license.json")));
            Assert.Equal(identity, File.ReadAllText(Path.Combine(StorageLayout.Backup(temp.Root), "last-success.txt")));
        }
    }

    [Theory]
    [InlineData("flat", "kagayoi")]
    [InlineData("flat", "nested")]
    [InlineData("kagayoi", "nested")]
    public void 複数の保全先があればユーザーデータも保全先も動かさず停止する(string first, string second)
    {
        using var temp = new TempDirectory();
        var old = Path.Combine(temp.Root, "Kagayoi", "Kiriha");
        var flat = Path.Combine(temp.Root, "Kiriha.UserData");
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(flat);
        File.WriteAllText(Path.Combine(old, "settings.json"), "stale");
        File.WriteAllText(Path.Combine(flat, "settings.json"), "current");
        string Backup(string name) => name switch
        {
            "flat" => Path.Combine(temp.Root, "Kiriha.SetupData"),
            "kagayoi" => Path.Combine(temp.Root, "Kagayoi", "Kiriha.SetupData"),
            _ => StorageLayout.Backup(temp.Root)
        };
        foreach (var name in new[] { first, second })
        {
            Directory.CreateDirectory(Backup(name));
            File.WriteAllText(Path.Combine(Backup(name), "keep.txt"), name);
        }

        Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temp.Root));

        Assert.Equal("stale", File.ReadAllText(Path.Combine(old, "settings.json")));
        Assert.Equal("current", File.ReadAllText(Path.Combine(flat, "settings.json")));
        Assert.False(Directory.Exists(StorageLayout.Data(temp.Root)));
        foreach (var name in new[] { first, second })
            Assert.Equal(name, File.ReadAllText(Path.Combine(Backup(name), "keep.txt")));
    }

    [Fact]
    public void 旧インストールはSetup確認まで外側保存先を維持する()
    {
        using var temp = new TempDirectory();
        var root = StorageLayout.Root(temp.Root);
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Update.exe"), "updater");
        File.WriteAllText(Path.Combine(root, "settings.json"), "settings");
        SetupUserDataBackup.Initialize(temp.Root);
        Assert.Equal(Path.Combine(temp.Root, "Kiriha.UserData"), StorageLayout.Data(temp.Root));
        StorageLayout.RelocateInstall(temp.Root);
        Assert.True(File.Exists(Path.Combine(StorageLayout.App(temp.Root), "Update.exe")));
        Assert.True(StorageLayout.UsesLegacyStorage(temp.Root));
        StorageLayout.ConfirmInstall(temp.Root);
        SetupUserDataBackup.Commit(temp.Root);
        Assert.Equal("settings", File.ReadAllText(Path.Combine(StorageLayout.Data(temp.Root), "settings.json")));
        Assert.False(Directory.Exists(Path.Combine(temp.Root, "Kiriha.UserData")));
        Assert.False(Directory.Exists(Path.Combine(temp.Root, "Kiriha.SetupData")));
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

    [Fact]
    public void 退避直後の中断でも旧状態を保全してセットアップ完了時に引き継ぐ()
    {
        using var temp = new TempDirectory();
        var staging = StorageLayout.Staging(temp.Root);
        Directory.CreateDirectory(Path.Combine(staging, "logs"));
        File.WriteAllText(Path.Combine(staging, "settings.json"), "settings");
        File.WriteAllText(Path.Combine(staging, "license.json"), "license");
        File.WriteAllText(Path.Combine(staging, "logs", "diagnostic.log"), "log");
        Assert.False(Directory.Exists(Path.Combine(temp.Root, "Kiriha.UserData")));

        SetupUserDataBackup.Prepare(temp.Root);
        StorageLayout.RelocateInstall(temp.Root);
        StorageLayout.ConfirmInstall(temp.Root);
        SetupUserDataBackup.Commit(temp.Root);

        var data = StorageLayout.Data(temp.Root);
        Assert.Equal("settings", File.ReadAllText(Path.Combine(data, "settings.json")));
        Assert.Equal("license", File.ReadAllText(Path.Combine(data, "license.json")));
        Assert.Equal("log", File.ReadAllText(Path.Combine(data, "logs", "diagnostic.log")));
        Assert.False(Directory.Exists(staging));
        Assert.False(File.Exists(Path.Combine(StorageLayout.Backup(temp.Root), "pending.txt")));
    }

    [Fact]
    public void 旧インストールに新保存先があれば移動せず停止する()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(StorageLayout.Root(temp.Root), "UserData"));
        File.WriteAllText(Path.Combine(StorageLayout.Root(temp.Root), "Update.exe"), "updater");
        Assert.Throws<IOException>(() => StorageLayout.RelocateInstall(temp.Root));
        Assert.True(File.Exists(Path.Combine(StorageLayout.Root(temp.Root), "Update.exe")));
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
    public void 外側と統合後の保全先が両方ある場合は保持して停止する()
    {
        using var temp = new TempDirectory();
        var old = Path.Combine(temp.Root, "Kiriha.SetupData");
        var nested = StorageLayout.Backup(temp.Root);
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(old, "old.txt"), "old");
        File.WriteAllText(Path.Combine(nested, "new.txt"), "new");
        Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temp.Root));
        Assert.True(File.Exists(Path.Combine(old, "old.txt")));
        Assert.True(File.Exists(Path.Combine(nested, "new.txt")));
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
        var start = new System.Diagnostics.ProcessStartInfo("pwsh.exe") { UseShellExecute = false };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:KIRIHA_TEST_LINK -Target $env:KIRIHA_TEST_TARGET | Out-Null" }) start.ArgumentList.Add(arg);
        start.Environment["KIRIHA_TEST_LINK"] = Path.Combine(StorageLayout.Root(temp.Root), "linked");
        start.Environment["KIRIHA_TEST_TARGET"] = neighbor;
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        Assert.Throws<IOException>(() => StorageLayout.RelocateInstall(temp.Root));
        Assert.Equal("safe", File.ReadAllText(Path.Combine(neighbor, "safe.txt")));
        Assert.True(File.Exists(Path.Combine(StorageLayout.Root(temp.Root), "Update.exe")));
        Assert.False(Directory.Exists(StorageLayout.App(temp.Root)));
    }

    [Fact]
    public void Setup引数は正規化した保存先を必ず一度渡す()
    {
        using var temp = new TempDirectory();
        var root = InstallArguments.ParseInstallRoot([], temp.Root);
        Assert.Equal(StorageLayout.App(temp.Root), root);
        Assert.Equal(root, InstallArguments.ParseInstallRoot(["-t", StorageLayout.Root(temp.Root)], temp.Root));
        Assert.Equal(["--silent", "--installto", root, "--"], InstallArguments.PayloadArguments(["--silent", "-t", root, "--"], root));
        Assert.Throws<ArgumentException>(() => InstallArguments.ParseInstallRoot(["-t", root, "--installto", root], temp.Root));
        Assert.Throws<IOException>(() => InstallArguments.ParseInstallRoot(["--installto", StorageLayout.Data(temp.Root)], temp.Root));
        Assert.Throws<IOException>(() => InstallArguments.ParseInstallRoot(["--installto", StorageLayout.Backup(temp.Root)], temp.Root));
        Assert.Throws<IOException>(() => InstallArguments.ParseInstallRoot(["--installto", StorageLayout.Staging(temp.Root)], temp.Root));
        Assert.Throws<ArgumentException>(() => InstallArguments.ParseInstallRoot(["--", "folder"], temp.Root));
    }
}
