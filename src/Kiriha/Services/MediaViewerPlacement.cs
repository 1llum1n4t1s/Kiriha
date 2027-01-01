namespace Kiriha.Services;

internal readonly record struct MediaViewerSavedPlacement(double Width, double Height, int X, int Y, bool Maximized);

internal readonly record struct MediaViewerFrame(double Width, double Height, (int X, int Y)? Position, bool Maximized);

internal static class MediaViewerPlacement
{
    public const double DefaultWidth = 1280;

    public const double DefaultHeight = 800;

    public const double MinimumWidth = 360;

    public const double MinimumHeight = 240;

    private const double ValidSizeThreshold = 200;

    private const double MaxWorkAreaRatio = 0.9;

    public static MediaViewerFrame Resolve(
        MediaViewerSavedPlacement? saved,
        (int X, int Y, int Width, int Height)? workArea,
        double scaling,
        Func<int, int, bool> isOnAnyMonitor)
    {
        if (!double.IsFinite(scaling) || scaling <= 0)
        {
            scaling = 1.0;
        }

        var width = DefaultWidth;
        var height = DefaultHeight;
        if (saved is { } s
            && double.IsFinite(s.Width) && double.IsFinite(s.Height)
            && s.Width > ValidSizeThreshold && s.Height > ValidSizeThreshold)
        {
            width = s.Width;
            height = s.Height;
        }

        if (workArea is { } area)
        {
            width = Math.Min(width, area.Width * MaxWorkAreaRatio / scaling);
            height = Math.Min(height, area.Height * MaxWorkAreaRatio / scaling);
        }

        width = Math.Max(width, MinimumWidth);
        height = Math.Max(height, MinimumHeight);

        (int X, int Y)? position = null;
        if (saved is { X: not int.MinValue, Y: not int.MinValue } p && isOnAnyMonitor(p.X, p.Y))
        {
            position = (p.X, p.Y);
        }
        else if (workArea is { } center)
        {
            var x = center.X + (int)Math.Round((center.Width - width * scaling) / 2);
            var y = center.Y + (int)Math.Round((center.Height - height * scaling) / 2);
            position = (Math.Max(x, center.X), Math.Max(y, center.Y));
        }

        return new MediaViewerFrame(width, height, position, saved?.Maximized ?? false);
    }
}
