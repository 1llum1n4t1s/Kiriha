using System.Collections.Generic;
using Avalonia.Input;
using Kiriha.Models;

namespace Kiriha.Controls;

/// <summary>フォルダーツリーの行で扱うキー操作。</summary>
internal enum FolderTreeCommand
{
    None,
    Previous,
    Next,
    PageUp,
    PageDown,
    CollapseOrParent,
    Expand,
    ExpandOrNext,
    RecursiveExpandOrNext,
    RecursiveExpand,
    RecursiveCollapse,
    Toggle,
    RecursiveToggle,
}

/// <summary>キー操作の結果として行う開閉と選択の移動。</summary>
/// <param name="Handled">キーを消費するか。</param>
/// <param name="Changes">この順に設定する展開状態。</param>
/// <param name="Select">選択してフォーカスを移すノード。移さないなら null。</param>
internal sealed record FolderTreeKeyPlan(
    bool Handled,
    IReadOnlyList<(FolderTreeNode Node, bool IsExpanded)> Changes,
    FolderTreeNode? Select);

/// <summary>
/// フォルダーツリーのキー操作の判定（画面に依存しない部分）。
/// 開閉のキーは、行そのもので変えるものが無ければ親、その親へと順に試す（TreeView でキーが親の項目へ
/// 伝わっていた動きと同じ）。親を畳んで元の行が隠れても、選択（＝タブの場所）は移さない。
/// </summary>
internal static class FolderTreeKeys
{
    private static readonly FolderTreeKeyPlan NotHandled = new(false, [], null);

    /// <summary>戻る / 進む / 上へ / ホームとして、ウィンドウ側へ流すキー。</summary>
    public static bool PassesToWindow(Key key, KeyModifiers modifiers)
        => modifiers.HasFlag(KeyModifiers.Alt) && key is Key.Left or Key.Right or Key.Up or Key.Home;

    /// <summary>行や行の中で処理されなかったキーを、ListBox の標準処理へ渡すか。標準の移動は左右キーや
    /// Alt 付きの方向キーも消費して選択し直すので渡さない。行の上下キーは、端で処理しなかった分も渡さない。</summary>
    public static bool PassesToList(Key key, KeyModifiers modifiers, bool fromRow)
    {
        var isAltNavigation = modifiers.HasFlag(KeyModifiers.Alt) && (key == Key.Down || PassesToWindow(key, modifiers));
        var isRowArrow = fromRow && key is Key.Up or Key.Down;
        return !(isAltNavigation || isRowArrow || key is Key.Left or Key.Right);
    }

    public static FolderTreeCommand Resolve(Key key, KeyModifiers modifiers)
    {
        if (PassesToWindow(key, modifiers))
        {
            return FolderTreeCommand.None;
        }

        var control = modifiers.HasFlag(KeyModifiers.Control);
        return key switch
        {
            Key.Up => FolderTreeCommand.Previous,
            Key.Down => FolderTreeCommand.Next,
            // Ctrl 付きの PageUp / PageDown は ScrollViewer のスクロールに任せる
            Key.PageUp when !control => FolderTreeCommand.PageUp,
            Key.PageDown when !control => FolderTreeCommand.PageDown,
            Key.Left or Key.Subtract => FolderTreeCommand.CollapseOrParent,
            Key.Right => control ? FolderTreeCommand.RecursiveExpandOrNext : FolderTreeCommand.ExpandOrNext,
            Key.Add => FolderTreeCommand.Expand,
            Key.Multiply => FolderTreeCommand.RecursiveExpand,
            Key.Divide => FolderTreeCommand.RecursiveCollapse,
            Key.Enter => control ? FolderTreeCommand.RecursiveToggle : FolderTreeCommand.Toggle,
            _ => FolderTreeCommand.None,
        };
    }

