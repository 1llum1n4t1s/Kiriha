using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// Exif の Orientation を書き換える無劣化回転の回帰テスト。
/// 画素に触れないこと（＝圧縮データ部分が 1 バイトも変わらないこと）まで含めて確認する。
/// </summary>
public class ExifOrientationTests
{
    /// <summary>Orientation だけを持つ最小の JPEG を組み立てる。</summary>
    /// <param name="orientation">IFD0 に書き込む Orientation 値。</param>
    /// <param name="bigEndian">true で TIFF ヘッダーをビッグエンディアン（MM）にする。</param>
    private static byte[] BuildJpeg(int orientation, bool bigEndian = false)
        => BuildJpegFromTiff(BuildTiff(orientation, bigEndian));

    /// <summary>Orientation だけを持つ最小の TIFF（IFD0 に 1 エントリー）を組み立てる。</summary>
    private static byte[] BuildTiff(int orientation, bool bigEndian = false)
        => bigEndian
            ? new byte[]
            {
                0x4D, 0x4D, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08, // TIFF ヘッダー（IFD0 は +8）
                0x00, 0x01,                                     // エントリー数 = 1
                0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, // タグ 0x0112 / SHORT / 個数 1
                (byte)(orientation >> 8), (byte)orientation, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00,                         // 次 IFD なし
            }
            : new byte[]
            {
                0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00,
                0x01, 0x00,
                0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00,
                (byte)orientation, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00,
            };

    /// <summary>TIFF を Exif の APP1 に包み、SOI の後ろへ <paramref name="before"/> を挟んで JPEG にする。</summary>
    private static byte[] BuildJpegFromTiff(byte[] tiff, params byte[][] before)
    {
        var exif = new byte[] { 0x45, 0x78, 0x69, 0x66, 0x00, 0x00 }; // "Exif\0\0"
        var payload = exif.Concat(tiff).ToArray();
        var length = payload.Length + 2;

        return new byte[] { 0xFF, 0xD8 }
            .Concat(before.SelectMany(segment => segment))
            .Concat(new byte[] { 0xFF, 0xE1, (byte)(length >> 8), (byte)length })
            .Concat(payload)
            .Concat(BuildScan())
            .ToArray();
    }

    /// <summary>SOI の後ろへ任意のバイト列を並べ、SOS 以降を付けた JPEG。</summary>
    private static byte[] BuildJpegFromBytes(params byte[] afterSoi)
        => new byte[] { 0xFF, 0xD8 }.Concat(afterSoi).Concat(BuildScan()).ToArray();

    /// <summary>JFIF 風の APP0（長さ 16）。Exif ではないので読み飛ばされる。</summary>
    private static byte[] App0()
        => [0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00];

    /// <summary>SOS 以降の「圧縮データのつもり」の部分。回転で書き換わってはいけない。</summary>
    private static byte[] BuildScan()
        => [0xFF, 0xDA, 0x00, 0x04, 0x11, 0x22, 0x33, 0x44, 0x55, 0xFF, 0xD9];

    [Theory]
    [InlineData(1, true, 6)]
    [InlineData(6, true, 3)]
    [InlineData(3, true, 8)]
    [InlineData(8, true, 1)]
    [InlineData(1, false, 8)]
    [InlineData(8, false, 3)]
    [InlineData(3, false, 6)]
    [InlineData(6, false, 1)]
    public void TryRotate_AdvancesOrientation(int start, bool clockwise, int expected)
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("photo.jpg");
        File.WriteAllBytes(path, BuildJpeg(start));

