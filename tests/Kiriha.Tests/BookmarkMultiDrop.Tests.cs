using Kiriha.Models;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// お気に入りペインへの複数ドロップ（<see cref="MainWindowViewModel.InsertMissingBookmarks"/>）の挿入本体。
/// 保存と再構築を最後に 1 回へまとめるため保存なしで切り出した部分なので、
/// 並び（掴んだ順・登録済みは飛ばす）と「保存が必要か」の戻り値を確認する。
/// </summary>
public class BookmarkMultiDropTests
{
    private const string PathA = @"C:\BookmarkDrop\A";
    private const string PathB = @"C:\BookmarkDrop\B";
    private const string PathC = @"C:\BookmarkDrop\C";
    private const string PathD = @"C:\BookmarkDrop\D";
    private const string PathE = @"C:\BookmarkDrop\E";

    private static BookmarkNode Link(string path) => new() { Name = "", Path = path };

    private static List<string> Paths(List<BookmarkNode> list) => list.Select(node => node.Path ?? "").ToList();

    [Fact]
    public void 登録済みを含む複数ドロップで未登録の項目だけが指定位置へ入ること()
    {
        var a = Link(PathA);
        var b = Link(PathB);
        var c = Link(PathC);
        List<BookmarkNode> list = [a, b, c];

        // B の後ろへ A/B/C/D を落とす。登録済みの A/B/C は移動せず、D だけが B の直後へ入る。
        var inserted = MainWindowViewModel.InsertMissingBookmarks(
            list, [PathA, PathB, PathC, PathD], b, BookmarkDropMark.After);

        Assert.True(inserted);
        Assert.Equal([PathA, PathB, PathD, PathC], Paths(list));
        // 既存の項目はインスタンスごと元の位置に残る（並べ替えられていない）
        Assert.Same(a, list[0]);
        Assert.Same(b, list[1]);
        Assert.Same(c, list[3]);
    }

    [Fact]
    public void 全件登録済みなら並びを変えず保存不要を返すこと()
    {
        var a = Link(PathA);
        var b = Link(PathB);
        var c = Link(PathC);
        List<BookmarkNode> list = [a, b, c];

        var inserted = MainWindowViewModel.InsertMissingBookmarks(
            list, [PathC, PathA, PathB], a, BookmarkDropMark.Before);

        Assert.False(inserted);
        Assert.Equal([PathA, PathB, PathC], Paths(list));
        Assert.Same(a, list[0]);
        Assert.Same(b, list[1]);
        Assert.Same(c, list[2]);
    }

    [Fact]
    public void 未登録の複数項目は掴んだ順に続けて入り入力内の重複は一度だけ入ること()
    {
        List<BookmarkNode> list = [Link(PathA), Link(PathB)];

        // 余白へのドロップ（目印なし）は末尾。2 件目以降は 1 件前の後ろへ続き、重複した D は飛ばされる。
        var inserted = MainWindowViewModel.InsertMissingBookmarks(
            list, [PathD, PathE, PathD], null, BookmarkDropMark.None);

        Assert.True(inserted);
        Assert.Equal([PathA, PathB, PathD, PathE], Paths(list));
    }
}
