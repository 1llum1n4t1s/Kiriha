using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Kiriha.Services;

internal static class GammaAdjustService
{
    public const double Neutral = 1.0;

    public const double Minimum = 0.4;

    public const double Maximum = 2.5;

    private static double _gamma = Neutral;
    private static byte[]? _table;

    public static double Gamma
    {
        get => _gamma;
        set
        {
            var clamped = Math.Clamp(value, Minimum, Maximum);
            if (Math.Abs(clamped - _gamma) < 0.0005)
            {
                return;
            }

            _gamma = clamped;
            _table = IsNeutral ? null : BuildTable(clamped);
        }
    }

    public static bool IsNeutral => IsNeutralValue(_gamma);

    public static bool IsNeutralValue(double gamma) => Math.Abs(gamma - Neutral) < 0.0005;

    private static byte[] BuildTable(double gamma)
    {
        var table = new byte[256];
        var inverse = 1.0 / gamma;
        for (var i = 0; i < table.Length; i++)
        {
            var value = Math.Pow(i / 255.0, inverse) * 255.0 + 0.5;
            table[i] = (byte)Math.Clamp((int)value, 0, 255);
        }

        return table;
    }

    public static void Apply(nint pixels, int width, int height, int stride)
    {
        if (_table is { } table)
        {
            ApplyTable(table, pixels, width, height, stride);
        }
    }

    private static unsafe void ApplyTable(byte[] table, nint pixels, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var buffer = (uint*)pixels;
        fixed (byte* map = table)
        {
            var chunk = Math.Max(32, height / (Environment.ProcessorCount * 4));
            var address = (nint)map;
            Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, height, chunk), range =>
            {
                var lut = (byte*)address;
                for (var y = range.Item1; y < range.Item2; y++)
                {
                    var row = buffer + (nint)y * stride;
                    for (var x = 0; x < width; x++)
                    {
                        var pixel = row[x];
                        row[x] = (pixel & 0xFF000000)
                                 | ((uint)lut[(pixel >> 16) & 0xFF] << 16)
                                 | ((uint)lut[(pixel >> 8) & 0xFF] << 8)
                                 | lut[pixel & 0xFF];
                    }
                }
            });
        }
    }

    public static Bitmap Apply(Bitmap source)
    {
        if (_table is not { } table || CreateAdjusted(source, table) is not { } result)
        {
            return source;
        }

        source.Dispose();
        return result;
    }

    public static Bitmap? CreateAdjusted(Bitmap source, double gamma)
        => IsNeutralValue(gamma) ? null : CreateAdjusted(source, BuildTable(Math.Clamp(gamma, Minimum, Maximum)));

    private static Bitmap? CreateAdjusted(Bitmap source, byte[] table)
    {
        if (source.Format is not { BitsPerPixel: 32 } format)
        {
            return null;
        }

        try
        {
            var size = source.PixelSize;
            var result = new WriteableBitmap(size, source.Dpi, format, source.AlphaFormat ?? AlphaFormat.Premul);
            using (var locked = result.Lock())
            {
                source.CopyPixels(new PixelRect(size), locked.Address, locked.RowBytes * size.Height, locked.RowBytes);
                ApplyTable(table, locked.Address, size.Width, size.Height, locked.RowBytes / 4);
            }

            return result;
        }
        catch (Exception ex)
        {
            Logger.Log($"ガンマ補正に失敗したため元の画像を表示します: {ex.Message}", LogLevel.Debug);
            return null;
        }
    }
}
