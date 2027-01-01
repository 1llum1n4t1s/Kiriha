using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Kiriha.Controls;

public sealed class ClippingStackPanel : StackPanel
{
    public ClippingStackPanel()
    {
        Orientation = Avalonia.Layout.Orientation.Horizontal;
        ClipToBounds = true;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        foreach (var child in Children)
        {
            SetReachable(child, child.Bounds.Right <= finalSize.Width + 0.5);
        }

        return size;
    }

    internal static void SetReachable(Control child, bool reachable)
    {
        child.IsTabStop = reachable;
        KeyboardNavigation.SetTabNavigation(child,
            reachable ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None);
    }
}
