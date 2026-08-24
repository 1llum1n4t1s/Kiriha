using Avalonia;
using Kiriha.Services;
using Kiriha.ViewModels;
using Kiriha.Views;
using Xunit;

namespace Kiriha.Tests;

public sealed class ViewportMetricsTests
{
    [Fact]
    public void 選択したギャラリータブへ実領域を反映すると拡大中心が領域中央になること()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            tab.GalleryZoom = 2;

            MainWindow.ApplyGalleryViewportMetrics(tab, new Size(800, 600), scaling: 1.25);

            var matrix = tab.GalleryImageTransform.Value;
            Assert.Equal(new Point(400, 300), matrix.Transform(new Point(400, 300)));
            Assert.Equal(new Point(-400, -300), matrix.Transform(default));
        }
        finally
        {
            tab.Detach();
        }
    }
}
