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
        // 署名
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
        // IHDR の幅（ビッグエンディアン）= 1920、高さ = 1080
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
        // 論理画面幅・高さ（リトルエンディアン）= 640x480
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
        // BITMAPINFOHEADER (40 bytes), biWidth / biHeight（リトルエンディアン）= 300x200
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
        // BITMAPCOREHEADER (12 bytes), 幅・高さ（各 16bit）= 320x240
        bytes[14] = 12;
        bytes[18] = 0x40; bytes[19] = 0x01;
        bytes[20] = 0xF0;

        Assert.Equal(320, ImageDecodeService.TryReadPixelSize(bytes)?.Width);
        Assert.Equal(240, ImageDecodeService.TryReadPixelSize(bytes)?.Height);
    }

    [Fact]
    public void JPEGはセグメントを辿ってSOFの幅を読む()
    {
        // SOI + APP0(長さ 16) + SOF0(長さ 17, 高さ 1080, 幅 1920)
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
    public void JPEGのDHTはSOFと間違えない()
    {
        // SOI + DHT(0xC4, 長さ 6) + SOF0(幅 800)。DHT を SOF と誤認すると 800 にならない。
        var bytes = new byte[]
        {
            0xFF, 0xD8,
            0xFF, 0xC4, 0x00, 0x06, 0x00, 0x01, 0x02, 0x03,
            0xFF, 0xC0, 0x00, 0x11, 0x08, 0x02, 0x58, 0x03, 0x20, 0x03,
            0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
        };

        Assert.Equal(800, ImageDecodeService.TryReadPixelSize(bytes)?.Width);
        Assert.Equal(600, ImageDecodeService.TryReadPixelSize(bytes)?.Height);
    }

    [Fact]
    public void 拡張WebPの幅を読む()
    {
        var bytes = new byte[30];
        WriteAscii(bytes, 0, "RIFF");
        WriteAscii(bytes, 8, "WEBP");
        WriteAscii(bytes, 12, "VP8X");
        // キャンバス幅・高さ - 1 = 1279x719（各 3 バイトのリトルエンディアン）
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
        // フレーム幅・高さ（各 14bit）= 640x480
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
        // 幅・高さ - 1 = 639x479（各 14bit、リトルエンディアンで連結）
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
    [InlineData(new byte[] { 0xFF, 0xD8 })]                      // SOF まで届かない JPEG
    public void 判別できないヘッダーは0を返す(byte[] bytes)
    {
        // 判別できない場合は寸法を返さず（幅は 0 扱い）、呼び出し側は指定幅のままデコードする従来の挙動へ倒れる。
        Assert.Equal(0, ImageDecodeService.TryReadPixelSize(bytes)?.Width ?? 0);
    }

    private static void WriteAscii(byte[] bytes, int offset, string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            bytes[offset + i] = (byte)text[i];
        }
    }
}
