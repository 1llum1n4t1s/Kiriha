using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class AutomaticStorageMigrationTests
{
    [Fact]
    public async Task TestStorageNeverStartsRealMigration()
    {
        using var scope = new AppStorageScope();
        Assert.False(await AutomaticStorageMigration.TryStartAsync(CancellationToken.None));
    }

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
