using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class ImageDenoiserTests
{
    [Theory]
    [InlineData(4, 1, 0.6)]
    [InlineData(8, 2, 0.4)]
    public void 平らな面と緩い階調のざらつきを減らす(int noise, int denoise, double remaining)
    {
        const int width = 200, height = 150;
        var clean = Gradient(width, height);
        var noisy = AddNoise(clean, noise);

        var result = ImageDenoiser.Apply(noisy, width, height, (MlDenoise)denoise, CancellationToken.None);

        Assert.True(Error(result, clean) < Error(noisy, clean) * remaining, $"{Error(noisy, clean)} → {Error(result, clean)}");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 70)]
    [InlineData(33, 17)]
    [InlineData(64, 65)]
    public void 一色の画像はどの寸法でも色と透明度が変わらない(int width, int height)
    {
        var source = new byte[width * height * 4];
        for (var i = 0; i < source.Length; i += 4) (source[i], source[i + 1], source[i + 2], source[i + 3]) = (200, 30, 90, 128);

        Assert.Equal(source, ImageDenoiser.Apply(source, width, height, MlDenoise.Strong, CancellationToken.None));
    }

    [Fact]
    public void 強い輪郭を残す()
    {
        const int size = 96;
        var source = new byte[size * size * 4];
        for (var i = 0; i < size * size; i++)
        {
            var value = (byte)(i % size < 41 ? 20 : 230);
            (source[i * 4], source[i * 4 + 1], source[i * 4 + 2], source[i * 4 + 3]) = (value, value, value, 255);
        }

        var result = ImageDenoiser.Apply(source, size, size, MlDenoise.Strong, CancellationToken.None);

        for (var i = 0; i < source.Length; i++) Assert.InRange(result[i], source[i] - 12, source[i] + 12);
    }

    [Fact]
    public void 透明な画素に残った色は変えず周りへもにじませない()
    {
        const int size = 64;
        var source = new byte[size * size * 4];
        for (var i = 0; i < size * size; i++)
        {
            var hidden = i % size < 32;
            (source[i * 4], source[i * 4 + 1], source[i * 4 + 2], source[i * 4 + 3]) = hidden
                ? ((byte)255, (byte)0, (byte)255, (byte)0) : ((byte)0, (byte)0, (byte)0, (byte)255);
        }

        Assert.Equal(source, ImageDenoiser.Apply(source, size, size, MlDenoise.Strong, CancellationToken.None));
    }

    [Fact]
    public void 中止した計算は結果を返さない()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => ImageDenoiser.Apply(new byte[4], 1, 1, MlDenoise.Weak, cancellation.Token));
    }

    private static byte[] Gradient(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
        {
            pixels[i * 4] = (byte)(60 + i % width / 3);
            pixels[i * 4 + 1] = (byte)(80 + i / width / 3);
            pixels[i * 4 + 2] = 120;
            pixels[i * 4 + 3] = 255;
        }

        return pixels;
    }

    private static byte[] AddNoise(byte[] source, double sigma)
    {
        var random = new Random(1);
        var result = (byte[])source.Clone();
        for (var i = 0; i < result.Length; i++)
        {
            if (i % 4 == 3) continue;
            var value = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            result[i] = (byte)Math.Clamp(Math.Round(source[i] + value * sigma), 0, 255);
        }

        return result;
    }

    private static double Error(byte[] actual, byte[] expected)
        => Math.Sqrt(actual.Zip(expected, (a, b) => (double)(a - b) * (a - b)).Average());
}
