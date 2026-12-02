using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>お気に入りのアイコン解決とサイドバー（クイックアクセス・ドライブ）の再構築。
/// クイックアクセスとドライブの列挙は実シェルの読み取りだけを使い、状態は書き換えない。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class MainWindowViewModelSidebarTests
{
    private static MainWindowViewModelHost HostWithBookmarks(Func<TempDirectory, List<BookmarkNode>> bookmarks)
        => new((settings, temp) =>
        {
            settings.IconSet = nameof(FileIconSet.Original);
            settings.Bookmarks = bookmarks(temp);
        });

    private static IEnumerable<SidebarLink> Links(MainWindowViewModel vm) => vm.SidebarItems.OfType<SidebarLink>();

    [Fact]
    public async Task お気に入りのPCは専用の絵文字になりフォルダーとファイルは実体で区別される()
    {
        using var host = HostWithBookmarks(temp =>
        {
            var dir = new BookmarkNode { Name = "d", Path = temp.CreateSubDirectory("docs") };
            return
            [
                new BookmarkNode { Name = "PC", Path = FileSystemService.ComputerPath },
                new BookmarkNode { Name = "f", Path = temp.CreateFile("note.txt") },
                new BookmarkNode { Name = "m", Path = temp.Combine("gone.txt") },
                new BookmarkNode { Name = "group", Children = [dir] },
            ];
        });

        await host.ViewModel.RefreshBookmarkIconsAsync();

        // 設定は保存・読み込みを経るため、ノードは仮想マシンが持つ側から取る
        var roots = host.ViewModel.Settings.Bookmarks;
        var pc = roots[0];
        var file = roots[1];
        var missing = roots[2];
        var dir = roots[3].Children![0];
        Assert.Equal("🖥", pc.Icon);
        Assert.True(dir.IsDirectoryTarget);
        Assert.Equal(FileSystemEntry.ResolveEmojiIcon("docs", true), dir.Icon);
        Assert.False(file.IsDirectoryTarget);
        Assert.Equal(FileSystemEntry.ResolveEmojiIcon("note.txt", false), file.Icon);
        Assert.Null(file.ResolvedDisplayName);
        Assert.False(missing.IsDirectoryTarget);
        Assert.Equal(FileSystemEntry.ResolveEmojiIcon("gone.txt", false), missing.Icon);
        Assert.All([dir, file, missing], node => Assert.Null(node.IconImage));
    }

    [Fact]
    public async Task お気に入りがPCだけでも実体の解決を待たずにアイコンが付く()
    {
        using var host = HostWithBookmarks(_ => [new BookmarkNode { Name = "PC", Path = FileSystemService.ComputerPath }]);

        await host.ViewModel.RefreshBookmarkIconsAsync();
        await host.ViewModel.RefreshBookmarkIconsAsync();

        Assert.Equal("🖥", Assert.Single(host.ViewModel.Settings.Bookmarks).Icon);
    }

    [Fact]
    public async Task クイックアクセスの期待を足すと一覧にその項目が出る()
    {
        using var host = new MainWindowViewModelHost();
        var dir = host.Temp.CreateSubDirectory("pinned");

        await host.ViewModel.RefreshSidebarAfterQuickAccessChangeAsync(dir, expectedPresent: true);

        var link = Assert.Single(Links(host.ViewModel), l => l.Path == dir);
        Assert.True(link.IsQuickAccess);
        Assert.Equal(dir, link.Tooltip);
    }

    [Fact]
    public async Task 再構築を繰り返しても固定項目は重複しない()
    {
        using var host = new MainWindowViewModelHost();

        await host.ViewModel.RefreshSidebarAsync();
        await host.ViewModel.RefreshSidebarAsync();

        Assert.Single(Links(host.ViewModel), l => l.Path == FileSystemService.ComputerPath);
        Assert.Single(Links(host.ViewModel), l => l.Path == "shell:RecycleBinFolder");
        Assert.Equal(1, host.ViewModel.SidebarItems.OfType<SidebarHeader>()
            .Count(h => h.Title == LocalizationService.Text("Text.Sidebar.QuickAccess")));
    }

    [Fact]
    public async Task 空白だけの対象は期待なしとして扱い再構築だけを行う()
    {
        using var host = new MainWindowViewModelHost();

        await host.ViewModel.RefreshSidebarAfterQuickAccessChangeAsync(["", "  "], expectedPresent: true);

        Assert.Single(Links(host.ViewModel), l => l.Path == FileSystemService.ComputerPath);
        Assert.DoesNotContain(Links(host.ViewModel), l => string.IsNullOrWhiteSpace(l.Path) && l.Name != "PC");
    }

    [Fact]
    public async Task 並走した呼び出しでは新しい方の結果だけが反映される()
    {
        using var host = new MainWindowViewModelHost();
        var older = host.Temp.CreateSubDirectory("older");
        var newer = host.Temp.CreateSubDirectory("newer");

        var first = host.ViewModel.RefreshSidebarAfterQuickAccessChangeAsync(older, expectedPresent: true);
        var second = host.ViewModel.RefreshSidebarAfterQuickAccessChangeAsync(newer, expectedPresent: true);
        await Task.WhenAll(first, second);

        Assert.Contains(Links(host.ViewModel), l => l.Path == newer);
        Assert.DoesNotContain(Links(host.ViewModel), l => l.Path == older);
    }

    [Fact]
    public void 絵文字セットではサイドバーの画像アイコンを引かない()
    {
        var snapshot = new QuickAccessService.Snapshot([("docs", @"C:\Work\docs")], [("a.txt", @"C:\Work\a.txt")], IsLive: true);
        var drives = new[] { new MainWindowViewModel.DriveDisplay("C:", @"C:\", "") };

        var icons = MainWindowViewModel.BuildSidebarIconImages(snapshot, drives, FileIconSet.Original, preferLight: false);

        Assert.Empty(icons);
    }

    [Fact]
    public void 画像セットでも空のパスは対象外で何も引かない()
    {
        var snapshot = new QuickAccessService.Snapshot([("empty", "")], [("blank", "")], IsLive: false);

        var icons = MainWindowViewModel.BuildSidebarIconImages(snapshot, [], FileIconSet.Material, preferLight: true);

        Assert.Empty(icons);
    }
}
