using Avalonia;
using Kiriha.Services;
using SkiaSharp;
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
        File.WriteAllBytes(path, [.. PngHeader(23171, 23171), 8, 6, 0, 0, 0]);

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
    public unsafe void PNGを行ごとに読んで縮小できること()
    {
        using var temp = new TempDirectory("decode-streamed");
        var path = temp.Combine("streamed.png");
        const int width = 512, height = 1040;
        using (var source = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul)))
        {
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(source.GetPixelSpan())[..(width * (height / 2))].Fill(0xFF000000u);
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(source.GetPixelSpan())[(width * (height / 2))..].Fill(0xFF0A64C8u);
            using var output = File.Create(path);
            Assert.True(source.Encode(output, SKEncodedImageFormat.Png, 100));
        }

        var size = new PixelSize(width, height);
        using var png = File.OpenRead(path);
        var header = new byte[29];
        png.ReadExactly(header);
        Assert.True(ImageDecodeService.TryGetLargePngSourceSize(png.Length, header, out var actualSize));
        Assert.Equal(size, actualSize);
        var pixels = new uint[32 * 65];
        fixed (uint* address = pixels)
        {
            Assert.True(ImageDecodeService.DecodeByRows(png, header, size, new PixelSize(32, 65), (nint)address, 32 * 4, CancellationToken.None));
        }
        Assert.Equal(0xFF000000u, pixels[0]);
        Assert.Equal(0xFF643205u, pixels[(32 * 32) + 7]);
        Assert.Equal(0xFFC8640Au, pixels[^1]);
    }

    [Theory]
    [InlineData(23168, 23168, 0, true)]
    [InlineData(23171, 23171, 0, false)]
    [InlineData(11585, 11585, 1, true)]
    [InlineData(11586, 11586, 1, false)]
    public void 大容量PNGの画素数の上限は読み方に応じて決まること(int width, int height, byte interlace, bool expected)
    {
        byte[] header = [.. PngHeader(width, height), 8, 6, 0, 0, interlace];

        Assert.Equal(expected, ImageDecodeService.TryGetLargePngSourceSize(header.Length, header, out _));
    }

    [Theory]
    [InlineData(true, SKPngEncoderFilterFlags.NoFilters)]
    [InlineData(true, SKPngEncoderFilterFlags.Sub)]
    [InlineData(true, SKPngEncoderFilterFlags.Up)]
    [InlineData(true, SKPngEncoderFilterFlags.Avg)]
    [InlineData(true, SKPngEncoderFilterFlags.Paeth)]
    [InlineData(false, SKPngEncoderFilterFlags.Sub)]
    [InlineData(false, SKPngEncoderFilterFlags.Up)]
    [InlineData(false, SKPngEncoderFilterFlags.Avg)]
    [InlineData(false, SKPngEncoderFilterFlags.Paeth)]
    public void 一行ずつ読んだ画素はSkiaのデコード結果と一致すること(bool hasAlpha, SKPngEncoderFilterFlags filter)
    {
        const int width = 131, height = 97;
        using var source = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888,
            hasAlpha ? SKAlphaType.Unpremul : SKAlphaType.Opaque));
        new Random(20270101).NextBytes(source.GetPixelSpan());
        using var pixmap = source.PeekPixels();
        using var encoded = pixmap.Encode(new SKPngEncoderOptions(filter, 6));
        var bytes = encoded!.ToArray();
        Assert.Equal(hasAlpha ? 6 : 2, bytes[25]);
        using var codec = SKCodec.Create(new MemoryStream(bytes));
        using var expected = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(expected.Info, expected.GetPixels()));
        using var reader = PngRowReader.TryOpen(new MemoryStream(bytes), bytes.AsSpan(0, 29));
        Assert.NotNull(reader);

        var row = new uint[width];
        for (var y = 0; y < height; y++)
        {
            reader.ReadPremultipliedBgra(row);
            var actualBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(row.AsSpan());
            var expectedBytes = expected.GetPixelSpan().Slice(y * expected.RowBytes, width * 4);
            for (var i = 0; i < actualBytes.Length; i++) Assert.InRange(actualBytes[i] - expectedBytes[i], -1, 1);
        }
    }

    [Fact]
    public void 途中で切れたPNGの行は例外で知らせること()
    {
        using var source = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        new Random(1).NextBytes(source.GetPixelSpan());
        using var encoded = source.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = encoded.ToArray()[..2000];
        using var reader = PngRowReader.TryOpen(new MemoryStream(bytes), bytes.AsSpan(0, 29))!;
        var row = new uint[64];

        Assert.Throws<EndOfStreamException>(() =>
        {
            for (var y = 0; y < 64; y++) reader.ReadPremultipliedBgra(row);
        });
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 3)]
    [InlineData(5, 4)]
    [InlineData(7, 5)]
    public void 行ごとの縮小は面積平均と一致すること(int targetWidth, int targetHeight)
    {
        const int width = 7, height = 5;
        var source = new uint[width * height];
        for (var i = 0; i < source.Length; i++) source[i] = (uint)((i * 7) | ((i * 3) << 8) | ((255 - i) << 16)) | 0xFF000000u;
        var stride = targetWidth + 2;
        var actual = new uint[stride * targetHeight];
        var downscaler = new ScanlineDownscaler(new PixelSize(width, height), new PixelSize(targetWidth, targetHeight));

        for (var y = 0; y < height; y++) downscaler.AddRow(source.AsSpan(y * width, width), actual, stride);

        for (var ty = 0; ty < targetHeight; ty++)
        for (var tx = 0; tx < targetWidth; tx++)
        for (var shift = 0; shift < 32; shift += 8)
        {
            double expected = 0;
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                expected += ((source[(y * width) + x] >> shift) & 255) * Overlap(x, tx, width, targetWidth) * Overlap(y, ty, height, targetHeight);
            Assert.InRange((double)((actual[(ty * stride) + tx] >> shift) & 255), expected - 0.51, expected + 0.51);
        }
    }

    private static double Overlap(int source, int target, int sourceLength, int targetLength)
        => Math.Max(0, Math.Min((source + 1) * targetLength, (target + 1) * sourceLength)
            - Math.Max(source * targetLength, target * sourceLength)) / (double)sourceLength;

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
