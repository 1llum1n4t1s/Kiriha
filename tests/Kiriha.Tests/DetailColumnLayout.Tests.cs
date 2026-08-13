using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

public sealed class DetailColumnLayoutTests
{
    [Theory]
    [InlineData(true, 300, 1000, 570, 430)]
    [InlineData(true, 500, 900, 570, 500)]
    [InlineData(true, 300, 0, 570, 300)]
    [InlineData(false, 160, 1000, 570, 160)]
    public void 名前列だけが余剰幅を埋めて保存幅を下回らないこと(
        bool isFlexibleColumn,
        double preferredWidth,
        double availableWidth,
        double otherVisibleWidths,
        double expected)
    {
        var actual = DetailColumnViewModel.CalculateDisplayWidth(
            isFlexibleColumn,
            preferredWidth,
            availableWidth,
            otherVisibleWidths);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void 詳細表示のサイズ列は60pxで名前列は50pxまで縮められること()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            var name = Assert.Single(tab.DetailColumns, column => column.IsName);
            var size = Assert.Single(tab.DetailColumns, column => column.IsSize);

            Assert.Equal(60, size.Width);

            name.Width = 1;
            Assert.Equal(50, name.Width);
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void 余剰幅を埋めた名前列を縮めると右側の列へ幅を移すこと()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            tab.SetDetailContentWidth(1000);
            var name = Assert.Single(tab.DetailColumns, column => column.IsName);
            var size = Assert.Single(tab.DetailColumns, column => column.IsSize);
            Assert.Equal(640, name.DisplayWidth);

            tab.ResizeDetailColumn(name, -200);

            Assert.Equal(440, name.DisplayWidth);
            Assert.Equal(300, name.Width);
            Assert.Equal(260, size.Width);
            Assert.Equal(1000, tab.DetailColumns.Where(column => column.IsVisible).Sum(column => column.DisplayWidth));
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void 名前列は自動充填を保ったまま50pxまで縮めて再び広げられること()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            tab.SetDetailContentWidth(1000);
            var name = Assert.Single(tab.DetailColumns, column => column.IsName);
            var size = Assert.Single(tab.DetailColumns, column => column.IsSize);

            tab.ResizeDetailColumn(name, -1000);

            Assert.Equal(50, name.DisplayWidth);
            Assert.Equal(50, name.Width);
            Assert.Equal(650, size.Width);
            Assert.Equal(1000, tab.DetailColumns.Where(column => column.IsVisible).Sum(column => column.DisplayWidth));

            tab.ResizeDetailColumn(name, 200);

            Assert.Equal(250, name.DisplayWidth);
            Assert.Equal(250, name.Width);
            Assert.Equal(450, size.Width);
            Assert.Equal(1000, tab.DetailColumns.Where(column => column.IsVisible).Sum(column => column.DisplayWidth));
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void 名前列の右側に表示列が無ければ自動充填の境界を動かさないこと()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            tab.SetDetailContentWidth(1000);
            var name = Assert.Single(tab.DetailColumns, column => column.IsName);
            var size = Assert.Single(tab.DetailColumns, column => column.IsSize);
            tab.MoveDetailColumn(name, size);
            var originalWidth = name.DisplayWidth;

            tab.ResizeDetailColumn(name, -200);

            Assert.Equal(originalWidth, name.DisplayWidth);
        }
        finally
        {
            tab.Detach();
        }
    }
}
