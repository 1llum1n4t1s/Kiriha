using Avalonia;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class DecodeSizeLimitTests
{
    [Theory]
    [InlineData(3840, 2160)]
    [InlineData(6000, 4000)]
    [InlineData(4000, 6000)]
    [InlineData(20000, 1000)]
    [InlineData(1, 20000000)]
    public void ギャラリーは元の解像度を画素数上限まで保つこと(int width, int height)
    {
        var source = new PixelSize(width, height);
        var success = ImageDecodeService.TryGetDecodeTargetSize(source, int.MaxValue, out var target,
            fitToPixelLimit: true);

        if (!success)
        {
            // 幅 1px でも上限を超える縦長画像は安全に拒否する。
            Assert.True(height > ImageDecodeService.MaxDecodedPixels && width == 1);
            return;
        }

        Assert.InRange(target.Width, 1, width);
        Assert.InRange(target.Height, 1, height);
        Assert.InRange((long)target.Width * target.Height, 1, ImageDecodeService.MaxDecodedPixels);
        if ((long)width * height <= ImageDecodeService.MaxDecodedPixels)
        {
            Assert.Equal(source, target);
        }
        else
        {
            var nextWidth = target.Width + 1;
            var nextHeight = ((long)height * nextWidth + width - 1) / width;
            Assert.True(nextWidth * nextHeight > ImageDecodeService.MaxDecodedPixels);
        }
    }

    [Fact]
    public void 上限を超える画像は全体をメモリへ読み込まないこと()
    {
        using var temp = new TempDirectory("decode-limit");
        var path = temp.Combine("large.png");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.SetLength(ImageDecodeService.MaxFileBytes + 1);
        }

        Assert.Null(ImageDecodeService.TryDecodeToWidth(path, 32));
    }

    [Theory]
    [InlineData(64L * 1024 * 1024, false)]
    [InlineData(64L * 1024 * 1024 + 1, true)]
    [InlineData(512L * 1024 * 1024, true)]
    [InlineData(512L * 1024 * 1024 + 1, false)]
    public void 大容量Pngはファイルサイズ上限内だけ受け付けること(long length, bool expected)
    {
        byte[] header = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13,
            73, 72, 68, 82, 0, 0, 16, 0, 0, 0, 16, 0];
        Assert.Equal(expected, ImageDecodeService.TryGetLargePngSourceSize(length, header, out _));
    }

    [Theory]
    [InlineData(4)] // PNG 署名の後半
    [InlineData(11)] // IHDR の長さ
    [InlineData(12)] // IHDR の種別
    public void 大容量Pngは正しい署名とIhdrを要求すること(int index)
    {
        byte[] header = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13,
            73, 72, 68, 82, 0, 0, 16, 0, 0, 0, 16, 0];
        header[index] ^= 1;
        Assert.False(ImageDecodeService.TryGetLargePngSourceSize(ImageDecodeService.MaxFileBytes + 1, header, out _));
    }

    [Fact]
    public void 大容量Pngも元画像の画素数上限を守ること()
    {
        byte[] header = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13,
            73, 72, 68, 82, 0, 0, 0, 1, 8, 0, 0, 1];
        Assert.False(ImageDecodeService.TryGetLargePngSourceSize(ImageDecodeService.MaxFileBytes + 1, header, out _));
    }

    [Fact]
    public void 縦長の寸法爆弾はデコード前に拒否すること()
    {
        var source = new PixelSize(1, checked((int)ImageDecodeService.MaxDecodedPixels + 1));

        Assert.True(ImageDecodeService.IsSourceSizeAllowed(source));
        Assert.False(ImageDecodeService.TryGetDecodeTargetSize(source, requestedWidth: 1, out _));
    }

    [Fact]
    public void 元画像の寸法が展開前上限を超えるときは拒否すること()
    {
        var source = new PixelSize(1, checked((int)ImageDecodeService.MaxSourcePixels + 1));

        Assert.False(ImageDecodeService.IsSourceSizeAllowed(source));
    }
}
