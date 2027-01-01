using System.Buffers.Binary;
using System.IO.Compression;

namespace Kiriha.Services;

internal static class PngRotationService
{
    private static readonly string[] RotatableExtensions = [".png"];

    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool CanRotate(string extension)
        => Array.IndexOf(RotatableExtensions, extension) >= 0;

    public static bool TryRotate(string path, bool clockwise)
    {
        try
        {
            if (ImageDecodeService.TryReadAllBytes(path, ImageRotationService.FileSizeLimit) is not { } bytes)
            {
                return false;
            }

            if (!TryRotateBytes(bytes, clockwise, out var rotated))
            {
                return false;
            }

            AtomicFile.WriteAllBytes(path, rotated);
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException($"PNG の回転に失敗しました: {path}", ex);
            return false;
        }
    }

    internal static bool TryRotateBytes(byte[] png, bool clockwise, out byte[] rotated)
    {
        rotated = [];
        if (!TryReadChunks(png, out var chunks))
        {
            return false;
        }

        var header = chunks.FirstOrDefault(chunk => chunk.Type == "IHDR");
        if (header is null || header.Data.Length < 13 || chunks.Any(chunk => chunk.Type == "acTL"))
        {
            return false;
        }

        var width = BinaryPrimitives.ReadInt32BigEndian(header.Data.AsSpan(0));
        var height = BinaryPrimitives.ReadInt32BigEndian(header.Data.AsSpan(4));
        var bitDepth = header.Data[8];
        var colorType = header.Data[9];
        var interlace = header.Data[12];

        if (width <= 0 || height <= 0 || interlace != 0 || bitDepth is not (8 or 16))
        {
            return false;
        }

        var channels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => 0,
        };
        if (channels == 0)
        {
            return false;
        }

        var pixelBytes = channels * (bitDepth / 8);
        var compressed = JoinImageData(chunks);
        if (compressed.Length == 0)
        {
            return false;
        }

        const long MaxRawBytes = 512L * 1024 * 1024;
        var expectedLength = (long)height * (1 + ((long)width * pixelBytes));
        if (expectedLength <= 0 || expectedLength > MaxRawBytes)
        {
            return false;
        }

        if (!TryInflate(compressed, expectedLength, MaxRawBytes, out var raw))
        {
            return false;
        }

        if (!TryUnfilter(raw, width, height, pixelBytes, out var pixels))
        {
            return false;
        }

        var turned = Turn(pixels, width, height, pixelBytes, clockwise);
        var body = Deflate(Filter(turned, height, width, pixelBytes));

