using System.Globalization;
using System.Text;
using System.Text.Json;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Kiriha.Views;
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

[Collection(AppStorageCollection.Name)]
public sealed class FileListOperationRegressionTests
{
    [Theory]
    [InlineData(@"C:\photos", @"C:\photos", true)]
    [InlineData(@"C:\photos", @"C:\photos\2026\image.jpg", true)]
    [InlineData(@"C:\photos", @"C:\photos2\image.jpg", false)]
    [InlineData(@"C:/photos/", @"C:\photos\child", true)]
    public void 自分自身または子孫へのドロップをパス境界込みで判定すること(
        string source,
        string destination,
        bool expected)
        => Assert.Equal(expected, WindowsPathIdentity.IsSelfOrDescendant(source, destination));

    [Fact]
    public void タブへ開く候補は実在フォルダーだけに限定すること()
    {
        using var temp = new TempDirectory("drop-tabs");
        var folder = temp.CreateSubDirectory("folder");
        var file = temp.CreateFile("file.txt");

        var actual = MainWindowViewModel.FilterExistingFolderPaths([file, folder, folder]);

        Assert.Equal([folder], actual);
    }

    [Theory]
    [InlineData(false, false, @"C:\work", true)]
    [InlineData(false, true, @"C:\work\recent.txt", false)]
    [InlineData(true, false, "shell:RecycleBinFolder", false)]
    [InlineData(false, false, "", false)]
    public void サイドバーのドロップ先は実フォルダー項目だけに限定すること(
        bool isShellCommand,
        bool isFile,
        string path,
        bool expected)
    {
        var link = new SidebarLink
        {
            Name = "target",
            Path = path,
            Icon = "folder",
            IsShellCommand = isShellCommand,
            IsFile = isFile,
        };

        Assert.Equal(expected, MainWindow.IsSidebarFileDropTarget(link));
    }

    [Fact]
    public void PC一覧のドライブ行はドロップ先として解決すること()
        => Assert.Equal(
            @"D:\",
            MainWindow.ResolveFileListDropTargetPath("", @"D:\", true, null));

    [Fact]
    public void 未解決のショートカット行は現在のフォルダーへ落とすこと()
        => Assert.Equal(
            @"C:\work",
            MainWindow.ResolveFileListDropTargetPath(
                @"C:\work", @"C:\work\target.lnk", false, null));

    [Fact]
    public void 解決済みのフォルダーショートカット行はリンク先へ落とすこと()
        => Assert.Equal(
            @"D:\target",
            MainWindow.ResolveFileListDropTargetPath(
                @"C:\work", @"C:\work\target.lnk", false, @"D:\target"));

    [Theory]
    [InlineData(@"C:\temp\song #1.mp3")]
    [InlineData(@"C:\temp\percent%25.txt")]
    [InlineData(@"C:\temp\query?.txt")]
    public void Windows絶対パスのUriは予約文字をLocalPathから欠落させないこと(string path)
        => Assert.Equal(path, new Uri(path).LocalPath);

    [Fact]
    public void 表示モード切替は複数選択の復元を要求すること()
    {
        using var scope = new AppStorageScope();
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        FileSystemEntry[] selection =
        [
            new() { Name = "a.txt", DisplayName = "a.txt", FullPath = @"C:\work\a.txt", IsDirectory = false },
            new() { Name = "b.txt", DisplayName = "b.txt", FullPath = @"C:\work\b.txt", IsDirectory = false },
        ];
        tab.SetSelection(selection);
        IReadOnlyList<FileSystemEntry>? requested = null;
        void Capture(TabViewModel owner, IReadOnlyList<FileSystemEntry> entries)
        {
            if (ReferenceEquals(owner, tab)) requested = entries;
        }

        TabViewModel.SelectionRestoreRequested += Capture;
        try
        {
            tab.ViewMode = ViewMode.List;
        }
        finally
        {
            TabViewModel.SelectionRestoreRequested -= Capture;
        }

        Assert.Equal(selection, requested);
    }

    [Fact]
    public void 同一フォルダーへのコピードロップは自動リネーム対象として残すこと()
    {
        var source = @"C:\work\sample.txt";

        var (effective, renameOnCollision) = TabViewModel.PrepareDropOperation(
            [source], @"C:\work", move: false);

        Assert.Equal([source], effective);
        Assert.True(renameOnCollision);
    }

    [Fact]
    public void 同一フォルダーへの移動ドロップだけを除外すること()
    {
        var (effective, renameOnCollision) = TabViewModel.PrepareDropOperation(
            [@"C:\work\same.txt", @"C:\other\move.txt"], @"C:\work", move: true);

        Assert.Equal([@"C:\other\move.txt"], effective);
        Assert.False(renameOnCollision);
    }

    [Theory]
    [InlineData(@"C:\photos", @"C:\photos", @"D:\archive", @"D:\archive\photos")]
    [InlineData(@"C:\photos", @"C:\photos\2026", @"D:\archive", @"D:\archive\photos\2026")]
    public void 表示中フォルダーまたは祖先の移動後パスを追跡すること(
        string source,
        string currentPath,
        string destination,
        string expected)
        => Assert.Equal(
            expected,
            TabViewModel.ResolveMovedCurrentPath([source], currentPath, destination, move: true));

    [Fact]
    public void 移動先の新パスが見つからない場合は移動先フォルダーへ戻ること()
    {
        var existing = new HashSet<string>(WindowsPathIdentity.Instance) { @"D:\archive" };

        var actual = TabViewModel.ResolveMovedFolderNavigationTarget(
            @"D:\archive\photos", @"D:\archive", @"C:\photos", existing.Contains);

        Assert.Equal(@"D:\archive", actual);
    }
}
