using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kiriha.Models;

namespace Kiriha.Controls;

public sealed class FolderTreeNodeEventArgs(FolderTreeNode node) : EventArgs
{
    public FolderTreeNode Node { get; } = node;
}

public sealed class FolderTreeList : ListBox
{
    public static readonly StyledProperty<int> IconGenerationProperty =
        AvaloniaProperty.Register<FolderTreeList, int>(nameof(IconGeneration));

    private readonly Control _peerAnchor = new()
    {
        Width = 0,
        Height = 0,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
    };

    private FolderTreeRow? _focusedRow;
    private FolderTreeAutomation? _automation;
    private bool _isRestorePosted;
    private bool _isRestoringSelection;
    private bool _isScrollPending;

    static FolderTreeList()
    {
        ItemsPanelProperty.OverrideDefaultValue<FolderTreeList>(new FuncTemplate<Panel?>(() => new FolderTreePanel()));
        KeyboardNavigation.TabOnceActiveElementProperty.OverrideMetadata<FolderTreeList>(
            new StyledPropertyMetadata<IInputElement?>(
                coerce: (o, value) => o is FolderTreeList { _focusedRow: { } row } ? row : value));
    }

    public FolderTreeList()
    {
        Classes.Add("foldertree");
        AutoScrollToSelectedItem = false;
        ItemsView.CollectionChanged += Rows_CollectionChanged;
        SelectionChanged += (_, e) =>
        {
            _automation?.SelectionChanged(e.RemovedItems, e.AddedItems);
            if (e.AddedItems.Count > 0 && !_isRestoringSelection)
            {
                ScrollToSelection();
            }
        };
    }

    public event EventHandler? SelectionRestoreRequested;

    public event EventHandler<FolderTreeNodeEventArgs>? IconRequested;

    public int IconGeneration
    {
        get => GetValue(IconGenerationProperty);
        set => SetValue(IconGenerationProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(ListBox);

    internal FolderTreeAutomation Automation => _automation ??= new FolderTreeAutomation(this, _peerAnchor);

    public void FocusNode(FolderTreeNode node, NavigationMethod method = NavigationMethod.Unspecified)
    {
        ScrollIntoView(node);
        ContainerFromItem(node)?.Focus(method);
    }

    internal void RestoreSelection(FolderTreeNode node)
    {
        _isRestoringSelection = true;
        try
        {
            SelectedItem = node;
        }
        finally
        {
            _isRestoringSelection = false;
        }
    }

    internal void HandleRowKey(FolderTreeRow row, KeyEventArgs e)
    {
        var command = FolderTreeKeys.Resolve(e.Key, e.KeyModifiers);
        var index = IndexFromContainer(row);
        if (command == FolderTreeCommand.None || index < 0 || ItemsSource is not IReadOnlyList<FolderTreeNode> rows)
        {
            return;
        }

        if (command is FolderTreeCommand.PageUp or FolderTreeCommand.PageDown)
        {
            e.Handled = true;
            MoveByPage(rows, index, command == FolderTreeCommand.PageDown);
            return;
        }

        var plan = FolderTreeKeys.Plan(rows, index, command, static node => node.IsExpanded);
        e.Handled = plan.Handled;
        Apply(plan);
    }

    internal void NotifyNodeChanged(FolderTreeNode node) => _automation?.NodeChanged(node);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (FolderTreeKeys.PassesToList(e.Key, e.KeyModifiers, e.Source is FolderTreeRow))
        {
            base.OnKeyDown(e);
        }
    }

    protected override bool ShouldTriggerSelection(Visual selectable, KeyEventArgs eventArgs)
        => eventArgs.Key != Key.Enter && base.ShouldTriggerSelection(selectable, eventArgs);

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        var row = (e.Source as Visual)?.FindAncestorOfType<FolderTreeRow>(true);
        _focusedRow = row ?? _focusedRow;
        base.OnGotFocus(e);
        if (row is not null)
        {
            KeyboardNavigation.SetTabOnceActiveElement(this, row);
        }
    }

