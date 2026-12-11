namespace Kiriha.Services;

/// <summary>Exif の Orientation（2〜8）に従う、32bpp 画素の並べ替え。座標対応の実装をここ 1 か所にまとめる。</summary>
internal static class PixelOrientation
{
    /// <summary>Orientation が並べ替えを要する値（2〜8）か。</summary>
    internal static bool NeedsTransform(int orientation) => orientation is >= 2 and <= 8;

    /// <summary>
    /// <paramref name="source"/>（幅 <paramref name="width"/>・高さ <paramref name="height"/>、行の間隔は幅ちょうど）を
    /// Orientation の定義どおりに並べ替えて <paramref name="destination"/> へ書く。
    /// 5〜8 は 90 度成分を含むので、出力の縦横は入れ替わる。出力の行の間隔は <paramref name="destinationStride"/>（画素数）。
    /// <paramref name="orientation"/> が 2〜8 でなければ何も書かず false を返す。
    /// 取り消しは行ごとに確認する。
    /// </summary>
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
                // 出力画素ごとに、元画像のどこから持ってくるかを Orientation の定義どおりに引く。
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
