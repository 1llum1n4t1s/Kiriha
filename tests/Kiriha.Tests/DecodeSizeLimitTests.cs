using Avalonia;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class DecodeSizeLimitTests
{
    [Theory]
    [InlineData(3840, 2160)]
    [InlineData(6000, 4000)]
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
    [InlineData(500, 300, 2560, 500, 300)]   // 元より大きい幅は求めても元の幅で止まる
    [InlineData(4000, 3000, 1000, 1000, 750)] // 縦横比を保って縮小する
    [InlineData(1000, 333, 500, 500, 167)]    // 高さは切り上げる（166.5 → 167）
    [InlineData(4096, 4096, int.MaxValue, 4096, 4096)] // 画素数上限ちょうどは通す
    public void 指定幅へ縮小した寸法を返す(int sourceWidth, int sourceHeight, int requestedWidth,
        int expectedWidth, int expectedHeight)
    {
        var success = ImageDecodeService.TryGetDecodeTargetSize(
            new PixelSize(sourceWidth, sourceHeight), requestedWidth, out var target);

        Assert.True(success);
        Assert.Equal(new PixelSize(expectedWidth, expectedHeight), target);
    }

    [Theory]
    [InlineData(0, 100, 100)]
    [InlineData(100, 0, 100)]
    [InlineData(100, 100, 0)]
    [InlineData(100, 100, -5)]
    public void 寸法が0以下なら拒否して寸法を返さない(int sourceWidth, int sourceHeight, int requestedWidth)
    {
        var success = ImageDecodeService.TryGetDecodeTargetSize(
            new PixelSize(sourceWidth, sourceHeight), requestedWidth, out var target);

        Assert.False(success);
        Assert.Equal(default, target);
    }

    [Theory]
    [InlineData(10000, 10000, 10000)]      // 縮小せずに 1 億画素で上限を超える
    [InlineData(4097, 4096, int.MaxValue)] // 画素数上限を 1 超える
    public void 縮小後の画素数が上限を超えるなら拒否する(int sourceWidth, int sourceHeight, int requestedWidth)
    {
        Assert.False(ImageDecodeService.TryGetDecodeTargetSize(
            new PixelSize(sourceWidth, sourceHeight), requestedWidth, out _));
    }

    [Theory]
    [InlineData(10000, 10000, int.MaxValue, 4096, 4096)] // 上限ちょうどの正方形
    [InlineData(6000, 4000, int.MaxValue, 5016, 3344)]   // 5017 だと高さの切り上げで上限を超える
    [InlineData(6000, 4000, 1000, 1000, 667)]            // 上限より小さい要求はそのまま通す
    public void 画素数上限へ収める要求は縦横比を保つ最大の寸法を返す(int sourceWidth, int sourceHeight,
        int requestedWidth, int expectedWidth, int expectedHeight)
    {
        var success = ImageDecodeService.TryGetDecodeTargetSize(
            new PixelSize(sourceWidth, sourceHeight), requestedWidth, out var target, fitToPixelLimit: true);

        Assert.True(success);
        Assert.Equal(new PixelSize(expectedWidth, expectedHeight), target);
    }

    [Fact]
    public void 存在しないファイルはnullを返すこと()
    {
        using var temp = new TempDirectory("decode-missing");

        Assert.Null(ImageDecodeService.TryDecodeToWidth(temp.Combine("missing.png"), 32));
    }

    [Fact]
    public void 寸法を読めない壊れたPNGヘッダーはコーデックへ渡さずnullを返すこと()
    {
        using var temp = new TempDirectory("decode-broken");
        var path = temp.Combine("broken.png");
        // 署名だけが正しく、IHDR の幅・高さが 0。
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[16]]);

        Assert.Null(ImageDecodeService.TryDecodeToWidth(path, 32));
    }

    [Fact]
    public void 元画像の寸法が上限を超えるPNGはデコードしないこと()
    {
        using var temp = new TempDirectory("decode-oversize");
        var path = temp.Combine("huge-dimensions.png");
        // 20000 x 20000 = 4 億画素（MaxSourcePixels の 1.28 億を超える）。本体は 1 バイトも無い。
        File.WriteAllBytes(path, PngHeader(20000, 20000));

        Assert.Null(ImageDecodeService.TryDecodeToWidth(path, 32));
    }

    [Fact]
    public void 大容量PNGでも寸法が上限を超えるならネイティブ読み込みへ進まないこと()
    {
        using var temp = new TempDirectory("decode-large-oversize");
        var path = temp.Combine("large-huge-dimensions.png");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(PngHeader(20000, 20000));
            stream.SetLength(ImageDecodeService.MaxFileBytes + 1);
        }

        Assert.Null(ImageDecodeService.TryDecodeToWidth(path, 32));
    }

    [Fact]
    public void 画像として解釈できない内容は例外にせずnullを返すこと()
    {
        using var temp = new TempDirectory("decode-garbage");
        var path = temp.Combine("garbage.png");
        File.WriteAllBytes(path, "not an image at all"u8.ToArray());

        Assert.Null(ImageDecodeService.TryDecodeToWidth(path, 32));
    }

    /// <summary>署名と IHDR（長さ 13・型・幅・高さ）だけの 24 バイトの PNG 先頭部。</summary>
    private static byte[] PngHeader(int width, int height)
    {
        var header = new byte[24];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(header, 0);
        header[11] = 13;
        "IHDR"u8.CopyTo(header.AsSpan(12));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(20), height);
        return header;
    }

    [Fact]
    public void 縦長の寸法爆弾はデコード前に拒否すること()
    {
        var source = new PixelSize(1, checked((int)ImageDecodeService.MaxDecodedPixels + 1));

        Assert.True(ImageDecodeService.IsSourceSizeAllowed(source));
        Assert.False(ImageDecodeService.TryGetDecodeTargetSize(source, requestedWidth: 1, out _));
    }
}