    /// <summary><paramref name="index"/> の行で <paramref name="command"/> を実行する内容を決める。
    /// ページ移動は表示範囲が要るので <see cref="PageTarget"/> を使う。</summary>
    /// <param name="rows">表示中の行（<see cref="FolderTreeNode.Depth"/> 設定済みの深さ優先順）。</param>
    /// <param name="isExpanded">ノードの現在の展開状態。</param>
    public static FolderTreeKeyPlan Plan(
        IReadOnlyList<FolderTreeNode> rows,
        int index,
        FolderTreeCommand command,
        Func<FolderTreeNode, bool> isExpanded)
    {
        var node = rows[index];
        var canExpand = node.Children.Count > 0 && !isExpanded(node);
        return command switch
        {
            FolderTreeCommand.Previous => SelectRow(rows, index - 1),
            FolderTreeCommand.Next => SelectRow(rows, index + 1),
            FolderTreeCommand.CollapseOrParent => node.Children.Count > 0 && isExpanded(node)
                ? Change(node, false)
                : SelectRow(rows, ParentIndex(rows, index, node.Depth)),
            FolderTreeCommand.Expand => canExpand ? Change(node, true) : NotHandled,
            FolderTreeCommand.ExpandOrNext => canExpand ? Change(node, true) : SelectRow(rows, index + 1),
            FolderTreeCommand.RecursiveExpandOrNext =>
                Climb(rows, index, c => SubtreeChanges(c, true, isExpanded)) ?? SelectRow(rows, index + 1),
            FolderTreeCommand.RecursiveExpand =>
                Climb(rows, index, c => SubtreeChanges(c, true, isExpanded)) ?? NotHandled,
            FolderTreeCommand.RecursiveCollapse =>
                Climb(rows, index, c => SubtreeChanges(c, false, isExpanded)) ?? NotHandled,
            FolderTreeCommand.Toggle =>
                Climb(rows, index, c => c.Children.Count > 0 ? [(c, !isExpanded(c))] : []) ?? NotHandled,
            FolderTreeCommand.RecursiveToggle =>
                Climb(rows, index, c => SubtreeChanges(c, !isExpanded(c), isExpanded)) ?? NotHandled,
            _ => NotHandled,
        };
    }

    /// <summary><paramref name="before"/> より手前で、深さが <paramref name="depth"/> より小さい最初の行（親の行）。
    /// 無ければ -1。</summary>
    public static int ParentIndex(IReadOnlyList<FolderTreeNode> rows, int before, int depth)
    {
        var index = before - 1;
        while (index >= 0 && rows[index].Depth >= depth)
        {
            index--;
        }

        return index;
    }

    /// <summary>
    /// エクスプローラーと同じページ移動の行き先。表示範囲の端の行より手前にいれば端の行へ、
    /// 端の行にいれば 1 画面ぶん先へ進む。
    /// </summary>
    /// <param name="firstVisible">全体が見えている最初の行（無ければ -1）。</param>
    /// <param name="lastVisible">全体が見えている最後の行（無ければ -1）。</param>
    public static int PageTarget(int current, int firstVisible, int lastVisible, int count, bool down)
    {
        var page = Math.Max(1, lastVisible - firstVisible);
        if (down)
        {
            return current < lastVisible ? lastVisible : Math.Min(count - 1, current + page);
        }

        return firstVisible >= 0 && current > firstVisible ? firstVisible : Math.Max(0, current - page);
    }

    private static FolderTreeKeyPlan SelectRow(IReadOnlyList<FolderTreeNode> rows, int index)
        => index >= 0 && index < rows.Count ? new(true, [], rows[index]) : NotHandled;

    private static FolderTreeKeyPlan Change(FolderTreeNode node, bool isExpanded)
        => new(true, [(node, isExpanded)], null);

    /// <summary>行から親へ順に、最初に変更のある行を探して開閉だけを返す。どこにも無ければ null。</summary>
    private static FolderTreeKeyPlan? Climb(
        IReadOnlyList<FolderTreeNode> rows,
        int index,
        Func<FolderTreeNode, List<(FolderTreeNode Node, bool IsExpanded)>> changesFor)
    {
        for (var i = index; i >= 0; i = ParentIndex(rows, i, rows[i].Depth))
        {
            var changes = changesFor(rows[i]);
            if (changes.Count > 0)
            {
                return new(true, changes, null);
            }
        }

        return null;
    }

    /// <summary>読み込み済みの部分木のうち、子を持ち展開状態が <paramref name="expand"/> と違うノードを親から順に返す。</summary>
    private static List<(FolderTreeNode Node, bool IsExpanded)> SubtreeChanges(
        FolderTreeNode root,
        bool expand,
        Func<FolderTreeNode, bool> isExpanded)
    {
        var changes = new List<(FolderTreeNode, bool)>();
        var pending = new Stack<FolderTreeNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (node.Children.Count == 0)
            {
                continue;
            }

            if (isExpanded(node) != expand)
            {
                changes.Add((node, expand));
            }

            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                pending.Push(node.Children[i]);
            }
        }

        return changes;
    }
}
