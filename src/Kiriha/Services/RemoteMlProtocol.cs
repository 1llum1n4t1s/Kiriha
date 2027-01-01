using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiriha.Services;

public sealed class RemoteMlPeer
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Address { get; set; } = "";
}

internal enum RemoteMlError
{
    Unreachable,
    Disconnected,
    NotPaired,
    IdentityMismatch,
    Version,
    Refused,
    Busy,
    Failed,
}

internal sealed class RemoteMlException(RemoteMlError error, string computer, string? detail = null, Exception? inner = null)
    : Exception(LocalizationService.Text($"Text.MlRemote.{error}", computer, detail), inner)
{
    public RemoteMlError Error { get; } = error;
}

internal sealed class RemoteMlMessage
{
    public string Kind { get; set; } = "";
    public int Version { get; set; }
    public string? Name { get; set; }
    public string? Id { get; set; }
    public int Port { get; set; }
    public string? Model { get; set; }
    public int Strength { get; set; }
    public long Length { get; set; }
    public int Position { get; set; }
    public double Fraction { get; set; }
    public int Completed { get; set; }
    public int Total { get; set; }
    public string? Error { get; set; }
    public string? Detail { get; set; }
    public byte[]? Value { get; set; }

    public int Shrink { get; set; }

    public MlDenoise Denoise { get; set; }

    public bool Mp4 { get; set; }

    public VideoEnhanceSummary? Video { get; set; }

    public double? Remaining { get; set; }

    public bool OnCpu { get; set; }

    public bool LowSpace { get; set; }

    public bool Incomplete { get; set; }

    public string? Reason { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(RemoteMlMessage))]
internal sealed partial class RemoteMlJsonContext : JsonSerializerContext;

internal static class RemoteMlProtocol
{
    public const int Version = 1;

    public const int VideoVersion = 2;

    public const int VideoShrinkVersion = 3;

    public const int VideoMp4Version = 4;

    public const int VideoTripleVersion = 5;

    public const int DenoiseVersion = 6;

    public static int ImageRequestVersion(MlDenoise denoise) => denoise == MlDenoise.None ? Version : DenoiseVersion;

    public static int VideoRequestVersion(VideoEnhanceOptions options)
        => options.Denoise != MlDenoise.None ? DenoiseVersion
            : options.Shrink == VideoEnhanceService.SmallShrinkSize ? VideoTripleVersion
            : options.Mp4 ? VideoMp4Version
            : options.Shrink == 0 ? VideoVersion : VideoShrinkVersion;

    public static bool IsVideoVersionSupported(int version, int shrink)
        => version == DenoiseVersion || (shrink == VideoEnhanceService.SmallShrinkSize ? version == VideoTripleVersion : version is VideoVersion or VideoShrinkVersion or VideoMp4Version);

    public const int DefaultPort = 47623;

    public const int NonceBytes = 32;

    public static readonly TimeSpan PairingTimeout = TimeSpan.FromMinutes(2);

    public static bool IsDisconnect(Exception ex)
        => ex is EndOfStreamException
            or IOException { InnerException: System.Net.Sockets.SocketException or OperationCanceledException or ObjectDisposedException };

    public static byte[] Commit(byte[] nonce) => SHA256.HashData(nonce);

    public static string PairingCode(string hostId, string clientId, byte[] hostNonce, byte[] clientNonce)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes($"Kiriha.RemoteMl.Pair.1|{hostId}|{clientId}|"));
        hash.AppendData(hostNonce);
        hash.AppendData(clientNonce);
        var number = BinaryPrimitives.ReadUInt32BigEndian(hash.GetHashAndReset()) % 1_000_000;
        var digits = number.ToString("D6", CultureInfo.InvariantCulture);
        return $"{digits[..3]} {digits[3..]}";
    }

    public static string CleanName(string? name) => Clean(name, 64) is { Length: > 0 } cleaned ? cleaned : "PC";

    public static string Clean(string? text, int maximumLength)
    {
        var builder = new StringBuilder();
        foreach (var c in text ?? "")
        {
            if (builder.Length >= maximumLength) break;
            if (char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.Surrogate) continue;
            builder.Append(c);
        }

        return builder.ToString().Trim();
    }

    public static (string Host, int Port) ParseAddress(string address)
    {
        address = address.Trim();
        if (!address.StartsWith('[') && System.Net.IPAddress.TryParse(address, out _)) return (address, DefaultPort);
        var colon = address.LastIndexOf(':');
        return colon > 0 && int.TryParse(address.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
               && port is > 0 and <= ushort.MaxValue
            ? (address[..colon].Trim('[', ']'), port)
            : (address, DefaultPort);
    }
}

internal sealed class RemoteMlChannel(SslStream stream, string peerId) : IAsyncDisposable
{
    private const byte ControlFrame = 1;
    private const byte DataFrame = 2;
    private const int HeaderBytes = 5;
    private const int MaxControlBytes = 64 * 1024;
    internal const int DataChunkBytes = 256 * 1024;
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    private readonly byte[] _header = new byte[HeaderBytes];

    public string PeerId { get; } = peerId;

    public void StartKeepAlive() => _ = KeepAliveAsync();

