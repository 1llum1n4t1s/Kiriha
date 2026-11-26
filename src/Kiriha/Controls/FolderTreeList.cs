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

/// <summary><see cref="FolderTreeList.IconRequested"/> の対象ノード。</summary>
public sealed class FolderTreeNodeEventArgs(FolderTreeNode node) : EventArgs
{
    public FolderTreeNode Node { get; } = node;
}

/// <summary>
/// 表示中のノードを 1 本に並べた一覧（<c>ViewModels.FolderTreeRows</c>）を、仮想化したツリーとして表示する。
/// 開閉はノードの <see cref="FolderTreeNode.IsExpanded"/> を書き換えるだけで、行の増減は一覧側が行う。
/// 行の中身はデータテンプレートで与え、当たる部品には FolderTreeRowText などの行の部品を使う（読み上げのため）。
/// </summary>
public sealed class FolderTreeList : ListBox
{
    public static readonly StyledProperty<int> IconGenerationProperty =
        AvaloniaProperty.Register<FolderTreeList, int>(nameof(IconGeneration));

    /// <summary>ノードの読み上げの部品が所有者にする、画面上の大きさ 0 のコントロール（画面座標への変換に要る）。
    /// 大きさが変わると全ノードが通知を出すので、左上に固定する。</summary>
    private readonly Control _peerAnchor = new()
    {
        Width = 0,
        Height = 0,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
    };

    /// <summary>最後にキーボードフォーカスを持った行（入力行を含む）。画面外へ出ても回収させない。</summary>
    private FolderTreeRow? _focusedRow;
    private FolderTreeAutomation? _automation;
    private bool _isRestorePosted;
    private bool _isRestoringSelection;
    private bool _isScrollPending;

    static FolderTreeList()
    {
        ItemsPanelProperty.OverrideDefaultValue<FolderTreeList>(new FuncTemplate<Panel?>(() => new FolderTreePanel()));
        // 仮想化パネルは TabOnceActiveElement の行だけを画面外でも残し、値が別へ移った瞬間に回収する。
        // 値は選択の変更や上の行の増減でも書き換わる（後で戻しても間に合わない）ため、フォーカスのある行を
        // 強制値にする。一覧の外へフォーカスが出ても、戻り先（メニューを閉じたときや Shift+Tab）として保つ。
        KeyboardNavigation.TabOnceActiveElementProperty.OverrideMetadata<FolderTreeList>(
            new StyledPropertyMetadata<IInputElement?>(
                coerce: (o, value) => o is FolderTreeList { _focusedRow: { } row } ? row : value));
    }

    public FolderTreeList()
    {
        Classes.Add("foldertree");
        // 標準の自動スクロールは、選択より上の行が増減して位置がずれるたびに選択行へ戻る。
        // TreeView と同じく、選ぶノードが変わったときと表示したときだけ自分で見える位置へ移す
        AutoScrollToSelectedItem = false;
        ItemsView.CollectionChanged += Rows_CollectionChanged;
        SelectionChanged += (_, e) =>
        {
            _automation?.SelectionChanged(e.RemovedItems, e.AddedItems);
            // 選び直し（RestoreSelection）はノードが変わらないので、表示範囲を動かさない
            if (e.AddedItems.Count > 0 && !_isRestoringSelection)
            {
                ScrollToSelection();
            }
        };
    }

    /// <summary>行が追加されたあとと一覧が表示されたときに、まとめて 1 回発生する。画面側は
    /// 保持している選択を <see cref="RestoreSelection"/> で戻す。</summary>
    public event EventHandler? SelectionRestoreRequested;

    /// <summary>行が実体化・再利用されたときと <see cref="IconGeneration"/> が変わったときに、
    /// そのノードのアイコンを要求する。</summary>
    public event EventHandler<FolderTreeNodeEventArgs>? IconRequested;

    /// <summary>アイコンの世代。変わると実体化中の全行で <see cref="IconRequested"/> を呼び直す。</summary>
    public int IconGeneration
    {
        get => GetValue(IconGenerationProperty);
        set => SetValue(IconGenerationProperty, value);
    }

