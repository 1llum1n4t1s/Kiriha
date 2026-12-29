using Avalonia;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// 画像ヘッダーからの寸法読み取りのテスト。
///
/// この値は「元より大きい幅でデコードしない」判断と、デコード前の画素数上限に使う。
/// 誤った寸法では巨大な確保や不要な縮小が起きるため、形式ごとのバイト位置を固定しておく。
/// </summary>
public sealed class ImageHeaderSizeTests
{
    [Fact]
    public void PNGの幅を読む()
    {
        var bytes = new byte[24];
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
        bytes[16] = 0x00; bytes[17] = 0x00; bytes[18] = 0x07; bytes[19] = 0x80;
        bytes[20] = 0x00; bytes[21] = 0x00; bytes[22] = 0x04; bytes[23] = 0x38;

        Assert.Equal(1920, ImageDecodeService.TryReadPixelSize(bytes)?.Width);
        Assert.Equal(1080, ImageDecodeService.TryReadPixelSize(bytes)?.Height);
    }

    [Fact]
    public void GIFの幅を読む()
    {
        var bytes = new byte[10];
        bytes[0] = (byte)'G'; bytes[1] = (byte)'I'; bytes[2] = (byte)'F';
        bytes[3] = (byte)'8'; bytes[4] = (byte)'9'; bytes[5] = (byte)'a';
        bytes[6] = 0x80; bytes[7] = 0x02;
        bytes[8] = 0xE0; bytes[9] = 0x01;

        Assert.Equal(640, ImageDecodeService.TryReadPixelSize(bytes)?.Width);
        Assert.Equal(480, ImageDecodeService.TryReadPixelSize(bytes)?.Height);
    }

    [Fact]
    public void BMPの幅を読む()
    {
        var bytes = new byte[26];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        bytes[14] = 40;
        bytes[18] = 0x2C; bytes[19] = 0x01;
        bytes[22] = 0xC8;

        Assert.Equal(300, ImageDecodeService.TryReadPixelSize(bytes)?.Width);
        Assert.Equal(200, ImageDecodeService.TryReadPixelSize(bytes)?.Height);
    }

    [Fact]
    public void 旧BMPの寸法を読む()
    {
        var bytes = new byte[26];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        bytes[14] = 12;
        bytes[18] = 0x40; bytes[19] = 0x01;
        bytes[20] = 0xF0;

        Assert.Equal(320, ImageDecodeService.TryReadPixelSize(bytes)?.Width);
        Assert.Equal(240, ImageDecodeService.TryReadPixelSize(bytes)?.Height);
    }

    [Fact]
    public void JPEGはセグメントを辿ってSOFの幅を読む()
    {
        var bytes = new byte[]
        {
            0xFF, 0xD8,
            0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00,
            0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
            0xFF, 0xC0, 0x00, 0x11, 0x08, 0x04, 0x38, 0x07, 0x80, 0x03,
            0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
        };

        Assert.Equal(1920, ImageDecodeService.TryReadPixelSize(bytes)?.Width);
        Assert.Equal(1080, ImageDecodeService.TryReadPixelSize(bytes)?.Height);
    }

    [Fact]
    public void 拡張WebPの幅を読む()
    {
        var bytes = new byte[30];
        WriteAscii(bytes, 0, "RIFF");
        WriteAscii(bytes, 8, "WEBP");
        WriteAscii(bytes, 12, "VP8X");
        bytes[24] = 0xFF; bytes[25] = 0x04; bytes[26] = 0x00;
        bytes[27] = 0xCF; bytes[28] = 0x02; bytes[29] = 0x00;

        Assert.Equal(1280, ImageDecodeService.TryReadPixelSize(bytes)?.Width);
        Assert.Equal(720, ImageDecodeService.TryReadPixelSize(bytes)?.Height);
    }

    [Fact]
    public void 非可逆WebPの寸法を読む()
    {
        var bytes = new byte[30];
        WriteAscii(bytes, 0, "RIFF");
        WriteAscii(bytes, 8, "WEBP");
        WriteAscii(bytes, 12, "VP8 ");
        bytes[26] = 0x80; bytes[27] = 0x02;
        bytes[28] = 0xE0; bytes[29] = 0x01;

        Assert.Equal(640, ImageDecodeService.TryReadPixelSize(bytes)?.Width);
        Assert.Equal(480, ImageDecodeService.TryReadPixelSize(bytes)?.Height);
    }

