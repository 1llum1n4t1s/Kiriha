using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Kiriha.Models;

namespace Kiriha.Controls;

// 読み上げの階層は行ではなくノードで組む。行は仮想化で再利用され、親の行が実体化していないこともあるため。
//
// 座標からの要素の取得は、一番深いコントロールの部品を返す（IsHitTestVisible は関係しない）。コントロール既定の
// 部品は親をたどれず UI Automation の FromPoint が失敗するので、行の中の部品はすべてノードの部品を返す。

/// <summary>行の中にあって、読み上げではノードそのものとして扱う部品。</summary>
public interface IFolderTreeRowPart;

public sealed class FolderTreeRowBorder : Border, IFolderTreeRowPart
{
    protected override Type StyleKeyOverride => typeof(Border);

    protected override AutomationPeer OnCreateAutomationPeer()
        => FolderTreeAutomation.PeerForPart(this) ?? base.OnCreateAutomationPeer();
}

public sealed class FolderTreeRowGrid : Grid, IFolderTreeRowPart
{
    protected override Type StyleKeyOverride => typeof(Grid);

    protected override AutomationPeer OnCreateAutomationPeer()
        => FolderTreeAutomation.PeerForPart(this) ?? base.OnCreateAutomationPeer();
}

public sealed class FolderTreeRowPresenter : ContentPresenter, IFolderTreeRowPart
{
    protected override Type StyleKeyOverride => typeof(ContentPresenter);

    protected override AutomationPeer OnCreateAutomationPeer()
        => FolderTreeAutomation.PeerForPart(this) ?? base.OnCreateAutomationPeer();
}

public sealed class FolderTreeRowPanel : StackPanel, IFolderTreeRowPart
{
    protected override Type StyleKeyOverride => typeof(StackPanel);

    protected override AutomationPeer OnCreateAutomationPeer()
        => FolderTreeAutomation.PeerForPart(this) ?? base.OnCreateAutomationPeer();
}

public sealed class FolderTreeRowText : TextBlock, IFolderTreeRowPart
{
    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override AutomationPeer OnCreateAutomationPeer()
        => FolderTreeAutomation.PeerForPart(this) ?? base.OnCreateAutomationPeer();
}

public sealed class FolderTreeRowImage : Image, IFolderTreeRowPart
{
    protected override Type StyleKeyOverride => typeof(Image);

    protected override AutomationPeer OnCreateAutomationPeer()
        => FolderTreeAutomation.PeerForPart(this) ?? base.OnCreateAutomationPeer();
}

/// <summary>1 つのツリーのノードの読み上げ部品を管理する。読み上げ側が問い合わせるまで作らない。</summary>
/// <remarks>
/// Avalonia の ControlAutomationPeer は所有者のイベントを部品ごとに購読し、解除する手段が無い。画面座標への変換に
/// 要るので所有者は外せないため、大きさの変わらない専用のコントロールを所有者にして通知が出ないようにする。
/// 作った部品はツリーが破棄されるまで残る。
/// </remarks>
internal sealed class FolderTreeAutomation(FolderTreeList tree, Control anchor)
{
    private readonly ConditionalWeakTable<FolderTreeNode, FolderTreeNodeAutomationPeer> _peers = new();

    public FolderTreeList Tree { get; } = tree;

    public AutomationPeer ListPeer => ControlAutomationPeer.CreatePeerForElement(Tree);

    private IReadOnlyList<FolderTreeNode> Rows => Tree.ItemsSource as IReadOnlyList<FolderTreeNode> ?? [];

    /// <summary>Control が 1 回だけ作って保持する読み上げ部品。Avalonia にフィールドが無くなると
    /// <see cref="MissingFieldException"/> になる（テストで確かめる）。</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_automationPeer")]
    internal static extern ref AutomationPeer? PeerField(Control control);

    /// <summary>行の部品が返すノードの読み上げ部品。行に属していなければ null。</summary>
    public static AutomationPeer? PeerForPart(Control part)
        => part.FindAncestorOfType<FolderTreeRow>(includeSelf: true) is { Node: { } node, Owner: { } owner }
            ? owner.Automation.PeerOf(node)
            : null;

