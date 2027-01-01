using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Kiriha.Services;

internal enum SharpenStrength
{
    Low,

    Normal,

    High,

    Max,
}

internal static class ContrastAdaptiveSharpenService
{
    public static bool Enabled { get; set; } = true;

    public static SharpenStrength Strength
    {
        get => _strength;
        set
        {
            _strength = value;
            _con = value switch
            {
                SharpenStrength.Low => MathF.Pow(2f, -0.7f),
                _ => 1f,
            };
            _denoise = value == SharpenStrength.Low;
            _useCas = value is SharpenStrength.High or SharpenStrength.Max;
            _casPeak = -1f / (8f - 3f * (value == SharpenStrength.Max ? 1f : 0.85f));
        }
    }

    private static SharpenStrength _strength = SharpenStrength.Normal;
    private static float _con = 1f;
    private static bool _denoise;
    private static bool _useCas;

    public static int ShaderMode => !Enabled ? 0 : _useCas ? 2 : 1;

    public static float ShaderSharpness => _con;

    public static bool ShaderDenoise => _denoise;

    public static float ShaderCasPeak => _casPeak;

    private static float _casPeak = -1f / (8f - 3f * 0.85f);

    private const float Limit = 0.25f - 1f / 16f;

    private const float Epsilon = 1e-5f;

    public static Bitmap ApplyScaled(Bitmap source, PixelSize target)
    {
        if (!Enabled)
        {
            return source;
        }

        Bitmap scaled;
        try
        {
            scaled = source.PixelSize == target ? source : ScaleTo(source, target);
        }
        catch (Exception ex)
        {
            Logger.Log($"表示サイズへの縮小拡大に失敗したため元の解像度で表示します: {ex.Message}", LogLevel.Debug);
            return Apply(source);
        }

        if (!ReferenceEquals(scaled, source))
        {
            source.Dispose();
        }

        return Apply(scaled);
    }

    private static unsafe Bitmap ScaleTo(Bitmap source, PixelSize target)
    {
        if (source is not WriteableBitmap)
        {
            return source.CreateScaledBitmap(target, BitmapInterpolationMode.HighQuality);
        }

        var size = source.PixelSize;
        var stride = checked(size.Width * 4);
        var byteCount = checked(stride * size.Height);
        var buffer = System.Runtime.InteropServices.NativeMemory.Alloc((nuint)byteCount);
        try
        {
            source.CopyPixels(new PixelRect(size), (nint)buffer, byteCount, stride);
            using var immutable = new Bitmap(
                source.Format ?? PixelFormat.Bgra8888,
                source.AlphaFormat ?? AlphaFormat.Premul,
                (nint)buffer,
                size,
                source.Dpi,
                stride);
            return immutable.CreateScaledBitmap(target, BitmapInterpolationMode.HighQuality);
        }
        finally
        {
            System.Runtime.InteropServices.NativeMemory.Free(buffer);
        }
    }

    public static unsafe Bitmap Apply(Bitmap source, bool disposeSource = true, Vector? dpi = null)
    {
        if (!Enabled
            || source.Format is not { BitsPerPixel: 32 } format
            || source.PixelSize.Width < 3
            || source.PixelSize.Height < 3)
        {
            return source;
        }

        try
        {
            var size = source.PixelSize;
            var byteCount = checked(size.Width * size.Height * 4);
            var pixels = System.Runtime.InteropServices.NativeMemory.Alloc((nuint)byteCount);
            WriteableBitmap result;
            try
            {
                source.CopyPixels(new PixelRect(size), (nint)pixels, byteCount, size.Width * 4);

                result = new WriteableBitmap(size, dpi ?? source.Dpi, format, source.AlphaFormat ?? AlphaFormat.Premul);
                try
                {
                    using var locked = result.Lock();
                    ApplyFromAddress((nint)pixels, size.Width, size.Height, locked.Address, locked.RowBytes / 4);
                }
                catch
                {
                    result.Dispose();
                    throw;
                }
            }
            finally
            {
                System.Runtime.InteropServices.NativeMemory.Free(pixels);
            }

            if (disposeSource)
            {
                source.Dispose();
            }

            return result;
        }
        catch (Exception ex)
        {
            Logger.Log($"鮮鋭化に失敗したため元の画像を表示します: {ex.Message}", LogLevel.Debug);
            return source;
        }
    }

