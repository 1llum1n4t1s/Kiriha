using System.Buffers.Binary;
using System.IO.Compression;

namespace Kiriha.Tests;

/// <summary>
/// テスト用の PNG を組み立てる。<c>using static Kiriha.Tests.TestPng;</c> で
/// <see cref="BuildPng"/> と <see cref="WriteChunk"/> を直接呼ぶ（PNG の回転と、ギャラリーの回転表示のテストで共有）。
/// </summary>
internal static class TestPng
{
    /// <summary>指定した画素（RGBA 8bit）から PNG を組み立てる。フィルターは全行 None。</summary>
    /// <param name="pixel">(x, y) の画素を 0xRRGGBBAA で返す。</param>
    /// <param name="physical">null でなければ pHYs チャンクとして IHDR の直後へ入れる。</param>
    /// <param name="textChunk">true なら、補助チャンクの保持を確かめるための tEXt チャンクを入れる。</param>
    internal static byte[] BuildPng(
        int width, int height, Func<int, int, uint> pixel, byte[]? physical = null, bool textChunk = true)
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

        if (textChunk)
        {
            WriteChunk(output, "tEXt", "Kiriha\0test"u8.ToArray());
        }

        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    /// <summary>長さ・種別・本体・CRC の順に PNG のチャンクを 1 つ書く。</summary>
    internal static void WriteChunk(Stream output, string type, byte[] data)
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
}
