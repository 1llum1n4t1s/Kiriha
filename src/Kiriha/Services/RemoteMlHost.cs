using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LlmChamber.SuperResolution;

namespace Kiriha.Services;

/// <summary>GPU を貸す側が、アプリの他の部分から受け取る処理。</summary>
internal sealed class RemoteMlHostOptions
{
    /// <summary>この識別子の PC を許可済みか。</summary>
    public required Func<string, bool> IsAllowed { get; init; }

    /// <summary>相手の名前と番号を見せて、この PC の利用者に許可を求める。</summary>
    public required Func<string, string, CancellationToken, Task<bool>> ApproveAsync { get; init; }

    /// <summary>許可した PC を保存する。終わってから相手へ成功を伝える。</summary>
    public required Func<RemoteMlPeer, Task> PairedAsync { get; init; }

    /// <summary>この PC の演算の順番を取る。返した値を破棄すると次へ譲る。</summary>
    public required Func<CancellationToken, Task<IDisposable>> AcquireAsync { get; init; }

    /// <summary>元画像のファイルの中身・モデル・適用量・ノイズを除く強さから、できた PNG を返す。</summary>
    public required Func<byte[], string, int, MlDenoise, IProgress<SuperResolutionProgress>, CancellationToken, Task<byte[]>> ComputeAsync { get; init; }

    /// <summary>この PC で動画を変換する順番を取る。返した値を破棄すると次へ譲る。</summary>
    public required Func<CancellationToken, Task<IDisposable>> AcquireVideoAsync { get; init; }

    /// <summary>受け取った動画のパスと、頼まれた変換のしかたから、変換の内容を決める。足りないファイルがあれば取得し、その割合を知らせる。</summary>
    public required Func<string, VideoEnhanceOptions, IProgress<double>, CancellationToken, Task<VideoEnhancePlan>> PlanVideoAsync { get; init; }

    /// <summary>内容どおりに変換し、渡したパスへ保存する。元の動画を最後まで読めなかったと見られるときは true を返す。</summary>
    public required Func<VideoEnhancePlan, string, IProgress<VideoEnhanceProgress>, CancellationToken, Task<bool>> ConvertVideoAsync { get; init; }

    public int Port { get; init; } = RemoteMlProtocol.DefaultPort;

    /// <summary>この PC の中からの接続だけを受ける（テスト用。ファイアウォールの確認を出さない）。</summary>
    public bool LoopbackOnly { get; init; }
}

/// <summary>
/// 許可した PC から演算を受け付ける。受け取った画像と結果はメモリだけで扱い、ファイルへ書かない。
/// 動画はメモリに載らないので、終わるまで一時ファイルに置く。
/// </summary>
internal sealed partial class RemoteMlHost : IDisposable
{
    private const int MaxConnections = 16;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private const int MaxConnectionsPerAddress = 4;
    private static readonly TimeSpan PairingCooldown = TimeSpan.FromSeconds(30);

    /// <summary>操作を間違えてやり直す人を長く待たせないよう、最初の数回の中断だけ短くする。</summary>
    private static readonly TimeSpan ShortPairingCooldown = TimeSpan.FromSeconds(3);
    private const int ShortPairingCooldowns = 2;

    private static readonly TimeSpan SourceStartTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SourceTimeout = TimeSpan.FromMinutes(10);

    private readonly RemoteMlIdentity _identity;
    private readonly RemoteMlHostOptions _options;
    private readonly TcpListener _listener;
    private readonly Socket? _discovery;
    private readonly CancellationTokenSource _stopping = new();
    private readonly RemoteMlQueue _queue = new();
    private readonly ConcurrentDictionary<CancellationTokenSource, string> _active = new();
    private readonly Dictionary<IPAddress, int> _connectionsByAddress = [];
    private int _pairing;
    private long _pairingBlockedUntil;
    private int _pairingFailures;