        Assert.True(ExifOrientationService.TryRotate(path, clockwise));
        Assert.Equal(expected, ExifOrientationService.ReadOrientation(File.ReadAllBytes(path)));
    }

    [Fact]
    public void TryRotate_KeepsCompressedDataByteForByte()
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("photo.jpg");
        var original = BuildJpeg(1);
        File.WriteAllBytes(path, original);

        Assert.True(ExifOrientationService.TryRotate(path, clockwise: true));

        var rotated = File.ReadAllBytes(path);
        // 無劣化回転なので、長さも SOS 以降も一切変わらない（差分は Orientation の 1 バイトだけ）。
        Assert.Equal(original.Length, rotated.Length);
        Assert.Equal(1, original.Zip(rotated).Count(pair => pair.First != pair.Second));
        Assert.Equal(BuildScan(), rotated[^BuildScan().Length..]);
    }

    [Fact]
    public void TryRotate_HandlesBigEndianExif()
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("photo.jpg");
        File.WriteAllBytes(path, BuildJpeg(1, bigEndian: true));

        Assert.True(ExifOrientationService.TryRotate(path, clockwise: true));
        Assert.Equal(6, ExifOrientationService.ReadOrientation(File.ReadAllBytes(path)));
    }

    [Fact]
    public void TryRotate_InsertsExifWhenMissing()
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("plain.jpg");
        var original = new byte[] { 0xFF, 0xD8 }.Concat(BuildScan()).ToArray();
        File.WriteAllBytes(path, original);

        Assert.Equal(1, ExifOrientationService.ReadOrientation(original));
        Assert.True(ExifOrientationService.TryRotate(path, clockwise: true));

        var rotated = File.ReadAllBytes(path);
        Assert.Equal(6, ExifOrientationService.ReadOrientation(rotated));
        // 挿入しただけなので、元の圧縮データは末尾にそのまま残る。
        Assert.Equal(BuildScan(), rotated[^BuildScan().Length..]);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF })]                                      // JPEG と呼ぶには短すぎる
    [InlineData(new byte[] { 0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00 })]               // TIFF と呼ぶには短すぎる
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 })]  // PNG は対象外
    public void ReadOrientation_ReturnsUprightForBytesThatAreNotJpegOrTiff(byte[] bytes)
    {
        Assert.Equal(1, ExifOrientationService.ReadOrientation(bytes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadOrientation_ReadsBareTiff(bool bigEndian)
    {
        Assert.Equal(6, ExifOrientationService.ReadOrientation(BuildTiff(6, bigEndian)));
    }

    [Theory]
    [InlineData(18, 9)]    // 値が 8 を超える
    [InlineData(18, 0)]    // 値が 0
    [InlineData(12, 4)]    // 型が SHORT ではなく LONG
    [InlineData(10, 0x13)] // Orientation 以外のタグ
    [InlineData(2, 43)]    // マジックナンバーが 42 でない（BigTIFF など）
    [InlineData(0, 0x00)]  // バイトオーダー印が II / MM でない
    [InlineData(8, 0xFF)]  // エントリー数が実データより多い
    [InlineData(8, 0x00)]  // エントリー数が 0
    [InlineData(7, 0x80)]  // IFD0 のオフセットが int の範囲を超える
    [InlineData(7, 0x7F)]  // IFD0 のオフセットがデータの外
    public void ReadOrientation_ReturnsUprightWhenTheEntryIsMissingOrMalformed(int index, byte value)
    {
        // 正しければ 6 になる TIFF を 1 バイトだけ壊す。壊れた箇所が原因で 1 に倒れることを確かめる。
        var tiff = BuildTiff(6);
        tiff[index] = value;

        Assert.Equal(1, ExifOrientationService.ReadOrientation(tiff));
    }

    [Fact]
    public void ReadOrientation_SkipsNonExifSegmentsBeforeTheExif()
    {
        Assert.Equal(6, ExifOrientationService.ReadOrientation(BuildJpegFromTiff(BuildTiff(6), App0())));
    }

    [Fact]
    public void ReadOrientation_SkipsAnXmpApp1BeforeTheExifApp1()
    {
        // "http\0\0" で始まる APP1（長さ 8）は Exif ではないので読み飛ばす。
        byte[] xmp = [0xFF, 0xE1, 0x00, 0x08, 0x68, 0x74, 0x74, 0x70, 0x00, 0x00];

        Assert.Equal(6, ExifOrientationService.ReadOrientation(BuildJpegFromTiff(BuildTiff(6), xmp)));
    }

    [Fact]
    public void ReadOrientation_SkipsFillBytesBeforeAMarker()
    {
        Assert.Equal(6, ExifOrientationService.ReadOrientation(BuildJpegFromTiff(BuildTiff(6), [0xFF])));
    }

    [Theory]
    [InlineData(0x01)] // TEM
    [InlineData(0xD0)] // RST0
    [InlineData(0xD8)] // SOI
    public void ReadOrientation_SkipsMarkersWithoutLength(byte marker)
    {
        Assert.Equal(6, ExifOrientationService.ReadOrientation(BuildJpegFromTiff(BuildTiff(6), [0xFF, marker])));
    }

    [Fact]
    public void ReadOrientation_ReturnsUprightWhenTheScanStartsBeforeAnyExif()
    {
        Assert.Equal(1, ExifOrientationService.ReadOrientation(BuildJpegFromBytes()));
    }

    [Theory]
    [InlineData(0xFF, 0xE0, 0x00, 0x01)] // 長さが 2 未満
    [InlineData(0xFF, 0xE0, 0xFF, 0xFF)] // 長さがデータの外へはみ出す
    [InlineData(0x12, 0x34, 0x56, 0x78)] // マーカーが FF で始まらない
    public void ReadOrientation_ReturnsUprightForBrokenSegments(byte first, byte second, byte third, byte fourth)
    {
        Assert.Equal(1, ExifOrientationService.ReadOrientation(BuildJpegFromBytes(first, second, third, fourth)));
    }

    [Fact]
    public void ReadOrientation_ReturnsUprightWhenTheExifSegmentHasNoRoomForATiffHeader()
    {
        // 長さ 14 の Exif APP1 は "Exif\0\0" の後ろに 6 バイトしか無く、TIFF ヘッダー（8 バイト）が収まらない。
        byte[] bytes =
        [
            0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x0E, 0x45, 0x78, 0x69, 0x66, 0x00, 0x00,
            0x49, 0x49, 0x2A, 0x00, 0x08, 0x00,
        ];

        Assert.Equal(1, ExifOrientationService.ReadOrientation(bytes));
    }

    [Fact]
    public void TryRotate_TreatsAnOutOfRangeOrientationAsUpright()
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("photo.jpg");
        File.WriteAllBytes(path, BuildJpeg(9));

        Assert.True(ExifOrientationService.TryRotate(path, clockwise: true));
        Assert.Equal(6, ExifOrientationService.ReadOrientation(File.ReadAllBytes(path)));
    }

    [Fact]
    public void TryRotate_RotatesABareTiffInPlace()
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("scan.tif");
        var original = BuildTiff(1);
        File.WriteAllBytes(path, original);

        Assert.True(ExifOrientationService.TryRotate(path, clockwise: true));

        var rotated = File.ReadAllBytes(path);
        Assert.Equal(6, ExifOrientationService.ReadOrientation(rotated));
        Assert.Equal(original.Length, rotated.Length);
    }

    [Fact]
    public void TryRotate_LeavesAJpegWithExifButNoOrientationUntouched()
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("photo.jpg");
        var tiff = BuildTiff(6);
        tiff[10] = 0x13; // Orientation 以外のタグ。Exif はあるので APP1 の挿入もしない。
        var original = BuildJpegFromTiff(tiff);
        File.WriteAllBytes(path, original);

        Assert.False(ExifOrientationService.TryRotate(path, clockwise: true));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void TryRotate_FailsForAMissingFile()
    {
        using var temp = new TempDirectory("exif");

        Assert.False(ExifOrientationService.TryRotate(temp.Combine("missing.jpg"), clockwise: true));
    }

    [Fact]
    public void TryRotate_RefusesAFileAtTheSizeLimit()
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("huge.jpg");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.SetLength(ImageRotationService.FileSizeLimit);
        }

        Assert.False(ExifOrientationService.TryRotate(path, clockwise: true));
    }

    [Fact]
    public void TryRotate_FailsWhileAnotherHandleHoldsTheFileAndWorksAfterRelease()
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("photo.jpg");
        var original = BuildJpeg(1);
        File.WriteAllBytes(path, original);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(ExifOrientationService.TryRotate(path, clockwise: true));
        }

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.True(ExifOrientationService.TryRotate(path, clockwise: true));
    }

    [Fact]
    public void TryRotate_CalledTwiceTurnsTheImageHalfwayAround()
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("photo.jpg");
        File.WriteAllBytes(path, BuildJpeg(1));

        Assert.True(ExifOrientationService.TryRotate(path, clockwise: true));
        Assert.True(ExifOrientationService.TryRotate(path, clockwise: true));

        Assert.Equal(3, ExifOrientationService.ReadOrientation(File.ReadAllBytes(path)));
    }

    [Fact]
    public void TryRotate_FailsForFormatWithoutOrientationSupport()
    {
        using var temp = new TempDirectory("exif");
        var path = temp.Combine("image.png");
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Assert.False(ExifOrientationService.CanRotate(".png"));
        Assert.False(ExifOrientationService.TryRotate(path, clockwise: true));
    }
}
