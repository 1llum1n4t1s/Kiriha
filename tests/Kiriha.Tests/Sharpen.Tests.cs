using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// RCAS 鮮鋭化の性質テスト。
///
/// 見た目の良し悪しは数値では測れないので、ここでは「壊れていないこと」を固定する:
/// 平坦な面は 1 ビットも動かさない（＝ノイズを持ち上げない）、値は 0〜255 に収まる
/// （＝白飛び・黒潰れを作らない）、アルファは触らない、端の画素は素通しする。
/// </summary>
[Collection(SharpenSettingsCollection.Name)]
public sealed class ContrastAdaptiveSharpenTests
{
    public ContrastAdaptiveSharpenTests()
    {
        ContrastAdaptiveSharpenService.Enabled = true;
        ContrastAdaptiveSharpenService.Strength = SharpenStrength.Normal;
    }

    [Fact]
    public void 強さの段階どおりに効きが変わる()
    {
        const int size = 8;
        var source = new uint[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                source[y * size + x] = x < size / 2 ? Gray(80) : Gray(180);
            }
        }

        var row = 4 * size;
        var edge = row + (size / 2) - 1; // 境目の暗い側。強いほど値が下がる。

        ContrastAdaptiveSharpenService.Strength = SharpenStrength.Low;
        var low = Channel(Run(source, size, size)[edge]);
        ContrastAdaptiveSharpenService.Strength = SharpenStrength.Normal;
        var normalResult = Run(source, size, size);
        var normal = Channel(normalResult[edge]);
        var normalBright = Channel(normalResult[edge + 1]); // 境目の明るい側。
        ContrastAdaptiveSharpenService.Strength = SharpenStrength.High;
        var high = Channel(Run(source, size, size)[edge]);
        ContrastAdaptiveSharpenService.Strength = SharpenStrength.Max;
        var max = Channel(Run(source, size, size)[edge]);

        Assert.True(low > normal, $"弱が標準より効いている: low={low} normal={normal}");
        Assert.True(normal > high, $"標準が強より効いている: normal={normal} high={high}");
        Assert.True(high > max, $"強が最強(CAS)より効いている: high={high} max={max}");
        Assert.True(low < 80, $"弱でも締まっていない: {low}");
        Assert.True(normalBright > 180, $"明るい側が締まっていない: {normalBright}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 平坦な面は変化しない(bool max)
    {
        // CAS も RCAS と同じく、凹凸の無い場所には何もしない（ノイズを持ち上げない）。
        ContrastAdaptiveSharpenService.Strength = max ? SharpenStrength.Max : SharpenStrength.Normal;
        const int size = 8;
        var source = new uint[size * size];
        Array.Fill(source, 0xFF808080u);

        var result = Run(source, size, size);

        Assert.All(result, pixel => Assert.Equal(0xFF808080u, pixel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 黒地の白い点は変化しない(bool max)
    {
        // 黒と白は値域の限界なので、鮮鋭化しても全画素が変化しない。
        ContrastAdaptiveSharpenService.Strength = max ? SharpenStrength.Max : SharpenStrength.Normal;
        const int size = 5;
        var source = new uint[size * size];
        Array.Fill(source, Gray(0));
        source[(2 * size) + 2] = Gray(255);

        var result = Run(source, size, size);

        Assert.Equal(source, result);
    }

    [Fact]
    public void 端の画素はそのまま写す()
    {
        const int size = 5;
        var source = new uint[size * size];
        for (var i = 0; i < source.Length; i++)
        {
            source[i] = Gray((byte)(i * 7));
        }

        var result = Run(source, size, size);

        for (var x = 0; x < size; x++)
        {
            Assert.Equal(source[x], result[x]);                                   // 上端
            Assert.Equal(source[(size - 1) * size + x], result[(size - 1) * size + x]); // 下端
        }

        for (var y = 0; y < size; y++)
        {
            Assert.Equal(source[y * size], result[y * size]);                     // 左端
            Assert.Equal(source[y * size + size - 1], result[y * size + size - 1]); // 右端
        }
    }

    [Fact]
    public void アルファは中心画素の値を保つ()
    {
        const int size = 5;
        var source = new uint[size * size];
        Array.Fill(source, 0x80404040u);

        var result = Run(source, size, size);

        Assert.All(result, pixel => Assert.Equal(0x80u, pixel >> 24));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 縦横を入れ替えた入力は結果も入れ替わる(bool max)
    {
        // 上下・左右の近傍の扱いが対称であること（どちらかの向きの取り違えを検出する）。
        ContrastAdaptiveSharpenService.Strength = max ? SharpenStrength.Max : SharpenStrength.Normal;
        const int size = 8;
        var vertical = new uint[size * size];
        var horizontal = new uint[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                vertical[(y * size) + x] = x < size / 2 ? Gray(80) : Gray(180);
                horizontal[(x * size) + y] = vertical[(y * size) + x];
            }
        }

        var verticalResult = Run(vertical, size, size);
        var horizontalResult = Run(horizontal, size, size);

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                Assert.Equal(verticalResult[(y * size) + x], horizontalResult[(x * size) + y]);
            }
        }
    }

    [Fact]
    public unsafe void 転送先の行が画素幅より広いとき余白に触れず各行を正しい位置へ書く()
    {
        const int width = 5, height = 5, stride = 8;
        var source = new uint[width * height];
        for (var i = 0; i < source.Length; i++)
        {
            source[i] = Gray((byte)(i * 7));
        }

        var padded = new uint[stride * height];
        Array.Fill(padded, 0xDEADBEEFu);
        fixed (uint* buffer = padded)
        {
            ContrastAdaptiveSharpenService.Apply(source, width, height, (nint)buffer, stride);
        }

        var compact = Run(source, width, height);
        for (var y = 0; y < height; y++)
        {
            Assert.Equal(compact[(y * width)..((y + 1) * width)], padded[(y * stride)..((y * stride) + width)]);
            Assert.All(padded[((y * stride) + width)..((y + 1) * stride)], pixel => Assert.Equal(0xDEADBEEFu, pixel));
        }
    }

    /// <summary>不透明なグレー 1 画素。</summary>
    private static uint Gray(byte value)
        => 0xFF000000u | ((uint)value << 16) | ((uint)value << 8) | value;

    private static int Channel(uint pixel) => (int)(pixel & 0xFF);

    private static unsafe uint[] Run(uint[] source, int width, int height)
    {
        var destination = new uint[width * height];
        fixed (uint* buffer = destination)
        {
            ContrastAdaptiveSharpenService.Apply(source, width, height, (nint)buffer, width);
        }

        return destination;
    }
}
