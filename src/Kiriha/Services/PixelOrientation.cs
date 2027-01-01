namespace Kiriha.Services;

internal static class PixelOrientation
{
    internal static bool NeedsTransform(int orientation) => orientation is >= 2 and <= 8;

    internal static bool TryTransform(
        ReadOnlySpan<uint> source,
        Span<uint> destination,
        int width,
        int height,
        int orientation,
        int destinationStride,
        CancellationToken cancellationToken = default)
    {
        if (!NeedsTransform(orientation))
        {
            return false;
        }

        var outputWidth = orientation >= 5 ? height : width;
        var outputHeight = orientation >= 5 ? width : height;
        for (var y = 0; y < outputHeight; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = y * destinationStride;
            for (var x = 0; x < outputWidth; x++)
            {
                var (sx, sy) = orientation switch
                {
                    2 => (width - 1 - x, y),
                    3 => (width - 1 - x, height - 1 - y),
                    4 => (x, height - 1 - y),
                    5 => (y, x),
                    6 => (y, height - 1 - x),
                    7 => (width - 1 - y, height - 1 - x),
                    _ => (width - 1 - y, x),
                };
                destination[row + x] = source[(sy * width) + sx];
            }
        }

        return true;
    }
}
