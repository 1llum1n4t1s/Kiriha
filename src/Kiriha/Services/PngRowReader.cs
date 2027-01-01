using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Kiriha.Services;

internal sealed class PngRowReader : IDisposable
{
    private const int SignatureBytes = 8;
    private const int IhdrDataBytes = 13;
    private const int ChunkOverheadBytes = 12;

    private readonly ZLibStream _inflate;
    private readonly int _channels;
    private byte[] _row;
    private byte[] _previous;

    private PngRowReader(Stream imageData, int width, int channels)
    {
        _inflate = new ZLibStream(imageData, CompressionMode.Decompress);
        _channels = channels;
        _row = new byte[checked(width * channels)];
        _previous = new byte[_row.Length];
    }

    public static bool SupportsFormat(ReadOnlySpan<byte> header)
        => header.Length >= 29 && header[24] == 8 && header[25] is 2 or 6
           && header[26] == 0 && header[27] == 0 && header[28] == 0;

    public static PngRowReader? TryOpen(Stream png, ReadOnlySpan<byte> header)
    {
        if (!SupportsFormat(header)) return null;
        var width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
        png.Position = SignatureBytes + ChunkOverheadBytes + IhdrDataBytes;
        Span<byte> chunk = stackalloc byte[8];
        while (true)
        {
            png.ReadExactly(chunk);
            var length = BinaryPrimitives.ReadUInt32BigEndian(chunk);
            var type = chunk[4..];
            if (type.SequenceEqual("IDAT"u8))
                return new PngRowReader(new ImageDataStream(png, length), width, header[25] == 6 ? 4 : 3);
            if (type.SequenceEqual("tRNS"u8) || type.SequenceEqual("IEND"u8)) return null;
            png.Seek(length + 4L, SeekOrigin.Current);
        }
    }

    public void ReadPremultipliedBgra(Span<uint> destination)
    {
        var filter = _inflate.ReadByte();
        _inflate.ReadExactly(_row);
        Unfilter(filter, _row, _previous, _channels);
        if (_channels == 4)
        {
            var source = MemoryMarshal.Cast<byte, uint>(_row);
            for (var x = 0; x < destination.Length; x++) destination[x] = ToPremultipliedBgra(source[x]);
        }
        else
        {
            for (int x = 0, i = 0; x < destination.Length; x++, i += 3)
                destination[x] = 0xFF000000u | ((uint)_row[i] << 16) | ((uint)_row[i + 1] << 8) | _row[i + 2];
        }

        (_row, _previous) = (_previous, _row);
    }

    public void Dispose() => _inflate.Dispose();

    private static uint ToPremultipliedBgra(uint rgba)
    {
        var alpha = rgba >> 24;
        var red = rgba & 255;
        var green = (rgba >> 8) & 255;
        var blue = (rgba >> 16) & 255;
        if (alpha != 255)
        {
            red = ((red * alpha) + 127) / 255;
            green = ((green * alpha) + 127) / 255;
            blue = ((blue * alpha) + 127) / 255;
        }

        return (alpha << 24) | (red << 16) | (green << 8) | blue;
    }

    internal static void Unfilter(int filter, Span<byte> row, ReadOnlySpan<byte> previous, int channels)
    {
        switch (filter)
        {
            case 0:
                break;
            case 1:
                for (var i = channels; i < row.Length; i++) row[i] += row[i - channels];
                break;
            case 2:
                AddRows(row, previous);
                break;
            case 3:
                for (var i = 0; i < row.Length; i++)
                    row[i] += (byte)(((i < channels ? 0 : row[i - channels]) + previous[i]) >> 1);
                break;
            case 4:
                UnfilterPaeth(row, previous, channels);
                break;
            default:
                throw new InvalidDataException("PNG の行フィルターが不正です。");
        }
    }

    private static void AddRows(Span<byte> row, ReadOnlySpan<byte> previous)
    {
        var i = 0;
        for (; i <= row.Length - Vector256<byte>.Count; i += Vector256<byte>.Count)
            (Vector256.Create<byte>(row[i..]) + Vector256.Create(previous[i..])).CopyTo(row[i..]);
        for (; i < row.Length; i++) row[i] += previous[i];
    }

    private static void UnfilterPaeth(Span<byte> row, ReadOnlySpan<byte> previous, int channels)
    {
        for (var i = 0; i < channels; i++) row[i] += previous[i];
        if (channels != 4)
        {
            for (var i = channels; i < row.Length; i++)
                row[i] += Paeth(row[i - channels], previous[i], previous[i - channels]);
            return;
        }

        var pixels = MemoryMarshal.Cast<byte, uint>(row);
        var above = MemoryMarshal.Cast<byte, uint>(previous);
        var left = Widen(pixels[0]);
        var upperLeft = Widen(above[0]);
        for (var x = 1; x < pixels.Length; x++)
        {
            var up = Widen(above[x]);
            var toLeft = Vector128.Abs(up - upperLeft);
            var toUp = Vector128.Abs(left - upperLeft);
            var toUpperLeft = Vector128.Abs(left + up - upperLeft - upperLeft);
            var useLeft = Vector128.LessThanOrEqual(toLeft, Vector128.Min(toUp, toUpperLeft));
            var useUp = Vector128.LessThanOrEqual(toUp, toUpperLeft);
            var predicted = Vector128.ConditionalSelect(useLeft, left, Vector128.ConditionalSelect(useUp, up, upperLeft));
            left = (Widen(pixels[x]) + predicted) & Vector128.Create((short)255);
            pixels[x] = Vector128.Narrow(left.AsUInt16(), left.AsUInt16()).AsUInt32().ToScalar();
            upperLeft = up;
        }
    }

    private static Vector128<short> Widen(uint pixel)
        => Vector128.WidenLower(Vector128.CreateScalarUnsafe(pixel).AsByte()).AsInt16();

    private static byte Paeth(int left, int up, int upperLeft)
    {
        var toLeft = Math.Abs(up - upperLeft);
        var toUp = Math.Abs(left - upperLeft);
        var toUpperLeft = Math.Abs(left + up - (2 * upperLeft));
        if (toLeft <= toUp && toLeft <= toUpperLeft) return (byte)left;
        return (byte)(toUp <= toUpperLeft ? up : upperLeft);
    }

    private sealed class ImageDataStream(Stream png, long remaining) : Stream
    {
        private long _remaining = remaining;

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            Span<byte> next = stackalloc byte[12];
            while (_remaining == 0)
            {
                png.ReadExactly(next);
                if (!next[8..].SequenceEqual("IDAT"u8))
                {
                    _remaining = -1;
                    break;
                }

                _remaining = BinaryPrimitives.ReadUInt32BigEndian(next[4..]);
            }

            if (_remaining < 0) return 0;
            var read = png.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
            if (read == 0) throw new EndOfStreamException();
            _remaining -= read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
