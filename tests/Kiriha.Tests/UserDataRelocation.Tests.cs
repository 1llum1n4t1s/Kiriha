using System.Diagnostics;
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

        var snapshot = Path.Combine(local, "Kiriha.SetupData", "relocated-user-data");
        Assert.Equal("new", File.ReadAllText(Path.Combine(data, "settings.json")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(snapshot, "settings.json")));
        Assert.Equal("extra", File.ReadAllText(Path.Combine(data, "extra.bin")));
        Assert.False(Directory.Exists(oldData));
        File.Delete(Path.Combine(data, "extra.bin"));
        SetupUserDataBackup.Initialize(local);
        Assert.False(File.Exists(Path.Combine(data, "extra.bin")));
    }

    [Fact]
    public void 保全中の記録を引き継いで確定する()
    {
        using var temporary = new TempDirectory();
        var local = temporary.Root;
        var backup = Path.Combine(local, "Kagayoi", "Kiriha.SetupData");
        var identity = Guid.NewGuid().ToString("N");
        var snapshot = Path.Combine(backup, identity);
        Directory.CreateDirectory(snapshot);
        File.WriteAllText(Path.Combine(snapshot, "license.json"), "license");
        File.WriteAllText(Path.Combine(backup, "pending.txt"), identity);

        SetupUserDataBackup.Initialize(local);

        Assert.Equal("license", File.ReadAllText(Path.Combine(UserDataMigration.GetDataDirectory(local), "license.json")));
        var newBackup = Path.Combine(local, "Kiriha.SetupData");
        Assert.Equal(identity, File.ReadAllText(Path.Combine(newBackup, "last-success.txt")));
        Assert.True(File.Exists(Path.Combine(newBackup, identity, "license.json")));
        Assert.False(File.Exists(Path.Combine(newBackup, "pending.txt")));
    }

    [Fact]
    public void 新旧保全先が両方存在する場合はどちらも保持し停止する()
    {
        using var temporary = new TempDirectory();
        var oldBackup = Path.Combine(temporary.Root, "Kagayoi", "Kiriha.SetupData");
        var newBackup = Path.Combine(temporary.Root, "Kiriha.SetupData");
        Directory.CreateDirectory(oldBackup);
        Directory.CreateDirectory(newBackup);
        File.WriteAllText(Path.Combine(oldBackup, "old.txt"), "old");
        File.WriteAllText(Path.Combine(newBackup, "new.txt"), "new");

        Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temporary.Root));
        Assert.True(File.Exists(Path.Combine(oldBackup, "old.txt")));
        Assert.True(File.Exists(Path.Combine(newBackup, "new.txt")));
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
        var start = new ProcessStartInfo("pwsh.exe") { UseShellExecute = false };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:KIRIHA_TEST_LINK -Target $env:KIRIHA_TEST_TARGET | Out-Null");
        start.Environment["KIRIHA_TEST_LINK"] = Path.Combine(oldData, "linked");
        start.Environment["KIRIHA_TEST_TARGET"] = target;
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);

        Assert.Throws<IOException>(() => SetupUserDataBackup.Initialize(temporary.Root));
        Assert.True(Directory.Exists(Path.Combine(oldData, "linked")));
        Assert.Equal("safe", File.ReadAllText(Path.Combine(target, "untouched.txt")));
        Assert.False(Directory.Exists(UserDataMigration.GetDataDirectory(temporary.Root)));
    }
}
