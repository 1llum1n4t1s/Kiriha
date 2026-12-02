using Kiriha.Services;
using Microsoft.Win32;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class InstallRegistrationMigrationTests
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Kiriha";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    [Fact]
    public void 新しい削除先の確認後に既存の自動起動とシェル登録を移す()
    {
        using var scope = new AppStorageScope();
        using var registry = Registry.CurrentUser.CreateSubKey(AppStoragePaths.RegistryPath(""));
        var legacy = Path.Combine(scope.Directory, "Kiriha");
        var install = Path.Combine(legacy, "App");
        Register(registry, install);
        var before = $"\"{Path.Combine(legacy, "current", "Kiriha.exe")}\"";
        var after = $"\"{Path.Combine(install, "current", "Kiriha.exe")}\"";
        using (var run = registry.CreateSubKey(RunKey))
        {
            run.SetValue("Kiriha", before);
            run.SetValue("Other", "unchanged");
        }
        foreach (var shellClass in new[] { "Directory", @"Directory\Background", "Drive" })
        {
            using var verb = registry.CreateSubKey($@"Software\Classes\{shellClass}\shell\Kiriha");
            verb.SetValue("Icon", before);
            using var command = verb.CreateSubKey("command");
            command.SetValue(null, before + " \"%V\"");
        }

        InstallRegistrationMigration.VerifyAndRepair(install, legacy, registry);
        InstallRegistrationMigration.VerifyAndRepair(install, legacy, registry);

        using var result = registry.OpenSubKey(RunKey)!;
        Assert.Equal(after, result.GetValue("Kiriha"));
        Assert.Equal("unchanged", result.GetValue("Other"));
        foreach (var shellClass in new[] { "Directory", @"Directory\Background", "Drive" })
        {
            using var verb = registry.OpenSubKey($@"Software\Classes\{shellClass}\shell\Kiriha")!;
            using var command = verb.OpenSubKey("command")!;
            Assert.Equal(after, verb.GetValue("Icon"));
            Assert.Equal(after + " \"%V\"", command.GetValue(null));
        }
    }

    [Theory]
    [InlineData("InstallLocation")]
    [InlineData("UninstallString")]
    [InlineData("QuietUninstallString")]
    public void 終了コードが成功でも旧インストール登録が残れば起動登録を変更しない(string staleValue)
    {
        using var scope = new AppStorageScope();
        using var registry = Registry.CurrentUser.CreateSubKey(AppStoragePaths.RegistryPath(""));
        var legacy = Path.Combine(scope.Directory, "Kiriha");
        var install = Path.Combine(legacy, "App");
        Register(registry, install);
        using (var uninstall = registry.OpenSubKey(UninstallKey, writable: true)!) uninstall.SetValue(staleValue, legacy);
        using (var run = registry.CreateSubKey(RunKey)) run.SetValue("Kiriha", "original");

        Assert.Throws<IOException>(() => InstallRegistrationMigration.VerifyAndRepair(install, legacy, registry));

        using var result = registry.OpenSubKey(RunKey)!;
        Assert.Equal("original", result.GetValue("Kiriha"));
    }

    [Fact]
    public void 未登録の機能を有効化せず別の起動先も上書きしない()
    {
        using var scope = new AppStorageScope();
        using var registry = Registry.CurrentUser.CreateSubKey(AppStoragePaths.RegistryPath(""));
        var legacy = Path.Combine(scope.Directory, "Kiriha");
        var install = Path.Combine(legacy, "App");
        Register(registry, install);
        using (var run = registry.CreateSubKey(RunKey)) run.SetValue("Kiriha", "other-command");

        InstallRegistrationMigration.VerifyAndRepair(install, legacy, registry);

        using var result = registry.OpenSubKey(RunKey)!;
        Assert.Equal("other-command", result.GetValue("Kiriha"));
        Assert.Null(registry.OpenSubKey(@"Software\Classes\Directory\shell\Kiriha"));
    }

    [Theory]
    [InlineData("relative", @"C:\Kiriha.Tests\Legacy")]
    [InlineData(@"C:\Kiriha.Tests\Install", "relative")]
    public void 相対パスは確認せず拒否する(string install, string legacy)
    {
        using var scope = new AppStorageScope();
        using var registry = Registry.CurrentUser.CreateSubKey(AppStoragePaths.RegistryPath(""));

        var error = Assert.Throws<ArgumentException>(() => InstallRegistrationMigration.VerifyAndRepair(install, legacy, registry));

        Assert.Equal("インストール先の確認には絶対パスが必要です。", error.Message);
    }

    [Fact]
    public void 削除先の登録が無ければ起動登録を変更しない()
    {
        using var scope = new AppStorageScope();
        using var registry = Registry.CurrentUser.CreateSubKey(AppStoragePaths.RegistryPath(""));
        var legacy = Path.Combine(scope.Directory, "Kiriha");
        using (var run = registry.CreateSubKey(RunKey)) run.SetValue("Kiriha", "original");

        var error = Assert.Throws<IOException>(() => InstallRegistrationMigration.VerifyAndRepair(Path.Combine(legacy, "App"), legacy, registry));

        using var result = registry.OpenSubKey(RunKey)!;
        Assert.Equal(("新しいインストール先の登録を確認できません。データは従来の保存先に保持しています。セットアップを再実行してください。", "original"),
            (error.Message, result.GetValue("Kiriha")));
    }

    [Fact]
    public void 引用符の無い旧自動起動も新しい起動先へ移す()
    {
        using var scope = new AppStorageScope();
        using var registry = Registry.CurrentUser.CreateSubKey(AppStoragePaths.RegistryPath(""));
        var legacy = Path.Combine(scope.Directory, "Kiriha");
        var install = Path.Combine(legacy, "App");
        Register(registry, install);
        using (var run = registry.CreateSubKey(RunKey)) run.SetValue("Kiriha", Path.Combine(legacy, "current", "Kiriha.exe"));

        InstallRegistrationMigration.VerifyAndRepair(install, legacy, registry);

        using var result = registry.OpenSubKey(RunKey)!;
        Assert.Equal($"\"{Path.Combine(install, "current", "Kiriha.exe")}\"", result.GetValue("Kiriha"));
    }

    [Fact]
    public void 末尾の区切りと大文字小文字が違っても登録を確認して移す()
    {
        using var scope = new AppStorageScope();
        using var registry = Registry.CurrentUser.CreateSubKey(AppStoragePaths.RegistryPath(""));
        var legacy = Path.Combine(scope.Directory, "Kiriha");
        var install = Path.Combine(legacy, "App");
        Register(registry, install);
        using (var run = registry.CreateSubKey(RunKey)) run.SetValue("Kiriha", $"\"{Path.Combine(legacy, "current", "Kiriha.exe")}\"");

        InstallRegistrationMigration.VerifyAndRepair(install.ToUpperInvariant() + @"\", legacy + @"\", registry);

        using var result = registry.OpenSubKey(RunKey)!;
        Assert.Equal($"\"{Path.Combine(install.ToUpperInvariant(), "current", "Kiriha.exe")}\"", result.GetValue("Kiriha"));
    }

    private static void Register(RegistryKey registry, string install)
    {
        using var key = registry.CreateSubKey(UninstallKey);
        var updater = Path.Combine(install, "Update.exe");
        key.SetValue("InstallLocation", install);
        key.SetValue("UninstallString", $"\"{updater}\" --uninstall");
        key.SetValue("QuietUninstallString", $"\"{updater}\" --uninstall --silent");
    }
}
