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

internal sealed class FolderTreeAutomation(FolderTreeList tree, Control anchor)
{
    private readonly ConditionalWeakTable<FolderTreeNode, FolderTreeNodeAutomationPeer> _peers = new();

    public FolderTreeList Tree { get; } = tree;

    public AutomationPeer ListPeer => ControlAutomationPeer.CreatePeerForElement(Tree);

    private IReadOnlyList<FolderTreeNode> Rows => Tree.ItemsSource as IReadOnlyList<FolderTreeNode> ?? [];

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_automationPeer")]
    internal static extern ref AutomationPeer? PeerField(Control control);

    public static AutomationPeer? PeerForPart(Control part)
        => part.FindAncestorOfType<FolderTreeRow>(includeSelf: true) is { Node: { } node, Owner: { } owner }
            ? owner.Automation.PeerOf(node)
            : null;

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

    protected override bool TrySetParent(AutomationPeer? parent) => true;

    protected override IReadOnlyList<AutomationPeer> GetChildrenCore()
    {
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
