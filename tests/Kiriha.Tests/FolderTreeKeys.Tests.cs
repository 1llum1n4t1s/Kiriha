using Avalonia.Input;
using Kiriha.Controls;
using Kiriha.Models;
using Xunit;

namespace Kiriha.Tests;

/// <summary>フォルダーツリーのキー操作の判定（<see cref="FolderTreeKeys"/>）。画面に依存しない部分だけを検証する。</summary>
public sealed class FolderTreeKeysTests
{
    // PC
    //   a (展開)
    //     a1 (閉・子あり)
    //     a2 (展開・子あり)
    //       a2x (子なし)
    //   b (子なし)
    private sealed class Tree
    {
        private readonly HashSet<FolderTreeNode> _expanded = [];

        public Tree()
        {
            A2X = Node("a2x", 3);
            A1 = Node("a1", 2, Node("a1x", 3));
            A2 = Node("a2", 2, A2X);
            A = Node("a", 1, A1, A2);
            B = Node("b", 1);
            Root = Node("PC", 0, A, B);
            _expanded.UnionWith([Root, A, A2]);
        }

        public FolderTreeNode Root { get; }

        public FolderTreeNode A { get; }

        public FolderTreeNode A1 { get; }

        public FolderTreeNode A2 { get; }

        public FolderTreeNode A2X { get; }

        public FolderTreeNode B { get; }

        public List<FolderTreeNode> Rows => [Root, A, A1, A2, A2X, B];

        public void Close(params FolderTreeNode[] nodes) => _expanded.ExceptWith(nodes);

        public FolderTreeKeyPlan Plan(FolderTreeNode node, FolderTreeCommand command)
        {
            var rows = Rows;
            return FolderTreeKeys.Plan(rows, rows.IndexOf(node), command, _expanded.Contains);
        }

        private static FolderTreeNode Node(string name, int depth, params FolderTreeNode[] children)
        {
            var node = new FolderTreeNode { Name = name, Path = name, Icon = "", Depth = depth };
            node.Children.AddRange(children);
            return node;
        }
    }

    private static void AssertPlan(
        FolderTreeKeyPlan plan,
        FolderTreeNode? select,
        params (FolderTreeNode, bool)[] changes)
    {
        Assert.True(plan.Handled);
        Assert.Same(select, plan.Select);
        Assert.Equal(changes, plan.Changes);
    }

    // ---- Resolve ----

    [Theory]
    [InlineData(Key.Left, KeyModifiers.None, nameof(FolderTreeCommand.CollapseOrParent))]
    [InlineData(Key.Left, KeyModifiers.Control, nameof(FolderTreeCommand.CollapseOrParent))]
    [InlineData(Key.Subtract, KeyModifiers.None, nameof(FolderTreeCommand.CollapseOrParent))]
    [InlineData(Key.Subtract, KeyModifiers.Control, nameof(FolderTreeCommand.CollapseOrParent))]
    [InlineData(Key.Right, KeyModifiers.None, nameof(FolderTreeCommand.ExpandOrNext))]
    [InlineData(Key.Right, KeyModifiers.Control, nameof(FolderTreeCommand.RecursiveExpandOrNext))]
    [InlineData(Key.Add, KeyModifiers.Control, nameof(FolderTreeCommand.Expand))]
    [InlineData(Key.Multiply, KeyModifiers.None, nameof(FolderTreeCommand.RecursiveExpand))]
    [InlineData(Key.Divide, KeyModifiers.Control, nameof(FolderTreeCommand.RecursiveCollapse))]
    [InlineData(Key.Enter, KeyModifiers.None, nameof(FolderTreeCommand.Toggle))]
    [InlineData(Key.Enter, KeyModifiers.Alt, nameof(FolderTreeCommand.Toggle))]
    [InlineData(Key.Enter, KeyModifiers.Control, nameof(FolderTreeCommand.RecursiveToggle))]
    [InlineData(Key.Up, KeyModifiers.Shift, nameof(FolderTreeCommand.Previous))]
    [InlineData(Key.Down, KeyModifiers.Alt, nameof(FolderTreeCommand.Next))]
    [InlineData(Key.PageDown, KeyModifiers.None, nameof(FolderTreeCommand.PageDown))]
    [InlineData(Key.PageUp, KeyModifiers.None, nameof(FolderTreeCommand.PageUp))]
    [InlineData(Key.PageUp, KeyModifiers.Control, nameof(FolderTreeCommand.None))]
    [InlineData(Key.PageDown, KeyModifiers.Control, nameof(FolderTreeCommand.None))]
    [InlineData(Key.Left, KeyModifiers.Alt, nameof(FolderTreeCommand.None))]
    [InlineData(Key.Right, KeyModifiers.Alt, nameof(FolderTreeCommand.None))]
    [InlineData(Key.Up, KeyModifiers.Alt, nameof(FolderTreeCommand.None))]
    [InlineData(Key.Home, KeyModifiers.Alt, nameof(FolderTreeCommand.None))]
    [InlineData(Key.Home, KeyModifiers.None, nameof(FolderTreeCommand.None))]
    [InlineData(Key.End, KeyModifiers.None, nameof(FolderTreeCommand.None))]
    [InlineData(Key.Space, KeyModifiers.None, nameof(FolderTreeCommand.None))]
    [InlineData(Key.F2, KeyModifiers.None, nameof(FolderTreeCommand.None))]
    [InlineData(Key.Delete, KeyModifiers.Shift, nameof(FolderTreeCommand.None))]
    [InlineData(Key.C, KeyModifiers.Control, nameof(FolderTreeCommand.None))]
    public void キーを操作へ対応付ける(Key key, KeyModifiers modifiers, string expected)
        => Assert.Equal(expected, FolderTreeKeys.Resolve(key, modifiers).ToString());

