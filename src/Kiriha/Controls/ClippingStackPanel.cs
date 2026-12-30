using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Kiriha.Controls;

/// <summary>幅が足りないときに末尾側を切る横並び。切れた子には Tab で止まらせない。</summary>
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

    /// <summary>画面に出ていない子を Tab の移動先から外す。</summary>
    /// <remarks>IsTabStop は子孫へ伝わらないので、中のボタンは TabNavigation で止める。
    /// IsVisible は変えない（レイアウトの最中に変えると測り直しになるため）。</remarks>
    internal static void SetReachable(Control child, bool reachable)
    {
        child.IsTabStop = reachable;
        KeyboardNavigation.SetTabNavigation(child,
            reachable ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None);
    }
}
