using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class AutomaticStorageMigrationTests
{
    [Fact]
    public void OnlyDefaultInstalledLayoutsNeedMigration()
    {
        using var temp = new TempDirectory();
        var legacy = StorageLayout.Root(temp.Root);
        Directory.CreateDirectory(Path.Combine(legacy, "current"));
        File.WriteAllText(Path.Combine(legacy, "Update.exe"), "updater");
        var oldExe = Path.Combine(legacy, "current", "Kiriha.exe");
        Assert.True(AutomaticStorageMigration.IsRequired(temp.Root, oldExe));
        Assert.False(AutomaticStorageMigration.IsRequired(temp.Root, Path.Combine(temp.Root, "portable", "Kiriha.exe")));
        StorageLayout.RelocateInstall(temp.Root);
        var movedExe = Path.Combine(StorageLayout.App(temp.Root), "current", "Kiriha.exe");
        Assert.True(AutomaticStorageMigration.IsRequired(temp.Root, movedExe));
        StorageLayout.ConfirmInstall(temp.Root);
        Assert.False(AutomaticStorageMigration.IsRequired(temp.Root, movedExe));
    }

    [Fact]
    public async Task TestStorageNeverStartsRealMigration()
    {
        using var scope = new AppStorageScope();
        Assert.False(await AutomaticStorageMigration.TryStartAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(Architecture.X64, "Kiriha-win-Setup.exe")]
    [InlineData(Architecture.Arm64, "Kiriha-win-arm64-Setup.exe")]
    public void UsesCanonicalInstallerForProcessArchitecture(Architecture architecture, string file)
        => Assert.Equal("https://kiriha.kagayoi.com/" + file, AutomaticStorageMigration.SetupUri(architecture).AbsoluteUri);

    [Fact]
    public void UnsignedInstallerCannotBeExecuted()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Root, "Setup.exe");
        File.WriteAllText(path, "not a signed installer");
        Assert.Throws<IOException>(() => SignedMigrationSetup.Verify(path, new Version(1, 1, 21), Architecture.X64));
    }

    [Fact]
    public async Task IncompleteDownloadIsRejected()
    {
        using var temp = new TempDirectory();
        using var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentLength = 10;
        await Assert.ThrowsAsync<IOException>(() => AutomaticStorageMigration.SaveDownloadAsync(content,
            Path.Combine(temp.Root, "Setup.exe"), CancellationToken.None));
    }

    [Fact]
    public async Task DownloadCannotOverwriteExistingFile()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Root, "Setup.exe");
        File.WriteAllText(path, "existing");
        using var content = new ByteArrayContent([1, 2, 3]);
        await Assert.ThrowsAsync<IOException>(() => AutomaticStorageMigration.SaveDownloadAsync(content, path, CancellationToken.None));
        Assert.Equal("existing", File.ReadAllText(path));
    }

    [Fact]
    public async Task OversizedDownloadIsRejectedBeforeCreatingFile()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Root, "Setup.exe");
        using var content = new ByteArrayContent([1]);
        content.Headers.ContentLength = 256L * 1024 * 1024 + 1;
        await Assert.ThrowsAsync<IOException>(() => AutomaticStorageMigration.SaveDownloadAsync(content, path, CancellationToken.None));
        Assert.False(File.Exists(path));
    }
}
