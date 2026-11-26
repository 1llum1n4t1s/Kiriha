using System.Text;
using System.Text.Json;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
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
            """{"PinnedPaths":null,"OpenTabPaths":null,"Bookmarks":null,"QuickAccessOrder":null}""");

        var settings = SettingsService.Load();

        Assert.Empty(settings.PinnedPaths);
        Assert.Empty(settings.OpenTabPaths);
        Assert.Empty(settings.Bookmarks);
        Assert.Empty(settings.QuickAccessOrder);
        Assert.True(settings.AvoidDuplicateTabs);
    }

    [Fact]
    public void タブ重複防止をOFFにした設定が保存されること()
    {
        using var scope = new AppStorageScope();
        SettingsService.Save(new AppSettings { AvoidDuplicateTabs = false });

        Assert.False(SettingsService.Load().AvoidDuplicateTabs);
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

public sealed class ShellContextMenuRegressionTests
{
    [Fact]
    public void 同一親フォルダーの表記揺れを許可すること()
    {
        var actual = WindowsPathIdentity.HaveSameParentDirectory(
            [@"C:\Work\one.txt", @"c:/work/two.txt"]);

        Assert.True(actual);
    }

    [Theory]
    [InlineData(@"C:\Work\one.txt", @"C:\Other\two.txt")]
    [InlineData(@"C:\", @"D:\")]
    public void 親フォルダーが異なる複数項目はシェルメニューから除外すること(string first, string second)
    {
        var actual = WindowsPathIdentity.HaveSameParentDirectory([first, second]);

        Assert.False(actual);
    }

    [Fact]
    public void 単一のシェル名前空間項目は従来どおり許可すること()
    {
        var actual = WindowsPathIdentity.HaveSameParentDirectory([@"::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"]);

        Assert.True(actual);
    }
}

[Collection(AppStorageCollection.Name)]
public sealed class FileListOperationRegressionTests
{
    [Fact]
    public async Task ファイルパスへの移動は親フォルダーを開いて対象を選択すること()
    {
        using var temp = new TempDirectory("file-navigation");
        var file = temp.CreateFile("target.txt");
        var tab = new TabViewModel(FileSystemService.ComputerPath, new ShellOptions());

        try
        {
            await tab.NavigateToAsync(file, record: false);

            Assert.Equal(temp.Root, tab.CurrentPath);
            Assert.Equal(file, tab.SelectedEntry?.FullPath);
            Assert.Equal([file], tab.Selection.Select(entry => entry.FullPath));
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void 保存したクイックアクセス順をWindows側の項目集合へ適用すること()
    {
        var actual = MainWindowViewModel.OrderQuickAccessFolders(
            [("A", @"C:\A"), ("B", @"C:\B"), ("C", @"C:\C"), ("D", @"C:\D")],
            [@"c:\C", @"C:\A"]);

        Assert.Equal([@"C:\C", @"C:\A", @"C:\B", @"C:\D"], actual.Select(item => item.Path));
    }

    [Fact]
    public void 複数ピン留めの未反映項目をすべて補うこと()
    {
        List<(string Name, string Path)> folders = [("A", @"C:\A")];

        MainWindowViewModel.ApplyQuickAccessExpectation(
            folders, [@"C:\A", @"C:\B", @"C:\C"], expectedPresent: true);

        Assert.True(MainWindowViewModel.QuickAccessExpectationSatisfied(
            folders, [@"c:\A", @"C:\B", @"C:\C"], expectedPresent: true));
        Assert.Equal([@"C:\A", @"C:\B", @"C:\C"], folders.Select(folder => folder.Path));
    }

    [Fact]
    public void 複数ピン留め解除の残留項目をすべて除くこと()
    {
        List<(string Name, string Path)> folders =
            [("A", @"C:\A"), ("B", @"C:\B"), ("C", @"C:\C")];

        MainWindowViewModel.ApplyQuickAccessExpectation(
            folders, [@"c:\A", @"C:\C"], expectedPresent: false);

        Assert.True(MainWindowViewModel.QuickAccessExpectationSatisfied(
            folders, [@"C:\A", @"C:\C"], expectedPresent: false));
        Assert.Equal([@"C:\B"], folders.Select(folder => folder.Path));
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
}
