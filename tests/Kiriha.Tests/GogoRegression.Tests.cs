using System.Globalization;
using System.Text;
using System.Text.Json;
using Kiriha.Models;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class PersistenceRegressionTests
{
    [Fact]
    public void 明示nullの設定コレクションを空へ正規化すること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(
            scope.SettingsPath,
            """{"PinnedPaths":null,"OpenTabPaths":null,"Bookmarks":null}""");

        var settings = SettingsService.Load();

        Assert.Empty(settings.PinnedPaths);
        Assert.Empty(settings.OpenTabPaths);
        Assert.Empty(settings.Bookmarks);
    }

    [Theory]
    [InlineData("{ 壊れた license JSON")]
    [InlineData("null")]
    public void 壊れたライセンス本体を退避してバックアップから復旧すること(string broken)
    {
        using var scope = new AppStorageScope();
        var statePath = Path.Combine(scope.Directory, "license.json");
        File.WriteAllText(statePath, broken);
        File.WriteAllText(
            statePath + ".bak",
            """{"Key":"recoverable-key","MaxSeenUtc":"2026-01-01T00:00:00.0000000Z"}""");

        LicenseService.Initialize();

        var preserved = Assert.Single(Directory.GetFiles(scope.Directory, "license-*.corrupt.json"));
        Assert.Equal(broken, File.ReadAllText(preserved));
        var restored = JsonSerializer.Deserialize(
            File.ReadAllText(statePath), LicenseJsonContext.Default.PersistedLicense);
        Assert.NotNull(restored);
        Assert.Equal("recoverable-key", restored!.Key);
    }

    [Fact]
    public void ライセンス保存失敗時は候補キーを現在状態へ確定しないこと()
    {
        using var scope = new AppStorageScope();
        LicenseService.Initialize();
        var statePath = Path.Combine(scope.Directory, "license.json");
        File.Delete(statePath);
        Directory.CreateDirectory(statePath);
        var before = LicenseService.PersistedKeyForTests;

        var saved = LicenseService.PersistVerifiedActivation("verified-test-key", DateTime.UtcNow);

        Assert.False(saved);
        Assert.Equal(before, LicenseService.PersistedKeyForTests);
    }

}

public sealed class ActivationPipeRegressionTests
{
    [Fact]
    public async Task 起動通知のCRLF行を上限内で読めること()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("C:\\work\r\n"));
        using var reader = new StreamReader(stream);

        var line = await Program.ReadActivationLineAsync(reader, 32, CancellationToken.None);

        Assert.Equal(@"C:\work", line);
    }

    [Fact]
    public async Task 起動通知の一行が上限を超えたら拒否すること()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("1234\n"));
        using var reader = new StreamReader(stream);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Program.ReadActivationLineAsync(reader, 3, CancellationToken.None));
    }
}

public sealed class PresentationRegressionTests
{
    [Fact]
    public void シェルパスは実在確認なしで正規化できること()
    {
        var result = WindowsPathIdentity.TryNormalizeShellPath(@"\\offline.invalid\share\", out var normalized);

        Assert.True(result);
        Assert.Equal(@"\\offline.invalid\share", normalized);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public void 日時表示は現在カルチャの短い日時書式を使うこと(string cultureName)
    {
        CultureScope.With(cultureName, () =>
        {
            var value = new DateTime(2026, 7, 25, 21, 5, 0);
            var entry = new FileSystemEntry
            {
                Name = "sample.txt",
                DisplayName = "sample.txt",
                FullPath = @"C:\sample.txt",
                IsDirectory = false,
                Modified = value,
                Created = value,
            };
            var culture = CultureInfo.GetCultureInfo(cultureName);

            Assert.Equal(value.ToString("g", culture), entry.ModifiedText);
            Assert.Equal(value.ToString("g", culture), entry.CreatedText);
        });
    }
}
