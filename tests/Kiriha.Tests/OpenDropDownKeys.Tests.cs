using Avalonia.Controls;
using Avalonia.LogicalTree;
using Kiriha.Views;
using Xunit;

namespace Kiriha.Tests;

/// <summary>開いたドロップダウンへのキーを、ウィンドウのショートカット（削除など）が横取りしないための判定。</summary>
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

    /// <summary>項目の論理上の親だけをつなぐ。<c>Items</c> への追加は UI スレッドを要求し、
    /// Headless の無いテストでは実行順で失敗するため。</summary>
    private static (ComboBox Combo, ComboBoxItem Item) ComboWithItem()
    {
        var combo = new ComboBox();
        var item = new ComboBoxItem();
        ((ISetLogicalParent)item).SetParent(combo);
        return (combo, item);
    }
}
