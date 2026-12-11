using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// <see cref="SetupUserDataBackup"/> の公開入口（Initialize / Prepare / Commit）から、
/// 保全先の採用・旧データの移動・保全記録の読み取りを確かめる。すべて一時ディレクトリの中で行う。
/// </summary>
public sealed class SetupUserDataBackupTests
{
    private static string Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>旧インストール（Update.exe が親直下にある配置）を作り、保存先を旧形式にする。</summary>
    private static void CreateLegacyInstall(string local) => Write(Path.Combine(StorageLayout.Root(local), "Update.exe"), "updater");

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
        File.WriteAllText(Path.Combine(backup, identity, "folder-views.json"), "sample");
        File.WriteAllText(Path.Combine(backup, "pending.txt"), identity);
        SetupUserDataBackup.Initialize(temp.Root);
        Assert.False(Directory.Exists(data));
        Assert.False(Directory.Exists(backup));
        var nested = StorageLayout.Data(temp.Root);
        Assert.Equal("settings", File.ReadAllText(Path.Combine(nested, "settings.json")));
        Assert.Equal("model", File.ReadAllText(Path.Combine(nested, "ml-super-resolution", "model.bin")));
        Assert.Equal("sample", File.ReadAllText(Path.Combine(nested, "folder-views.json")));
        File.Delete(Path.Combine(nested, "folder-views.json"));
        SetupUserDataBackup.Initialize(temp.Root);
        Assert.False(File.Exists(Path.Combine(nested, "folder-views.json")));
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
            File.WriteAllText(Path.Combine(backup, identity, "folder-views.json"), "sample");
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
            Assert.Equal("sample", File.ReadAllText(Path.Combine(data, "folder-views.json")));
            Assert.Equal(identity, File.ReadAllText(Path.Combine(StorageLayout.Backup(temp.Root), "last-success.txt")));
            Assert.True(File.Exists(Path.Combine(StorageLayout.Backup(temp.Root), identity, "folder-views.json")));
            Assert.False(File.Exists(Path.Combine(StorageLayout.Backup(temp.Root), "pending.txt")));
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
    public void 退避直後の中断でも旧状態を保全してセットアップ完了時に引き継ぐ()
    {
        using var temp = new TempDirectory();
        var staging = StorageLayout.Staging(temp.Root);
        Directory.CreateDirectory(Path.Combine(staging, "logs"));
        File.WriteAllText(Path.Combine(staging, "settings.json"), "settings");
        File.WriteAllText(Path.Combine(staging, "folder-views.json"), "sample");
        File.WriteAllText(Path.Combine(staging, "logs", "diagnostic.log"), "log");
        Assert.False(Directory.Exists(Path.Combine(temp.Root, "Kiriha.UserData")));

        SetupUserDataBackup.Prepare(temp.Root);
        StorageLayout.RelocateInstall(temp.Root);
        StorageLayout.ConfirmInstall(temp.Root);
        SetupUserDataBackup.Commit(temp.Root);

        var data = StorageLayout.Data(temp.Root);
        Assert.Equal("settings", File.ReadAllText(Path.Combine(data, "settings.json")));
        Assert.Equal("sample", File.ReadAllText(Path.Combine(data, "folder-views.json")));
        Assert.Equal("log", File.ReadAllText(Path.Combine(data, "logs", "diagnostic.log")));
        Assert.False(Directory.Exists(staging));
        Assert.False(File.Exists(Path.Combine(StorageLayout.Backup(temp.Root), "pending.txt")));
    }

