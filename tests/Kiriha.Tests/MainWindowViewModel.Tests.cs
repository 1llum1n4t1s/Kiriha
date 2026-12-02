using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// メインウィンドウの ViewModel（<see cref="MainWindowViewModel"/>）のうち、インスタンスを作らずに検証できる部分。
/// お気に入りの検索・挿入・追従、クイックアクセスの同期、タブの移動先、フォルダーツリーの検索と名前検証。
/// </summary>
[Collection(AppStorageCollection.Name)]
public sealed class MainWindowViewModelTests
{
    private const string PathA = @"C:\BookmarkDrop\A";
    private const string PathB = @"C:\BookmarkDrop\B";
    private const string PathC = @"C:\BookmarkDrop\C";
    private const string PathD = @"C:\BookmarkDrop\D";
    private const string PathE = @"C:\BookmarkDrop\E";

    private static BookmarkNode Link(string path) => new() { Name = "", Path = path };

    private static BookmarkNode Group(string name, params BookmarkNode[] children)
        => new() { Name = name, Children = [.. children] };

    private static List<string> Paths(List<BookmarkNode> list) => list.Select(node => node.Path ?? "").ToList();

    // ---- 「PC」（ドライブ一覧）もお気に入りとして扱える ----
    // 「PC」は実体を持たずパスが空文字なので、「パスの長さ＝実体の有無」で判断している場所に紛れ込むと
    // 登録済みでも見つけられなくなる。そうなるとドロップのたびに同じ「PC」が増えていく
    // （重複判定は FindBookmarkByPath に乗っている）。

    [Fact]
    public void 登録済みのPCはパスから見つけられる()
    {
        List<BookmarkNode> list =
            [new BookmarkNode { Path = @"C:\dev" }, new BookmarkNode { Name = "PC", Path = "" }];

        var found = MainWindowViewModel.FindBookmarkByPath(list, "");

        Assert.NotNull(found);
        Assert.Equal("PC", found!.DisplayName);
    }

    [Fact]
    public void グループ分けフォルダーはPCの検索に引っかからない()
    {
        // Path が null のグループ分けフォルダーは実体を指さないので、空文字の検索の対象外
        List<BookmarkNode> list = [new BookmarkNode { Name = "仕事", Children = [] }];

        Assert.Null(MainWindowViewModel.FindBookmarkByPath(list, ""));
    }

    // ---- FindBookmarkByPath ----

    [Fact]
    public void グループの中の登録もパスから見つけられる()
    {
        var deep = Link(@"C:\dev\deep");
        List<BookmarkNode> list = [Link(@"C:\dev"), Group("g", Group("inner", deep))];

        Assert.Same(deep, MainWindowViewModel.FindBookmarkByPath(list, @"C:\dev\deep"));
    }

    [Fact]
    public void 大文字小文字だけが違うパスは同じ登録として見つかる()
    {
        var node = Link(@"C:\Dev\Tools");
        List<BookmarkNode> list = [node];

        Assert.Same(node, MainWindowViewModel.FindBookmarkByPath(list, @"c:\dev\TOOLS"));
    }

    [Fact]
    public void 未登録のパスは見つからない()
    {
        List<BookmarkNode> list = [Link(@"C:\dev"), Group("g", Link(@"C:\dev\sub"))];

        Assert.Null(MainWindowViewModel.FindBookmarkByPath(list, @"C:\other"));
    }

    // ---- リネームでお気に入りの登録パスが追従する ----

    [Fact]
    public void 同じパスの登録が新しいパスへ付け替わる()
    {
        var node = new BookmarkNode { Path = @"C:\dev\old" };
        List<BookmarkNode> list = [node];

        Assert.True(MainWindowViewModel.UpdateBookmarkPaths(list, @"C:\dev\old", @"C:\dev\new"));
        Assert.Equal(@"C:\dev\new", node.Path);
    }