    // ---- PassesToList ----

    [Theory]
    [InlineData(Key.Home, KeyModifiers.None, true, true)]
    [InlineData(Key.End, KeyModifiers.None, true, true)]
    [InlineData(Key.Space, KeyModifiers.None, true, true)]
    [InlineData(Key.Up, KeyModifiers.None, false, true)]
    [InlineData(Key.Up, KeyModifiers.None, true, false)]
    [InlineData(Key.Down, KeyModifiers.None, true, false)]
    [InlineData(Key.Down, KeyModifiers.Control, true, false)]
    [InlineData(Key.Left, KeyModifiers.None, false, false)]
    [InlineData(Key.Right, KeyModifiers.Control, true, false)]
    [InlineData(Key.Up, KeyModifiers.Alt, false, false)]
    [InlineData(Key.Down, KeyModifiers.Alt, false, false)]
    [InlineData(Key.Home, KeyModifiers.Alt, true, false)]
    [InlineData(Key.PageDown, KeyModifiers.Alt, false, true)]
    public void 標準の移動へ渡すキーを選ぶ(Key key, KeyModifiers modifiers, bool fromRow, bool expected)
        => Assert.Equal(expected, FolderTreeKeys.PassesToList(key, modifiers, fromRow));

    // ---- Plan ----

    [Fact]
    public void 左は展開した行を閉じ_それ以外は親へ移る()
    {
        var tree = new Tree();

        AssertPlan(tree.Plan(tree.A2, FolderTreeCommand.CollapseOrParent), null, (tree.A2, false));
        AssertPlan(tree.Plan(tree.A1, FolderTreeCommand.CollapseOrParent), tree.A);
        AssertPlan(tree.Plan(tree.A2X, FolderTreeCommand.CollapseOrParent), tree.A2);

        tree.Close(tree.Root);
        Assert.False(tree.Plan(tree.Root, FolderTreeCommand.CollapseOrParent).Handled);
    }

    [Fact]
    public void 右は閉じた行を開き_それ以外は次の行へ移る()
    {
        var tree = new Tree();

        AssertPlan(tree.Plan(tree.A1, FolderTreeCommand.ExpandOrNext), null, (tree.A1, true));
        AssertPlan(tree.Plan(tree.A, FolderTreeCommand.ExpandOrNext), tree.A1);
        AssertPlan(tree.Plan(tree.A2X, FolderTreeCommand.ExpandOrNext), tree.B);
        Assert.False(tree.Plan(tree.B, FolderTreeCommand.ExpandOrNext).Handled);
    }