    /// <summary>受け付けを始める。番号が使用中などで始められなければ例外を投げる。</summary>
    public RemoteMlHost(RemoteMlIdentity identity, RemoteMlHostOptions options)
    {
        _identity = identity;
        _options = options;
        _listener = Listen(options.Port, options.LoopbackOnly);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _discovery = OpenDiscovery(Port, options.LoopbackOnly);
        _ = AcceptAsync();
        if (_discovery is not null)
            _ = RemoteMlDiscovery.RespondAsync(_discovery, identity.Id, Environment.MachineName, Port, _stopping.Token);
    }

    public int Port { get; }

    private static TcpListener Listen(int port, bool loopbackOnly)
    {
        var dual = !loopbackOnly && Socket.OSSupportsIPv6;
        var listener = new TcpListener(loopbackOnly ? IPAddress.Loopback : dual ? IPAddress.IPv6Any : IPAddress.Any, port) { ExclusiveAddressUse = true };
        if (dual) listener.Server.DualMode = true;
        try
        {
            listener.Start();
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    private static Socket? OpenDiscovery(int port, bool loopbackOnly)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
        try
        {
            socket.Bind(new IPEndPoint(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port));
            return socket;
        }
        catch (SocketException ex)
        {
            Logger.Log($"PC 探しへの応答を始められませんでした: {ex.SocketErrorCode}", LogLevel.Warning);
            socket.Dispose();
            return null;
        }
    }

    /// <summary>許可を取り消した PC の実行中の処理を止める。</summary>
    public void Revoke(string id)
    {
        foreach (var (cancellation, owner) in _active)
        {
            if (owner != id) continue;
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptSocketAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                Logger.Log($"超解像の接続を受け付けられませんでした: {ex.SocketErrorCode}", LogLevel.Debug);
                try { await Task.Delay(100, _stopping.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            if (!TryAddConnection(socket, out var address))
            {
                socket.Dispose();
                continue;
            }

            _ = Task.Run(async () =>
            {
                try { await ServeAsync(socket).ConfigureAwait(false); }
                finally { RemoveConnection(address); }
            });
        }
    }

    /// <summary>許可していない 1 台が接続の枠を使い切らないよう、全体と相手ごとの両方で数を限る。</summary>
    private bool TryAddConnection(Socket socket, out IPAddress address)
    {
        address = IPAddress.None;
        try
        {
            if (socket.RemoteEndPoint is not IPEndPoint remote) return false;
            address = remote.Address;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return false;
        }

        lock (_connectionsByAddress)
        {
            var count = _connectionsByAddress.GetValueOrDefault(address);
            if (count >= MaxConnectionsPerAddress || _connectionsByAddress.Values.Sum() >= MaxConnections) return false;
            _connectionsByAddress[address] = count + 1;
            return true;
        }
    }

    private void RemoveConnection(IPAddress address)
    {
        lock (_connectionsByAddress)
        {
            if (--_connectionsByAddress[address] == 0) _connectionsByAddress.Remove(address);
        }
    }

    private async Task ServeAsync(Socket socket)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        try
        {
            socket.NoDelay = true;
            await using var stream = new SslStream(new NetworkStream(socket, ownsSocket: true));
            RemoteMlMessage request;
            RemoteMlChannel channel;
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token))
            {
                handshake.CancelAfter(HandshakeTimeout);
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = SslStreamCertificateContext.Create(_identity.Certificate, null, offline: true),
                    ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    AllowTlsResume = false,
                }, handshake.Token).ConfigureAwait(false);
                channel = new RemoteMlChannel(stream, RemoteMlIdentity.IdOf(stream.RemoteCertificate!));
                request = await channel.ReceiveAsync(handshake.Token).ConfigureAwait(false);
            }