    [Fact]
    public void 可逆WebPの幅を読む()
    {
        var bytes = new byte[30];
        WriteAscii(bytes, 0, "RIFF");
        WriteAscii(bytes, 8, "WEBP");
        WriteAscii(bytes, 12, "VP8L");
        bytes[20] = 0x2F;
        var packed = 639 | (479 << 14);
        bytes[21] = (byte)packed;
        bytes[22] = (byte)(packed >> 8);
        bytes[23] = (byte)(packed >> 16);
        bytes[24] = (byte)(packed >> 24);

        Assert.Equal(640, ImageDecodeService.TryReadPixelSize(bytes)?.Width);
        Assert.Equal(480, ImageDecodeService.TryReadPixelSize(bytes)?.Height);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x00, 0x01, 0x02, 0x03 })]
    [InlineData(new byte[] { 0xFF, 0xD8 })]
    public void 判別できないヘッダーは0を返す(byte[] bytes)
    {
        Assert.Equal(0, ImageDecodeService.TryReadPixelSize(bytes)?.Width ?? 0);
    }

    /// <summary>SOI + 指定バイト列。SOF の位置・種別・長さを変えた JPEG を作る。</summary>
    private static byte[] Jpeg(params byte[] afterSoi) => new byte[] { 0xFF, 0xD8 }.Concat(afterSoi).ToArray();

    /// <summary>高さ 600・幅 800 の SOF 本体（長さ 17）。マーカーは呼び出し側が付ける。</summary>
    private static byte[] SofBody(byte marker)
        => [0xFF, marker, 0x00, 0x11, 0x08, 0x02, 0x58, 0x03, 0x20, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01];

    [Fact]
    public void プログレッシブJPEGのSOF2から寸法を読む()
    {
        Assert.Equal(new PixelSize(800, 600), ImageDecodeService.TryReadPixelSize(Jpeg(SofBody(0xC2))));
    }

    [Fact]
    public void マーカー前の詰め物FFを飛ばしてSOFを読む()
    {
        var bytes = Jpeg([0xFF, 0xFF, 0xFF, .. SofBody(0xC0)[1..]]);

        Assert.Equal(new PixelSize(800, 600), ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Theory]
    [InlineData(0x01)]
    [InlineData(0xD0)]
    [InlineData(0xD8)]
    public void 長さを持たないマーカーを飛ばしてSOFを読む(byte marker)
    {
        var bytes = Jpeg([0xFF, marker, .. SofBody(0xC0)]);

        Assert.Equal(new PixelSize(800, 600), ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Theory]
    [InlineData(0xC4)]
    [InlineData(0xC8)]
    [InlineData(0xCC)]
    public void SOFではないC0台のマーカーは寸法として読まない(byte marker)
    {
        var bytes = Jpeg([.. SofBody(marker), 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x04, 0x38, 0x07, 0x80, 0x03,
            0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01]);

        Assert.Equal(new PixelSize(1920, 1080), ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Fact]
    public void SOFの長さが7未満なら読まない()
    {
        var bytes = Jpeg(0xFF, 0xC0, 0x00, 0x06, 0x08, 0x02, 0x58, 0x03, 0x20);

        Assert.Null(ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Fact]
    public void SOFの幅が0なら読まない()
    {
        var bytes = Jpeg(0xFF, 0xC0, 0x00, 0x11, 0x08, 0x02, 0x58, 0x00, 0x00, 0x03,
            0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01);

        Assert.Null(ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xE0, 0x00, 0x01 })]
    [InlineData(new byte[] { 0xFF, 0xE0, 0xFF, 0xFF })]
    [InlineData(new byte[] { 0xFF, 0xE0, 0x00 })]
    [InlineData(new byte[] { 0xFF, 0xE0 })]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF })]
    [InlineData(new byte[] { 0x12, 0x34, 0x56 })]
    public void 壊れたJPEGのセグメントは読まない(byte[] afterSoi)
    {
        Assert.Null(ImageDecodeService.TryReadPixelSize(Jpeg(afterSoi)));
    }

    [Fact]
    public void SOSに達してもSOFが無いJPEGは読まない()
    {
        var bytes = Jpeg(0xFF, 0xDA, 0x00, 0x04, 0x11, 0x22, 0x33, 0x44);

        Assert.Null(ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Fact]
    public void PNGのIHDRが24バイトに満たなければ読まない()
    {
        var bytes = new byte[23];
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;

        Assert.Null(ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Fact]
    public void PNGの幅が0なら読まない()
    {
        var bytes = new byte[24];
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
        bytes[22] = 0x04; bytes[23] = 0x38;

        Assert.Null(ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Fact]
    public void 上下反転のBMPは高さの絶対値を読む()
    {
        var bytes = new byte[26];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        bytes[14] = 40;
        bytes[18] = 0x2C; bytes[19] = 0x01;
        bytes[22] = 0x38; bytes[23] = 0xFF; bytes[24] = 0xFF; bytes[25] = 0xFF;

        Assert.Equal(new PixelSize(300, 200), ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Fact]
    public void BMPのDIBヘッダーが12と40の間の長さなら読まない()
    {
        var bytes = new byte[26];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        bytes[14] = 20;
        bytes[18] = 0x2C; bytes[19] = 0x01;
        bytes[22] = 0xC8;

        Assert.Null(ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Fact]
    public void BMPが26バイトに満たなければ読まない()
    {
        var bytes = new byte[25];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        bytes[14] = 40;

        Assert.Null(ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Fact]
    public void WebPの未知のチャンクは読まない()
    {
        var bytes = new byte[30];
        WriteAscii(bytes, 0, "RIFF");
        WriteAscii(bytes, 8, "WEBP");
        WriteAscii(bytes, 12, "VP8Z");

        Assert.Null(ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Fact]
    public void 可逆WebPの署名が0x2Fでなければ読まない()
    {
        var bytes = new byte[30];
        WriteAscii(bytes, 0, "RIFF");
        WriteAscii(bytes, 8, "WEBP");
        WriteAscii(bytes, 12, "VP8L");
        bytes[20] = 0x2E;

        Assert.Null(ImageDecodeService.TryReadPixelSize(bytes));
    }

    [Fact]
    public void WebPが30バイトに満たなければ読まない()
    {
        var bytes = new byte[29];
        WriteAscii(bytes, 0, "RIFF");
        WriteAscii(bytes, 8, "WEBP");
        WriteAscii(bytes, 12, "VP8X");

        Assert.Null(ImageDecodeService.TryReadPixelSize(bytes));
    }

    private static void WriteAscii(byte[] bytes, int offset, string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            bytes[offset + i] = (byte)text[i];
        }
    }
}
