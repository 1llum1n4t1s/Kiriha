using System;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Kiriha.Models;

namespace Kiriha.Controls;

/// <summary><see cref="FolderTreeList"/> の行。深さの字下げと開閉記号を持つ。
/// StyleKey は型そのものなので、ListBoxItem 向けのスタイルは当たらない。</summary>
[PseudoClasses(":expanded", ":empty")]
public sealed class FolderTreeRow : ListBoxItem
{
    /// <summary>1 段ごとの字下げ。</summary>
    private const double IndentPerDepth = 8;

    public static readonly StyledProperty<Thickness> IndentProperty =
        AvaloniaProperty.Register<FolderTreeRow, Thickness>(nameof(Indent));

    private Control? _header;
    private ContentPresenter? _presenter;

    static FolderTreeRow()
        => RequestBringIntoViewEvent.AddClassHandler<FolderTreeRow>((row, e) => row.NarrowBringIntoView(e));

    /// <summary>深さに応じた左の余白（テンプレート用）。</summary>
    public Thickness Indent
    {
        get => GetValue(IndentProperty);
        private set => SetValue(IndentProperty, value);
    }

    /// <summary>表示中のノード。回収した行では null。</summary>
    public FolderTreeNode? Node { get; private set; }

    internal FolderTreeList? Owner { get; private set; }

    internal void Attach(FolderTreeList owner, FolderTreeNode node)
    {
        Detach();
        // 回収中に作られた読み上げ部品も残さない
        FolderTreeAutomation.ResetRowPeers(this);
        Owner = owner;
        Node = node;
        Indent = new Thickness(node.Depth * IndentPerDepth, 0, 0, 0);
        UpdateState();
        node.PropertyChanged += Node_PropertyChanged;
        node.Children.CollectionChanged += Children_CollectionChanged;
    }

    internal void Detach()
    {
        if (Node is { } node)
        {
            node.PropertyChanged -= Node_PropertyChanged;
            node.Children.CollectionChanged -= Children_CollectionChanged;
            FolderTreeAutomation.ResetRowPeers(this);
            Node = null;
        }
    }

    /// <summary>子を持つ行の開閉を切り替える。切り替えたら true。</summary>
    internal bool ToggleExpanded()
    {
        if (Node is not { Children.Count: > 0 } node)
        {
            return false;
        }

        node.IsExpanded = !node.IsExpanded;
        return true;
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (_presenter is not null)
        {
            _presenter.DoubleTapped -= Content_DoubleTapped;
        }

        _header = e.NameScope.Find<Control>("PART_Header");
        _presenter = e.NameScope.Find<ContentPresenter>("PART_ContentPresenter");
        if (_presenter is not null)
        {
            _presenter.DoubleTapped += Content_DoubleTapped;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // 入力行の入力欄などから伝わったキーは扱わない
        if (!e.Handled && ReferenceEquals(e.Source, this))
        {
            Owner?.HandleRowKey(this, e);
        }

        base.OnKeyDown(e);
    }

    protected override AutomationPeer OnCreateAutomationPeer()
        => FolderTreeAutomation.PeerForPart(this) ?? base.OnCreateAutomationPeer();

    private void Content_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ToggleExpanded())
        {
            e.Handled = true;
        }
    }

    /// <summary>横スクロールは字下げと名前の範囲に合わせる（行は一覧の最大幅まで広がるため）。
    /// TreeViewItem と同じ計算。</summary>
    private void NarrowBringIntoView(RequestBringIntoViewEventArgs e)
    {
        if (!ReferenceEquals(e.TargetObject, this) || _header?.TransformToVisual(this) is not { } toRow)
        {
            return;
        }

        var margin = _header.Margin;
        var width = Math.Clamp(_header.DesiredSize.Width - margin.Left - margin.Right, 0, _header.Bounds.Width);
        e.TargetRect = new Rect(_header.Bounds.Size.WithWidth(width)).TransformToAABB(toRow);
    }

    private void Node_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FolderTreeNode.IsExpanded))
        {
            NodeStateChanged();
        }
    }

    private void Children_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => NodeStateChanged();

    private void NodeStateChanged()
    {
        UpdateState();
        if (Node is { } node)
        {
            Owner?.NotifyNodeChanged(node);
        }
    }

    private void UpdateState()
    {
        PseudoClasses.Set(":expanded", Node is { IsExpanded: true });
        PseudoClasses.Set(":empty", Node is not { Children.Count: > 0 });
    }
}

/// <summary>行の開閉記号。子を持たない 1 つの部品で、子を持つ行では左クリックで開閉する（行は選択しない）。</summary>
public sealed class FolderTreeChevron : Control, IFolderTreeRowPart
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<FolderTreeChevron, Geometry?>(nameof(Data));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<FolderTreeChevron, IBrush?>(nameof(Fill));

    static FolderTreeChevron() => AffectsRender<FolderTreeChevron>(DataProperty, FillProperty);

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    private FolderTreeRow? ExpandableRow
        => this.FindAncestorOfType<FolderTreeRow>() is { Node.Children.Count: > 0 } row ? row : null;

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        // 記号の形に関係なく、全体をクリックできるようにする
        context.FillRectangle(Brushes.Transparent, new Rect(size));
        if (Data is not { Bounds: { Width: > 0, Height: > 0 } shape } data)
        {
            return;
        }

        var scale = Math.Min(size.Width / shape.Width, size.Height / shape.Height);
        var transform = Matrix.CreateTranslation(-shape.X, -shape.Y)
            * Matrix.CreateScale(scale, scale)
            * Matrix.CreateTranslation(
                (size.Width - (shape.Width * scale)) / 2,
                (size.Height - (shape.Height * scale)) / 2);
        using (context.PushTransform(transform))
        {
            context.DrawGeometry(Fill, null, data);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && ExpandableRow is not null)
        {
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton == MouseButton.Left && ExpandableRow is { } row)
        {
            e.Handled = true;
            if (new Rect(Bounds.Size).Contains(e.GetPosition(this)))
            {
                row.ToggleExpanded();
            }
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer()
        => FolderTreeAutomation.PeerForPart(this) ?? base.OnCreateAutomationPeer();
}
