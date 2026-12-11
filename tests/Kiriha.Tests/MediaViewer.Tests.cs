using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>ビューアーのウィンドウ配置の計算（純粋関数）。</summary>
public sealed class MediaViewerPlacementTests
{
    private static readonly (int X, int Y, int Width, int Height) WorkArea = (0, 0, 1920, 1040);

    private static bool OnMonitor(int x, int y) => x >= 0 && x < 1920 && y >= 0 && y < 1040;

    [Fact]
    public void 未保存なら既定サイズで作業領域の中央に置く()
    {
        var frame = MediaViewerPlacement.Resolve(null, WorkArea, 1.0, OnMonitor);

        Assert.Equal(1280, frame.Width);
        Assert.Equal(800, frame.Height);
        Assert.Equal((320, 120), frame.Position);
        Assert.False(frame.Maximized);
    }

    [Fact]
    public void 保存サイズが小さすぎる値なら既定サイズへ戻す()
    {
        var saved = new MediaViewerSavedPlacement(200, 150, 100, 100, false);

        var frame = MediaViewerPlacement.Resolve(saved, WorkArea, 1.0, OnMonitor);

        Assert.Equal(1280, frame.Width);
        Assert.Equal(800, frame.Height);
        Assert.Equal((100, 100), frame.Position);
    }

    [Fact]
    public void 保存サイズが未保存の値のときも既定サイズへ戻す()
    {
        var saved = new MediaViewerSavedPlacement(0, 0, int.MinValue, int.MinValue, false);

        var frame = MediaViewerPlacement.Resolve(saved, WorkArea, 1.0, OnMonitor);

        Assert.Equal(1280, frame.Width);
        Assert.Equal((320, 120), frame.Position);
    }

    [Fact]
    public void 作業領域の9割を超えるサイズは縮める()
    {
        var saved = new MediaViewerSavedPlacement(3000, 2000, 0, 0, false);

        var frame = MediaViewerPlacement.Resolve(saved, WorkArea, 1.0, OnMonitor);

        Assert.Equal(1728, frame.Width, 3);
        Assert.Equal(936, frame.Height, 3);
    }

    [Fact]
    public void 拡大率が高い画面では作業領域をDIPへ換算して縮める()
    {
        var saved = new MediaViewerSavedPlacement(1600, 900, 0, 0, false);

        // 作業領域 1920x1040 の 9 割は DIP で 1152x624（拡大率 1.5）
        var frame = MediaViewerPlacement.Resolve(saved, WorkArea, 1.5, OnMonitor);

        Assert.Equal(1152, frame.Width, 3);
        Assert.Equal(624, frame.Height, 3);
    }

    [Fact]
    public void 作業領域が極端に小さくても最小サイズは割らない()
    {
        var frame = MediaViewerPlacement.Resolve(null, (0, 0, 300, 200), 1.0, OnMonitor);

        Assert.Equal(360, frame.Width);
        Assert.Equal(240, frame.Height);
    }

    [Fact]
    public void 画面外の位置は使わず中央へ寄せる()
    {
        var saved = new MediaViewerSavedPlacement(1000, 600, 5000, 5000, false);

        var frame = MediaViewerPlacement.Resolve(saved, WorkArea, 1.0, OnMonitor);

        Assert.Equal(1000, frame.Width);
        Assert.Equal((460, 220), frame.Position);
    }

    [Fact]
    public void 作業領域が分からず位置も無いときは位置を決めない()
    {
        var frame = MediaViewerPlacement.Resolve(null, null, 1.0, OnMonitor);

        Assert.Null(frame.Position);
        Assert.Equal(1280, frame.Width);
    }

    [Fact]
    public void 最大化フラグを引き継ぐ()
    {
        var saved = new MediaViewerSavedPlacement(1000, 600, 10, 10, true);

        var frame = MediaViewerPlacement.Resolve(saved, WorkArea, 1.0, OnMonitor);

        Assert.True(frame.Maximized);
        Assert.Equal(1000, frame.Width);
        Assert.Equal((10, 10), frame.Position);
    }
}

/// <summary>ビューアーを閉じるときのサイズ保存。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class MediaViewerViewModelTests
{
    [Fact]
    public void サイズ保存はOFFなら書かずONなら保存して読み直せる()
    {
        using (var host = new MainWindowViewModelHost((settings, _) => settings.RememberWindowBounds = false))
        {
            host.ViewModel.SaveMediaViewerBounds(900, 700, 40, 50, true);

            var saved = host.LoadSaved();
            Assert.Equal(0, saved.ViewerWindowWidth);
            Assert.Equal(int.MinValue, saved.ViewerWindowX);
            Assert.False(saved.ViewerWindowMaximized);
            Assert.Null(host.ViewModel.MediaViewerPlacement);
        }

        using (var host = new MainWindowViewModelHost())
        {
            host.ViewModel.SaveMediaViewerBounds(900, 700, 40, 50, true);

            var saved = host.LoadSaved();
            Assert.Equal(900, saved.ViewerWindowWidth);
            Assert.Equal(700, saved.ViewerWindowHeight);
            Assert.Equal(40, saved.ViewerWindowX);
            Assert.Equal(50, saved.ViewerWindowY);
            Assert.True(saved.ViewerWindowMaximized);
            Assert.Equal(new MediaViewerSavedPlacement(900, 700, 40, 50, true), host.ViewModel.MediaViewerPlacement);
        }
    }
}
