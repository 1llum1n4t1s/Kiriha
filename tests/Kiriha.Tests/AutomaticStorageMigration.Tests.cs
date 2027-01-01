using System.Net;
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
    public void 移行が不要なら清掃の失敗を移行の失敗にしないこと()
    {
        Assert.False(AutomaticStorageMigration.PrepareCache("relative", () => false));
        Assert.Throws<IOException>(() => AutomaticStorageMigration.PrepareCache("relative", () => true));
    }

    [Fact]
    public async Task 取得した内容をそのまま保存する()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Root, "Setup.exe");
        using var content = new ByteArrayContent([1, 2, 3]);
        await AutomaticStorageMigration.SaveDownloadAsync(content, path, CancellationToken.None);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task 空の内容は保存前に拒否する()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Root, "Setup.exe");
        using var content = new ByteArrayContent([]);
        var error = await Assert.ThrowsAsync<IOException>(() => AutomaticStorageMigration.SaveDownloadAsync(content, path, CancellationToken.None));
        Assert.Equal(("移行用Setupのサイズが不正です。", false), (error.Message, File.Exists(path)));
    }

    [Fact]
    public async Task 長さが不明で中身が空なら取得未完了として拒否する()
    {
        using var temp = new TempDirectory();
        using var content = new UnknownLengthContent([]);
        var error = await Assert.ThrowsAsync<IOException>(() => AutomaticStorageMigration.SaveDownloadAsync(content,
            Path.Combine(temp.Root, "Setup.exe"), CancellationToken.None));
        Assert.Equal("移行用Setupの取得が完了していません。", error.Message);
    }

    [Fact]
    public async Task 宣言より多く届いた内容は取得未完了として拒否する()
    {
        using var temp = new TempDirectory();
        using var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentLength = 2;
        var error = await Assert.ThrowsAsync<IOException>(() => AutomaticStorageMigration.SaveDownloadAsync(content,
            Path.Combine(temp.Root, "Setup.exe"), CancellationToken.None));
        Assert.Equal("移行用Setupの取得が完了していません。", error.Message);
    }

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(bytes, 0, bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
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

    [Theory]
    [InlineData("""{"Assets":[{"Version":"1.4.8","Type":"Full"}]}""", false)]
    [InlineData("""{"Assets":[{"Version":"1.4.8","Type":"Full"},{"Version":"1.4.10","Type":"Full"}]}""", true)]
    [InlineData("""{"Assets":[{"Version":"1.4.9","Type":"Delta"},{"Version":"1.4.8","Type":"Full"}]}""", false)]
    [InlineData("""{"Assets":[]}""", false)]
    [InlineData("""{"Other":1}""", false)]
    [InlineData("<html>", false)]
    public void 配信中の最新版が違うと分かったときだけSetupの取得を見送る(string releases, bool expected)
        => Assert.Equal(expected, AutomaticStorageMigration.PublishesOtherVersion(releases, new Version(1, 4, 8, 0)));
}
