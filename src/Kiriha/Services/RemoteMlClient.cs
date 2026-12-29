using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Kiriha.Services;

/// <summary>超解像の演算を別の PC に任せる側。</summary>
internal static class RemoteMlClient
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DiscoveryDuration = TimeSpan.FromSeconds(1.5);

    /// <summary>同じネットワークの PC 探し。テストで実際のネットワークへ問い合わせないよう差し替えられる。</summary>
    internal static Func<CancellationToken, Task<IReadOnlyList<RemoteMlPeer>>> FindPeersAsync { get; set; }
        = token => RemoteMlDiscovery.FindAsync(DiscoveryDuration, token);

    /// <summary>登録した PC の住所が変わっていて、探し直して見つけたとき（識別子、新しい住所）。</summary>
    public static event Action<string, string>? AddressChanged;

    /// <summary>元画像のファイルの中身を送り、できた PNG を <paramref name="openOutput"/> の書き込み先へ受け取る。</summary>
    public static async Task UpscaleAsync(RemoteMlIdentity identity, RemoteMlPeer peer, byte[] source, string model, int strength,
        long maximumResultBytes, Func<Stream> openOutput, IProgress<GalleryMlProgress>? progress, CancellationToken cancellationToken,
        string? foundAddress = null)
    {
        void Report(GalleryMlPhase phase, double fraction = 0, int completed = 0, int total = 0)
            => progress?.Report(new GalleryMlProgress(phase, peer.Name, fraction, completed, total));

        Report(GalleryMlPhase.Connecting);
        await using var channel = await ConnectToPeerAsync(identity, peer, foundAddress, cancellationToken).ConfigureAwait(false);
        await TranslateAsync(peer.Name, async () =>
        {
            await channel.SendAsync(new RemoteMlMessage
            {
                Kind = "job", Version = RemoteMlProtocol.Version, Name = Environment.MachineName,
                Model = model, Strength = strength, Length = source.Length,
            }, cancellationToken).ConfigureAwait(false);

            var sent = false;
            while (true)
            {
                var message = await ReceiveAsync(channel, peer.Name, cancellationToken).ConfigureAwait(false);
                switch (message.Kind)
                {
                    case "queued":
                        Report(GalleryMlPhase.Queued, completed: message.Position);
                        break;
                    case "ready" when !sent:
                        sent = true;
                        await channel.SendAsync(new RemoteMlMessage { Kind = "source" }, cancellationToken).ConfigureAwait(false);
                        await channel.SendDataAsync(source, fraction => Report(GalleryMlPhase.Sending, fraction), cancellationToken).ConfigureAwait(false);
                        break;
                    case "download":
                        Report(GalleryMlPhase.Downloading, message.Fraction);
                        break;
                    case "progress":
                        Report(GalleryMlPhase.Processing, 1, message.Completed, message.Total);
                        break;
                    case "result" when sent:
                        if (message.Length <= 0 || message.Length > maximumResultBytes)
                            throw new InvalidDataException("できた画像の大きさが不正です。");
                        await using (var output = openOutput())
                        {
                            await channel.ReceiveDataAsync(output, message.Length,
                                fraction => Report(GalleryMlPhase.Receiving, fraction), cancellationToken).ConfigureAwait(false);
                            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                            // 閉じてから開き直すと、同期ソフトなどが読んでいて失敗することがある。書いたまま確定する。
                            if (output is FileStream file) file.Flush(flushToDisk: true);
                        }

                        return true;
                    default:
                        throw new InvalidDataException($"想定しない通知を受信しました: {message.Kind}");
                }
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 相手を登録する。両方の画面に同じ番号を出し、<paramref name="confirm"/>（こちらの利用者）と相手の利用者の
    /// 両方が許可したときだけ成功する。どちらか一方だけの確認では、間に入った PC を見抜けない。
    /// </summary>
    public static async Task<RemoteMlPeer> PairAsync(RemoteMlIdentity identity, string address,
        Func<string, string, CancellationToken, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        await using var channel = await ConnectAsync(identity, address, address, cancellationToken).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(RemoteMlProtocol.PairingTimeout);
        try
        {
            return await TranslateAsync(address, () => ExchangeAsync(channel, limit.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new RemoteMlException(RemoteMlError.Disconnected, address, inner: ex);
        }

        async Task<RemoteMlPeer> ExchangeAsync(RemoteMlChannel channel, CancellationToken cancellationToken)
        {
            await channel.SendAsync(new RemoteMlMessage
            {
                Kind = "pair", Version = RemoteMlProtocol.Version, Name = Environment.MachineName,
            }, cancellationToken).ConfigureAwait(false);
            var commit = Expect(await ReceiveAsync(channel, address, cancellationToken).ConfigureAwait(false), "commit");
            var name = RemoteMlProtocol.CleanName(commit.Name);
            var nonce = RandomNumberGenerator.GetBytes(RemoteMlProtocol.NonceBytes);
            await channel.SendAsync(new RemoteMlMessage { Kind = "nonce", Value = nonce }, cancellationToken).ConfigureAwait(false);
            var reveal = Expect(await ReceiveAsync(channel, name, cancellationToken).ConfigureAwait(false), "reveal");
            if (reveal.Value is not { Length: RemoteMlProtocol.NonceBytes } hostNonce || commit.Value is not { } commitment
                || !RemoteMlProtocol.Commit(hostNonce).AsSpan().SequenceEqual(commitment))
                throw new InvalidDataException("番号の確認に使う値が一致しません。");

            var code = RemoteMlProtocol.PairingCode(channel.PeerId, identity.Id, hostNonce, nonce);
            using var dialog = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var reply = ReceiveAsync(channel, name, cancellationToken);
            var decision = confirm(name, code, dialog.Token);
            if (await Task.WhenAny(reply, decision).ConfigureAwait(false) == reply)
            {
                // こちらの確認より先に届くのは、拒否・時間切れ・切断だけ。
                await dialog.CancelAsync().ConfigureAwait(false);
                await reply.ConfigureAwait(false);
                throw new InvalidDataException("確認の前に登録が完了しました。");
            }

            if (!await decision.ConfigureAwait(false)) throw new OperationCanceledException();
            await channel.SendAsync(new RemoteMlMessage { Kind = "confirm" }, cancellationToken).ConfigureAwait(false);
            Expect(await reply.ConfigureAwait(false), "paired");
            return new RemoteMlPeer { Id = channel.PeerId, Name = name, Address = address };
        }
    }

    private static RemoteMlMessage Expect(RemoteMlMessage message, string kind)
        => message.Kind == kind ? message : throw new InvalidDataException($"想定しない通知を受信しました: {message.Kind}");

    private static async Task<RemoteMlMessage> ReceiveAsync(RemoteMlChannel channel, string computer, CancellationToken cancellationToken)
    {
        var message = await channel.ReceiveAsync(cancellationToken).ConfigureAwait(false);
        if (message.Kind != "error") return message;
        var error = Enum.TryParse<RemoteMlError>(message.Error, out var parsed) && Enum.IsDefined(parsed)
                    && parsed != RemoteMlError.Unreachable ? parsed : RemoteMlError.Failed;
        throw new RemoteMlException(error, computer, RemoteMlProtocol.Clean(message.Detail ?? message.Error, 200));
    }

    /// <summary>通信の途中の失敗を、利用者に伝わる失敗へ置き換える。</summary>
    private static async Task<T> TranslateAsync<T>(string computer, Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            throw new RemoteMlException(RemoteMlError.Failed, computer, ex.Message, ex);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException { InnerException: SocketException or OperationCanceledException or ObjectDisposedException })
        {
            throw new RemoteMlException(RemoteMlError.Disconnected, computer, inner: ex);
        }
    }

    /// <summary>
    /// 登録した相手へつなぐ。登録した住所、前に見つけた住所の順に試し、どちらにも居なければ同じネットワークから
    /// 同じ識別子の PC を探す。
    /// </summary>
    private static async Task<RemoteMlChannel> ConnectToPeerAsync(RemoteMlIdentity identity, RemoteMlPeer peer, string? foundAddress,
        CancellationToken cancellationToken)
    {
        using var search = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var discovery = FindPeersAsync(search.Token);
        try
        {
            RemoteMlException failure;
            try
            {
                return await ConnectVerifiedAsync(peer.Address).ConfigureAwait(false);
            }
            catch (RemoteMlException ex)
            {
                failure = ex;
            }

            if (!string.IsNullOrEmpty(foundAddress) && foundAddress != peer.Address)
            {
                try
                {
                    return await ConnectVerifiedAsync(foundAddress).ConfigureAwait(false);
                }
                catch (RemoteMlException ex)
                {
                    // 相手が居なければ「届かない」と伝え、この PC での処理へ切り替えられるようにする。ほかは入力した住所の失敗のまま。
                    if (ex.Error == RemoteMlError.Unreachable) failure = ex;
                }
            }

            var found = (await discovery.ConfigureAwait(false)).FirstOrDefault(candidate => candidate.Id == peer.Id);
            if (found is null || found.Address == peer.Address || found.Address == foundAddress) throw failure;
            var channel = await ConnectVerifiedAsync(found.Address).ConfigureAwait(false);
            AddressChanged?.Invoke(peer.Id, found.Address);
            return channel;
        }
        finally
        {
            await search.CancelAsync().ConfigureAwait(false);
            _ = discovery.ContinueWith(task => task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        async Task<RemoteMlChannel> ConnectVerifiedAsync(string address)
        {
            var channel = await ConnectAsync(identity, address, peer.Name, cancellationToken).ConfigureAwait(false);
            if (channel.PeerId == peer.Id) return channel;
            // 画像を送る前に必ず確かめる。同じ住所を別の PC が使っていることがある。
            await channel.DisposeAsync().ConfigureAwait(false);
            throw new RemoteMlException(RemoteMlError.IdentityMismatch, peer.Name);
        }
    }

    private static async Task<RemoteMlChannel> ConnectAsync(RemoteMlIdentity identity, string address, string computer, CancellationToken cancellationToken)
    {
        var (host, port) = RemoteMlProtocol.ParseAddress(address);
        Socket? socket = null;
        SslStream? stream = null;
        try
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(ConnectTimeout);
                socket = await ConnectSocketAsync(host, port, timeout.Token).ConfigureAwait(false);
            }

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(HandshakeTimeout);
                stream = new SslStream(new NetworkStream(socket, ownsSocket: true));
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "Kiriha",
                    ClientCertificates = [identity.Certificate],
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => identity.Certificate,
                    // 認証局は使わない。証明書の識別子を、登録済みの値か両画面の番号で確かめる。
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    AllowTlsResume = false,
                }, timeout.Token).ConfigureAwait(false);
            }

            var channel = new RemoteMlChannel(stream, RemoteMlIdentity.IdOf(stream.RemoteCertificate!));
            channel.StartKeepAlive();
            return channel;
        }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException or OperationCanceledException
                                       or ArgumentException)
        {
            if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
            socket?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw new RemoteMlException(RemoteMlError.Unreachable, computer, inner: ex);
        }
    }

    /// <summary>名前から得た全ての住所へ同時につなぎ、最初に成功したものを使う。つながらない住所を待って時間を使い切らないため。</summary>
    private static async Task<Socket> ConnectSocketAsync(string host, int port, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        using var losers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var attempts = addresses.Select(address => TryAsync(address, losers.Token)).ToList();
        Exception? failure = null;
        while (attempts.Count > 0)
        {
            var finished = await Task.WhenAny(attempts).ConfigureAwait(false);
            attempts.Remove(finished);
            try
            {
                var socket = await finished.ConfigureAwait(false);
                foreach (var attempt in attempts)
                {
                    _ = attempt.ContinueWith(task =>
                    {
                        if (task.IsCompletedSuccessfully) task.Result.Dispose();
                        else _ = task.Exception;
                    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                }

                await losers.CancelAsync().ConfigureAwait(false);
                return socket;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                failure = ex;
            }
        }

        throw failure ?? new SocketException((int)SocketError.HostNotFound);

        async Task<Socket> TryAsync(IPAddress address, CancellationToken token)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), token).ConfigureAwait(false);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }
}
