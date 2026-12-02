using System.Buffers.Binary;
using System.IO.Compression;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// PNG の無劣化回転（画素の並べ替え＋再エンコード）の回帰テスト。
/// 「4 回回すと元の画素へ完全に戻る」ことを軸に、寸法・補助チャンク・非対応形式の扱いを確認する。
/// </summary>
public class PngRotationTests
{
    /// <summary>指定した画素（RGBA 8bit）から PNG を組み立てる。フィルターは全行 None。</summary>
    private static byte[] BuildPng(int width, int height, Func<int, int, uint> pixel, byte[]? physical = null)
    {
        var stride = width * 4;
        var raw = new byte[(stride + 1) * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var value = pixel(x, y);
                var offset = (y * (stride + 1)) + 1 + (x * 4);
                raw[offset] = (byte)(value >> 24);
                raw[offset + 1] = (byte)(value >> 16);
                raw[offset + 2] = (byte)(value >> 8);
                raw[offset + 3] = (byte)value;
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;  // ビット深度
        header[9] = 6;  // カラータイプ = RGBA
        header[12] = 0; // インターレースなし

        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(output, "IHDR", header);
        if (physical is not null)
        {
            WriteChunk(output, "pHYs", physical);
        }

        WriteChunk(output, "tEXt", "Kiriha\0test"u8.ToArray());
        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        output.Write(length);

        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);

        var crc = 0xFFFFFFFFu;
        foreach (var value in typeBytes.Concat(data))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        Span<byte> checksum = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(checksum, crc ^ 0xFFFFFFFFu);
        output.Write(checksum);
    }

    /// <summary>PNG を読み戻して (幅, 高さ, 画素) を取り出す。テスト側の独立した検証用デコーダー。</summary>
    private static (int Width, int Height, uint[] Pixels) Decode(byte[] png)
    {
        var position = 8;
        var header = Array.Empty<byte>();
        using var compressed = new MemoryStream();
        while (position + 8 <= png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position));
            var type = System.Text.Encoding.ASCII.GetString(png, position + 4, 4);
            var data = png.AsSpan(position + 8, length);
            if (type == "IHDR")
            {
                header = data.ToArray();
            }
            else if (type == "IDAT")
            {
                compressed.Write(data);
            }