        rotated = Rebuild(chunks, header, width: height, height: width, body);
        return true;
    }

    private sealed record PngChunk(string Type, byte[] Data);

    private static bool TryReadChunks(byte[] png, out List<PngChunk> chunks)
    {
        chunks = [];
        if (png.Length < Signature.Length + 12 || !png.AsSpan(0, Signature.Length).SequenceEqual(Signature))
        {
            return false;
        }

        var position = Signature.Length;
        while (position + 8 <= png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(position));
            if (length < 0 || position + 12 + length > png.Length)
            {
                return false;
            }

            var type = System.Text.Encoding.ASCII.GetString(png, position + 4, 4);
            chunks.Add(new PngChunk(type, png[(position + 8)..(position + 8 + length)]));
            position += 12 + length;

            if (type == "IEND")
            {
                return true;
            }
        }

        return false;
    }

    private static byte[] JoinImageData(List<PngChunk> chunks)
    {
        var joined = new byte[chunks.Where(chunk => chunk.Type == "IDAT").Sum(chunk => chunk.Data.Length)];
        var offset = 0;
        foreach (var chunk in chunks.Where(chunk => chunk.Type == "IDAT"))
        {
            Buffer.BlockCopy(chunk.Data, 0, joined, offset, chunk.Data.Length);
            offset += chunk.Data.Length;
        }

        return joined;
    }

    private static bool TryInflate(byte[] compressed, long expectedLength, long maxLength, out byte[] raw)
    {
        raw = [];
        using var source = new MemoryStream(compressed, writable: false);
        using var zlib = new ZLibStream(source, CompressionMode.Decompress);
        var output = new byte[expectedLength];
        if (zlib.ReadAtLeast(output, output.Length, throwOnEndOfStream: false) < output.Length)
        {
            return false;
        }

        var buffer = new byte[81920];
        long total = output.Length;
        int read;
        while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxLength)
            {
                return false;
            }
        }

        raw = output;
        return true;
    }

    private static byte[] Deflate(byte[] raw)
    {
        using var output = new MemoryStream(raw.Length / 2);
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        return output.ToArray();
    }

    private static bool TryUnfilter(byte[] raw, int width, int height, int pixelBytes, out byte[] pixels)
    {
        var stride = width * pixelBytes;
        pixels = new byte[stride * height];
        ReadOnlySpan<byte> previous = new byte[stride];

        for (var y = 0; y < height; y++)
        {
            var filter = raw[y * (stride + 1)];
            if (filter > 4)
            {
                return false;
            }

            var row = pixels.AsSpan(y * stride, stride);
            raw.AsSpan((y * (stride + 1)) + 1, stride).CopyTo(row);
            PngRowReader.Unfilter(filter, row, previous, pixelBytes);
            previous = row;
        }

        return true;
    }

    private static byte[] Filter(byte[] pixels, int width, int height, int pixelBytes)
    {
        var stride = width * pixelBytes;
        var output = new byte[(stride + 1) * height];
        var candidate = new byte[stride];
        var bestBytes = new byte[stride];

        for (var y = 0; y < height; y++)
        {
            var line = y * stride;
            var previous = line - stride;
            var best = 0;
            var bestScore = long.MaxValue;

            for (var filter = 0; filter <= 4; filter++)
            {
                long score = 0;
                for (var x = 0; x < stride; x++)
                {
                    int left = x >= pixelBytes ? pixels[line + x - pixelBytes] : 0;
                    int up = y > 0 ? pixels[previous + x] : 0;
                    int upLeft = y > 0 && x >= pixelBytes ? pixels[previous + x - pixelBytes] : 0;

                    var value = (byte)(pixels[line + x] - filter switch
                    {
                        1 => left,
                        2 => up,
                        3 => (left + up) / 2,
                        4 => Paeth(left, up, upLeft),
                        _ => 0,
                    });

                    candidate[x] = value;
                    score += value < 128 ? value : 256 - value;
                }

                if (score < bestScore)
                {
                    bestScore = score;
                    best = filter;
                    (bestBytes, candidate) = (candidate, bestBytes);
                }
            }

            output[y * (stride + 1)] = (byte)best;
            bestBytes.CopyTo(output.AsSpan((y * (stride + 1)) + 1, stride));
        }

        return output;
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var estimate = left + up - upLeft;
        var distanceLeft = Math.Abs(estimate - left);
        var distanceUp = Math.Abs(estimate - up);
        var distanceUpLeft = Math.Abs(estimate - upLeft);

        if (distanceLeft <= distanceUp && distanceLeft <= distanceUpLeft)
        {
            return left;
        }

        return distanceUp <= distanceUpLeft ? up : upLeft;
    }

    private static byte[] Turn(byte[] pixels, int width, int height, int pixelBytes, bool clockwise)
    {
        var destination = new byte[pixels.Length];
        var sourceStride = width * pixelBytes;
        var destinationStride = height * pixelBytes;

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var destinationX = clockwise ? height - 1 - y : y;
                var destinationY = clockwise ? x : width - 1 - x;

                var source = (y * sourceStride) + (x * pixelBytes);
                var target = (destinationY * destinationStride) + (destinationX * pixelBytes);
                pixels.AsSpan(source, pixelBytes).CopyTo(destination.AsSpan(target, pixelBytes));
            }
        }

        return destination;
    }

    private static byte[] Rebuild(List<PngChunk> chunks, PngChunk header, int width, int height, byte[] body)
    {
        var newHeader = (byte[])header.Data.Clone();
        BinaryPrimitives.WriteInt32BigEndian(newHeader.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(newHeader.AsSpan(4), height);

        using var output = new MemoryStream();
        output.Write(Signature);

        var idatWritten = false;
        foreach (var chunk in chunks)
        {
            switch (chunk.Type)
            {
                case "IHDR":
                    WriteChunk(output, "IHDR", newHeader);
                    break;
                case "IDAT":
                    if (!idatWritten)
                    {
                        WriteChunk(output, "IDAT", body);
                        idatWritten = true;
                    }

                    break;
                case "pHYs":
                    WriteChunk(output, "pHYs", SwapPhysicalSize(chunk.Data));
                    break;
                default:
                    WriteChunk(output, chunk.Type, chunk.Data);
                    break;
            }
        }

        return output.ToArray();
    }

    private static byte[] SwapPhysicalSize(byte[] data)
    {
        if (data.Length < 9)
        {
            return data;
        }

        var swapped = (byte[])data.Clone();
        data.AsSpan(0, 4).CopyTo(swapped.AsSpan(4));
        data.AsSpan(4, 4).CopyTo(swapped.AsSpan(0));
        return swapped;
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        output.Write(length);

        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);

        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typeBytes, data));
        output.Write(crc);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var i = 0; i < 256; i++)
        {
            var value = (uint)i;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }

    private static uint Crc32(byte[] type, byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in type)
        {
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        foreach (var value in data)
        {
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }
}
