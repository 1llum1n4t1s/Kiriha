using System.Collections.Generic;
using Avalonia.Input;
using Kiriha.Models;

namespace Kiriha.Controls;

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

internal sealed record FolderTreeKeyPlan(
    bool Handled,
    IReadOnlyList<(FolderTreeNode Node, bool IsExpanded)> Changes,
    FolderTreeNode? Select);

internal static class FolderTreeKeys
{
    private static readonly FolderTreeKeyPlan NotHandled = new(false, [], null);

    public static bool PassesToWindow(Key key, KeyModifiers modifiers)
        => modifiers.HasFlag(KeyModifiers.Alt) && key is Key.Left or Key.Right or Key.Up or Key.Home;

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

    public static int ParentIndex(IReadOnlyList<FolderTreeNode> rows, int before, int depth)
    {
        var index = before - 1;
        while (index >= 0 && rows[index].Depth >= depth)
        {
            index--;
        }

        return index;
    }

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
