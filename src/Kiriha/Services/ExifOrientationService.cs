namespace Kiriha.Services;

internal static class ExifOrientationService
{
    private static readonly string[] RotatableExtensions =
        [".jpg", ".jpeg", ".jpe", ".jfif", ".tif", ".tiff"];

    private const ushort OrientationTag = 0x0112;

    private const ushort TypeShort = 3;

    private static readonly int[] ClockwiseMap = [0, 6, 7, 8, 5, 2, 3, 4, 1];

    private static readonly int[] CounterClockwiseMap = [0, 8, 5, 6, 7, 4, 1, 2, 3];

    public static bool CanRotate(string extension)
        => Array.IndexOf(RotatableExtensions, extension) >= 0;

    public static int ReadOrientation(byte[] bytes)
        => TryLocate(bytes, out var location)
            || (TryFindWebpTiffHeader(bytes, out var tiffStart) && TryReadOrientationEntry(bytes, tiffStart, out location))
                ? location.Value
                : 1;

    private static bool TryFindWebpTiffHeader(byte[] bytes, out int tiffStart)
    {
        tiffStart = 0;
        if (bytes.Length < 12 || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8))
        {
            return false;
        }

        long position = 12;
        while (position + 8 <= bytes.Length)
        {
            var chunk = (int)position;
            var length = ReadUInt32(bytes, chunk + 4, bigEndian: false);
            if (position + 8 + length > bytes.Length)
            {
                return false;
            }

            if (bytes.AsSpan(chunk, 4).SequenceEqual("EXIF"u8))
            {
                tiffStart = chunk + 8;
                if (bytes.AsSpan(tiffStart, (int)length).StartsWith("Exif\0\0"u8))
                {
                    tiffStart += 6;
                }

                return true;
            }

            position += 8 + length + (length & 1);
        }

