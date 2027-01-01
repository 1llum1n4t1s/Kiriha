using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Kiriha.Controls;

public sealed class BreadcrumbPanel : Panel
{
    public static readonly AttachedProperty<bool> HasOverflowProperty =
        AvaloniaProperty.RegisterAttached<BreadcrumbPanel, Control, bool>("HasOverflow");

    public static readonly AttachedProperty<int> OverflowCountProperty =
        AvaloniaProperty.RegisterAttached<BreadcrumbPanel, Control, int>("OverflowCount");

    public static bool GetHasOverflow(Control element) => element.GetValue(HasOverflowProperty);

    public static void SetHasOverflow(Control element, bool value) => element.SetValue(HasOverflowProperty, value);

    public static int GetOverflowCount(Control element) => element.GetValue(OverflowCountProperty);

    public static void SetOverflowCount(Control element, int value) => element.SetValue(OverflowCountProperty, value);

    private int _firstVisible;

    public BreadcrumbPanel()
    {
        ClipToBounds = true;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = 0.0;
        foreach (var child in Children)
        {
            child.ClipToBounds = true;
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }

        var used = 0.0;
        var first = 0;
        if (double.IsFinite(availableSize.Width))
        {
            for (var i = Children.Count - 1; i >= 0; i--)
            {
                var width = Children[i].DesiredSize.Width;
                if (i < Children.Count - 1 && used + width > availableSize.Width)
                {
                    first = i + 1;
                    break;
                }

                used += width;
            }
        }
        else
        {
            foreach (var child in Children)
            {
                used += child.DesiredSize.Width;
            }
        }

        _firstVisible = first;
        PublishOverflow(first);
        return new Size(
            double.IsFinite(availableSize.Width) ? Math.Min(used, availableSize.Width) : used,
            height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        for (var i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            ClippingStackPanel.SetReachable(child, i >= _firstVisible);
            if (i < _firstVisible)
            {
                child.Arrange(default);
                continue;
            }

            var width = child.DesiredSize.Width;
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }

        return finalSize;
    }

    private void PublishOverflow(int count)
    {
        if (this.FindAncestorOfType<ItemsControl>() is not { } owner)
        {
            return;
        }

        if (GetOverflowCount(owner) != count)
        {
            SetOverflowCount(owner, count);
        }

        var hasOverflow = count > 0;
        if (GetHasOverflow(owner) != hasOverflow)
        {
            SetHasOverflow(owner, hasOverflow);
        }
    }
}