    [Fact]
    public void 旧保存先と保全記録を移しリセット後に復元しない()
    {
        using var temporary = new TempDirectory();
        var local = temporary.Root;
        var oldData = Path.Combine(local, "Kagayoi", "Kiriha");
        var oldBackup = Path.Combine(local, "Kagayoi", "Kiriha.SetupData");
        Directory.CreateDirectory(Path.Combine(oldData, "ml-super-resolution"));
        Directory.CreateDirectory(oldBackup);
        File.WriteAllText(Path.Combine(oldData, "settings.json"), "current");
        File.WriteAllText(Path.Combine(oldData, "ml-super-resolution", "model.bin"), "model");
        File.WriteAllText(Path.Combine(oldBackup, "legacy-migration-complete.txt"), "1");
        var legacy = Path.Combine(local, "Kiriha");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "settings.json"), "stale");

        SetupUserDataBackup.Initialize(local);

        var data = UserDataMigration.GetDataDirectory(local);
        Assert.Equal("current", File.ReadAllText(Path.Combine(data, "settings.json")));
        Assert.Equal("model", File.ReadAllText(Path.Combine(data, "ml-super-resolution", "model.bin")));
        Assert.False(Directory.Exists(Path.Combine(local, "Kagayoi")));
        File.Delete(Path.Combine(data, "settings.json"));
        Directory.CreateDirectory(Path.Combine(local, "Kagayoi")); // 移行直後の中断を模擬する。
        SetupUserDataBackup.Initialize(local);
        Assert.False(File.Exists(Path.Combine(data, "settings.json")));
        Assert.False(Directory.Exists(Path.Combine(local, "Kagayoi")));
    }

    [Fact]
    public void 移行先との衝突を保全し不足ファイルを移し再復元しない()
    {
        using var temporary = new TempDirectory();
        var local = temporary.Root;
        var oldData = Path.Combine(local, "Kagayoi", "Kiriha");
        var data = UserDataMigration.GetDataDirectory(local);
        Directory.CreateDirectory(oldData);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(oldData, "settings.json"), "old");
        File.WriteAllText(Path.Combine(oldData, "extra.bin"), "extra");
        File.WriteAllText(Path.Combine(data, "settings.json"), "new");

        SetupUserDataBackup.Initialize(local);

        var snapshot = Path.Combine(StorageLayout.Backup(local), "relocated-user-data");
        Assert.Equal("new", File.ReadAllText(Path.Combine(data, "settings.json")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(snapshot, "settings.json")));
        Assert.Equal("extra", File.ReadAllText(Path.Combine(data, "extra.bin")));
        Assert.False(Directory.Exists(oldData));
        File.Delete(Path.Combine(data, "extra.bin"));
        SetupUserDataBackup.Initialize(local);
        Assert.False(File.Exists(Path.Combine(data, "extra.bin")));
    }

    [Fact]
    public void 旧データの子リンクは移動せず停止する()
    {
        using var temporary = new TempDirectory();
        var oldData = Path.Combine(temporary.Root, "Kagayoi", "Kiriha");
        var target = Path.Combine(temporary.Root, "link-target");
        Directory.CreateDirectory(oldData);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "untouched.txt"), "safe");
        TestJunction.Create(Path.Combine(oldData, "linked"), target);

        Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temporary.Root));
        Assert.True(Directory.Exists(Path.Combine(oldData, "linked")));
        Assert.Equal("safe", File.ReadAllText(Path.Combine(target, "untouched.txt")));
        Assert.False(Directory.Exists(UserDataMigration.GetDataDirectory(temporary.Root)));
    }

    // ---- 保全記録の読み取り（ReadMarker） ----

    [Theory]
    [InlineData("abc")]
    [InlineData("gggggggggggggggggggggggggggggggg")]
    public void 保全の記録がGUIDでなければ停止する(string content)
    {
        using var temp = new TempDirectory();
        Write(Path.Combine(StorageLayout.Backup(temp.Root), "pending.txt"), content);

        var error = Assert.Throws<IOException>(() => SetupUserDataBackup.Commit(temp.Root));

        Assert.Equal("セットアップ保全の記録が不正です。", error.Message);
    }

    [Fact]
    public void 保全の記録がフォルダーなら停止する()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(StorageLayout.Backup(temp.Root), "pending.txt"));

        var error = Assert.Throws<IOException>(() => SetupUserDataBackup.Commit(temp.Root));

        Assert.Equal("セットアップ保全の記録がファイルではありません。", error.Message);
    }

    [Fact]
    public void 保全の記録が指すスナップショットが無ければ停止する()
    {
        using var temp = new TempDirectory();
        Write(Path.Combine(StorageLayout.Backup(temp.Root), "pending.txt"), Guid.NewGuid().ToString("N"));

        var error = Assert.Throws<IOException>(() => SetupUserDataBackup.Commit(temp.Root));

        Assert.Equal("セットアップ保全データが見つかりません。", error.Message);
    }

    // ---- 保全先の採用（AdoptBackupRoot） ----

    [Fact]
    public void 保全先がファイルなら停止する()
    {
        using var temp = new TempDirectory();
        Write(Path.Combine(temp.Root, "Kiriha.SetupData"), "file");

        var error = Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temp.Root));

        Assert.Equal("セットアップ保全先がフォルダーではありません。", error.Message);
    }

    [Fact]
    public void 保全先の中にリンクがあれば移動せず停止する()
    {
        using var temp = new TempDirectory();
        var flat = Path.Combine(temp.Root, "Kiriha.SetupData");
        Write(Path.Combine(flat, "keep.txt"), "keep");
        Write(Path.Combine(temp.Root, "target", "untouched.txt"), "safe");
        var link = Path.Combine(flat, "linked");
        TestJunction.Create(link, Path.Combine(temp.Root, "target"));

        var error = Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temp.Root));

        Assert.Equal(($"リンクを経由する保存先はセットアップ保全に使用できません: {link}", "keep"),
            (error.Message, File.ReadAllText(Path.Combine(flat, "keep.txt"))));
    }

    // ---- 旧データの移動（RelocateStorage） ----

    [Fact]
    public void 旧形式のインストールでは旧保全先を外側の保全先へ移す()
    {
        using var temp = new TempDirectory();
        CreateLegacyInstall(temp.Root);
        Write(Path.Combine(temp.Root, "Kagayoi", "Kiriha.SetupData", "keep.txt"), "keep");

        SetupUserDataBackup.Initialize(temp.Root);

        Assert.Equal(("keep", false), (File.ReadAllText(Path.Combine(temp.Root, "Kiriha.SetupData", "keep.txt")),
            Directory.Exists(Path.Combine(temp.Root, "Kagayoi", "Kiriha.SetupData"))));
    }

    [Fact]
    public void 旧形式のインストールで旧保全先がファイルなら停止する()
    {
        using var temp = new TempDirectory();
        CreateLegacyInstall(temp.Root);
        Write(Path.Combine(temp.Root, "Kagayoi", "Kiriha.SetupData"), "file");

        var error = Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temp.Root));

        Assert.Equal("旧セットアップ保全先がフォルダーではありません。", error.Message);
    }

    [Fact]
    public void 旧形式のインストールで旧保全先と新保全先が両方あれば動かさず停止する()
    {
        using var temp = new TempDirectory();
        CreateLegacyInstall(temp.Root);
        Write(Path.Combine(temp.Root, "Kagayoi", "Kiriha.SetupData", "old.txt"), "old");
        Write(Path.Combine(temp.Root, "Kiriha.SetupData", "new.txt"), "new");

        var error = Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temp.Root));

        Assert.Equal(("旧・新両方にセットアップ保全先があります。両方のデータを確認してください。", "old", "new"),
            (error.Message, File.ReadAllText(Path.Combine(temp.Root, "Kagayoi", "Kiriha.SetupData", "old.txt")),
                File.ReadAllText(Path.Combine(temp.Root, "Kiriha.SetupData", "new.txt"))));
    }

    [Theory]
    [InlineData(@"Kagayoi\Kiriha")]
    [InlineData("Kiriha.UserData")]
    public void 旧ユーザーデータの保存先がファイルなら停止する(string oldData)
    {
        using var temp = new TempDirectory();
        Write(Path.Combine(temp.Root, oldData), "file");

        var error = Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temp.Root));

        Assert.Equal("旧ユーザーデータの保存先がフォルダーではありません。", error.Message);
    }

    [Fact]
    public void 旧データと移行中の保全データが両方あれば動かさず停止する()
    {
        using var temp = new TempDirectory();
        Write(Path.Combine(temp.Root, "Kagayoi", "Kiriha", "settings.json"), "old");
        Write(Path.Combine(StorageLayout.Data(temp.Root), "settings.json"), "new");
        Write(Path.Combine(StorageLayout.Backup(temp.Root), "relocated-user-data", "settings.json"), "snapshot");

        var error = Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temp.Root));

        Assert.Equal(("移行元と移行中の保全データが両方あります。両方のデータを確認してください。", "old"),
            (error.Message, File.ReadAllText(Path.Combine(temp.Root, "Kagayoi", "Kiriha", "settings.json"))));
    }

    [Fact]
    public void 移行中の保全データがファイルなら停止する()
    {
        using var temp = new TempDirectory();
        Write(Path.Combine(StorageLayout.Backup(temp.Root), "relocated-user-data"), "file");

        var error = Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temp.Root));

        Assert.Equal("移行中の保全データがフォルダーではありません。", error.Message);
    }

    [Fact]
    public void 移動の途中で中断した保全データは次回に不足分だけを補い完了を記録する()
    {
        using var temp = new TempDirectory();
        var data = StorageLayout.Data(temp.Root);
        var backup = StorageLayout.Backup(temp.Root);
        Write(Path.Combine(backup, "relocated-user-data", "settings.json"), "snapshot");
        Write(Path.Combine(backup, "relocated-user-data", "extra.bin"), "extra");
        Write(Path.Combine(data, "settings.json"), "new");

        SetupUserDataBackup.Initialize(temp.Root);

        Assert.Equal("new|extra|1", string.Join("|", File.ReadAllText(Path.Combine(data, "settings.json")),
            File.ReadAllText(Path.Combine(data, "extra.bin")), File.ReadAllText(Path.Combine(backup, "kagayoi-data-relocated.txt"))));
    }

    [Fact]
    public void 旧親フォルダーに他のデータがあれば削除せず残す()
    {
        using var temp = new TempDirectory();
        Write(Path.Combine(temp.Root, "Kagayoi", "Kiriha", "settings.json"), "settings");
        Write(Path.Combine(temp.Root, "Kagayoi", "Other", "keep.txt"), "keep");

        SetupUserDataBackup.Initialize(temp.Root);

        Assert.Equal("keep", File.ReadAllText(Path.Combine(temp.Root, "Kagayoi", "Other", "keep.txt")));
    }
}
