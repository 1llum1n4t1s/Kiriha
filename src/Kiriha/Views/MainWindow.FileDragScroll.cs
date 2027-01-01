using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kiriha.ViewModels;

namespace Kiriha.Views;

public partial class MainWindow
{
    private ScrollViewer? _fileDragScrollViewer;
    private Vector _fileDragScrollStep;
    private DispatcherTimer? _fileDragScrollTimer;

    private void UpdateFileDragAutoScroll(DragEventArgs e, IReadOnlyList<string> files)
    {
        var list = (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<ListBox>()
            .FirstOrDefault(candidate => candidate.DataContext is TabViewModel
                && (candidate.Classes.Contains("files") || candidate.Classes.Contains("icons")));
        if (list is null
            || list.Classes.Contains("gallerystrip")
            || (files.Count == 0 && _shellDropIdLists.Count == 0)
            || list.FindDescendantOfType<ScrollViewer>() is not { } viewer)
        {
            StopFileDragAutoScroll();
            return;
        }

        var point = e.GetPosition(viewer);
        var step = new Vector(
            FileDragScrollStep(point.X, viewer.Bounds.Width, viewer.Extent.Width, viewer.Viewport.Width),
            FileDragScrollStep(point.Y, viewer.Bounds.Height, viewer.Extent.Height, viewer.Viewport.Height));
        if (step == default)
        {
            StopFileDragAutoScroll();
            return;
        }

        _fileDragScrollViewer = viewer;
        _fileDragScrollStep = step;
        if (_fileDragScrollTimer is null)
        {
            _fileDragScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _fileDragScrollTimer.Tick += (_, _) =>
            {
                if (_fileDragScrollViewer is not { IsEffectivelyVisible: true } active
                    || TopLevel.GetTopLevel(active) is null)
                {
                    StopFileDragAutoScroll();
                    return;
                }

                var previous = active.Offset;
                active.Offset += _fileDragScrollStep;
                if (active.Offset == previous)
                {
                    _fileDragScrollTimer.Stop();
                }
            };
        }
        _fileDragScrollTimer.Start();
    }

    internal static double FileDragScrollStep(double position, double size, double extent, double viewport)
    {
        if (size <= 0 || position < 0 || position > size || extent <= viewport + 0.5)
        {
            return 0;
        }
        var zone = Math.Min(32, size / 2);
        return position < zone ? -16 : position > size - zone ? 16 : 0;
    }

    private void StopFileDragAutoScroll()
    {
        _fileDragScrollTimer?.Stop();
        _fileDragScrollViewer = null;
        _fileDragScrollStep = default;
    }
}