    public static void Apply(uint[] source, int width, int height, nint destination, int destinationStride)
    {
        if (width < 3 || height < 3 || source.Length < width * height)
        {
            return;
        }

        var handle = GCHandle.Alloc(source, GCHandleType.Pinned);
        try
        {
            ApplyFromAddress(handle.AddrOfPinnedObject(), width, height, destination, destinationStride);
        }
        finally
        {
            handle.Free();
        }
    }

    private static void ApplyFromAddress(nint address, int width, int height, nint destination, int destinationStride)
    {
        var chunk = Math.Max(16, height / (Environment.ProcessorCount * 4));
        Parallel.ForEach(Partitioner.Create(0, height, chunk), range =>
        {
            for (var y = range.Item1; y < range.Item2; y++)
            {
                ProcessRow(address, destination, width, height, destinationStride, y);
            }
        });
    }

    private static unsafe void ProcessRow(nint source, nint destination, int width, int height, int destinationStride, int y)
    {
        var src = (uint*)source;
        var dst = (uint*)destination + (nint)y * destinationStride;
        var row = src + (nint)y * width;

        if (y == 0 || y == height - 1)
        {
            for (var x = 0; x < width; x++)
            {
                dst[x] = row[x];
            }

            return;
        }

        var above = row - width;
        var below = row + width;
        dst[0] = row[0];
        dst[width - 1] = row[width - 1];

        if (_useCas)
        {
            ProcessRowCas(above, row, below, dst, width);
            return;
        }

        Unpack(row[0], out var d);
        Unpack(row[1], out var e);

        for (var x = 1; x < width - 1; x++)
        {
            Unpack(row[x + 1], out var f);
            Unpack(above[x], out var b);
            Unpack(below[x], out var h);
            dst[x] = Sharpen(b, d, e, f, h, row[x]);
            d = e;
            e = f;
        }
    }

    private static unsafe void ProcessRowCas(uint* above, uint* row, uint* below, uint* dst, int width)
    {
        Unpack3(above[0], row[0], below[0], out var left);
        Unpack3(above[1], row[1], below[1], out var mid);

        for (var x = 1; x < width - 1; x++)
        {
            Unpack3(above[x + 1], row[x + 1], below[x + 1], out var right);
            dst[x] = SharpenCas(left, mid, right, row[x]);
            left = mid;
            mid = right;
        }
    }

