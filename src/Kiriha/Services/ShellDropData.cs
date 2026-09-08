using System.Buffers.Binary;
using Avalonia.Input;

namespace Kiriha.Services;

/// <summary>パスを持たない Shell 項目を、ドロップ後も有効な絶対 PIDL として取り出す。</summary>
internal static class ShellDropData
{
    private static readonly DataFormat<byte[]> IdListFormat =
        DataFormat.CreateBytesPlatformFormat("Shell IDList Array");

    public static IReadOnlyList<byte[]> Read(IDataTransfer transfer)
    {
        try
        {
            return Parse(transfer.TryGetValue(IdListFormat) ?? []);
        }
        catch
        {
            // 外部プロセスの提供する任意形式は、取得不能なら拒否する。
            return [];
        }
    }

    internal static IReadOnlyList<byte[]> Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || data.Length > 16 * 1024 * 1024)
            return [];
        var count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count is 0 or > 4096 || 8L + count * 4L > data.Length)
            return [];
        var headerLength = 8 + (int)count * 4;
        var parent = ReadPidl(data, 4, headerLength);
        if (parent.IsEmpty)
            return [];

        var result = new List<byte[]>((int)count);
        var remainingBytes = 16 * 1024 * 1024;
        for (var i = 0; i < count; i++)
        {
            var child = ReadPidl(data, 8 + i * 4, headerLength);
            if (child.Length <= 2)
                return [];
            var combinedLength = parent.Length - 2 + child.Length;
            if (combinedLength > remainingBytes)
                return [];
            remainingBytes -= combinedLength;
            var absolute = new byte[combinedLength];
            parent[..^2].CopyTo(absolute);
            child.CopyTo(absolute.AsSpan(parent.Length - 2));
            result.Add(absolute);
        }
        return result;
    }

    private static ReadOnlySpan<byte> ReadPidl(ReadOnlySpan<byte> data, int offsetIndex, int headerLength)
    {
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(data[offsetIndex..]);
        if (offset < headerLength || offset > data.Length - 2)
            return [];
        var start = (int)offset;
        var cursor = start;
        while (cursor <= data.Length - 2)
        {
            var length = BinaryPrimitives.ReadUInt16LittleEndian(data[cursor..]);
            if (length == 0)
                return data.Slice(start, cursor + 2 - start);
            if (length < 2 || length > data.Length - cursor)
                return [];
            cursor += length;
        }
        return [];
    }
}