    /// <summary>テーマは ListBox のものを使う。型の選択子は StyleKey で一致するので、ツリー固有の見た目は
    /// <c>ListBox.foldertree</c> で指定する。</summary>
    protected override Type StyleKeyOverride => typeof(ListBox);

    internal FolderTreeAutomation Automation => _automation ??= new FolderTreeAutomation(this, _peerAnchor);

    /// <summary>ノードの行を見える位置へスクロールしてキーボードフォーカスを移す（選択は変えない）。</summary>
    public void FocusNode(FolderTreeNode node, NavigationMethod method = NavigationMethod.Unspecified)
    {
        ScrollIntoView(node);
        ContainerFromItem(node)?.Focus(method);
    }

    /// <summary>消えていた選択を戻す。表示範囲は動かさない。</summary>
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

    /// <summary>行にフォーカスがあるときのキー操作。処理したキーだけを消費する。</summary>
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

    /// <summary>実体化中の行のノードの状態が変わったことを読み上げ側へ反映する。</summary>
    internal void NotifyNodeChanged(FolderTreeNode node) => _automation?.NodeChanged(node);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (FolderTreeKeys.PassesToList(e.Key, e.KeyModifiers, e.Source is FolderTreeRow))
        {
            base.OnKeyDown(e);
        }
    }

    /// <summary>Enter は開閉に使い、行の選択のきっかけにしない。</summary>
    protected override bool ShouldTriggerSelection(Visual selectable, KeyEventArgs eventArgs)
        => eventArgs.Key != Key.Enter && base.ShouldTriggerSelection(selectable, eventArgs);

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        var row = (e.Source as Visual)?.FindAncestorOfType<FolderTreeRow>(true);
        _focusedRow = row ?? _focusedRow;
        base.OnGotFocus(e);
        if (row is not null)
        {
            // 基底は入力欄などフォーカスのある部品そのものを指すので、回収の対象になる行へ付け替える
            KeyboardNavigation.SetTabOnceActiveElement(this, row);
        }
    }

    protected override void OnApplyTemplate(Avalonia.Controls.Primitives.TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        // テンプレートの適用は視覚上の子を作り直すので、ここで足し直す
        if (!VisualChildren.Contains(_peerAnchor))
        {
            VisualChildren.Add(_peerAnchor);
        }
    }

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        // 入力行は専用のプールにして、通常の行へ転用されないようにする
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
                // ノードが一覧から無くなった。再利用される行を指したままにしない
                _focusedRow = null;
                // 仮想化パネルが行を回収している最中なので、値の変更（パネルが回収を始める）は後にする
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
            // 隠れている間に選ぶノードが変わった分は、表示されてから移す
            Dispatcher.UIThread.Post(ScrollToSelection, DispatcherPriority.Loaded);
        }
    }

    protected override void OnLoaded(Avalonia.Interactivity.RoutedEventArgs e)
    {
        base.OnLoaded(e);
        // 生成した一覧（タブの切り替えを含む）は、保持している選択を表示して見える位置へ移す
        _isScrollPending = true;
        PostSelectionRestore();
    }

    /// <summary>フォーカスのあった行が無くなったあと、Tab の戻り先を選択行にする。</summary>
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
        // 一覧の通知の処理中は選択を変えないので後で行う。破棄した一覧では何もしない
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
        // GetRealizedContainers は画面外に残した行を含まないので、パネルの子をたどる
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
        // 画面外に入った入力行は実体化されず入力欄がフォーカスを取れないので、追加されたら見える位置へ移す。
        // 通知の処理中は一覧を変えられないため後で行う。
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

/// <summary>
/// 実体化した行の最大幅を保ち、縦スクロール中に横幅が縮まないようにする。
/// 行が減る・入れ替わるときは作り直す。
/// 行をスクロール位置の基準にせず、TreeView と同じく上の行が増減しても位置を動かさない。
/// </summary>
public sealed class FolderTreePanel : VirtualizingStackPanel
{
    private double _maxWidth;

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        // 基底が配置のたびに行を基準の候補へ登録するので外す。基準があると、行を作り直す向きによって
        // 位置が 1 行ずれる（読み込み中の行が画面より上で消えたときなど）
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