    /// <summary>行を別のノードに使い回すので、行と中の部品が保持する読み上げ部品を捨てる。</summary>
    public static void ResetRowPeers(FolderTreeRow row)
    {
        PeerField(row) = null;
        foreach (var part in row.GetVisualDescendants().OfType<Control>().Where(c => c is IFolderTreeRowPart))
        {
            PeerField(part) = null;
        }
    }

    public FolderTreeNodeAutomationPeer PeerOf(FolderTreeNode node)
        => _peers.GetValue(node, n => new FolderTreeNodeAutomationPeer(anchor, this, n));

    /// <summary>表示中のノードの親の部品。ルートの親は一覧、表示に無いノードは null。</summary>
    public AutomationPeer? FindParent(FolderTreeNode node)
    {
        var index = Tree.Items.IndexOf(node);
        if (index < 0)
        {
            return null;
        }

        var parent = FolderTreeKeys.ParentIndex(Rows, index, node.Depth);
        return parent < 0 ? ListPeer : PeerOf(Rows[parent]);
    }

    public void NodeChanged(FolderTreeNode node)
    {
        if (_peers.TryGetValue(node, out var peer))
        {
            peer.Refresh();
        }
    }

    /// <summary>増減した行の親の子一覧を作り直させる。</summary>
    public void RowsChanged(NotifyCollectionChangedEventArgs e)
    {
        var (changed, index) = e.NewItems is { } added ? (added, e.NewStartingIndex) : (e.OldItems, e.OldStartingIndex);
        var rows = Rows;
        var parent = changed is [FolderTreeNode first, ..]
            ? FolderTreeKeys.ParentIndex(rows, Math.Min(index, rows.Count), first.Depth)
            : -1;
        if (parent >= 0)
        {
            NodeChanged(rows[parent]);
        }
        else
        {
            (ListPeer as FolderTreeListAutomationPeer)?.Refresh();
        }
    }

    public void SelectionChanged(IList removed, IList added)
    {
        RaiseSelection(removed, false);
        RaiseSelection(added, true);
    }

    private void RaiseSelection(IList nodes, bool isSelected)
    {
        foreach (var node in nodes.OfType<FolderTreeNode>())
        {
            if (_peers.TryGetValue(node, out var peer))
            {
                peer.RaisePropertyChangedEvent(
                    SelectionItemPatternIdentifiers.IsSelectedProperty, !isSelected, isSelected);
            }
        }
    }
}

/// <summary>ツリー全体の部品。子はルートのノードとスクロールバー。</summary>
internal sealed class FolderTreeListAutomationPeer(FolderTreeList tree) : ControlAutomationPeer(tree), ISelectionProvider
{
    public bool CanSelectMultiple => false;

    public bool IsSelectionRequired => false;

    public IReadOnlyList<AutomationPeer> GetSelection()
        => tree.SelectedItem is FolderTreeNode node ? [tree.Automation.PeerOf(node)] : [];

    internal void Refresh() => InvalidateChildren();

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tree;

    protected override string GetClassNameCore() => nameof(TreeView);

    protected override IReadOnlyList<AutomationPeer> GetChildrenCore()
    {
        var children = new List<AutomationPeer>();
        if (tree.ItemsSource is IReadOnlyList<FolderTreeNode> { Count: > 0 } rows)
        {
            children.Add(tree.Automation.PeerOf(rows[0]));
        }

        if (tree.Scroll is ScrollViewer viewer)
        {
            children.AddRange(viewer.GetVisualDescendants()
                .OfType<ScrollBar>()
                .Where(bar => bar.TemplatedParent == viewer)
                .Select(CreatePeerForElement));
        }

        return children;
    }
}

