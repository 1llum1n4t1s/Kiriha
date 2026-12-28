using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Collections;
using Kiriha.Models;

namespace Kiriha.ViewModels;

/// <summary>
/// サイドバーのフォルダーツリーで表示中のノードを、深さ優先で 1 本に並べた行の一覧（仮想化リストの ItemsSource）。
/// ノードの展開状態と子の一覧に追従し、一覧は行を作った側だけが書き換える（利用側は読み取りと通知の購読のみ）。
/// 行が減ったことは <c>CollectionChanged</c> の Remove で分かる。
/// 購読するのは行に出ているノードだけで、行から外すときに解除する。隠れている間の変化は再び展開したときに読み直す。
/// UI スレッドから使うこと。
/// </summary>
public sealed class FolderTreeRows : AvaloniaList<FolderTreeNode>
{
    /// <summary>行に出ているノードを、子の一覧から引けるようにする（子の変更通知は一覧が送り元になる）。</summary>
    private readonly Dictionary<object, FolderTreeNode> _parentsByChildren = new(ReferenceEqualityComparer.Instance);

    private int _changing;

    /// <summary>行を足し引きしている最中か。一覧はこの間に選択の変化を同期的に通知する。</summary>
    public bool IsChanging => _changing > 0;

    /// <summary>ルートを差し替え、展開状態どおりに行を作り直す。</summary>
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

    /// <summary>index の行の部分木の直後の位置。</summary>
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

    /// <summary>まとめて挿入し、変更通知を 1 回にする。</summary>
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

    /// <summary>parent より下の行を、現在の展開状態と子の一覧から作り直す。</summary>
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

    /// <summary>追加された子（とその表示中の子孫）を、次の兄弟の行の手前へ差し込む。</summary>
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