    private struct Rgb
    {
        public float R;
        public float G;
        public float B;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Unpack(uint pixel, out Rgb rgb)
    {
        const float Scale = 1f / 255f;
        rgb.B = (pixel & 0xFF) * Scale;
        rgb.G = ((pixel >> 8) & 0xFF) * Scale;
        rgb.R = ((pixel >> 16) & 0xFF) * Scale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Sharpen(in Rgb b, in Rgb d, in Rgb e, in Rgb f, in Rgb h, uint center)
    {
        var bL = Luma(b);
        var dL = Luma(d);
        var eL = Luma(e);
        var fL = Luma(f);
        var hL = Luma(h);
        var noise = 1f;
        if (_denoise)
        {
            var range = Max(Max(bL, dL), Max(Max(fL, hL), eL))
                        - Min(Min(bL, dL), Min(Min(fL, hL), eL));
            var bump = 0.25f * (bL + dL + fL + hL) - eL;
            bump = range > Epsilon ? Min(MathF.Abs(bump) / range, 1f) : 0f;
            noise = 1f - 0.5f * bump;
        }

        var lobe = Max(
            Lobe(b.R, d.R, f.R, h.R, e.R),
            Max(Lobe(b.G, d.G, f.G, h.G, e.G), Lobe(b.B, d.B, f.B, h.B, e.B)));
        lobe = Max(-Limit, Min(lobe, 0f)) * _con * noise;

        var rcp = 1f / (4f * lobe + 1f);
        return (center & 0xFF000000)
               | ((uint)Resolve(b.R, d.R, f.R, h.R, e.R, lobe, rcp) << 16)
               | ((uint)Resolve(b.G, d.G, f.G, h.G, e.G, lobe, rcp) << 8)
               | Resolve(b.B, d.B, f.B, h.B, e.B, lobe, rcp);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Luma(in Rgb c) => c.B * 0.5f + (c.R * 0.5f + c.G);

    private struct Column
    {
        public Rgb Top;
        public Rgb Middle;
        public Rgb Bottom;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Unpack3(uint top, uint middle, uint bottom, out Column column)
    {
        Unpack(top, out column.Top);
        Unpack(middle, out column.Middle);
        Unpack(bottom, out column.Bottom);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint SharpenCas(in Column left, in Column mid, in Column right, uint center)
    {
        var minR = Min(Min(Min(left.Middle.R, mid.Top.R), Min(mid.Middle.R, mid.Bottom.R)), right.Middle.R);
        var minG = Min(Min(Min(left.Middle.G, mid.Top.G), Min(mid.Middle.G, mid.Bottom.G)), right.Middle.G);
        var minB = Min(Min(Min(left.Middle.B, mid.Top.B), Min(mid.Middle.B, mid.Bottom.B)), right.Middle.B);
        var maxR = Max(Max(Max(left.Middle.R, mid.Top.R), Max(mid.Middle.R, mid.Bottom.R)), right.Middle.R);
        var maxG = Max(Max(Max(left.Middle.G, mid.Top.G), Max(mid.Middle.G, mid.Bottom.G)), right.Middle.G);
        var maxB = Max(Max(Max(left.Middle.B, mid.Top.B), Max(mid.Middle.B, mid.Bottom.B)), right.Middle.B);

        minR += Min(Min(left.Top.R, left.Bottom.R), Min(right.Top.R, right.Bottom.R));
        minG += Min(Min(left.Top.G, left.Bottom.G), Min(right.Top.G, right.Bottom.G));
        minB += Min(Min(left.Top.B, left.Bottom.B), Min(right.Top.B, right.Bottom.B));
        maxR += Max(Max(left.Top.R, left.Bottom.R), Max(right.Top.R, right.Bottom.R));
        maxG += Max(Max(left.Top.G, left.Bottom.G), Max(right.Top.G, right.Bottom.G));
        maxB += Max(Max(left.Top.B, left.Bottom.B), Max(right.Top.B, right.Bottom.B));

        var weightR = CasWeight(minR, maxR);
        var weightG = CasWeight(minG, maxG);
        var weightB = CasWeight(minB, maxB);

        return (center & 0xFF000000)
               | ((uint)CasResolve(left.Middle.R, mid.Top.R, mid.Middle.R, mid.Bottom.R, right.Middle.R, weightR) << 16)
               | ((uint)CasResolve(left.Middle.G, mid.Top.G, mid.Middle.G, mid.Bottom.G, right.Middle.G, weightG) << 8)
               | CasResolve(left.Middle.B, mid.Top.B, mid.Middle.B, mid.Bottom.B, right.Middle.B, weightB);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float CasWeight(float min, float max)
    {
        var amp = Math.Clamp(Min(min, 2f - max) / Max(max, Epsilon), 0f, 1f);
        return MathF.Sqrt(amp) * _casPeak;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CasResolve(float d, float b, float e, float h, float f, float weight)
    {
        var value = (b + d + f + h) * weight + e;
        value = value / (1f + 4f * weight) * 255f + 0.5f;
        return (uint)Math.Clamp((int)value, 0, 255);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Lobe(float b, float d, float f, float h, float e)
    {
        var min4 = Min(Min(b, d), Min(f, h));
        var max4 = Max(Max(b, d), Max(f, h));
        var hitMin = Min(min4, e) / Max(4f * max4, Epsilon);
        var hitMax = (1f - Max(max4, e)) / Min(4f * min4 - 4f, -Epsilon);
        return Max(-hitMin, hitMax);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Max(float a, float b) => MathF.Max(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Min(float a, float b) => MathF.Min(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Resolve(float b, float d, float f, float h, float e, float lobe, float rcp)
    {
        var value = (lobe * (b + d + f + h) + e) * rcp * 255f + 0.5f;
        return (uint)Math.Clamp((int)value, 0, 255);
    }
}
