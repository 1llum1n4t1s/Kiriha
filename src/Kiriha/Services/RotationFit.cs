using Avalonia;

namespace Kiriha.Services;

internal static class RotationFit
{
    public static double QuarterTurnScale(Size viewport, Size content)
    {
        if (content.Width <= 0 || content.Height <= 0 || viewport.Width <= 0 || viewport.Height <= 0)
        {
            return 1.0;
        }

        var fit = Math.Min(viewport.Width / content.Width, viewport.Height / content.Height);
        return Math.Min(viewport.Width / (content.Height * fit), viewport.Height / (content.Width * fit));
    }
}
