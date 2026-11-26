using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class UserDataRelocationTests
{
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
}
