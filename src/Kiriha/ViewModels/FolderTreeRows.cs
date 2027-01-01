using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Collections;
using Kiriha.Models;

namespace Kiriha.ViewModels;

public sealed class FolderTreeRows : AvaloniaList<FolderTreeNode>
{
    private readonly Dictionary<object, FolderTreeNode> _parentsByChildren = new(ReferenceEqualityComparer.Instance);

    private int _changing;

    public bool IsChanging => _changing > 0;

    public void SetRoot(FolderTreeNode root)
    {
        RemoveRows(0, Count);
        root.Depth = 0;
        var rows = new List<FolderTreeNode> { root };
        CollectVisibleDescendants(root, rows);
        InsertRows(0, rows);
    }

    private static void CollectVisibleDescendants(FolderTreeNode parent, List<FolderTreeNode> into)
    {
        if (!parent.IsExpanded)
        {
            return;
        }

        foreach (var child in parent.Children)
        {
            CollectSubtree(child, parent.Depth + 1, into);
        }
    }

    private static void CollectSubtree(FolderTreeNode node, int depth, List<FolderTreeNode> into)
    {
        node.Depth = depth;
        into.Add(node);
        CollectVisibleDescendants(node, into);
    }

    private int SubtreeEnd(int index)
    {
        var depth = this[index].Depth;
        var end = index + 1;
        while (end < Count && this[end].Depth > depth)
        {
            end++;
        }

        return end;
    }

    private void InsertRows(int index, List<FolderTreeNode> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        foreach (var node in rows)
        {
            node.PropertyChanged += Node_PropertyChanged;
            node.Children.CollectionChanged += Children_CollectionChanged;
            _parentsByChildren[node.Children] = node;
        }

        _changing++;
        try { InsertRange(index, rows); }
        finally { _changing--; }
    }

    private void RemoveRows(int index, int count)
    {
        if (count == 0)
        {
            return;
        }

        for (var i = index; i < index + count; i++)
        {
            var node = this[i];
            node.PropertyChanged -= Node_PropertyChanged;
            node.Children.CollectionChanged -= Children_CollectionChanged;
            _parentsByChildren.Remove(node.Children);
        }

        _changing++;
        try { RemoveRange(index, count); }
        finally { _changing--; }
    }

    private void Node_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FolderTreeNode.IsExpanded) && sender is FolderTreeNode node)
        {
            RebuildDescendants(node);
        }
    }

    private void RebuildDescendants(FolderTreeNode parent)
    {
        var index = IndexOf(parent);
        if (index < 0)
        {
            return;
        }

        RemoveRows(index + 1, SubtreeEnd(index) - index - 1);
        var rows = new List<FolderTreeNode>();
        CollectVisibleDescendants(parent, rows);
        InsertRows(index + 1, rows);
    }

    private void Children_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (sender is null || !_parentsByChildren.TryGetValue(sender, out var parent) || !parent.IsExpanded)
        {
            return;
        }

        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                InsertChildren(parent, e.NewStartingIndex, e.NewItems!.Count);
                break;
            case NotifyCollectionChangedAction.Remove:
                RemoveSubtrees(e.OldItems!.Cast<FolderTreeNode>());
                break;
            default:
                RebuildDescendants(parent);
                break;
        }
    }

    private void InsertChildren(FolderTreeNode parent, int childIndex, int childCount)
    {
        var next = childIndex + childCount;
        var at = next < parent.Children.Count
            ? IndexOf(parent.Children[next])
            : SubtreeEnd(IndexOf(parent));
        var rows = new List<FolderTreeNode>();
        for (var i = childIndex; i < next; i++)
        {
            CollectSubtree(parent.Children[i], parent.Depth + 1, rows);
        }

        InsertRows(at, rows);
    }

    private void RemoveSubtrees(IEnumerable<FolderTreeNode> nodes)
    {
        foreach (var node in nodes)
        {
            var index = IndexOf(node);
            if (index >= 0)
            {
                RemoveRows(index, SubtreeEnd(index) - index);
            }
        }
    }
}