        return false;
    }

    public static bool TryRotate(string path, bool clockwise)
    {
        try
        {
            if (ImageDecodeService.TryReadAllBytes(path, ImageRotationService.FileSizeLimit) is not { } bytes)
            {
                return false;
            }

            if (TryLocate(bytes, out var location))
            {
                var next = Advance(location.Value, clockwise);
                WriteOrientationValue(bytes, location.ValueOffset, location.BigEndian, next);
                AtomicFile.WriteAllBytes(path, bytes);
                return true;
            }

            if (!HasExifSegment(bytes) && IsJpeg(bytes))
            {
                var next = Advance(1, clockwise);
                InsertOrientationApp1(path, bytes, next);
                return true;
            }

            Logger.Log($"Orientation タグが無いため無劣化回転できません: {path}", LogLevel.Warning);
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogException($"画像の回転に失敗しました: {path}", ex);
            return false;
        }
    }

    private static int Advance(int current, bool clockwise)
    {
        var value = current is >= 1 and <= 8 ? current : 1;
        return clockwise ? ClockwiseMap[value] : CounterClockwiseMap[value];
    }

    private static void WriteOrientationValue(byte[] bytes, int valueOffset, bool bigEndian, int value)
    {
        if (bigEndian)
        {
            bytes[valueOffset] = (byte)(value >> 8);
            bytes[valueOffset + 1] = (byte)value;
        }
        else
        {
            bytes[valueOffset] = (byte)value;
            bytes[valueOffset + 1] = (byte)(value >> 8);
        }
    }

    private static void InsertOrientationApp1(string path, byte[] bytes, int value)
    {
        var segment = new byte[]
        {
            0xFF, 0xE1, 0x00, 0x22,
            0x45, 0x78, 0x69, 0x66, 0x00, 0x00,
            0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00,
            0x01, 0x00,
            0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00,
            (byte)value, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
        };

        var output = new byte[bytes.Length + segment.Length];
        Buffer.BlockCopy(bytes, 0, output, 0, 2);
        Buffer.BlockCopy(segment, 0, output, 2, segment.Length);
        Buffer.BlockCopy(bytes, 2, output, 2 + segment.Length, bytes.Length - 2);

        AtomicFile.WriteAllBytes(path, output);
    }

    private readonly record struct OrientationLocation(int ValueOffset, bool BigEndian, int Value);

    private static bool IsJpeg(byte[] bytes)
        => bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8;

    private static bool IsTiff(byte[] bytes)
        => bytes.Length >= 8
           && ((bytes[0] == 0x49 && bytes[1] == 0x49) || (bytes[0] == 0x4D && bytes[1] == 0x4D));

    private static bool HasExifSegment(byte[] bytes)
        => TryFindTiffHeader(bytes, out _);

    private static bool TryLocate(byte[] bytes, out OrientationLocation location)
    {
        location = default;
        return TryFindTiffHeader(bytes, out var tiffStart) && TryReadOrientationEntry(bytes, tiffStart, out location);
    }

    private static bool TryFindTiffHeader(byte[] bytes, out int tiffStart)
    {
        tiffStart = 0;
        if (IsTiff(bytes))
        {
            return true;
        }

        if (!IsJpeg(bytes))
        {
            return false;
        }

        var pos = 2;
        while (pos + 4 <= bytes.Length)
        {
            if (bytes[pos] != 0xFF)
            {
                return false;
            }

            var marker = bytes[pos + 1];

            if (marker == 0xFF)
            {
                pos++;
                continue;
            }

            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD8)
            {
                pos += 2;
                continue;
            }

            if (marker is 0xDA or 0xD9)
            {
                return false;
            }

            var length = (bytes[pos + 2] << 8) | bytes[pos + 3];
            if (length < 2 || pos + 2 + length > bytes.Length)
            {
                return false;
            }

            if (marker == 0xE1 && length >= 8 + 6
                && bytes[pos + 4] == 0x45 && bytes[pos + 5] == 0x78 && bytes[pos + 6] == 0x69
                && bytes[pos + 7] == 0x66 && bytes[pos + 8] == 0x00 && bytes[pos + 9] == 0x00)
            {
                tiffStart = pos + 10;
                return tiffStart + 8 <= bytes.Length;
            }

            pos += 2 + length;
        }

        return false;
    }

    private static bool TryReadOrientationEntry(byte[] bytes, int tiffStart, out OrientationLocation location)
    {
        location = default;
        if (tiffStart + 8 > bytes.Length)
        {
            return false;
        }

        var bigEndian = bytes[tiffStart] == 0x4D && bytes[tiffStart + 1] == 0x4D;
        var littleEndian = bytes[tiffStart] == 0x49 && bytes[tiffStart + 1] == 0x49;
        if (!bigEndian && !littleEndian)
        {
            return false;
        }

        if (ReadUInt16(bytes, tiffStart + 2, bigEndian) != 42)
        {
            return false;
        }

        var ifdOffset = ReadUInt32(bytes, tiffStart + 4, bigEndian);
        if (ifdOffset > int.MaxValue)
        {
            return false;
        }

        var ifdStart = tiffStart + (int)ifdOffset;
        if (ifdStart < tiffStart || ifdStart + 2 > bytes.Length)
        {
            return false;
        }

        var count = ReadUInt16(bytes, ifdStart, bigEndian);
        if (ifdStart + 2 + count * 12 > bytes.Length)
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            var entry = ifdStart + 2 + (i * 12);
            if (ReadUInt16(bytes, entry, bigEndian) != OrientationTag)
            {
                continue;
            }

            if (ReadUInt16(bytes, entry + 2, bigEndian) != TypeShort)
            {
                return false;
            }

            var valueOffset = entry + 8;
            var value = ReadUInt16(bytes, valueOffset, bigEndian);
            location = new OrientationLocation(valueOffset, bigEndian, value is >= 1 and <= 8 ? value : 1);
            return true;
        }

        return false;
    }

    private static ushort ReadUInt16(byte[] bytes, int offset, bool bigEndian)
        => bigEndian
            ? (ushort)((bytes[offset] << 8) | bytes[offset + 1])
            : (ushort)((bytes[offset + 1] << 8) | bytes[offset]);

    private static uint ReadUInt32(byte[] bytes, int offset, bool bigEndian)
        => bigEndian
            ? ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3]
            : ((uint)bytes[offset + 3] << 24) | ((uint)bytes[offset + 2] << 16) | ((uint)bytes[offset + 1] << 8) | bytes[offset];
}
