using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LlmChamber.SuperResolution;

namespace Kiriha.Services;

internal sealed class RemoteMlHostOptions
{
    public required Func<string, bool> IsAllowed { get; init; }

    public required Func<string, string, CancellationToken, Task<bool>> ApproveAsync { get; init; }

    public required Func<RemoteMlPeer, Task> PairedAsync { get; init; }

    public required Func<CancellationToken, Task<IDisposable>> AcquireAsync { get; init; }

    public required Func<byte[], string, int, MlDenoise, IProgress<SuperResolutionProgress>, CancellationToken, Task<byte[]>> ComputeAsync { get; init; }

    public required Func<CancellationToken, Task<IDisposable>> AcquireVideoAsync { get; init; }

    public required Func<string, VideoEnhanceOptions, IProgress<double>, CancellationToken, Task<VideoEnhancePlan>> PlanVideoAsync { get; init; }

    public required Func<VideoEnhancePlan, string, IProgress<VideoEnhanceProgress>, CancellationToken, Task<bool>> ConvertVideoAsync { get; init; }

    public int Port { get; init; } = RemoteMlProtocol.DefaultPort;

    public bool LoopbackOnly { get; init; }
}

internal sealed partial class RemoteMlHost : IDisposable
{
    private const int MaxConnections = 16;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private const int MaxConnectionsPerAddress = 4;
    private static readonly TimeSpan PairingCooldown = TimeSpan.FromSeconds(30);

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

    internal static async Task<RemoteMlHost> StartAsync(Func<RemoteMlHost> create, Func<bool> isWanted, int attempts, TimeSpan delay)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await Task.Run(create);
            }
            catch (SocketException ex) when (attempt < attempts && isWanted()
                && ex.SocketErrorCode is (SocketError.AddressAlreadyInUse or SocketError.AccessDenied))
            {
                await Task.Delay(delay);
            }
        }
    }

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

internal sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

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
