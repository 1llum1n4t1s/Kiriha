using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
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

/// <summary>ビューアーの前後送りと、閉じるときのサイズ保存。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class MediaViewerViewModelTests
{
    private static FileSystemEntry File(string name, bool isDirectory = false) => new()
    {
        Name = name,
        DisplayName = name,
        FullPath = Path.Combine("C:\\viewer-test", name),
        IsDirectory = isDirectory,
    };

    [Fact]
    public void 一覧からフォルダーと画像動画以外を除き表示順のまま作る()
    {
        var entries = new[]
        {
            File("sub", isDirectory: true), File("a.png"), File("memo.txt"), File("b.mp4"), File("c.jpg"),
        };

        var (items, index) = MediaViewerViewModel.BuildItems(entries, entries[3]);

        Assert.Equal(["a.png", "b.mp4", "c.jpg"], items.Select(i => i.Name));
        Assert.Equal(1, index);
    }

    [Fact]
    public void 一覧に無いファイルを開いたときは末尾へ足してそれを指す()
    {
        var entries = new[] { File("a.png") };
        var extra = File("z.png");

        var (items, index) = MediaViewerViewModel.BuildItems(entries, extra);

        Assert.Equal(["a.png", "z.png"], items.Select(i => i.Name));
        Assert.Equal(1, index);
    }

    [Fact]
    public void 端で止まりIndexとタイトルを更新する()
    {
        using var viewer = new MediaViewerViewModel(_ => { });
        viewer.Load([File("a.png"), File("b.png"), File("c.png")], 1);
        Assert.Equal("b.png", viewer.Title);
        Assert.Equal(1, viewer.Index);

        Assert.True(viewer.Move(1));
        Assert.Equal(2, viewer.Index);
        Assert.Equal("c.png", viewer.Title);
        Assert.False(viewer.CanMoveNext);

        Assert.False(viewer.Move(1));
        Assert.Equal(2, viewer.Index);
        Assert.Equal("c.png", viewer.Title);

        Assert.True(viewer.Move(-2));
        Assert.Equal(0, viewer.Index);
        Assert.Equal("a.png", viewer.Title);
        Assert.False(viewer.CanMovePrevious);

        Assert.False(viewer.Move(-1));
        Assert.Equal(0, viewer.Index);
    }

    [Fact]
    public void 開き直すとズームを初期化して差し替える()
    {
        using var viewer = new MediaViewerViewModel(_ => { });
        viewer.Load([File("a.png"), File("b.png")], 0);
        viewer.ZoomBy(1.0);
        Assert.True(viewer.IsZoomed);

        viewer.Load([File("x.png")], 0);

        Assert.Equal(1.0, viewer.Zoom);
        Assert.Equal("x.png", viewer.Title);
        Assert.Equal(1, viewer.Count);
    }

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

    [Fact]
    public void ダブルクリックの対象判定は設定とフォルダーを見る()
    {
        using var host = new MainWindowViewModelHost((settings, _) =>
        {
            settings.OpenImagesInGallery = true;
            settings.OpenVideosInGallery = false;
        });
        var vm = host.ViewModel;

        Assert.True(vm.ShouldOpenInViewer(File("a.png")));
        Assert.False(vm.ShouldOpenInViewer(File("a.mp4")));
        Assert.False(vm.ShouldOpenInViewer(File("memo.txt")));
        Assert.False(vm.ShouldOpenInViewer(File("folder.png", isDirectory: true)));

        vm.OptOpenImagesInGallery = false;
        Assert.False(vm.ShouldOpenInViewer(File("a.png")));
    }

    [Fact]
    public void Indexへ代入するとその位置へ移り範囲外と現在位置は無視する()
    {
        using var viewer = new MediaViewerViewModel(_ => { });
        viewer.Load([File("a.png"), File("b.png"), File("c.png")], 0);
        var navigated = 0;
        viewer.Navigated += (_, _) => navigated++;

        viewer.Index = 2;
        Assert.Equal(2, viewer.Index);
        Assert.Equal("c.png", viewer.Title);
        Assert.Equal("3 / 3", viewer.PositionText);
        Assert.Equal(1, navigated);

        viewer.Index = 2;
        viewer.Index = -1;
        viewer.Index = 3;
        Assert.Equal(2, viewer.Index);
        Assert.Equal(1, navigated);
    }

    [Fact]
    public void 先頭末尾へ移りスライドショー用の送りは末尾から先頭へ戻る()
    {
        using var viewer = new MediaViewerViewModel(_ => { });
        viewer.Load([File("a.png"), File("b.png"), File("c.png")], 1);

        Assert.True(viewer.MoveToEdge(last: true));
        Assert.Equal(2, viewer.Index);
        Assert.False(viewer.MoveToEdge(last: true));

        viewer.MoveWrapped();
        Assert.Equal(0, viewer.Index);
        viewer.MoveWrapped();
        Assert.Equal(1, viewer.Index);

        Assert.True(viewer.MoveToEdge(last: false));
        Assert.Equal(0, viewer.Index);
    }

    [Fact]
    public void カーソルの指す点を動かさずに拡大する()
    {
        using var viewer = new MediaViewerViewModel(_ => { });
        viewer.SetViewport(new Avalonia.Size(1000, 800), 1.0);
        var anchor = new Avalonia.Point(700, 300);

        viewer.ZoomAt(2.0, anchor);

        Assert.Equal(2.0, viewer.Zoom, 6);
        var mapped = viewer.ImageTransform.Value.Transform(anchor);
        Assert.Equal(anchor.X, mapped.X, 6);
        Assert.Equal(anchor.Y, mapped.Y, 6);
        Assert.True(viewer.CanResetZoom);

        // さらに拡大しても、その点は同じ所に残る
        viewer.ZoomAt(3.5, anchor);
        mapped = viewer.ImageTransform.Value.Transform(anchor);
        Assert.Equal(anchor.X, mapped.X, 6);
        Assert.Equal(anchor.Y, mapped.Y, 6);

        // 収めた状態まで縮めると、ずれた分は戻る
        viewer.ZoomAt(1.0, anchor);
        Assert.False(viewer.CanResetZoom);
        var center = viewer.ImageTransform.Value.Transform(new Avalonia.Point(500, 400));
        Assert.Equal(500, center.X, 6);
        Assert.Equal(400, center.Y, 6);
    }

    [Fact]
    public void ダブルクリックの切り替えは収めた状態と拡大を行き来する()
    {
        using var viewer = new MediaViewerViewModel(_ => { });
        viewer.SetViewport(new Avalonia.Size(1000, 800), 1.0);

        viewer.ToggleActualSize(new Avalonia.Point(500, 400));
        Assert.True(viewer.Zoom > 1.0);
        Assert.True(viewer.IsZoomed);

        viewer.ToggleActualSize(new Avalonia.Point(500, 400));
        Assert.Equal(1.0, viewer.Zoom);
        Assert.False(viewer.CanResetZoom);
    }

    [Fact]
    public void ボタンとキーの拡大縮小は1段階ずつ倍率を掛ける()
    {
        using var viewer = new MediaViewerViewModel(_ => { });
        viewer.SetViewport(new Avalonia.Size(1000, 800), 1.0);

        viewer.ZoomStep(zoomIn: true);
        Assert.Equal(1.25, viewer.Zoom, 6);
        viewer.ZoomStep(zoomIn: false);
        Assert.Equal(1.0, viewer.Zoom, 6);

        for (var i = 0; i < 40; i++)
        {
            viewer.ZoomStep(zoomIn: true);
        }

        Assert.Equal(MediaViewerViewModel.ZoomMaximum, viewer.Zoom, 6);
    }

    [Fact]
    public void 表示倍率はモニターの拡大率を含めた実寸の割合で出す()
    {
        using var viewer = new MediaViewerViewModel(_ => { });
        viewer.SetViewport(new Avalonia.Size(1000, 800), 2.0);

        // 画像の大きさが分からないうちは、収めた状態を 1 画素 = 1 DIP として数える
        Assert.Equal("200%", viewer.ZoomText);
        viewer.Zoom = 2.0;
        Assert.Equal("400%", viewer.ZoomText);
    }

    [Fact]
    public void 一覧からファイルが消えたら外して次のファイルを出し最後の1件でBecameEmptyを出す()
    {
        using var viewer = new MediaViewerViewModel(_ => { });
        viewer.Load([File("a.png"), File("b.png")], 0);
        Assert.Equal(2, viewer.Thumbs.Count);
        var changed = 0;
        var empty = 0;
        viewer.FilesChanged += (_, _) => changed++;
        viewer.BecameEmpty += (_, _) => empty++;

        // C:\viewer-test は存在しないので、どれも「消えている」扱いになる
        viewer.RemoveCurrentIfMissing();
        Assert.Equal(1, viewer.Count);
        Assert.Single(viewer.Thumbs);
        Assert.Equal("b.png", viewer.Title);
        Assert.Equal(0, viewer.Index);
        Assert.Equal(1, changed);
        Assert.Equal(0, empty);

        viewer.RemoveCurrentIfMissing();
        Assert.Equal(0, viewer.Count);
        Assert.Empty(viewer.Thumbs);
        Assert.Equal(-1, viewer.Index);
        Assert.Equal(1, empty);
    }

    [Fact]
    public void 通知は出して表示中だけHasNoticeが立つ()
    {
        using var viewer = new MediaViewerViewModel(_ => { });
        Assert.False(viewer.HasNotice);

        viewer.ShowNotice("コピーしました");

        Assert.True(viewer.HasNotice);
        Assert.Equal("コピーしました", viewer.Notice);
    }
}
