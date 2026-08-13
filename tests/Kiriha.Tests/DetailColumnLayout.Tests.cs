using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

public sealed class DetailColumnLayoutTests
{
    [Theory]
    [InlineData(true, 300, 50, 1000, 570, 430)]
    [InlineData(true, 500, 50, 900, 570, 330)]
    [InlineData(true, 500, 50, 300, 570, 50)]
    [InlineData(true, 300, 50, 0, 570, 300)]
    [InlineData(false, 160, 60, 1000, 570, 160)]
    public void 名前列だけが余剰幅を埋めて保存幅ではなく最小幅まで縮むこと(
        bool isFlexibleColumn,
        double preferredWidth,
        double minimumWidth,
        double availableWidth,
        double otherVisibleWidths,
        double expected)
    {
        var actual = DetailColumnViewModel.CalculateDisplayWidth(
            isFlexibleColumn,
            preferredWidth,
            minimumWidth,
            availableWidth,
            otherVisibleWidths);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void 保存された名前列幅が広くてもウィンドウ縮小時はその幅を下回って縮むこと()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            tab.SetDetailContentWidth(1000);
            var name = Assert.Single(tab.DetailColumns, column => column.IsName);
            name.Width = 800;

            Assert.Equal(640, name.DisplayWidth);

            tab.SetDetailContentWidth(500);

            Assert.Equal(140, name.DisplayWidth);
            Assert.True(name.DisplayWidth < name.Width);
        }
        finally
        {
            tab.Detach();
        }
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

    [Fact]
    public void 更新日時列を広げても名前列は左へ縮まず境界がドラッグ量だけ右へ動くこと()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            tab.SetDetailContentWidth(1000);
            var name = Assert.Single(tab.DetailColumns, column => column.IsName);
            var modified = Assert.Single(tab.DetailColumns, column => column.IsModified);
            var type = Assert.Single(tab.DetailColumns, column => column.IsType);
            var originalBoundary = name.DisplayWidth + modified.DisplayWidth;

            tab.ResizeDetailColumn(modified, 40);

            Assert.Equal(640, name.DisplayWidth);
            Assert.Equal(200, modified.Width);
            Assert.Equal(100, type.Width);
            Assert.Equal(originalBoundary + 40, name.DisplayWidth + modified.DisplayWidth);
            Assert.Equal(1000, tab.DetailColumns.Where(column => column.IsVisible).Sum(column => column.DisplayWidth));
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void 種類列を広げる余地が右側に無くても名前列を縮めず横スクロールへ逃がすこと()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            tab.SetDetailContentWidth(1000);
            var name = Assert.Single(tab.DetailColumns, column => column.IsName);
            var type = Assert.Single(tab.DetailColumns, column => column.IsType);

            tab.ResizeDetailColumn(type, 40);

            Assert.Equal(640, name.DisplayWidth);
            Assert.Equal(180, type.Width);
            Assert.Equal(1040, tab.DetailColumns.Where(column => column.IsVisible).Sum(column => column.DisplayWidth));

            tab.ResizeDetailColumn(type, -40);

            Assert.Equal(640, name.DisplayWidth);
            Assert.Equal(140, type.Width);
            Assert.Equal(1000, tab.DetailColumns.Where(column => column.IsVisible).Sum(column => column.DisplayWidth));
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void 末尾の固定列は従来どおり単独で縮められること()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            tab.SetDetailContentWidth(1000);
            var size = Assert.Single(tab.DetailColumns, column => column.IsSize);
            size.Width = 120;

            tab.ResizeDetailColumn(size, -40);

            Assert.Equal(80, size.Width);
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void 固定列調整で広がった一覧もウィンドウ幅変更時は名前列が自動縮小すること()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            tab.SetDetailContentWidth(1000);
            var name = Assert.Single(tab.DetailColumns, column => column.IsName);
            var type = Assert.Single(tab.DetailColumns, column => column.IsType);
            tab.ResizeDetailColumn(type, 40);
            Assert.Equal(640, name.DisplayWidth);

            tab.SetDetailContentWidth(500);

            Assert.Equal(100, name.DisplayWidth);
            Assert.Equal(500, tab.DetailColumns.Where(column => column.IsVisible).Sum(column => column.DisplayWidth));
        }
        finally
        {
            tab.Detach();
        }
    }
}
