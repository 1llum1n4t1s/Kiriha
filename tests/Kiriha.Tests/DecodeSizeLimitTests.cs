using Avalonia;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class DecodeSizeLimitTests
{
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
    [InlineData(500, 300, 2560, 500, 300)]
    [InlineData(4000, 3000, 1000, 1000, 750)]
    [InlineData(1000, 333, 500, 500, 167)]
    [InlineData(4096, 4096, int.MaxValue, 4096, 4096)]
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
    [InlineData(10000, 10000, 10000)]
    [InlineData(4097, 4096, int.MaxValue)]
    public void 縮小後の画素数が上限を超えるなら拒否する(int sourceWidth, int sourceHeight, int requestedWidth)
    {
        Assert.False(ImageDecodeService.TryGetDecodeTargetSize(
            new PixelSize(sourceWidth, sourceHeight), requestedWidth, out _));
    }

    [Theory]
    [InlineData(10000, 10000, int.MaxValue, 4096, 4096)]
    [InlineData(6000, 4000, int.MaxValue, 5016, 3344)]
    [InlineData(6000, 4000, 1000, 1000, 667)]
    [InlineData(3840, 2160, int.MaxValue, 3840, 2160)]
    [InlineData(20000, 1000, int.MaxValue, 18315, 916)]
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
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[16]]);

        Assert.Null(ImageDecodeService.TryDecodeToWidth(path, 32));
    }

    [Fact]
    public void 元画像の寸法が上限を超えるPNGはデコードしないこと()
    {
        using var temp = new TempDirectory("decode-oversize");
        var path = temp.Combine("huge-dimensions.png");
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
        Assert.False(ImageDecodeService.TryGetDecodeTargetSize(source, requestedWidth: int.MaxValue, out _,
            fitToPixelLimit: true));
    }
}