    [Fact]
    public void 親フォルダーのリネームで配下の登録も付け替わる()
    {
        var child = new BookmarkNode { Path = @"C:\dev\old\sub\deep" };
        List<BookmarkNode> list = [new BookmarkNode { Name = "g", Children = [child] }];

        Assert.True(MainWindowViewModel.UpdateBookmarkPaths(list, @"C:\dev\old", @"C:\dev\new"));
        Assert.Equal(@"C:\dev\new\sub\deep", child.Path);
    }

    [Fact]
    public void 名前が前方一致しただけの別フォルダーは巻き込まない()
    {
        // C:\dev\old2 は C:\dev\old の配下ではない
        var sibling = new BookmarkNode { Path = @"C:\dev\old2" };
        List<BookmarkNode> list = [sibling];

        Assert.False(MainWindowViewModel.UpdateBookmarkPaths(list, @"C:\dev\old", @"C:\dev\new"));
        Assert.Equal(@"C:\dev\old2", sibling.Path);
    }

    [Fact]
    public void 末尾に区切りの付いた登録も付け替わる()
    {
        var node = Link(@"C:\dev\old\");
        List<BookmarkNode> list = [node];

        Assert.True(MainWindowViewModel.UpdateBookmarkPaths(list, @"C:\dev\old", @"C:\dev\new"));
        Assert.Equal(@"C:\dev\new", node.Path);
    }

    [Fact]
    public void 大文字小文字だけが違う登録も付け替わる()
    {
        var node = Link(@"C:\DEV\Old\sub");
        List<BookmarkNode> list = [node];

        Assert.True(MainWindowViewModel.UpdateBookmarkPaths(list, @"C:\dev\old", @"C:\dev\new"));
        Assert.Equal(@"C:\dev\new\sub", node.Path);
    }

    [Fact]
    public void 実体を持たないPCは付け替えの対象外()
    {
        var pc = new BookmarkNode { Name = "PC", Path = "" };
        List<BookmarkNode> list = [pc, Group("g")];

        Assert.False(MainWindowViewModel.UpdateBookmarkPaths(list, @"C:\dev\old", @"C:\dev\new"));
        Assert.Equal("", pc.Path);
    }

    [Fact]
    public void 一致する登録が無ければ何も変えず偽を返す()
    {
        var node = Link(@"D:\other");
        List<BookmarkNode> list = [node];

        Assert.False(MainWindowViewModel.UpdateBookmarkPaths(list, @"C:\dev\old", @"C:\dev\new"));
        Assert.Equal(@"D:\other", node.Path);
    }

    // ---- お気に入りの挿入位置（ResolveBookmarkInsertion / FindBookmarkParent） ----

    [Fact]
    public void 基準が無ければ末尾へ入る()
    {
        List<BookmarkNode> list = [Link(PathA), Link(PathB)];

        var (target, index) = MainWindowViewModel.ResolveBookmarkInsertion(list, null, BookmarkDropMark.Before);

        Assert.Same(list, target);
        Assert.Equal(2, index);
    }

    [Fact]
    public void 目印が無ければ基準があっても末尾へ入る()
    {
        var a = Link(PathA);
        List<BookmarkNode> list = [a, Link(PathB)];

        var (target, index) = MainWindowViewModel.ResolveBookmarkInsertion(list, a, BookmarkDropMark.None);

        Assert.Same(list, target);
        Assert.Equal(2, index);
    }

    [Fact]
    public void フォルダーの中へのドロップは中の末尾へ入る()
    {
        var group = Group("g", Link(PathA));
        List<BookmarkNode> list = [group, Link(PathB)];

        var (target, index) = MainWindowViewModel.ResolveBookmarkInsertion(list, group, BookmarkDropMark.Into);

        Assert.Same(group.Children, target);
        Assert.Equal(1, index);
    }

    [Fact]
    public void フォルダーでない項目へのドロップは直前へ入る()
    {
        var b = Link(PathB);
        List<BookmarkNode> list = [Link(PathA), b];

        var (target, index) = MainWindowViewModel.ResolveBookmarkInsertion(list, b, BookmarkDropMark.Into);

        Assert.Same(list, target);
        Assert.Equal(1, index);
    }

    [Fact]
    public void 前の目印は基準の位置へ入る()
    {
        var b = Link(PathB);
        List<BookmarkNode> list = [Link(PathA), b, Link(PathC)];

        var (_, index) = MainWindowViewModel.ResolveBookmarkInsertion(list, b, BookmarkDropMark.Before);

        Assert.Equal(1, index);
    }

    [Fact]
    public void 後ろの目印は基準の次の位置へ入る()
    {
        var b = Link(PathB);
        List<BookmarkNode> list = [Link(PathA), b, Link(PathC)];

        var (_, index) = MainWindowViewModel.ResolveBookmarkInsertion(list, b, BookmarkDropMark.After);

        Assert.Equal(2, index);
    }

    [Fact]
    public void 深い階層の基準は属するリストを対象にする()
    {
        var c = Link(PathC);
        var inner = Group("inner", Link(PathB), c);
        List<BookmarkNode> list = [Link(PathA), Group("outer", inner)];

        var (target, index) = MainWindowViewModel.ResolveBookmarkInsertion(list, c, BookmarkDropMark.After);

        Assert.Same(inner.Children, target);
        Assert.Equal(2, index);
    }

    [Fact]
    public void ツリーに無い基準は末尾へ入る()
    {
        List<BookmarkNode> list = [Link(PathA), Link(PathB)];

        var (target, index) = MainWindowViewModel.ResolveBookmarkInsertion(list, Link(PathC), BookmarkDropMark.Before);

        Assert.Same(list, target);
        Assert.Equal(2, index);
    }

    // ---- 複数ドロップ（InsertMissingBookmarks） ----
    // 保存と再構築を最後に 1 回へまとめるため保存なしで切り出した部分。
    // 並び（掴んだ順・登録済みは飛ばす）と「保存が必要か」の戻り値を確認する。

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

    [Fact]
    public void フォルダーの中へ落とした複数項目は中へ掴んだ順に入ること()
    {
        var group = Group("g", Link(PathA));
        List<BookmarkNode> list = [group];

        var inserted = MainWindowViewModel.InsertMissingBookmarks(
            list, [PathB, PathC], group, BookmarkDropMark.Into);

        Assert.True(inserted);
        Assert.Equal([PathA, PathB, PathC], Paths(group.Children!));
    }

    [Fact]
    public void 入力が空なら何も足さず保存不要を返すこと()
    {
        List<BookmarkNode> list = [Link(PathA)];

        Assert.False(MainWindowViewModel.InsertMissingBookmarks(list, [], null, BookmarkDropMark.None));
    }

    // ---- クイックアクセス ----

    [Fact]
    public void 保存したクイックアクセス順をWindows側の項目集合へ適用すること()
    {
        var actual = MainWindowViewModel.OrderQuickAccessFolders(
            [("A", @"C:\A"), ("B", @"C:\B"), ("C", @"C:\C"), ("D", @"C:\D")],
            [@"c:\C", @"C:\A"]);

        Assert.Equal([@"C:\C", @"C:\A", @"C:\B", @"C:\D"], actual.Select(item => item.Path));
    }

    [Fact]
    public void 保存順にあってもWindows側に無い項目は加えないこと()
    {
        var actual = MainWindowViewModel.OrderQuickAccessFolders(
            [("A", @"C:\A"), ("B", @"C:\B")],
            [@"C:\Gone", @"C:\B"]);

        Assert.Equal([@"C:\B", @"C:\A"], actual.Select(item => item.Path));
    }

    [Fact]
    public void 保存順の重複とWindows側の重複はそれぞれ一度だけ数えること()
    {
        var actual = MainWindowViewModel.OrderQuickAccessFolders(
            [("A", @"C:\A"), ("a", @"c:\a"), ("B", @"C:\B")],
            [@"C:\B", @"c:\b", @"C:\A"]);

        Assert.Equal([("B", @"C:\B"), ("A", @"C:\A")], actual);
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

    [Fact]
    public void 補った項目の表示名はフォルダー名になること()
    {
        List<(string Name, string Path)> folders = [];

        MainWindowViewModel.ApplyQuickAccessExpectation(folders, [@"C:\Work\Docs\"], expectedPresent: true);

        Assert.Equal([("Docs", @"C:\Work\Docs\")], folders);
    }

    [Fact]
    public void 期待の重複と既存の項目は二重に補わないこと()
    {
        List<(string Name, string Path)> folders = [("A", @"C:\A")];

        MainWindowViewModel.ApplyQuickAccessExpectation(
            folders, [@"c:\a", @"C:\B", @"c:\b"], expectedPresent: true);

        Assert.Equal([@"C:\A", @"C:\B"], folders.Select(folder => folder.Path));
    }

    [Fact]
    public void 解除の期待で元から無い項目は何もしないこと()
    {
        List<(string Name, string Path)> folders = [("A", @"C:\A")];

        MainWindowViewModel.ApplyQuickAccessExpectation(folders, [@"C:\Z"], expectedPresent: false);

        Assert.Equal([@"C:\A"], folders.Select(folder => folder.Path));
    }

    [Fact]
    public void 期待するパスが空なら満たされたとみなすこと()
    {
        Assert.True(MainWindowViewModel.QuickAccessExpectationSatisfied(
            [("A", @"C:\A")], [], expectedPresent: true));
    }

    [Fact]
    public void 一覧が空でピン留めを期待するなら満たされないこと()
    {
        Assert.False(MainWindowViewModel.QuickAccessExpectationSatisfied(
            [], [@"C:\A"], expectedPresent: true));
    }

    [Fact]
    public void 一覧が空で解除を期待するなら満たされること()
    {
        Assert.True(MainWindowViewModel.QuickAccessExpectationSatisfied(
            [], [@"C:\A", @"C:\B"], expectedPresent: false));
    }

    [Fact]
    public void 単一対象が一覧にありピン留めを期待するなら満たされること()
    {
        Assert.True(MainWindowViewModel.QuickAccessExpectationSatisfied(
            [("B", @"C:\B"), ("A", @"C:\A")], [@"c:\a"], expectedPresent: true));
    }

    [Fact]
    public void 単一対象が一覧に無くピン留めを期待するなら満たされないこと()
    {
        Assert.False(MainWindowViewModel.QuickAccessExpectationSatisfied(
            [("B", @"C:\B")], [@"C:\A"], expectedPresent: true));
    }

    [Fact]
    public void 単一対象が一覧に残り解除を期待するなら満たされないこと()
    {
        Assert.False(MainWindowViewModel.QuickAccessExpectationSatisfied(
            [("A", @"C:\A")], [@"C:\A"], expectedPresent: false));
    }

    [Fact]
    public void 単一対象が一覧に無く解除を期待するなら満たされること()
    {
        Assert.True(MainWindowViewModel.QuickAccessExpectationSatisfied(
            [("B", @"C:\B")], [@"C:\A"], expectedPresent: false));
    }

    [Fact]
    public void 複数対象の一部が欠けていればピン留めの期待は満たされないこと()
    {
        Assert.False(MainWindowViewModel.QuickAccessExpectationSatisfied(
            [("A", @"C:\A"), ("B", @"C:\B")], [@"C:\A", @"C:\C"], expectedPresent: true));
    }

    [Fact]
    public void 複数対象の一部が残っていれば解除の期待は満たされないこと()
    {
        Assert.False(MainWindowViewModel.QuickAccessExpectationSatisfied(
            [("A", @"C:\A"), ("B", @"C:\B")], [@"C:\A", @"C:\C"], expectedPresent: false));
    }

    // ---- タブの移動先（ResolveTabMoveTarget） ----
    // 5 タブ（固定 2 + 通常 3）を基準にする。固定 / 非固定の境界は 2。

    [Fact]
    public void 同じブロック内の移動先はそのまま返す()
    {
        Assert.Equal(4, MainWindowViewModel.ResolveTabMoveTarget(3, 4, 5, 2, isPinned: false));
    }

    [Fact]
    public void 固定タブどうしの入れ替えはそのまま返す()
    {
        Assert.Equal(0, MainWindowViewModel.ResolveTabMoveTarget(1, 0, 5, 2, isPinned: true));
    }

    [Fact]
    public void 通常タブが固定ブロックへ入る移動は固定ブロックの直後へ丸める()
    {
        Assert.Equal(2, MainWindowViewModel.ResolveTabMoveTarget(4, 0, 5, 2, isPinned: false));
    }

    [Fact]
    public void 固定タブが通常ブロックへ出る移動は固定ブロックの末尾へ丸める()
    {
        Assert.Equal(1, MainWindowViewModel.ResolveTabMoveTarget(0, 4, 5, 2, isPinned: true));
    }

    [Fact]
    public void 丸めた結果が元の位置なら動かさない()
    {
        Assert.Equal(-1, MainWindowViewModel.ResolveTabMoveTarget(2, 0, 5, 2, isPinned: false));
    }

    [Fact]
    public void 移動元が一覧に無ければ動かさない()
    {
        Assert.Equal(-1, MainWindowViewModel.ResolveTabMoveTarget(-1, 3, 5, 2, isPinned: false));
    }

    [Fact]
    public void 移動先が負なら動かさない()
    {
        Assert.Equal(-1, MainWindowViewModel.ResolveTabMoveTarget(3, -1, 5, 2, isPinned: false));
    }

    [Fact]
    public void 移動先が末尾を超えるなら動かさない()
    {
        Assert.Equal(-1, MainWindowViewModel.ResolveTabMoveTarget(3, 5, 5, 2, isPinned: false));
    }

    [Fact]
    public void 同じ位置への移動は動かさない()
    {
        Assert.Equal(-1, MainWindowViewModel.ResolveTabMoveTarget(3, 3, 5, 2, isPinned: false));
    }

    // ---- フォルダーツリーの検索（FindLoadedNodeByPath） ----

    private static FolderTreeNode TreeNode(string path, params FolderTreeNode[] children)
    {
        var node = new FolderTreeNode { Name = path, Path = path, Icon = "" };
        node.Children.AddRange(children);
        return node;
    }

    [Fact]
    public void ルート自身のパスならルートを返す()
    {
        var root = TreeNode(@"C:\");

        Assert.Same(root, MainWindowViewModel.FindLoadedNodeByPath(root, @"C:\"));
    }

    [Fact]
    public void 深い階層のノードをパスから見つける()
    {
        var target = TreeNode(@"C:\a\b\c");
        var root = TreeNode("", TreeNode(@"C:\x"), TreeNode(@"C:\a", TreeNode(@"C:\a\b", target)));

        Assert.Same(target, MainWindowViewModel.FindLoadedNodeByPath(root, @"C:\a\b\c"));
    }

    [Fact]
    public void 大文字小文字だけが違うパスでもノードを見つける()
    {
        var target = TreeNode(@"C:\Dev");
        var root = TreeNode("", target);

        Assert.Same(target, MainWindowViewModel.FindLoadedNodeByPath(root, @"c:\DEV"));
    }

    [Fact]
    public void 読み込み済みの中に無いパスは見つからない()
    {
        var root = TreeNode("", TreeNode(@"C:\a"));

        Assert.Null(MainWindowViewModel.FindLoadedNodeByPath(root, @"C:\missing"));
    }

    [Fact]
    public void パスの無いノードは空文字の検索でも一致しない()
    {
        var root = TreeNode("", TreeNode(""));

        Assert.Null(MainWindowViewModel.FindLoadedNodeByPath(root, ""));
    }

    // ---- 新規項目の名前検証（ValidateNewTreeItemName） ----

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void 空の名前は空の名前として拒否する(string input)
    {
        using var temp = new TempDirectory("tree-name");

        Assert.Equal(
            LocalizationService.Text("Text.Tree.NewItemEmpty"),
            MainWindowViewModel.ValidateNewTreeItemName(temp.Root, input));
    }

    [Fact]
    public void 区切りだけの名前は入力全体を無効として拒否する()
    {
        using var temp = new TempDirectory("tree-name");

        Assert.Equal(
            LocalizationService.Text("Text.Tree.NewItemInvalid", @"\/"),
            MainWindowViewModel.ValidateNewTreeItemName(temp.Root, @"\/"));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("name.")]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("COM1.txt")]
    [InlineData("lpt9.log")]
    public void 使えない名前は無効として拒否する(string input)
    {
        using var temp = new TempDirectory("tree-name");

        Assert.Equal(
            LocalizationService.Text("Text.Tree.NewItemInvalid", input),
            MainWindowViewModel.ValidateNewTreeItemName(temp.Root, input));
    }

    [Fact]
    public void 階層の途中の使えない名前はその区間を無効として拒否する()
    {
        using var temp = new TempDirectory("tree-name");

        Assert.Equal(
            LocalizationService.Text("Text.Tree.NewItemInvalid", "bad."),
            MainWindowViewModel.ValidateNewTreeItemName(temp.Root, "ok/bad./leaf"));
    }

    [Fact]
    public void 階層の途中の末尾空白は無効として拒否する()
    {
        using var temp = new TempDirectory("tree-name");

        Assert.Equal(
            LocalizationService.Text("Text.Tree.NewItemInvalid", "dir "),
            MainWindowViewModel.ValidateNewTreeItemName(temp.Root, "dir /leaf"));
    }

    [Fact]
    public void 既存のフォルダーと同じ名前は既存として拒否する()
    {
        using var temp = new TempDirectory("tree-name");
        temp.CreateSubDirectory("exists");

        Assert.Equal(
            LocalizationService.Text("Text.Tree.NewItemExists", "exists"),
            MainWindowViewModel.ValidateNewTreeItemName(temp.Root, "exists"));
    }

    [Fact]
    public void 既存のファイルと同じ名前は既存として拒否する()
    {
        using var temp = new TempDirectory("tree-name");
        temp.CreateFile("note.txt");

        Assert.Equal(
            LocalizationService.Text("Text.Tree.NewItemExists", "note.txt"),
            MainWindowViewModel.ValidateNewTreeItemName(temp.Root, "note.txt"));
    }

    [Fact]
    public void 前後の空白を除いた名前で既存を判定する()
    {
        using var temp = new TempDirectory("tree-name");
        temp.CreateSubDirectory("exists");

        Assert.Equal(
            LocalizationService.Text("Text.Tree.NewItemExists", "exists"),
            MainWindowViewModel.ValidateNewTreeItemName(temp.Root, "  exists  "));
    }

    [Fact]
    public void 予約名を含むだけの名前は使える()
    {
        using var temp = new TempDirectory("tree-name");

        Assert.Null(MainWindowViewModel.ValidateNewTreeItemName(temp.Root, "console"));
    }

    [Fact]
    public void 既存フォルダー配下の新しい名前は使える()
    {
        using var temp = new TempDirectory("tree-name");
        temp.CreateSubDirectory("exists");

        Assert.Null(MainWindowViewModel.ValidateNewTreeItemName(temp.Root, "exists/new"));
    }

    [Fact]
    public void 区切りで階層を指定した新しい名前は使える()
    {
        using var temp = new TempDirectory("tree-name");

        Assert.Null(MainWindowViewModel.ValidateNewTreeItemName(temp.Root, @"a/b\c"));
    }
}