    [Fact]
    public void テンキーの足すは閉じた行だけを開く()
    {
        var tree = new Tree();

        AssertPlan(tree.Plan(tree.A1, FolderTreeCommand.Expand), null, (tree.A1, true));
        Assert.False(tree.Plan(tree.A, FolderTreeCommand.Expand).Handled);
    }

    [Fact]
    public void 上下は端では処理しない()
    {
        var tree = new Tree();

        Assert.False(tree.Plan(tree.Root, FolderTreeCommand.Previous).Handled);
        Assert.False(tree.Plan(tree.B, FolderTreeCommand.Next).Handled);
        AssertPlan(tree.Plan(tree.B, FolderTreeCommand.Previous), tree.A2X);
    }

    [Theory]
    [InlineData(nameof(FolderTreeCommand.None))]
    [InlineData(nameof(FolderTreeCommand.PageUp))]
    [InlineData(nameof(FolderTreeCommand.PageDown))]
    public void 表示範囲が要るコマンドと無指定は処理しない(string commandName)
    {
        var tree = new Tree();
        var command = Enum.Parse<FolderTreeCommand>(commandName);

        Assert.False(tree.Plan(tree.A, command).Handled);
    }

    [Fact]
    public void 再帰の開閉は読み込み済みの子孫を親から順に変える()
    {
        var tree = new Tree();
        tree.Close(tree.A, tree.A2);

        AssertPlan(
            tree.Plan(tree.A, FolderTreeCommand.RecursiveExpand),
            null,
            (tree.A, true),
            (tree.A1, true),
            (tree.A2, true));

        tree = new Tree();
        AssertPlan(
            tree.Plan(tree.A, FolderTreeCommand.RecursiveCollapse),
            null,
            (tree.A, false),
            (tree.A2, false));
    }

    [Fact]
    public void 畳むものが無い行の割り算は親の部分木を畳み選択を変えない()
    {
        var tree = new Tree();

        AssertPlan(
            tree.Plan(tree.A1, FolderTreeCommand.RecursiveCollapse),
            null,
            (tree.A, false),
            (tree.A2, false));
    }

    [Fact]
    public void 開くものが無い行の掛け算は親の部分木を開き選択を変えない()
    {
        var tree = new Tree();

        AssertPlan(tree.Plan(tree.A2X, FolderTreeCommand.RecursiveExpand), null, (tree.A1, true));
    }

    [Fact]
    public void 全て展開済みなら掛け算はどの親にも変更が無く処理しない()
    {
        var tree = new Tree();
        var rows = tree.Rows;

        var plan = FolderTreeKeys.Plan(rows, rows.IndexOf(tree.A2X), FolderTreeCommand.RecursiveExpand, _ => true);

        Assert.False(plan.Handled);
    }

    [Fact]
    public void Ctrl右は開くものがどこにも無ければ次の行へ移る()
    {
        var tree = new Tree();
        var rows = tree.Rows;

        var plan = FolderTreeKeys.Plan(rows, rows.IndexOf(tree.A2X), FolderTreeCommand.RecursiveExpandOrNext, _ => true);

        AssertPlan(plan, tree.B);
    }

    [Fact]
    public void Enterは開閉を切り替え_子の無い行では選択を変えずに親を畳む()
    {
        var tree = new Tree();

        AssertPlan(tree.Plan(tree.A1, FolderTreeCommand.Toggle), null, (tree.A1, true));
        AssertPlan(tree.Plan(tree.A2, FolderTreeCommand.Toggle), null, (tree.A2, false));
        AssertPlan(tree.Plan(tree.A2X, FolderTreeCommand.Toggle), null, (tree.A2, false));
        AssertPlan(tree.Plan(tree.A2X, FolderTreeCommand.RecursiveToggle), null, (tree.A2, false));
        AssertPlan(
            tree.Plan(tree.A, FolderTreeCommand.RecursiveToggle),
            null,
            (tree.A, false),
            (tree.A2, false));
    }
}