    private async Task KeepAliveAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(KeepAliveInterval);
            while (await timer.WaitForNextTickAsync(_closed.Token).ConfigureAwait(false))
                await SendAsync(new RemoteMlMessage { Kind = "ping" }, _closed.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    public Task SendAsync(RemoteMlMessage message, CancellationToken cancellationToken)
        => WriteFrameAsync(ControlFrame,
            JsonSerializer.SerializeToUtf8Bytes(message, RemoteMlJsonContext.Default.RemoteMlMessage), cancellationToken);

    public async Task SendDataAsync(ReadOnlyMemory<byte> data, Action<double>? progress, CancellationToken cancellationToken)
    {
        var percent = -1;
        for (var offset = 0; offset < data.Length;)
        {
            var count = Math.Min(DataChunkBytes, data.Length - offset);
            await WriteFrameAsync(DataFrame, data.Slice(offset, count), cancellationToken).ConfigureAwait(false);
            offset += count;
            ReportPercent(progress, offset, data.Length, ref percent);
        }
    }

    public async Task SendDataAsync(Stream source, long length, Action<double>? progress, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(DataChunkBytes);
        try
        {
            var percent = -1;
            for (long sent = 0; sent < length;)
            {
                var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(DataChunkBytes, length - sent)), cancellationToken).ConfigureAwait(false);
                if (count == 0) throw new IOException("送っている間にファイルが短くなりました。");
                await WriteFrameAsync(DataFrame, buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                sent += count;
                ReportPercent(progress, sent, length, ref percent);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[DataChunkBytes];
        while (true)
        {
            var (_, length) = await ReadHeaderAsync(cancellationToken).ConfigureAwait(false);
            await ReadExactlyAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task WriteFrameAsync(byte type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var frame = ArrayPool<byte>.Shared.Rent(HeaderBytes + payload.Length);
        try
        {
            frame[0] = type;
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), payload.Length);
            payload.CopyTo(frame.AsMemory(HeaderBytes));
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await WithTimeoutAsync(async token =>
                {
                    await stream.WriteAsync(frame.AsMemory(0, HeaderBytes + payload.Length), token).ConfigureAwait(false);
                    return true;
                }, WriteTimeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    public async Task<RemoteMlMessage> ReceiveAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var (type, length) = await ReadHeaderAsync(cancellationToken).ConfigureAwait(false);
            if (type != ControlFrame) throw new InvalidDataException("想定しないデータを受信しました。");
            var message = await ReadControlAsync(length, cancellationToken).ConfigureAwait(false);
            if (message.Kind != "ping") return message;
        }
    }

    public async Task ReceiveDataAsync(Stream destination, long length, Action<double>? progress, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(DataChunkBytes);
        try
        {
            var percent = -1;
            for (long received = 0; received < length;)
            {
                var (type, count) = await ReadHeaderAsync(cancellationToken).ConfigureAwait(false);
                if (type == ControlFrame)
                {
                    var message = await ReadControlAsync(count, cancellationToken).ConfigureAwait(false);
                    if (message.Kind == "ping") continue;
                    throw new InvalidDataException("データの途中で想定しない通知を受信しました。");
                }

                if (count == 0 || count > length - received) throw new InvalidDataException("予告と異なる長さのデータを受信しました。");
                await ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                received += count;
                ReportPercent(progress, received, length, ref percent);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ReportPercent(Action<double>? progress, long done, long total, ref int last)
    {
        var percent = (int)(done * 100 / total);
        if (progress is null || percent == last) return;
        last = percent;
        progress((double)done / total);
    }

    private async Task<(byte Type, int Length)> ReadHeaderAsync(CancellationToken cancellationToken)
    {
        await ReadExactlyAsync(_header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(1));
        var maximum = _header[0] switch { ControlFrame => MaxControlBytes, DataFrame => DataChunkBytes, _ => -1 };
        if (length < 0 || length > maximum) throw new InvalidDataException("通信の形式が不正です。");
        return (_header[0], length);
    }

    private async Task<RemoteMlMessage> ReadControlAsync(int length, CancellationToken cancellationToken)
    {
        var payload = new byte[length];
        await ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize(payload, RemoteMlJsonContext.Default.RemoteMlMessage)
                   ?? throw new InvalidDataException("通信の内容が空です。");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("通信の内容を読み取れません。", ex);
        }
    }

    private Task ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        => WithTimeoutAsync(async token =>
        {
            await stream.ReadExactlyAsync(buffer, token).ConfigureAwait(false);
            return true;
        }, IdleTimeout, cancellationToken);

    private async Task<T> WithTimeoutAsync<T>(Func<CancellationToken, Task<T>> operation, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        linked.CancelAfter(timeout);
        try
        {
            return await operation(linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("相手からの応答がありません。", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closed.CancelAsync().ConfigureAwait(false);
        await stream.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class RemoteMlLatestSender
{
    private readonly System.Threading.Channels.Channel<RemoteMlMessage> _messages =
        System.Threading.Channels.Channel.CreateBounded<RemoteMlMessage>(
            new System.Threading.Channels.BoundedChannelOptions(1)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
            });

    private readonly Task _loop;

    public RemoteMlLatestSender(RemoteMlChannel channel, CancellationToken cancellationToken)
        => _loop = SendAsync(channel, cancellationToken);

    public void Post(RemoteMlMessage message) => _messages.Writer.TryWrite(message);

    public Task CompleteAsync()
    {
        _messages.Writer.TryComplete();
        return _loop;
    }

    private async Task SendAsync(RemoteMlChannel channel, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in _messages.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                await channel.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }
}