/// <summary>ノード単位の行の部品。行が実体化していなくても親子をたどれる。</summary>
internal sealed class FolderTreeNodeAutomationPeer(Control anchor, FolderTreeAutomation automation, FolderTreeNode node)
    : ControlAutomationPeer(anchor), IExpandCollapseProvider, ISelectionItemProvider
{
    private AutomationPeer? _parent;
    private ExpandCollapseState _reportedState = StateOf(node);

    private FolderTreeList Tree => automation.Tree;

    private Control? Row => Tree.ContainerFromItem(node);

    public ExpandCollapseState ExpandCollapseState => StateOf(node);

    public bool ShowsMenu => false;

    public bool IsSelected => ReferenceEquals(Tree.SelectedItem, node);

    public ISelectionProvider? SelectionContainer => automation.ListPeer.GetProvider<ISelectionProvider>();

    /// <summary>開く。選択は変えず、キーボードフォーカスをこの行へ移す（TreeView と同じ）。</summary>
    public void Expand() => SetExpanded(true);

    public void Collapse() => SetExpanded(false);

    public void Select() => Tree.SelectedItem = node;

    public void AddToSelection() => Select();

    public void RemoveFromSelection()
    {
        if (IsSelected)
        {
            Tree.SelectedItem = null;
        }
    }

    internal void Refresh()
    {
        InvalidateChildren();
        var state = ExpandCollapseState;
        if (state != _reportedState)
        {
            var old = _reportedState;
            _reportedState = state;
            RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty, old, state);
        }
    }

    protected override AutomationPeer? GetParentCore() => _parent ??= automation.FindParent(node);

    // 基底は子の一覧を作り直すときに親を付け替える。親はノードから決めるので無視する
    protected override bool TrySetParent(AutomationPeer? parent) => true;

    protected override IReadOnlyList<AutomationPeer> GetChildrenCore()
    {
        // 入力行の入力欄は行の子にする。そうしないと入力欄の部品が親をたどれない
        if (node is NewTreeItemNode)
        {
            return Row?.GetVisualDescendants().OfType<TextBox>().Select(CreatePeerForElement).ToArray() ?? [];
        }

        if (!node.IsExpanded)
        {
            return [];
        }

        return node.Children.Select(child =>
        {
            var peer = automation.PeerOf(child);
            peer._parent = this;
            return (AutomationPeer)peer;
        }).ToArray();
    }

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TreeItem;

    protected override string GetClassNameCore() => nameof(TreeViewItem);

    protected override string? GetNameCore() => node.Name;

    protected override string? GetAutomationIdCore() => null;

    protected override string? GetHelpTextCore() => null;

    protected override AutomationPeer? GetLabeledByCore() => null;

    protected override bool IsEnabledCore() => Tree.IsEffectivelyEnabled;

    protected override bool IsKeyboardFocusableCore() => true;

    protected override bool HasKeyboardFocusCore() => Row?.IsKeyboardFocusWithin == true;

    protected override bool IsOffscreenCore() => Row is not { IsEffectivelyVisible: true } row || !InViewport(row);

    protected override bool ShowContextMenuCore() => false;

    protected override Rect GetBoundingRectangleCore()
    {
        if (Row is not { } row || !InViewport(row) || TopLevel.GetTopLevel(row) is not { } top)
        {
            return default;
        }

        return row.TransformToVisual(top) is { } toTop ? new Rect(row.Bounds.Size).TransformToAABB(toTop) : default;
    }

    protected override void BringIntoViewCore() => Tree.ScrollIntoView(node);

    protected override void SetFocusCore() => Tree.FocusNode(node);

    private static ExpandCollapseState StateOf(FolderTreeNode node)
    {
        if (node.Children.Count == 0)
        {
            return ExpandCollapseState.LeafNode;
        }

        return node.IsExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
    }

    private void SetExpanded(bool value)
    {
        if (node.Children.Count > 0)
        {
            node.IsExpanded = value;
            Tree.FocusNode(node);
        }
    }

    private bool InViewport(Control row)
        => row.TranslatePoint(default, Tree) is { } top
            && top.Y + row.Bounds.Height > 0
            && top.Y < Tree.Bounds.Height;
}