    protected override void OnApplyTemplate(Avalonia.Controls.Primitives.TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (!VisualChildren.Contains(_peerAnchor))
        {
            VisualChildren.Add(_peerAnchor);
        }
    }

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        recycleKey = item is NewTreeItemNode ? "input" : "row";
        return item is not FolderTreeRow;
    }

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey)
        => new FolderTreeRow();

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        if (container is FolderTreeRow row && item is FolderTreeNode node)
        {
            row.Attach(this, node);
        }

        base.PrepareContainerForItemOverride(container, item, index);
    }

    protected override void ContainerForItemPreparedOverride(Control container, object? item, int index)
    {
        base.ContainerForItemPreparedOverride(container, item, index);
        if (item is FolderTreeNode node)
        {
            RequestIcon(node);
        }
    }

    protected override void ClearContainerForItemOverride(Control container)
    {
        if (container is FolderTreeRow row)
        {
            row.Detach();
            if (row == _focusedRow)
            {
                _focusedRow = null;
                Dispatcher.UIThread.Post(ResetTabStop);
            }
        }

        base.ClearContainerForItemOverride(container);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IconGenerationProperty)
        {
            RequestAllIcons();
        }
        else if (change.Property == IsVisibleProperty && IsVisible && _isScrollPending)
        {
            Dispatcher.UIThread.Post(ScrollToSelection, DispatcherPriority.Loaded);
        }
    }

    protected override void OnLoaded(Avalonia.Interactivity.RoutedEventArgs e)
    {
        base.OnLoaded(e);
        _isScrollPending = true;
        PostSelectionRestore();
    }

    private void ResetTabStop()
    {
        if (_focusedRow is null)
        {
            KeyboardNavigation.SetTabOnceActiveElement(this, ContainerFromIndex(SelectedIndex));
        }
    }

    private void PostSelectionRestore()
    {
        if (_isRestorePosted)
        {
            return;
        }

        _isRestorePosted = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _isRestorePosted = false;
                if (!IsLoaded)
                {
                    return;
                }

                SelectionRestoreRequested?.Invoke(this, EventArgs.Empty);
                if (_isScrollPending)
                {
                    ScrollToSelection();
                }
            },
            DispatcherPriority.Loaded);
    }

    private void ScrollToSelection()
    {
        _isScrollPending = !IsEffectivelyVisible;
        if (!_isScrollPending && SelectedItem is { } selected)
        {
            ScrollIntoView(selected);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FolderTreeListAutomationPeer(this);

    private void RequestIcon(FolderTreeNode node) => IconRequested?.Invoke(this, new FolderTreeNodeEventArgs(node));

    private void RequestAllIcons()
    {
        var rows = ItemsPanelRoot?.Children.OfType<FolderTreeRow>().ToArray() ?? [];
        foreach (var node in rows.Select(row => row.Node).OfType<FolderTreeNode>())
        {
            RequestIcon(node);
        }
    }

    private void Apply(FolderTreeKeyPlan plan)
    {
        foreach (var (node, isExpanded) in plan.Changes)
        {
            node.IsExpanded = isExpanded;
        }

        if (plan.Select is { } target)
        {
            SelectAndFocus(target);
        }
    }

    private void SelectAndFocus(FolderTreeNode node)
    {
        SelectedItem = node;
        FocusNode(node, NavigationMethod.Directional);
    }

    private void MoveByPage(IReadOnlyList<FolderTreeNode> rows, int current, bool down)
    {
        if (Scroll is not ScrollViewer viewer)
        {
            return;
        }

        var visible = GetRealizedContainers()
            .Where(row => row.TranslatePoint(default, viewer) is { } top
                && top.Y >= -0.5
                && top.Y + row.Bounds.Height <= viewer.Viewport.Height + 0.5)
            .Select(IndexFromContainer)
            .DefaultIfEmpty(-1)
            .ToArray();
        var target = FolderTreeKeys.PageTarget(current, visible.Min(), visible.Max(), rows.Count, down);
        SelectAndFocus(rows[target]);
    }

    private void Rows_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems?.OfType<NewTreeItemNode>().FirstOrDefault() is { } input)
        {
            Dispatcher.UIThread.Post(() => ScrollIntoView(input), DispatcherPriority.Loaded);
        }

        _automation?.RowsChanged(e);
        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            PostSelectionRestore();
        }
    }
}

public sealed class FolderTreePanel : VirtualizingStackPanel
{
    private double _maxWidth;

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        if (this.FindAncestorOfType<IScrollAnchorProvider>() is { } anchors)
        {
            foreach (var row in Children)
            {
                anchors.UnregisterAnchorCandidate(row);
            }
        }

        return size;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        _maxWidth = Math.Max(_maxWidth, size.Width);
        return size.WithWidth(_maxWidth);
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(items, e);
        if (e.Action != NotifyCollectionChangedAction.Add)
        {
            _maxWidth = 0;
            InvalidateMeasure();
        }
    }
}
