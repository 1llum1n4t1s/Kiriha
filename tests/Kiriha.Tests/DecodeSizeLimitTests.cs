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