            position += 12 + length;
        }

        var width = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0));
        var height = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));

        compressed.Position = 0;
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var rawStream = new MemoryStream();
        zlib.CopyTo(rawStream);
        var raw = rawStream.ToArray();

        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            var filter = raw[y * (stride + 1)];
            for (var x = 0; x < stride; x++)
            {
                int left = x >= 4 ? pixels[(y * stride) + x - 4] : 0;
                int up = y > 0 ? pixels[((y - 1) * stride) + x] : 0;
                int upLeft = y > 0 && x >= 4 ? pixels[((y - 1) * stride) + x - 4] : 0;
                var value = raw[(y * (stride + 1)) + 1 + x] + filter switch
                {
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => Paeth(left, up, upLeft),
                    _ => 0,
                };

                pixels[(y * stride) + x] = (byte)value;
            }
        }

        var result = new uint[width * height];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = ((uint)pixels[i * 4] << 24) | ((uint)pixels[(i * 4) + 1] << 16)
                | ((uint)pixels[(i * 4) + 2] << 8) | pixels[(i * 4) + 3];
        }

        return (width, height, result);
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var estimate = left + up - upLeft;
        var a = Math.Abs(estimate - left);
        var b = Math.Abs(estimate - up);
        var c = Math.Abs(estimate - upLeft);
        return a <= b && a <= c ? left : b <= c ? up : upLeft;
    }

    /// <summary>座標がそのまま値になる画素（並べ替えの誤りを見逃さないため）。</summary>
    private static uint Coordinate(int x, int y) => (uint)(((x + 1) << 24) | ((y + 1) << 16) | 0x00A0FF);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryRotate_SwapsDimensionsAndMovesPixels(bool clockwise)
    {
        using var temp = new TempDirectory("png");
        var path = temp.Combine("image.png");
        File.WriteAllBytes(path, BuildPng(5, 3, Coordinate));

        // UI と同じ入口を通し、PNG が画素の回転へ振り分けられることも確認する。
        Assert.True(ImageRotationService.TryRotate(path, clockwise));

        var (width, height, pixels) = Decode(File.ReadAllBytes(path));
        Assert.Equal(3, width);
        Assert.Equal(5, height);

        for (var y = 0; y < 3; y++)
        {
            for (var x = 0; x < 5; x++)
            {
                // 右回りなら (x, y) は (H-1-y, x) へ、左回りなら (y, W-1-x) へ移る。
                var destinationX = clockwise ? 3 - 1 - y : y;
                var destinationY = clockwise ? x : 5 - 1 - x;
                Assert.Equal(Coordinate(x, y), pixels[(destinationY * width) + destinationX]);
            }
        }
    }

    [Fact]
    public void TryRotate_FourTimesRestoresPixelsExactly()
    {
        using var temp = new TempDirectory("png");
        var path = temp.Combine("image.png");
        var original = BuildPng(7, 4, (x, y) => Coordinate(x, y) ^ (uint)(x * y * 2654435761));
        File.WriteAllBytes(path, original);

        for (var i = 0; i < 4; i++)
        {
            Assert.True(PngRotationService.TryRotate(path, clockwise: true));
        }

        var before = Decode(original);
        var after = Decode(File.ReadAllBytes(path));
        // 可逆圧縮なので、4 回回せば画素は 1 ビットも変わらずに戻る。
        Assert.Equal(before.Width, after.Width);
        Assert.Equal(before.Height, after.Height);
        Assert.Equal(before.Pixels, after.Pixels);
    }

    [Fact]
    public void TryRotate_KeepsAncillaryChunksAndSwapsPhysicalSize()
    {
        using var temp = new TempDirectory("png");
        var path = temp.Combine("image.png");
        // pHYs: x = 2000, y = 1000, 単位 = メートル
        byte[] physical = [0x00, 0x00, 0x07, 0xD0, 0x00, 0x00, 0x03, 0xE8, 0x01];
        File.WriteAllBytes(path, BuildPng(4, 2, Coordinate, physical));

        Assert.True(PngRotationService.TryRotate(path, clockwise: true));

        var rotated = File.ReadAllBytes(path);
        Assert.Contains("Kiriha", System.Text.Encoding.ASCII.GetString(rotated));

        var index = IndexOfChunk(rotated, "pHYs");
        Assert.True(index > 0);
        Assert.Equal(1000, BinaryPrimitives.ReadInt32BigEndian(rotated.AsSpan(index)));
        Assert.Equal(2000, BinaryPrimitives.ReadInt32BigEndian(rotated.AsSpan(index + 4)));
        Assert.Equal(1, rotated[index + 8]);
    }

    /// <summary>チャンク種別を探して、そのデータ部の開始位置を返す。</summary>
    private static int IndexOfChunk(byte[] png, string type)
    {
        var position = 8;
        while (position + 8 <= png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position));
            if (System.Text.Encoding.ASCII.GetString(png, position + 4, 4) == type)
            {
                return position + 8;
            }

            position += 12 + length;
        }

        return -1;
    }

    [Fact]
    public void TryRotate_RejectsInterlacedPng()
    {
        using var temp = new TempDirectory("png");
        var path = temp.Combine("interlaced.png");
        var png = BuildPng(4, 4, Coordinate);
        // IHDR のインターレース欄（署名 8 + 長さ 4 + 型 4 + 12 バイト目）を Adam7 にする。
        png[8 + 8 + 12] = 1;
        File.WriteAllBytes(path, png);

        // CRC も合わなくなるが、いずれにせよ触らずに false を返せば良い（呼び出し側がエラー表示へ回す）。
        Assert.False(PngRotationService.TryRotate(path, clockwise: true));
    }

    [Fact]
    public void TryRotate_RejectsBrokenFile()
    {
        using var temp = new TempDirectory("png");
        var path = temp.Combine("broken.png");
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Assert.False(PngRotationService.TryRotate(path, clockwise: true));
    }

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>1 行をフィルター種別 <paramref name="type"/> で符号化する（テスト側の独立実装）。</summary>
    private static byte[] FilterRow(int type, byte[] row, byte[] previous, int bytesPerPixel)
    {
        var result = new byte[row.Length + 1];
        result[0] = (byte)type;
        for (var i = 0; i < row.Length; i++)
        {
            int left = i >= bytesPerPixel ? row[i - bytesPerPixel] : 0;
            int up = previous[i];
            int upLeft = i >= bytesPerPixel ? previous[i - bytesPerPixel] : 0;
            var predictor = type switch
            {
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                4 => Paeth(left, up, upLeft),
                _ => 0,
            };
            result[i + 1] = (byte)(row[i] - predictor);
        }

        return result;
    }

    /// <summary>画素バイト列（行ごと）とフィルター種別の並びから、任意の形式の PNG を組み立てる。</summary>
    private static byte[] BuildRawPng(int width, int height, int colorType, int bitDepth, int bytesPerPixel,
        byte[] pixels, Func<int, int> filterOf, int idatChunks = 1, byte[]? plte = null)
    {
        var stride = width * bytesPerPixel;
        var previous = new byte[stride];
        using var raw = new MemoryStream();
        for (var y = 0; y < height; y++)
        {
            var row = pixels[(y * stride)..((y + 1) * stride)];
            raw.Write(FilterRow(filterOf(y), row, previous, bytesPerPixel));
            previous = row;
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw.ToArray());
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = (byte)bitDepth;
        header[9] = (byte)colorType;

        using var output = new MemoryStream();
        output.Write(PngSignature);
        WriteChunk(output, "IHDR", header);
        if (plte is not null)
        {
            WriteChunk(output, "PLTE", plte);
        }

        var data = compressed.ToArray();
        var size = (data.Length + idatChunks - 1) / idatChunks;
        for (var offset = 0; offset < data.Length; offset += size)
        {
            WriteChunk(output, "IDAT", data[offset..Math.Min(data.Length, offset + size)]);
        }

        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    /// <summary>任意形式の PNG から画素バイト列を取り出す（インターレースなし・全フィルター対応）。</summary>
    private static (int Width, int Height, byte[] Pixels) DecodeRaw(byte[] png, int bytesPerPixel)
    {
        var position = 8;
        var width = 0;
        var height = 0;
        using var compressed = new MemoryStream();
        while (position + 8 <= png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position));
            var type = System.Text.Encoding.ASCII.GetString(png, position + 4, 4);
            var data = png.AsSpan(position + 8, length);
            if (type == "IHDR")
            {
                width = BinaryPrimitives.ReadInt32BigEndian(data);
                height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
            }
            else if (type == "IDAT")
            {
                compressed.Write(data);
            }

            position += 12 + length;
        }

        compressed.Position = 0;
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var rawStream = new MemoryStream();
        zlib.CopyTo(rawStream);
        var raw = rawStream.ToArray();

        var stride = width * bytesPerPixel;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            var filter = raw[y * (stride + 1)];
            for (var x = 0; x < stride; x++)
            {
                int left = x >= bytesPerPixel ? pixels[(y * stride) + x - bytesPerPixel] : 0;
                int up = y > 0 ? pixels[((y - 1) * stride) + x] : 0;
                int upLeft = y > 0 && x >= bytesPerPixel ? pixels[((y - 1) * stride) + x - bytesPerPixel] : 0;
                pixels[(y * stride) + x] = (byte)(raw[(y * (stride + 1)) + 1 + x] + filter switch
                {
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => Paeth(left, up, upLeft),
                    _ => 0,
                });
            }
        }

        return (width, height, pixels);
    }

    /// <summary>画素バイト列を時計回りに 90 度回した期待値（手書きの対応式）。</summary>
    private static byte[] ExpectedClockwise(byte[] pixels, int width, int height, int bytesPerPixel)
    {
        var result = new byte[pixels.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var destination = ((x * height) + (height - 1 - y)) * bytesPerPixel;
                Array.Copy(pixels, ((y * width) + x) * bytesPerPixel, result, destination, bytesPerPixel);
            }
        }

        return result;
    }

    /// <summary>画素ごとに異なる値を持つ決定的なバイト列。</summary>
    private static byte[] Pattern(int length) =>
        Enumerable.Range(0, length).Select(i => (byte)((i * 37) + 11)).ToArray();

    [Theory]
    [InlineData(0, 8, 1)]
    [InlineData(2, 8, 3)]
    [InlineData(3, 8, 1)]
    [InlineData(4, 8, 2)]
    [InlineData(6, 8, 4)]
    [InlineData(0, 16, 2)]
    [InlineData(2, 16, 6)]
    [InlineData(4, 16, 4)]
    [InlineData(6, 16, 8)]
    public void TryRotateBytes_RotatesEveryColorTypeAndBitDepthClockwise(int colorType, int bitDepth, int bytesPerPixel)
    {
        var pixels = Pattern(3 * 2 * bytesPerPixel);
        var png = BuildRawPng(3, 2, colorType, bitDepth, bytesPerPixel, pixels, _ => 0,
            plte: colorType == 3 ? new byte[256 * 3] : null);

        Assert.True(PngRotationService.TryRotateBytes(png, clockwise: true, out var rotated));

        var (width, height, decoded) = DecodeRaw(rotated, bytesPerPixel);
        Assert.Equal(2, width);
        Assert.Equal(3, height);
        Assert.Equal(ExpectedClockwise(pixels, 3, 2, bytesPerPixel), decoded);
    }

    [Fact]
    public void TryRotateBytes_RotatesCounterClockwiseAsTheInverseOfClockwise()
    {
        var pixels = Pattern(3 * 2 * 4);
        var png = BuildRawPng(3, 2, 6, 8, 4, pixels, _ => 0);

        Assert.True(PngRotationService.TryRotateBytes(png, clockwise: true, out var right));
        Assert.True(PngRotationService.TryRotateBytes(right, clockwise: false, out var back));

        Assert.Equal(pixels, DecodeRaw(back, 4).Pixels);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void TryRotateBytes_ReadsRowsStoredWithEachFilterType(int filterType)
    {
        // 行ごとに隣接画素と上の行から予測できる値を含むので、フィルターの取り違えは画素の差になる。
        var pixels = Enumerable.Range(0, 4 * 3 * 3).Select(i => (byte)((i * i) + (i * 5))).ToArray();
        var png = BuildRawPng(4, 3, 2, 8, 3, pixels, _ => filterType);

        Assert.True(PngRotationService.TryRotateBytes(png, clockwise: true, out var rotated));

        Assert.Equal(ExpectedClockwise(pixels, 4, 3, 3), DecodeRaw(rotated, 3).Pixels);
    }

    [Fact]
    public void TryRotateBytes_ReadsRowsThatMixAllFilterTypes()
    {
        var pixels = Enumerable.Range(0, 3 * 5 * 4).Select(i => (byte)((i * 91) ^ (i >> 2))).ToArray();
        var png = BuildRawPng(3, 5, 6, 8, 4, pixels, y => y % 5);

        Assert.True(PngRotationService.TryRotateBytes(png, clockwise: false, out var rotated));

        var clockwiseThreeTimes = pixels;
        var (w, h) = (3, 5);
        for (var i = 0; i < 3; i++)
        {
            clockwiseThreeTimes = ExpectedClockwise(clockwiseThreeTimes, w, h, 4);
            (w, h) = (h, w);
        }

        Assert.Equal(clockwiseThreeTimes, DecodeRaw(rotated, 4).Pixels);
    }

    [Fact]
    public void TryRotateBytes_RoundTripsASmoothGradientThatFavorsPredictiveFilters()
    {
        // なだらかな勾配は None 以外のフィルターが有利になり、出力側の Filter の選択分岐を通る。
        const int width = 64, height = 48;
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = ((y * width) + x) * 3;
                pixels[offset] = (byte)(x * 4);
                pixels[offset + 1] = (byte)(y * 5);
                pixels[offset + 2] = (byte)((x + y) * 2);
            }
        }

        var png = BuildRawPng(width, height, 2, 8, 3, pixels, _ => 0);

        Assert.True(PngRotationService.TryRotateBytes(png, clockwise: true, out var rotated));

        var (rotatedWidth, rotatedHeight, decoded) = DecodeRaw(rotated, 3);
        Assert.Equal(height, rotatedWidth);
        Assert.Equal(width, rotatedHeight);
        Assert.Equal(ExpectedClockwise(pixels, width, height, 3), decoded);
    }

    [Fact]
    public void TryRotateBytes_MergesPixelDataSplitAcrossSeveralIdatChunks()
    {
        var pixels = Pattern(8 * 6 * 4);
        var png = BuildRawPng(8, 6, 6, 8, 4, pixels, _ => 0, idatChunks: 3);

        Assert.True(PngRotationService.TryRotateBytes(png, clockwise: true, out var rotated));

        Assert.Equal(ExpectedClockwise(pixels, 8, 6, 4), DecodeRaw(rotated, 4).Pixels);
    }

    [Fact]
    public void TryRotateBytes_KeepsPaletteAndWritesValidChunkChecksums()
    {
        var palette = Pattern(12);
        var png = BuildRawPng(2, 2, 3, 8, 1, [0, 1, 2, 3], _ => 0, plte: palette);

        Assert.True(PngRotationService.TryRotateBytes(png, clockwise: true, out var rotated));

        Assert.Equal(palette, rotated.AsSpan(IndexOfChunk(rotated, "PLTE"), 12).ToArray());
        var position = 8;
        var types = new List<string>();
        while (position + 8 <= rotated.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(rotated.AsSpan(position));
            var type = System.Text.Encoding.ASCII.GetString(rotated, position + 4, 4);
            types.Add(type);
            using var expected = new MemoryStream();
            WriteChunk(expected, type, rotated[(position + 8)..(position + 8 + length)]);
            Assert.Equal(expected.ToArray(), rotated[position..(position + 12 + length)]);
            position += 12 + length;
        }

        Assert.Equal(["IHDR", "PLTE", "IDAT", "IEND"], types);
        Assert.Equal(rotated.Length, position);
    }

    [Fact]
    public void TryRotateBytes_RejectsAPngWhoseIdatIsShorterThanTheDimensionsRequire()
    {
        // 4x4 と申告しながら 2x2 分の画素しか持たない。
        var png = BuildRawPng(2, 2, 6, 8, 4, Pattern(16), _ => 0);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 4);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 4);

        Assert.False(PngRotationService.TryRotateBytes(png, clockwise: true, out var rotated));
        Assert.Empty(rotated);
    }

    [Fact]
    public void TryRotateBytes_RejectsDimensionsWhoseRawSizeExceedsTheLimit()
    {
        var png = BuildRawPng(2, 2, 6, 8, 4, Pattern(16), _ => 0);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 100000);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 100000);

        Assert.False(PngRotationService.TryRotateBytes(png, clockwise: true, out _));
    }

    [Theory]
    [InlineData(4, 6)] // ビット深度 4 は非対応
    [InlineData(1, 6)] // ビット深度 1 は非対応
    [InlineData(8, 9)] // 範囲外のカラータイプ
    [InlineData(8, 1)] // カラータイプ 1 は存在しない
    public void TryRotateBytes_RejectsUnsupportedBitDepthAndColorType(int bitDepth, int colorType)
    {
        var png = BuildRawPng(2, 2, 6, 8, 4, Pattern(16), _ => 0);
        png[8 + 8 + 8] = (byte)bitDepth;
        png[8 + 8 + 9] = (byte)colorType;

        Assert.False(PngRotationService.TryRotateBytes(png, clockwise: true, out _));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(2, 0)]
    public void TryRotateBytes_RejectsZeroDimensions(int width, int height)
    {
        var png = BuildRawPng(2, 2, 6, 8, 4, Pattern(16), _ => 0);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), height);

        Assert.False(PngRotationService.TryRotateBytes(png, clockwise: true, out _));
    }

    [Fact]
    public void TryRotateBytes_RejectsAPngWithoutIdat()
    {
        using var output = new MemoryStream();
        output.Write(PngSignature);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), 2);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), 2);
        header[8] = 8;
        header[9] = 6;
        WriteChunk(output, "IHDR", header);
        WriteChunk(output, "IEND", []);

        Assert.False(PngRotationService.TryRotateBytes(output.ToArray(), clockwise: true, out _));
    }

    [Theory]
    [InlineData(0)] // IHDR が無い
    [InlineData(1)] // IHDR が 13 バイトに満たない
    public void TryRotateBytes_RejectsAMissingOrShortHeader(int variant)
    {
        using var output = new MemoryStream();
        output.Write(PngSignature);
        if (variant == 1)
        {
            WriteChunk(output, "IHDR", new byte[12]);
        }

        WriteChunk(output, "IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        WriteChunk(output, "IEND", []);

        Assert.False(PngRotationService.TryRotateBytes(output.ToArray(), clockwise: true, out _));
    }

    [Fact]
    public void TryRotateBytes_RejectsABrokenSignature()
    {
        var png = BuildRawPng(2, 2, 6, 8, 4, Pattern(16), _ => 0);
        png[1] = (byte)'X';

        Assert.False(PngRotationService.TryRotateBytes(png, clockwise: true, out _));
    }

    [Fact]
    public void TryRotateBytes_RejectsAChunkLengthThatOverrunsTheFile()
    {
        var png = BuildRawPng(2, 2, 6, 8, 4, Pattern(16), _ => 0);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(8), 0x00FFFFFF);

        Assert.False(PngRotationService.TryRotateBytes(png, clockwise: true, out _));
    }

    [Fact]
    public void TryRotateBytes_RejectsAPngWithoutIend()
    {
        var png = BuildRawPng(2, 2, 6, 8, 4, Pattern(16), _ => 0);

        Assert.False(PngRotationService.TryRotateBytes(png[..^12], clockwise: true, out _));
    }

    [Fact]
    public void TryRotate_LeavesTheFileUntouchedWhenTheIdatIsNotZlib()
    {
        using var temp = new TempDirectory("png");
        var path = temp.Combine("bad-idat.png");
        var png = BuildRawPng(2, 2, 6, 8, 4, Pattern(16), _ => 0);
        var firstIdat = IndexOfChunk(png, "IDAT");
        for (var i = 0; i < 8; i++)
        {
            png[firstIdat + i] = 0xFF;
        }

        File.WriteAllBytes(path, png);

        Assert.False(PngRotationService.TryRotate(path, clockwise: true));
        Assert.Equal(png, File.ReadAllBytes(path));
    }

    [Fact]
    public void TryRotate_FailsForAMissingFile()
    {
        using var temp = new TempDirectory("png");

        Assert.False(PngRotationService.TryRotate(temp.Combine("missing.png"), clockwise: true));
    }

    [Fact]
    public void TryRotate_FailsWhileAnotherHandleHoldsTheFileAndWorksAfterRelease()
    {
        using var temp = new TempDirectory("png");
        var path = temp.Combine("locked.png");
        var png = BuildRawPng(3, 2, 6, 8, 4, Pattern(24), _ => 0);
        File.WriteAllBytes(path, png);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(PngRotationService.TryRotate(path, clockwise: true));
        }

        Assert.Equal(png, File.ReadAllBytes(path));
        Assert.True(PngRotationService.TryRotate(path, clockwise: true));
        Assert.Equal(ExpectedClockwise(Pattern(24), 3, 2, 4), DecodeRaw(File.ReadAllBytes(path), 4).Pixels);
    }

    [Fact]
    public void TryRotate_CalledTwiceTurnsTheImageHalfwayAround()
    {
        using var temp = new TempDirectory("png");
        var path = temp.Combine("twice.png");
        var pixels = Pattern(3 * 2 * 4);
        File.WriteAllBytes(path, BuildRawPng(3, 2, 6, 8, 4, pixels, _ => 0));

        Assert.True(PngRotationService.TryRotate(path, clockwise: true));
        Assert.True(PngRotationService.TryRotate(path, clockwise: true));

        var (width, height, decoded) = DecodeRaw(File.ReadAllBytes(path), 4);
        Assert.Equal((3, 2), (width, height));
        Assert.Equal(ExpectedClockwise(ExpectedClockwise(pixels, 3, 2, 4), 2, 3, 4), decoded);
    }
}
