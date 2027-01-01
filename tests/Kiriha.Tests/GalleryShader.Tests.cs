using System.Runtime.InteropServices;
using Kiriha.Services;
using SkiaSharp;
using Xunit;

namespace Kiriha.Tests;

[Collection(SharpenSettingsCollection.Name)]
public sealed class GalleryShaderTests
{
    private const int Tolerance = 2;

    public GalleryShaderTests()
    {
        ContrastAdaptiveSharpenService.Enabled = true;
        ContrastAdaptiveSharpenService.Strength = SharpenStrength.Normal;
        GammaAdjustService.Gamma = GammaAdjustService.Neutral;
    }

    [Theory]
    [InlineData(SharpenStrength.Normal)]
    [InlineData(SharpenStrength.Max)]
    internal void 鮮鋭化の結果がCPU実装と一致する(SharpenStrength strength)
    {
        ContrastAdaptiveSharpenService.Strength = strength;
        const int size = 24;
        var source = BuildPattern(size);

        var expected = RunCpu(source, size);
        var actual = RunShader(source, size);

        AssertInteriorMatches(expected, actual, size);
    }

    [Theory]
    [InlineData(0.5)]
    public void ガンマ補正の結果がCPU実装と一致する(double gamma)
    {
        ContrastAdaptiveSharpenService.Enabled = false;
        GammaAdjustService.Gamma = gamma;

        const int size = 16;
        var source = BuildPattern(size);

        var expected = (uint[])source.Clone();
        ApplyGammaCpu(expected, size);
        var actual = RunShader(source, size);

        AssertInteriorMatches(expected, actual, size);
    }

    [Fact]
    public void 鮮鋭化とガンマを同時に掛けてもCPU実装と一致する()
    {
        GammaAdjustService.Gamma = 1.4;
        const int size = 24;
        var source = BuildPattern(size);

        var expected = RunCpu(source, size);
        ApplyGammaCpu(expected, size);
        var actual = RunShader(source, size);

        AssertInteriorMatches(expected, actual, size);
    }

    private static uint[] BuildPattern(int size)
    {
        var pixels = new uint[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                byte r = (byte)(x * 255 / (size - 1));
                byte g = (byte)(y * 255 / (size - 1));
                byte b = (byte)(x + y < size ? 40 : 210);
                if (x is > 6 and < 12 && y is > 6 and < 12)
                {
                    r = g = b = 128;
                }

                pixels[(y * size) + x] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
            }
        }

        return pixels;
    }

    private static unsafe uint[] RunCpu(uint[] source, int size)
    {
        var destination = new uint[size * size];
        fixed (uint* buffer = destination)
        {
            ContrastAdaptiveSharpenService.Apply(source, size, size, (nint)buffer, size);
        }

        return destination;
    }

    private static unsafe void ApplyGammaCpu(uint[] pixels, int size)
    {
        fixed (uint* buffer = pixels)
        {
            GammaAdjustService.Apply((nint)buffer, size, size, size);
        }
    }

    private static uint[] RunShader(uint[] source, int size)
    {
        var effect = GalleryShaderService.Effect;
        Assert.True(effect is not null, GalleryShaderService.LastError);

        var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var handle = GCHandle.Alloc(source, GCHandleType.Pinned);
        SKImage image;
        try
        {
            image = SKImage.FromPixelCopy(info, handle.AddrOfPinnedObject(), size * 4);
        }
        finally
        {
            handle.Free();
        }

        using (image)
        using (var imageShader = image.ToShader(
                   SKShaderTileMode.Clamp,
                   SKShaderTileMode.Clamp,
                   new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None),
                   SKMatrix.Identity))
        {
            var parameters = GalleryShaderService.CurrentParameters(GammaAdjustService.Gamma);
            var uniforms = new SKRuntimeEffectUniforms(effect)
            {
                ["tapStep"] = new[] { 1f, 1f },
                ["con"] = parameters.Sharpness,
                ["denoise"] = parameters.Denoise,
                ["mode"] = (float)parameters.Mode,
                ["casPeak"] = parameters.CasPeak,
                ["gammaExp"] = parameters.GammaExponent,
            };
            var children = new SKRuntimeEffectChildren(effect) { ["src"] = imageShader };

            using var shader = effect.ToShader(uniforms, children);
            Assert.NotNull(shader);

            using var surface = SKSurface.Create(info);
            Assert.NotNull(surface);
            using (var paint = new SKPaint { Shader = shader, IsAntialias = false })
            {
                surface.Canvas.DrawRect(SKRect.Create(size, size), paint);
            }

            var result = new uint[size * size];
            var resultHandle = GCHandle.Alloc(result, GCHandleType.Pinned);
            try
            {
                Assert.True(surface.ReadPixels(info, resultHandle.AddrOfPinnedObject(), size * 4, 0, 0));
            }
            finally
            {
                resultHandle.Free();
            }

            return result;
        }
    }

    private static void AssertInteriorMatches(uint[] expected, uint[] actual, int size)
    {
        for (var y = 1; y < size - 1; y++)
        {
            for (var x = 1; x < size - 1; x++)
            {
                var index = (y * size) + x;
                for (var shift = 0; shift <= 16; shift += 8)
                {
                    var want = (int)((expected[index] >> shift) & 0xFF);
                    var got = (int)((actual[index] >> shift) & 0xFF);
                    Assert.True(
                        Math.Abs(want - got) <= Tolerance,
                        $"({x},{y}) shift={shift}: CPU={want} シェーダー={got}");
                }
            }
        }
    }
}
