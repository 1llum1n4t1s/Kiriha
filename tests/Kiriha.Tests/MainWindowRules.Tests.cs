using Kiriha.Models;
using Avalonia.Input;
using Kiriha.Controls;
using Kiriha.Services;
using Kiriha.Views;
using Xunit;

namespace Kiriha.Tests;

public sealed class VirtualizingWrapPanelNavigationTests
{
    [Theory]
    [InlineData(NavigationDirection.Up, 2, 2)]
    [InlineData(NavigationDirection.Up, 6, 2)]
    [InlineData(NavigationDirection.Down, 9, 9)]
    [InlineData(NavigationDirection.Down, 8, 8)]
    [InlineData(NavigationDirection.Down, 5, 9)]
    [InlineData(NavigationDirection.Down, 7, 9)]
    [InlineData(NavigationDirection.Down, 1, 5)]
    public void 上下で範囲外になる移動は今の位置に留め短い最終行へは最後の項目へ移ること(
        NavigationDirection direction, int current, int expected)
    {
        Assert.Equal(expected, VirtualizingWrapPanel.ResolveNavigationTarget(direction, current, 10, false, 4, 2, false));
    }

    [Theory]
    [InlineData(NavigationDirection.Left, 2, 2)]
    [InlineData(NavigationDirection.Right, 9, 9)]
    [InlineData(NavigationDirection.Right, 7, 9)]
    [InlineData(NavigationDirection.Right, 1, 5)]
    public void 縦向きの左右も同じ規則で移ること(NavigationDirection direction, int current, int expected)
    {
        Assert.Equal(expected, VirtualizingWrapPanel.ResolveNavigationTarget(direction, current, 10, true, 4, 2, false));
    }

    [Theory]
    [InlineData(NavigationDirection.PageUp, 2, 0)]
    [InlineData(NavigationDirection.PageDown, 6, 9)]
    public void ページ移動は端の項目で止まること(NavigationDirection direction, int current, int expected)
    {
        Assert.Equal(expected, VirtualizingWrapPanel.ResolveNavigationTarget(direction, current, 10, false, 4, 2, false));
    }
}

[Collection(NetworkAuthenticationCollection.Name)]
public sealed class MainWindowSharedPathRuleTests : IDisposable
{
    private readonly Func<string, FileAttributes> _originalReadAttributes = NetworkAuthenticationError.ReadAttributes;
    private readonly Func<string, bool> _originalIsLocalRoot = NetworkAuthenticationError.IsLocalRoot;

    public void Dispose()
    {
        NetworkAuthenticationError.ReadAttributes = _originalReadAttributes;
        NetworkAuthenticationError.IsLocalRoot = _originalIsLocalRoot;
    }

    [Fact]
    public void お気に入りは不在と確かめられたときだけリンク切れにすること()
    {
        using var temp = new TempDirectory();

        Assert.Equal(
            MainWindow.BookmarkTargetKind.Missing,
            MainWindow.ResolveBookmarkTargetKind(Path.Combine(temp.Root, "gone")));

        Assert.Equal(
            MainWindow.BookmarkTargetKind.Directory,
            MainWindow.ResolveBookmarkTargetKind($@"\\127.0.0.1\kiriha-{Guid.NewGuid():N}\folder"));
    }

    [Fact]
    public void 認証を拒否した共有は一度だけ試してリンク切れにしないこと()
    {
        var root = $@"\\kiriha-test-{Guid.NewGuid():N}\share";
        var attempts = 0;
        NetworkAuthenticationError.ReadAttributes = path =>
        {
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return _originalReadAttributes(path);
            attempts++;
            throw new IOException("認証の拒否", unchecked((int)0x8007052E));
        };

        Assert.Equal(MainWindow.BookmarkTargetKind.Directory, MainWindow.ResolveBookmarkTargetKind(root + @"\a"));
        Assert.Equal(1, attempts);

        Assert.False(MainWindow.IsExistingDirectory(root + @"\b"));
        Assert.False(MainWindow.IsExistingDirectory(root + @"\c"));
        Assert.False(MainWindow.IsMissingPath(root + @"\d"));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void 方向キーの通過は拒否を知らせず参照先が拒否済みのリンクを試さないこと()
    {
        using var temp = new TempDirectory("bookmark-link");
        var link = temp.Combine("link");
        var target = $@"\\kiriha-test-{Guid.NewGuid():N}\share";
        var direct = $@"\\kiriha-test-{Guid.NewGuid():N}\share";
        var attempts = 0;
        var originalLink = NetworkAuthenticationError.ReadLinkTarget;
        try
        {
            NetworkAuthenticationError.ReadLinkTarget = path => path == link ? target : originalLink(path);
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (path != link && !path.StartsWith(direct, StringComparison.OrdinalIgnoreCase))
                    return _originalReadAttributes(path);
                attempts++;
                throw new IOException("認証の拒否", unchecked((int)0x8007052E));
            };

            Assert.Equal(MainWindow.BookmarkOpenAction.Ignore, MainWindow.PlanBookmarkOpen(direct, launch: false).Action);
            Assert.Equal(1, attempts);

            NetworkAuthenticationError.RecordDenial(target, new IOException("認証の拒否", unchecked((int)0x8007052E)));
            Assert.Equal(MainWindow.BookmarkOpenAction.Ignore, MainWindow.PlanBookmarkOpen(link, launch: false).Action);
            Assert.Equal(1, attempts);
        }
        finally
        {
            NetworkAuthenticationError.ReadLinkTarget = originalLink;
            NetworkAuthenticationError.ClearDenial(target);
            NetworkAuthenticationError.ClearDenial(direct);
        }
    }

    [Fact]
    public void お気に入りを開く操作が認証を拒否した共有を重ねて試さないこと()
    {
        var root = $@"\\kiriha-test-{Guid.NewGuid():N}\share";
        var attempts = 0;
        NetworkAuthenticationError.ReadAttributes = path =>
        {
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return _originalReadAttributes(path);
            attempts++;
            throw new IOException("認証の拒否", unchecked((int)0x8007052E));
        };

        var first = MainWindow.PlanBookmarkOpen(root + @"\a", launch: true);
        Assert.Equal(MainWindow.BookmarkOpenAction.ReportDenied, first.Action);
        Assert.NotNull(first.Denial);
        Assert.Equal(1, attempts);

        Assert.Equal(MainWindow.BookmarkOpenAction.Navigate, MainWindow.PlanBookmarkOpen(root + @"\a", launch: true).Action);
        Assert.Equal(MainWindow.BookmarkOpenAction.Ignore, MainWindow.PlanBookmarkOpen(root + @"\a", launch: false).Action);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void まとめて選ぶ行は一覧にあるものだけを元の順で返す()
    {
        static FileSystemEntry Row(string name) => new() { Name = name, DisplayName = name, FullPath = @"C:\" + name, IsDirectory = false };
        var (a, b, c, removed) = (Row("a"), Row("b"), Row("c"), Row("removed"));

        var (present, indices) = MainWindow.LocateEntries([a, b, c], [c, removed, a]);

        Assert.Equal([c, a], present);
        Assert.Equal([0, 2], indices);
    }
}
