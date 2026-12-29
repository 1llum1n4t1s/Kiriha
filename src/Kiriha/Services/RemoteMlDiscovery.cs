using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace Kiriha.Services;

/// <summary>同じネットワークで GPU を貸している Kiriha を探す。見つけた情報は候補に過ぎず、本人確認は接続時の TLS で行う。</summary>
internal static class RemoteMlDiscovery
{
    private const string Probe = "kiriha-ml-probe";
    private const string Here = "kiriha-ml-here";

    public static async Task<IReadOnlyList<RemoteMlPeer>> FindAsync(TimeSpan duration, CancellationToken cancellationToken,
        IPEndPoint? target = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(duration);
        var destination = target ?? new IPEndPoint(IPAddress.Broadcast, RemoteMlProtocol.DefaultPort);
        var sources = target is null ? LocalAddresses() : [IPAddress.Any];
        var results = await Task.WhenAll(sources.Select(source => QueryAsync(source, destination, timeout.Token))).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return results.SelectMany(found => found).DistinctBy(peer => peer.Id).OrderBy(peer => peer.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>宛先が全体のブロードキャストは 1 つの接続にしか流れないため、使用中の接続ごとに送る。</summary>
    private static List<IPAddress> LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(network => network.OperationalStatus == OperationalStatus.Up
                                  && network.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(network => network.GetIPProperties().UnicastAddresses)
                .Select(address => address.Address)
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
                .ToList();
        }
        catch (NetworkInformationException ex)
        {
            // 探せないだけなので、見つからなかったものとして扱い、この PC での処理や名前の入力へ進ませる。
            Logger.Log($"ネットワークの一覧を取得できませんでした: {ex.Message}", LogLevel.Warning);
            return [];
        }
    }

    private static async Task<List<RemoteMlPeer>> QueryAsync(IPAddress source, IPEndPoint destination, CancellationToken cancellationToken)
    {
        var found = new List<RemoteMlPeer>();
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
            socket.Bind(new IPEndPoint(source, 0));
            await socket.SendToAsync(Serialize(new RemoteMlMessage { Kind = Probe, Version = RemoteMlProtocol.Version }),
                destination, cancellationToken).ConfigureAwait(false);
            var buffer = new byte[2048];
            while (true)
            {
                var received = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), cancellationToken).ConfigureAwait(false);
                if (Parse(buffer.AsSpan(0, received.ReceivedBytes)) is not { Kind: Here, Id.Length: 64, Port: > 0 and <= ushort.MaxValue } reply) continue;
                var address = ((IPEndPoint)received.RemoteEndPoint).Address.ToString();
                found.Add(new RemoteMlPeer
                {
                    Id = reply.Id,
                    Name = RemoteMlProtocol.CleanName(reply.Name),
                    Address = reply.Port == RemoteMlProtocol.DefaultPort ? address : $"{address}:{reply.Port}",
                });
            }
        }
        catch (OperationCanceledException)
        {
            // 探す時間が終わった。
        }
        catch (SocketException ex)
        {
            Logger.Log($"超解像を任せる PC を探せない接続がありました: {source} ({ex.SocketErrorCode})", LogLevel.Debug);
        }

        return found;
    }

    /// <summary>問い合わせに答え続ける。受け付けをやめる（ソケットを閉じる）と終わる。</summary>
    public static async Task RespondAsync(Socket socket, string id, string name, int port, CancellationToken cancellationToken)
    {
        var reply = Serialize(new RemoteMlMessage { Kind = Here, Version = RemoteMlProtocol.Version, Id = id, Name = name, Port = port });
        var buffer = new byte[2048];
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var received = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), cancellationToken).ConfigureAwait(false);
                if (Parse(buffer.AsSpan(0, received.ReceivedBytes)) is { Kind: Probe })
                    await socket.SendToAsync(reply, received.RemoteEndPoint, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // 返事の宛先が既に閉じている場合など。1 件の失敗で受け付けを止めない。
                Logger.Log($"PC 探しの問い合わせに答えられませんでした: {ex.SocketErrorCode}", LogLevel.Debug);
                try { await Task.Delay(100, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private static byte[] Serialize(RemoteMlMessage message)
        => JsonSerializer.SerializeToUtf8Bytes(message, RemoteMlJsonContext.Default.RemoteMlMessage);

    private static RemoteMlMessage? Parse(ReadOnlySpan<byte> data)
    {
        try { return JsonSerializer.Deserialize(data, RemoteMlJsonContext.Default.RemoteMlMessage); }
        catch (JsonException) { return null; }
    }
}