            await using (channel)
            {
                channel.StartKeepAlive();
                _active[cancellation] = channel.PeerId;
                await RespondAsync(channel, request, cancellation).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or AuthenticationException
                                       or InvalidDataException or ObjectDisposedException or SocketException or TimeoutException)
        {
            Logger.Log($"超解像の接続が終わりました: {ex.Message}", LogLevel.Debug);
        }
        catch (Exception ex)
        {
            Logger.LogException("超解像の接続の処理に失敗しました", ex);
        }
        finally
        {
            _active.TryRemove(cancellation, out _);
            socket.Dispose();
        }
    }

    private async Task RespondAsync(RemoteMlChannel channel, RemoteMlMessage request, CancellationTokenSource cancellation)
    {
        if (request.Kind == "video"
                ? !RemoteMlProtocol.IsVideoVersionSupported(request.Version, request.Shrink)
                : request.Version != (request.Kind == "job" ? RemoteMlProtocol.ImageRequestVersion(request.Denoise) : RemoteMlProtocol.Version))
        {
            await SendErrorAsync(channel, RemoteMlError.Version, null, cancellation.Token).ConfigureAwait(false);
            return;
        }

        switch (request.Kind)
        {
            case "pair":
                await PairAsync(channel, RemoteMlProtocol.CleanName(request.Name), cancellation.Token).ConfigureAwait(false);
                break;
            case "job" or "video" when !_options.IsAllowed(channel.PeerId):
                await SendErrorAsync(channel, RemoteMlError.NotPaired, null, cancellation.Token).ConfigureAwait(false);
                break;
            case "job":
                await RunJobAsync(channel, request, cancellation).ConfigureAwait(false);
                break;
            case "video":
                await VideoEnhanceService.ServeAsync(() => RunVideoAsync(channel, request, cancellation), cancellation).ConfigureAwait(false);
                break;
            default:
                throw new InvalidDataException($"想定しない要求です: {request.Kind}");
        }
    }

    /// <summary>失敗を伝え、相手が読み終えて閉じるまで少し待つ（先に閉じると、届く前に消えることがある）。</summary>
    private static async Task SendErrorAsync(RemoteMlChannel channel, RemoteMlError error, string? detail, CancellationToken cancellationToken)
    {
        await channel.SendAsync(new RemoteMlMessage { Kind = "error", Error = error.ToString(), Detail = detail }, cancellationToken).ConfigureAwait(false);
        await WaitForCloseAsync(channel.ReceiveAsync(cancellationToken), seconds: 2).ConfigureAwait(false);
    }

    private static async Task WaitForCloseAsync(Task<RemoteMlMessage> next, int seconds = 15)
    {
        try
        {
            await next.WaitAsync(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or InvalidDataException)
        {
        }
    }

    private async Task PairAsync(RemoteMlChannel channel, string name, CancellationToken cancellationToken)
    {
        var acquired = Interlocked.CompareExchange(ref _pairing, 1, 0) == 0;
        if (!acquired || Environment.TickCount64 < Interlocked.Read(ref _pairingBlockedUntil))
        {
            if (acquired) Interlocked.Exchange(ref _pairing, 0);
            await SendErrorAsync(channel, RemoteMlError.Busy, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        var revealed = false;
        var refused = false;
        var paired = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RemoteMlProtocol.PairingTimeout);
            var nonce = RandomNumberGenerator.GetBytes(RemoteMlProtocol.NonceBytes);
            await channel.SendAsync(new RemoteMlMessage
            {
                Kind = "commit", Name = Environment.MachineName, Value = RemoteMlProtocol.Commit(nonce),
            }, limit.Token).ConfigureAwait(false);
            var answer = await channel.ReceiveAsync(limit.Token).ConfigureAwait(false);
            if (answer is not { Kind: "nonce", Value: { Length: RemoteMlProtocol.NonceBytes } clientNonce })
                throw new InvalidDataException("番号の確認に使う値が届きませんでした。");
            revealed = true;
            await channel.SendAsync(new RemoteMlMessage { Kind = "reveal", Value = nonce }, limit.Token).ConfigureAwait(false);

            var code = RemoteMlProtocol.PairingCode(_identity.Id, channel.PeerId, nonce, clientNonce);
            using var dialog = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            var confirmed = channel.ReceiveAsync(limit.Token);
            var approval = _options.ApproveAsync(name, code, dialog.Token);
            var next = confirmed;
            if (await Task.WhenAny(confirmed, approval).ConfigureAwait(false) == confirmed)
            {
                try
                {
                    if ((await confirmed.ConfigureAwait(false)).Kind != "confirm") throw new InvalidDataException("相手の確認が届きませんでした。");
                    next = channel.ReceiveAsync(limit.Token);
                    if (await Task.WhenAny(approval, next).ConfigureAwait(false) == next)
                    {
                        await next.ConfigureAwait(false);
                        throw new InvalidDataException("許可の前に想定しない通知を受信しました。");
                    }
                }
                catch
                {
                    await dialog.CancelAsync().ConfigureAwait(false);
                    throw;
                }
            }

            if (!await approval.ConfigureAwait(false))
            {
                refused = true;
                await channel.SendAsync(new RemoteMlMessage { Kind = "error", Error = nameof(RemoteMlError.Refused) }, cancellationToken).ConfigureAwait(false);
                await WaitForCloseAsync(next).ConfigureAwait(false);
                return;
            }

            if ((await confirmed.ConfigureAwait(false)).Kind != "confirm") throw new InvalidDataException("相手の確認が届きませんでした。");
            await _options.PairedAsync(new RemoteMlPeer { Id = channel.PeerId, Name = name }).ConfigureAwait(false);
            paired = true;
            await channel.SendAsync(new RemoteMlMessage { Kind = "paired" }, cancellationToken).ConfigureAwait(false);
            await WaitForCloseAsync(ReferenceEquals(next, confirmed) ? channel.ReceiveAsync(cancellationToken) : next).ConfigureAwait(false);
        }
        finally
        {
            if (paired)
            {
                _pairingFailures = 0;
            }
            else if (revealed)
            {
                var cooldown = !refused && ++_pairingFailures <= ShortPairingCooldowns ? ShortPairingCooldown : PairingCooldown;
                Interlocked.Exchange(ref _pairingBlockedUntil, Environment.TickCount64 + (long)cooldown.TotalMilliseconds);
            }

            Interlocked.Exchange(ref _pairing, 0);
        }
    }

    private async Task RunJobAsync(RemoteMlChannel channel, RemoteMlMessage request, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        if (request.Length <= 0 || request.Length > ImageDecodeService.MaxFileBytes) throw new InvalidDataException("元画像の大きさが不正です。");
        if (!request.Denoise.IsKnown()) throw new InvalidDataException("ノイズを除く強さが不正です。");
        var model = GalleryMlService.NormalizeModel(request.Model);
        var strength = Math.Clamp(request.Strength, 0, 100);
        using var awake = new SleepBlocker("Kiriha: ML upscaling");
        using var held = GalleryMlService.HoldProcessing();
        byte[] result;

        var next = channel.ReceiveAsync(token);
        var waiting = new RemoteMlLatestSender(channel, token);
        using (var place = _queue.Enter(position => waiting.Post(new RemoteMlMessage { Kind = "queued", Position = position })))
        {
            await WhileConnectedAsync(place.Turn, next, token).ConfigureAwait(false);
            var acquiring = _options.AcquireAsync(token);
            if (!acquiring.IsCompleted) place.HeadIsWaiting();
            using var slot = await AcquireWhileConnectedAsync(acquiring, next, cancellation).ConfigureAwait(false);
            place.HeadIsRunning();
            await waiting.CompleteAsync().ConfigureAwait(false);

            await channel.SendAsync(new RemoteMlMessage { Kind = "ready" }, token).ConfigureAwait(false);
            if ((await next.WaitAsync(SourceStartTimeout, token).ConfigureAwait(false)).Kind != "source") throw new InvalidDataException("元画像が届きませんでした。");
            using var buffer = new MemoryStream((int)request.Length);
            using (var receiving = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                receiving.CancelAfter(SourceTimeout);
                await channel.ReceiveDataAsync(buffer, request.Length, null, receiving.Token).ConfigureAwait(false);
            }

            next = channel.ReceiveAsync(token);
            _ = next.ContinueWith(_ =>
            {
                try { cancellation.Cancel(); }
                catch (ObjectDisposedException) { }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            var running = new RemoteMlLatestSender(channel, token);
            try
            {
                result = await _options.ComputeAsync(buffer.GetBuffer().Length == request.Length ? buffer.GetBuffer() : buffer.ToArray(),
                    model, strength, request.Denoise, new ImmediateProgress<SuperResolutionProgress>(value => running.Post(
                        value.Stage == SuperResolutionStage.DownloadingModel
                            ? new RemoteMlMessage { Kind = "download", Fraction = value.DownloadFraction }
                            : new RemoteMlMessage { Kind = "progress", Completed = value.CompletedTiles, Total = value.TotalTiles })),
                    token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogException($"別の PC から受けた超解像に失敗しました（モデル: {model}）", ex);
                await running.CompleteAsync().ConfigureAwait(false);
                await channel.SendAsync(new RemoteMlMessage
                {
                    Kind = "error", Error = nameof(RemoteMlError.Failed), Detail = ex.Message,
                }, token).ConfigureAwait(false);
                await WaitForCloseAsync(next).ConfigureAwait(false);
                return;
            }

            await running.CompleteAsync().ConfigureAwait(false);
        }

        await channel.SendAsync(new RemoteMlMessage { Kind = "result", Length = result.Length }, token).ConfigureAwait(false);
        await channel.SendDataAsync(result, null, token).ConfigureAwait(false);
        await WaitForCloseAsync(next).ConfigureAwait(false);
    }

    /// <summary>順番を待つ。先に相手が閉じたら待つのをやめる。</summary>
    private static async Task WhileConnectedAsync(Task work, Task<RemoteMlMessage> next, CancellationToken cancellationToken)
    {
        if (await Task.WhenAny(work, next).WaitAsync(cancellationToken).ConfigureAwait(false) == next)
        {
            await next.ConfigureAwait(false);
            throw new InvalidDataException("順番が来る前に想定しない通知を受信しました。");
        }

        await work.ConfigureAwait(false);
    }

    private static async Task<IDisposable> AcquireWhileConnectedAsync(Task<IDisposable> acquiring, Task<RemoteMlMessage> next,
        CancellationTokenSource cancellation)
    {
        try
        {
            await WhileConnectedAsync(acquiring, next, cancellation.Token).ConfigureAwait(false);
        }
        catch
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            _ = acquiring.ContinueWith(task =>
            {
                if (task.IsCompletedSuccessfully) task.Result.Dispose();
                else _ = task.Exception;
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            throw;
        }

        return await acquiring.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _listener.Dispose();
        _discovery?.Dispose();
    }
}

/// <summary>値を受け取ったスレッドでそのまま処理する。<see cref="Progress{T}"/> は別スレッドへ回すので順序が入れ替わる。</summary>
internal sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

/// <summary>複数の PC から届いた演算の順番待ち。届いた順に 1 件ずつ進め、待っている相手へ何番目かを知らせる。</summary>
internal sealed class RemoteMlQueue
{
    private readonly Lock _lock = new();
    private readonly List<Place> _places = [];
    private bool _headWaiting;

    public Place Enter(Action<int> onPosition)
    {
        var place = new Place(this, onPosition);
        lock (_lock)
        {
            _places.Add(place);
            Update();
        }

        return place;
    }

    private void Update()
    {
        for (var index = 0; index < _places.Count; index++)
        {
            if (index == 0) _places[0].Start();
            var position = index + (_headWaiting ? 1 : 0);
            if (position > 0) _places[index].Notify(position);
        }
    }

    private void SetHeadWaiting(Place place, bool waiting)
    {
        lock (_lock)
        {
            if (_places.Count == 0 || _places[0] != place || _headWaiting == waiting) return;
            _headWaiting = waiting;
            Update();
        }
    }

    private void Leave(Place place)
    {
        lock (_lock)
        {
            var index = _places.IndexOf(place);
            if (index < 0) return;
            _places.RemoveAt(index);
            if (index == 0) _headWaiting = false;
            Update();
        }
    }

    internal sealed class Place(RemoteMlQueue queue, Action<int> onPosition) : IDisposable
    {
        private readonly TaskCompletionSource _turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _position;

        /// <summary>先頭になると完了する。</summary>
        public Task Turn => _turn.Task;

        public void HeadIsWaiting() => queue.SetHeadWaiting(this, true);

        public void HeadIsRunning() => queue.SetHeadWaiting(this, false);

        internal void Start() => _turn.TrySetResult();

        internal void Notify(int position)
        {
            if (_position == position) return;
            _position = position;
            onPosition(position);
        }

        public void Dispose() => queue.Leave(this);
    }
}
