using System.Numerics;

namespace Kiriha.Services;

internal static class ImageDenoiser
{
    private const int Size = 32;
    private const int Step = Size / 2;
    private const int Cells = Size * Size;
    private const int BandRows = Step * 4;

    private static readonly float[] Forward = CreateTransform();
    private static readonly float[] Inverse = Transposed(Forward);

    private static readonly float[] Window = CreateWindow();

    public static byte[] Apply(byte[] source, int width, int height, MlDenoise denoise, CancellationToken cancellationToken)
    {
        if (width < 1 || height < 1 || (long)width * height * 4 != source.Length)
            throw new InvalidDataException("元画像の寸法と画素数が一致しません。");
        cancellationToken.ThrowIfCancellationRequested();
        if (denoise == MlDenoise.None) return source;

        var sigma = denoise == MlDenoise.Strong ? 8f : 4f;
        var result = new byte[source.Length];
        Parallel.For(0, (height + BandRows - 1) / BandRows, new ParallelOptions { CancellationToken = cancellationToken },
            () => new Buffers(width),
            (band, _, buffers) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                FilterBand(source, result, width, height, band * BandRows, sigma * sigma, buffers);
                return buffers;
            },
            _ => { });
        return result;
    }

    private static void FilterBand(byte[] source, byte[] result, int width, int height, int top, float noise, Buffers buffers)
    {
        var rows = Math.Min(BandRows, height - top);
        Array.Clear(buffers.Sum);
        for (var blockY = top - Step; blockY < top + rows; blockY += Step)
        {
            for (var blockX = -Step; blockX < width; blockX += Step)
            {
                Load(source, width, height, blockX, blockY, buffers.Block);
                for (var plane = 0; plane < 3; plane++)
                {
                    var cells = buffers.Block.AsSpan(plane * Cells, Cells);
                    Filter(cells, noise, buffers.Work);
                    Accumulate(cells, buffers.Sum.AsSpan(plane * width * BandRows, width * BandRows), width, rows, blockX, blockY - top);
                }
            }
        }

        Store(source, result, width, top, rows, buffers.Sum);
    }

    private static void Load(byte[] source, int width, int height, int blockX, int blockY, float[] block)
    {
        for (var y = 0; y < Size; y++)
        {
            var row = Mirror(blockY + y, height) * width;
            for (var x = 0; x < Size; x++)
            {
                var offset = (row + Mirror(blockX + x, width)) * 4;
                var (luma, blue, red) = ToYcc(source, offset);
                var cell = y * Size + x;
                block[cell] = luma;
                block[Cells + cell] = blue;
                block[Cells * 2 + cell] = red;
            }
        }
    }

    private static (float Luma, float Blue, float Red) ToYcc(byte[] source, int offset)
    {
        var alpha = source[offset + 3] / 255f;
        var r = source[offset] * alpha;
        var g = source[offset + 1] * alpha;
        var b = source[offset + 2] * alpha;
        var luma = 0.299f * r + 0.587f * g + 0.114f * b;
        return (luma, (b - luma) / 1.772f, (r - luma) / 1.402f);
    }

    private static int Mirror(int index, int length)
    {
        if ((uint)index < (uint)length) return index;
        var period = length * 2;
        var position = (index % period + period) % period;
        return position < length ? position : period - 1 - position;
    }

    private static void Filter(Span<float> cells, float noise, float[] work)
    {
        Multiply(Forward, cells, work);
        Multiply(Forward, work, cells);
        for (var i = 1; i < cells.Length; i++)
        {
            var power = cells[i] * cells[i];
            cells[i] = power > noise ? cells[i] * ((power - noise) / power) : 0;
        }

        Multiply(Inverse, cells, work);
        Multiply(Inverse, work, cells);
    }

    private static void Multiply(float[] matrix, ReadOnlySpan<float> input, Span<float> output)
    {
        Span<float> line = stackalloc float[Size];
        for (var i = 0; i < Size; i++)
        {
            line.Clear();
            for (var k = 0; k < Size; k++)
            {
                var factor = matrix[i * Size + k];
                var row = input.Slice(k * Size, Size);
                var x = 0;
                var scale = new Vector<float>(factor);
                for (; x <= Size - Vector<float>.Count; x += Vector<float>.Count)
                    (new Vector<float>(line[x..]) + new Vector<float>(row[x..]) * scale).CopyTo(line[x..]);
                for (; x < Size; x++) line[x] += row[x] * factor;
            }

            for (var x = 0; x < Size; x++) output[x * Size + i] = line[x];
        }
    }

    private static void Accumulate(ReadOnlySpan<float> cells, Span<float> sum, int width, int rows, int blockX, int blockY)
    {
        for (var y = Math.Max(0, -blockY); y < Size && blockY + y < rows; y++)
        {
            for (var x = Math.Max(0, -blockX); x < Size && blockX + x < width; x++)
                sum[(blockY + y) * width + blockX + x] += cells[y * Size + x] * Window[y] * Window[x];
        }
    }

    private static void Store(byte[] source, byte[] result, int width, int top, int rows, float[] sum)
    {
        var plane = width * BandRows;
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = ((top + y) * width + x) * 4;
                var cell = y * width + x;
                var before = ToYcc(source, offset);
                var luma = sum[cell] - before.Luma;
                var blue = sum[plane + cell] - before.Blue;
                var red = sum[plane * 2 + cell] - before.Red;
                var visible = source[offset + 3] != 0;
                result[offset] = visible ? Add(source[offset], luma + 1.402f * red) : source[offset];
                result[offset + 1] = visible
                    ? Add(source[offset + 1], luma - (0.299f * 1.402f * red + 0.114f * 1.772f * blue) / 0.587f) : source[offset + 1];
                result[offset + 2] = visible ? Add(source[offset + 2], luma + 1.772f * blue) : source[offset + 2];
                result[offset + 3] = source[offset + 3];
            }
        }
    }

    private static byte Add(byte value, float change) => (byte)Math.Clamp((int)MathF.Round(value + change), 0, 255);

    private static float[] CreateTransform()
    {
        var result = new float[Cells];
        for (var k = 0; k < Size; k++)
        {
            for (var x = 0; x < Size; x++)
                result[k * Size + x] = (float)(Math.Sqrt((k == 0 ? 1.0 : 2.0) / Size) * Math.Cos(Math.PI * (2 * x + 1) * k / (2 * Size)));
        }

        return result;
    }

    private static float[] Transposed(float[] matrix)
    {
        var result = new float[Cells];
        for (var i = 0; i < Cells; i++) result[i % Size * Size + i / Size] = matrix[i];
        return result;
    }

    private static float[] CreateWindow()
    {
        var result = new float[Size];
        for (var i = 0; i < Size; i++) result[i] = (float)Math.Pow(Math.Sin(Math.PI * (i + 0.5) / Size), 2);
        return result;
    }

    private sealed class Buffers(int width)
    {
        public readonly float[] Block = new float[Cells * 3];
        public readonly float[] Work = new float[Cells];
        public readonly float[] Sum = new float[checked(width * BandRows * 3)];
    }
}
