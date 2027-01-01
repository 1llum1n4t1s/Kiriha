using Avalonia.Controls;
using Avalonia.LogicalTree;
using Kiriha.Views;
using Xunit;

namespace Kiriha.Tests;

public class OpenDropDownKeysTests
{
    [Fact]
    public void ItemOfOpenComboBoxBelongsToDropDown()
    {
        var (combo, item) = ComboWithItem();
        combo.IsDropDownOpen = true;

        Assert.True(MediaViewerWindow.IsForOpenDropDown(item, null));
        Assert.True(MediaViewerWindow.IsForOpenDropDown(null, item));
        Assert.True(MediaViewerWindow.IsForOpenDropDown(combo, combo));
    }

    [Fact]
    public void ClosedComboBoxKeepsWindowShortcuts()
    {
        var (combo, item) = ComboWithItem();

        Assert.False(MediaViewerWindow.IsForOpenDropDown(item, combo));
        Assert.False(MediaViewerWindow.IsForOpenDropDown(new Button(), null));
    }

    private static (ComboBox Combo, ComboBoxItem Item) ComboWithItem()
    {
        var combo = new ComboBox();
        var item = new ComboBoxItem();
        ((ISetLogicalParent)item).SetParent(combo);
        return (combo, item);
    }
}
