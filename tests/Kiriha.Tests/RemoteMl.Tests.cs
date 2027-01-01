using System.Net.Sockets;
using System.Security.Cryptography;
using Kiriha.Services;
using LlmChamber.SuperResolution;
using SkiaSharp;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class RemoteMlTests : IDisposable
{
    private static readonly TimeSpan Limit = TestWait.Limit;
    private readonly TempDirectory _directory = new("remote-ml");
    private readonly RemoteMlIdentity _host;
    private readonly RemoteMlIdentity _client;
    private readonly Func<CancellationToken, Task<IReadOnlyList<RemoteMlPeer>>> _find = RemoteMlClient.FindPeersAsync;

    public RemoteMlTests()
    {
        _host = RemoteMlIdentity.LoadOrCreate(_directory.Combine("host"));
        _client = RemoteMlIdentity.LoadOrCreate(_directory.Combine("client"));
        RemoteMlClient.FindPeersAsync = _ => Task.FromResult<IReadOnlyList<RemoteMlPeer>>([]);
    }

    public void Dispose()
    {
        RemoteMlClient.FindPeersAsync = _find;
        _host.Dispose();
        _client.Dispose();
        _directory.Dispose();
    }

    private delegate Task<bool> ConvertVideo(VideoEnhancePlan plan, string output, IProgress<VideoEnhanceProgress> progress, CancellationToken token);

    private delegate Task<byte[]> Compute(byte[] source, string model, int strength, MlDenoise denoise,
        IProgress<SuperResolutionProgress> progress, CancellationToken token);

    private RemoteMlHost StartHost(Compute? compute = null, Func<string, bool>? isAllowed = null,
        Func<string, string, CancellationToken, Task<bool>>? approve = null, Action<RemoteMlPeer>? paired = null,
        Func<CancellationToken, Task<IDisposable>>? acquire = null,
        Func<string, VideoEnhanceOptions, CancellationToken, Task<VideoEnhancePlan>>? planVideo = null, ConvertVideo? convertVideo = null)
        => new(_host, new RemoteMlHostOptions
        {
            Port = 0,
            LoopbackOnly = true,
            IsAllowed = isAllowed ?? (id => id == _client.Id),
            ApproveAsync = approve ?? ((_, _, _) => Task.FromResult(true)),
            PairedAsync = peer =>
            {
                paired?.Invoke(peer);
                return Task.CompletedTask;
            },
            AcquireAsync = acquire ?? (_ => Task.FromResult<IDisposable>(new Slot(() => { }))),
            ComputeAsync = (source, model, strength, denoise, progress, token)
                => compute?.Invoke(source, model, strength, denoise, progress, token) ?? Task.FromResult<byte[]>([1]),
            AcquireVideoAsync = acquire ?? (_ => Task.FromResult<IDisposable>(new Slot(() => { }))),
            PlanVideoAsync = async (path, options, _, token)
                => (planVideo is null ? PlanOf(path, options.Anime) : await planVideo(path, options, token)) with { Mp4 = options.Mp4, Denoise = options.Denoise },
            ConvertVideoAsync = (plan, output, progress, token) => convertVideo?.Invoke(plan, output, progress, token) ?? Task.FromResult(false),
        });

    private RemoteMlPeer PeerOf(RemoteMlHost host, string? id = null)
        => new() { Id = id ?? _host.Id, Name = "GPU-PC", Address = $"127.0.0.1:{host.Port}" };

    private Task UpscaleAsync(RemoteMlPeer peer, byte[] source, Stream output, Action<GalleryMlProgress>? progress = null,
        CancellationToken token = default)
        => RemoteMlClient.UpscaleAsync(_client, peer, source, "RealHatGan", 70, 10_000_000, () => output,
            new ImmediateProgress<GalleryMlProgress>(value => progress?.Invoke(value)), token).WaitAsync(Limit);

    [Fact]
    public async Task 登録では両方に同じ番号が出て互いの識別子が残る()
    {
        string? hostCode = null, clientCode = null;
        RemoteMlPeer? allowed = null;
        using var host = StartHost(approve: (_, code, _) =>
        {
            hostCode = code;
            return Task.FromResult(true);
        }, paired: peer => allowed = peer);

        var added = await RemoteMlClient.PairAsync(_client, $"127.0.0.1:{host.Port}", (_, code, _) =>
        {
            clientCode = code;
            return Task.FromResult(true);
        }, CancellationToken.None).WaitAsync(Limit);

        Assert.NotNull(hostCode);
        Assert.Equal(hostCode, clientCode);
        Assert.Equal(_host.Id, added.Id);
        Assert.Equal(_client.Id, allowed?.Id);
    }

    [Fact]
    public async Task 貸す側が断ると登録されず直後のやり直しも確認を出さない()
    {
        var asked = 0;
        var paired = false;
        using var host = StartHost(approve: (_, _, _) =>
        {
            asked++;
            return Task.FromResult(false);
        }, paired: _ => paired = true);

        var first = await Assert.ThrowsAsync<RemoteMlException>(Pair);
        var second = await Assert.ThrowsAsync<RemoteMlException>(Pair);

        Assert.Equal(RemoteMlError.Refused, first.Error);
        Assert.Equal(RemoteMlError.Busy, second.Error);
        Assert.Equal(1, asked);
        Assert.False(paired);

        Task Pair() => RemoteMlClient.PairAsync(_client, $"127.0.0.1:{host.Port}",
            async (_, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
                return false;
            }, CancellationToken.None).WaitAsync(Limit);
    }

    [Fact]
    public async Task 番号を見てから切ってもすぐには次の番号を試せない()
    {
        var asked = 0;
        using var host = StartHost(approve: async (_, _, token) =>
        {
            asked++;
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
            return false;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(Pair);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(RemoteMlError.Busy, (await Assert.ThrowsAsync<RemoteMlException>(Pair)).Error);
            await Task.Delay(100);
        }

        Assert.Equal(1, asked);

        Task Pair() => RemoteMlClient.PairAsync(_client, $"127.0.0.1:{host.Port}",
            (_, _, _) => Task.FromResult(false), CancellationToken.None).WaitAsync(Limit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 任せる側がやめると貸す側の確認も閉じて登録されない(bool afterConfirm)
    {
        var closed = new TaskCompletionSource();
        var asked = new TaskCompletionSource();
        var paired = false;
        using var cancellation = new CancellationTokenSource();
        using var host = StartHost(approve: async (_, _, token) =>
        {
            asked.SetResult();
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
            closed.SetResult();
            return false;
        }, paired: _ => paired = true);

        var pairing = RemoteMlClient.PairAsync(_client, $"127.0.0.1:{host.Port}", async (_, _, _) =>
        {
            await asked.Task;
            return afterConfirm;
        }, cancellation.Token);
        await asked.Task.WaitAsync(Limit);
        if (afterConfirm)
        {
            await Task.Delay(200);
            Assert.False(closed.Task.IsCompleted);
            await cancellation.CancelAsync();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pairing.WaitAsync(Limit));
        await closed.Task.WaitAsync(Limit);
        Assert.False(paired);
    }

    [Fact]
    public async Task 許可した相手の画像を演算して結果を返す()
    {
        var source = new byte[RemoteMlChannel.DataChunkBytes * 2 + 123];
        Random.Shared.NextBytes(source);
        var expected = new byte[RemoteMlChannel.DataChunkBytes + 7];
        Random.Shared.NextBytes(expected);
        byte[]? received = null;
        (string, int) settings = default;
        using var host = StartHost((bytes, model, strength, _, progress, _) =>
        {
            received = bytes;
            settings = (model, strength);
            progress.Report(new SuperResolutionProgress(SuperResolutionStage.Upscaling, 1, 3, 4));
            return Task.FromResult(expected);
        });
        var phases = new List<GalleryMlProgress>();
        using var output = new MemoryStream();

        await UpscaleAsync(PeerOf(host), source, output, phases.Add);

        Assert.Equal(source, received);
        Assert.Equal(("RealHatGan", 70), settings);
        Assert.Equal(expected, output.ToArray());
        Assert.Contains(phases, value => value is { Phase: GalleryMlPhase.Processing, Completed: 3, Total: 4, Computer: "GPU-PC" });
    }

    [Fact]
    public async Task 許可していない相手の画像は受け取らない()
    {
        var computed = false;
        using var host = StartHost((_, _, _, _, _, _) =>
        {
            computed = true;
            return Task.FromResult<byte[]>([1]);
        }, isAllowed: _ => false);

        var error = await Assert.ThrowsAsync<RemoteMlException>(() => UpscaleAsync(PeerOf(host), [1], new MemoryStream()));

        Assert.Equal(RemoteMlError.NotPaired, error.Error);
        Assert.False(computed);
    }

    [Fact]
    public async Task 登録と違うPCには画像を送らない()
    {
        var computed = false;
        using var host = StartHost((_, _, _, _, _, _) =>
        {
            computed = true;
            return Task.FromResult<byte[]>([1]);
        });

        var error = await Assert.ThrowsAsync<RemoteMlException>(
            () => UpscaleAsync(PeerOf(host, new string('0', 64)), [1], new MemoryStream()));

        Assert.Equal(RemoteMlError.IdentityMismatch, error.Error);
        Assert.False(computed);
    }

    [Fact]
    public async Task 住所が変わった相手は探し直してつなぐ()
    {
        using var host = StartHost();
        var peer = PeerOf(host);
        var current = peer.Address;
        RemoteMlClient.FindPeersAsync = _ => Task.FromResult<IReadOnlyList<RemoteMlPeer>>([PeerOf(host)]);
        peer.Address = "127.0.0.1:1";
        (string, string) changed = default;
        Action<string, string> handler = (id, address) => changed = (id, address);
        RemoteMlClient.AddressChanged += handler;
        try
        {
            using var output = new MemoryStream();
            await UpscaleAsync(peer, [1], output);
            Assert.Equal([1], output.ToArray());
        }
        finally
        {
            RemoteMlClient.AddressChanged -= handler;
        }

        Assert.Equal((_host.Id, current), changed);
        Assert.Equal("127.0.0.1:1", peer.Address);
    }

    [Fact]
    public async Task 入力した住所につながらなければ前に見つけた住所へつなぐ()
    {
        using var host = StartHost();
        var peer = PeerOf(host);
        var found = peer.Address;
        peer.Address = "127.0.0.1:1";
        using var output = new MemoryStream();

        await RemoteMlClient.UpscaleAsync(_client, peer, [1], "RealHatGan", 70, 10, () => output, null,
            CancellationToken.None, found).WaitAsync(Limit);

        Assert.Equal([1], output.ToArray());
        Assert.Equal("127.0.0.1:1", peer.Address);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task 画像のノイズを除く強さは貸す側の演算へ届く(int denoise)
    {
        MlDenoise? received = null;
        using var host = StartHost(compute: (_, _, _, value, _, _) =>
        {
            received = value;
            return Task.FromResult<byte[]>([1]);
        });

        await RemoteMlClient.UpscaleAsync(_client, PeerOf(host), [1], "RealHatGan", 70, 10, () => new MemoryStream(), null,
            CancellationToken.None, denoise: (MlDenoise)denoise).WaitAsync(Limit);

        Assert.Equal((MlDenoise)denoise, received);
        Assert.Equal(denoise == 0 ? RemoteMlProtocol.Version : RemoteMlProtocol.DenoiseVersion,
            RemoteMlProtocol.ImageRequestVersion((MlDenoise)denoise));
    }

    [Fact]
    public async Task 知らない強さの画像の要求は演算せずに断る()
    {
        var computed = false;
        using var host = StartHost(compute: (_, _, _, _, _, _) =>
        {
            computed = true;
            return Task.FromResult<byte[]>([1]);
        });

        await Assert.ThrowsAsync<RemoteMlException>(() => RemoteMlClient.UpscaleAsync(_client, PeerOf(host), [1], "RealHatGan", 70, 10,
            () => new MemoryStream(), null, CancellationToken.None, denoise: (MlDenoise)9).WaitAsync(Limit));

        Assert.False(computed);
    }

    [Fact]
    public async Task 入力した住所が別のPCで見つけた住所にも居なければ届かないと伝える()
    {
        using var other = StartHost();
        RemoteMlClient.FindPeersAsync = _ => Task.FromResult<IReadOnlyList<RemoteMlPeer>>([]);

        var error = await Assert.ThrowsAsync<RemoteMlException>(() => RemoteMlClient.UpscaleAsync(
            _client, PeerOf(other, new string('0', 64)), [1], "RealHatGan", 70, 10, () => new MemoryStream(), null,
            CancellationToken.None, "127.0.0.1:1").WaitAsync(Limit));

        Assert.Equal(RemoteMlError.Unreachable, error.Error);
    }

    [Theory]
    [InlineData(8, 4, true)]
    [InlineData(4, 4, false)]
    public void 受信した画像は署名と寸法で照合する(int width, int height, bool accepted)
    {
        var path = _directory.Combine("result.png");
        using (var bitmap = new SKBitmap(8, 4))
        using (var data = bitmap.Encode(SKEncodedImageFormat.Png, 100))
            File.WriteAllBytes(path, data.ToArray());

        var error = Record.Exception(() => GalleryMlService.VerifyResult(path, width, height, "GPU-PC"));

        Assert.Equal(accepted, error is null);
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Throws<RemoteMlException>(() => GalleryMlService.VerifyResult(path, width, height, "GPU-PC"));
    }

    [Fact]
    public void 異常終了で残った自分の鍵だけを次の読み込みで消す()
    {
        var directory = _directory.Combine("leftover");
        Directory.CreateDirectory(directory);
        var record = Path.Combine(directory, "remote-ml-key.txt");
        var leftover = "Kiriha.Test." + Guid.NewGuid().ToString("N");
        var other = "Kiriha.Test." + Guid.NewGuid().ToString("N");
        try
        {
            CngKey.Create(CngAlgorithm.ECDsaP256, leftover).Dispose();
            CngKey.Create(CngAlgorithm.ECDsaP256, other).Dispose();
            File.WriteAllText(record, leftover);

            string used;
            using (var first = RemoteMlIdentity.LoadOrCreate(directory))
            {
                Assert.False(CngKey.Exists(leftover));
                Assert.True(CngKey.Exists(other));
                used = File.ReadAllText(record);
                Assert.True(CngKey.Exists(used));

                using (RemoteMlIdentity.LoadOrCreate(directory)) { }

                Assert.True(CngKey.Exists(used));
                Assert.Equal(used, File.ReadAllText(record));
            }

            Assert.False(CngKey.Exists(used));
            Assert.False(File.Exists(record));
        }
        finally
        {
            foreach (var name in (string[])[leftover, other])
            {
                if (!CngKey.Exists(name)) continue;
                using var key = CngKey.Open(name);
                key.Delete();
            }
        }
    }

    [Fact]
    public async Task 順番を譲った後も結果を送り終えるまでは処理中とする()
    {
        var released = new TaskCompletionSource();
        using var host = StartHost((_, _, _, _, _, _) => Task.FromResult(new byte[8_000_000]),
            acquire: _ => Task.FromResult<IDisposable>(new Slot(released.SetResult)));
        using var output = new StalledStream();
        var running = UpscaleAsync(PeerOf(host), [1], output);

        await released.Task.WaitAsync(Limit);
        await output.Reached.Task.WaitAsync(Limit);
        Assert.True(GalleryMlService.IsProcessing);

        output.Resume.SetResult();
        await running;
        var deadline = Environment.TickCount64 + (long)Limit.TotalMilliseconds;
        while (GalleryMlService.IsProcessing && Environment.TickCount64 < deadline) await Task.Delay(20);
        Assert.False(GalleryMlService.IsProcessing);
    }

    [Fact]
    public async Task 演算の失敗は理由つきで伝わる()
    {
        using var host = StartHost((_, _, _, _, _, _) => throw new InvalidOperationException("boom"));

        var error = await Assert.ThrowsAsync<RemoteMlException>(() => UpscaleAsync(PeerOf(host), [1], new MemoryStream()));

        Assert.Equal(RemoteMlError.Failed, error.Error);
        Assert.Contains("boom", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 中止か許可の取り消しで演算が止まり次の人へ譲る(bool canceledByClient)
    {
        var started = new TaskCompletionSource();
        var released = new TaskCompletionSource();
        using var host = StartHost(async (_, _, _, _, _, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return [];
        }, acquire: _ => Task.FromResult<IDisposable>(new Slot(released.SetResult)));
        using var cancellation = new CancellationTokenSource();
        var running = UpscaleAsync(PeerOf(host), [1], new MemoryStream(), token: cancellation.Token);
        await started.Task.WaitAsync(Limit);

        if (canceledByClient)
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
        else
        {
            host.Revoke(_client.Id);
            Assert.Equal(RemoteMlError.Disconnected, (await Assert.ThrowsAsync<RemoteMlException>(() => running)).Error);
        }

        await released.Task.WaitAsync(Limit);
    }

    [Fact]
    public async Task 順番を待つ間にやめても後から取れた順番を返す()
    {
        var acquired = new TaskCompletionSource<IDisposable>();
        var released = new TaskCompletionSource();
        var queued = new TaskCompletionSource();
        using var host = StartHost(acquire: _ => acquired.Task);
        using var cancellation = new CancellationTokenSource();
        var running = UpscaleAsync(PeerOf(host), [1], new MemoryStream(), value =>
        {
            if (value is { Phase: GalleryMlPhase.Queued, Completed: 1 }) queued.TrySetResult();
        }, cancellation.Token);
        await queued.Task.WaitAsync(Limit);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        acquired.SetResult(new Slot(released.SetResult));

        await released.Task.WaitAsync(Limit);
    }

    [Fact]
    public void 順番待ちは前が抜けるたびに繰り上がる()
    {
        var queue = new RemoteMlQueue();
        List<int> second = [], third = [];
        var a = queue.Enter(_ => { });
        var b = queue.Enter(second.Add);
        var c = queue.Enter(third.Add);
        Assert.True(a.Turn.IsCompleted);
        Assert.False(b.Turn.IsCompleted);

        a.HeadIsWaiting();
        a.HeadIsRunning();
        b.Dispose();
        a.Dispose();

        Assert.Equal([1, 2, 1], second);
        Assert.Equal([2, 3, 2, 1], third);
        Assert.True(c.Turn.IsCompleted);
    }

    [Fact]
    public void 鍵は保存したものを使い続け開けないときだけ作り直す()
    {
        var directory = _directory.Combine("identity");
        using var first = RemoteMlIdentity.LoadOrCreate(directory);
        using var second = RemoteMlIdentity.LoadOrCreate(directory);
        File.WriteAllBytes(Path.Combine(directory, "remote-ml-identity.bin"), [1, 2, 3]);
        using var third = RemoteMlIdentity.LoadOrCreate(directory);

        Assert.Equal(first.Id, second.Id);
        Assert.NotEqual(first.Id, third.Id);
    }

    [Fact]
    public async Task 同じネットワークの問い合わせに名前と識別子を返す()
    {
        using var host = StartHost();

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        IReadOnlyList<RemoteMlPeer> found;
        do
        {
            found = await RemoteMlDiscovery.FindAsync(TimeSpan.FromSeconds(1), CancellationToken.None,
                new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, host.Port));
        }
        while (found.Count == 0 && elapsed.Elapsed < Limit);

        var peer = Assert.Single(found);
        Assert.Equal((_host.Id, $"127.0.0.1:{host.Port}"), (peer.Id, peer.Address));
    }

    [Theory]
    [InlineData("GPU-PC", "GPU-PC", RemoteMlProtocol.DefaultPort)]
    [InlineData(" gpu:5000 ", "gpu", 5000)]
    [InlineData("fe80::1", "fe80::1", RemoteMlProtocol.DefaultPort)]
    [InlineData("[::1]:5000", "::1", 5000)]
    [InlineData("gpu:99999", "gpu:99999", RemoteMlProtocol.DefaultPort)]
    public void 接続先を名前と番号へ分ける(string address, string host, int port)
        => Assert.Equal((host, port), RemoteMlProtocol.ParseAddress(address));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 受け取った画像は寸法が合うときだけ元画像の隣へ保存する(bool wrongSize)
    {
        using var storage = new AppStorageScope();
        var folder = _directory.Combine("images");
        Directory.CreateDirectory(folder);
        var source = Path.Combine(folder, "photo.png");
        await File.WriteAllBytesAsync(source, Png(3, 2));
        var identity = GalleryMlService.GetRemoteIdentity();
        using var host = StartHost((_, _, _, _, _, _) => Task.FromResult(wrongSize ? Png(12, 9) : Png(12, 8)), isAllowed: id => id == identity.Id);
        GalleryMlService.Remote = PeerOf(host);
        GalleryMlService.Enabled = true;
        try
        {
            var running = GalleryMlService.RunAsync(source, "RealEsrgan", null, CancellationToken.None).WaitAsync(Limit);
            if (wrongSize)
            {
                Assert.Equal(RemoteMlError.Failed, (await Assert.ThrowsAsync<RemoteMlException>(() => running)).Error);
                Assert.Equal([source], Directory.GetFiles(folder));
            }
            else
            {
                Assert.Equal(Path.Combine(folder, "photo.ML-RealESRGAN-x4.png"), await running);
                Assert.Equal(2, Directory.GetFiles(folder).Length);
            }
        }
        finally
        {
            GalleryMlService.Enabled = false;
            GalleryMlService.Remote = null;
            GalleryMlService.ReleaseRemoteIdentity();
        }
    }

    [Fact]
    public async Task 任せている間は書きかけの場所を控え終了の中止で残さず片付ける()
    {
        using var storage = new AppStorageScope();
        var folder = _directory.Combine("pending");
        Directory.CreateDirectory(folder);
        var source = Path.Combine(folder, "photo.png");
        await File.WriteAllBytesAsync(source, Png(3, 2));
        var identity = GalleryMlService.GetRemoteIdentity();
        var computing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = StartHost(async (_, _, _, _, _, token) =>
        {
            computing.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return [];
        }, isAllowed: id => id == identity.Id);
        GalleryMlService.Remote = PeerOf(host);
        GalleryMlService.Enabled = true;
        try
        {
            var pending = Path.Combine(VideoEnhanceFiles.Directory, "pending.txt");
            var running = GalleryMlService.RunAsync(source, "RealEsrgan", null, CancellationToken.None);
            await computing.Task.WaitAsync(Limit);
            Assert.Contains(folder, Assert.Single(File.ReadAllLines(pending)), StringComparison.OrdinalIgnoreCase);

            var stopping = GalleryMlService.CancelForShutdown();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping.WaitAsync(Limit));
            Assert.False(File.Exists(pending));
            Assert.Equal([source], Directory.GetFiles(folder));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
        finally
        {
            GalleryMlService.Enabled = false;
            GalleryMlService.Remote = null;
            GalleryMlService.ReleaseRemoteIdentity();
        }
    }

    [Fact]
    public async Task 別のPCに貸している間の自分の超解像は順番を待つ()
    {
        using var storage = new AppStorageScope();
        var source = _directory.Combine("photo.png");
        await File.WriteAllBytesAsync(source, Png(2, 2));
        var strength = GalleryMlService.StrengthPercent;
        GalleryMlService.StrengthPercent = 0;
        GalleryMlService.Enabled = true;
        try
        {
            var queued = new TaskCompletionSource();
            GalleryMlPhase? last = null;
            Task<string> running;
            using (await GalleryMlService.AcquireComputeAsync(CancellationToken.None))
            {
                running = GalleryMlService.RunAsync(source, "RealEsrgan", new ImmediateProgress<GalleryMlProgress>(value =>
                {
                    last = value.Phase;
                    if (value.Phase == GalleryMlPhase.Queued) queued.TrySetResult();
                }), CancellationToken.None);
                await queued.Task.WaitAsync(Limit);
                Assert.False(running.IsCompleted);
            }

            Assert.True(File.Exists(await running.WaitAsync(Limit)));
            Assert.Equal(GalleryMlPhase.Preparing, last);
        }
        finally
        {
            GalleryMlService.Enabled = false;
            GalleryMlService.StrengthPercent = strength;
        }
    }

    [Fact]
    public async Task 寸法だけ巨大な画像は展開せずに断る()
    {
        var png = Png(1, 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 60000);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 60000);
        var crc = uint.MaxValue;
        foreach (var value in png.AsSpan(12, 17))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) * 0xEDB88320);
        }

        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(29), ~crc);

        await Assert.ThrowsAsync<NotSupportedException>(() => GalleryMlService.ComputeForRemoteAsync(
            png, "RealEsrgan", 100, MlDenoise.None, new ImmediateProgress<SuperResolutionProgress>(_ => { }), CancellationToken.None));
    }

    [Fact]
    public async Task つながらずこのPCでも処理しない設定なら失敗する()
    {
        using var storage = new AppStorageScope();
        var source = _directory.Combine("photo.png");
        await File.WriteAllBytesAsync(source, Png(1, 1));
        GalleryMlService.Remote = new RemoteMlPeer { Id = _host.Id, Name = "GPU-PC", Address = "127.0.0.1:1" };
        GalleryMlService.FallbackToLocal = false;
        GalleryMlService.Enabled = true;
        try
        {
            var error = await Assert.ThrowsAsync<RemoteMlException>(
                () => GalleryMlService.RunAsync(source, "RealEsrgan", null, CancellationToken.None).WaitAsync(Limit));
            Assert.Equal(RemoteMlError.Unreachable, error.Error);
        }
        finally
        {
            GalleryMlService.Enabled = false;
            GalleryMlService.FallbackToLocal = true;
            GalleryMlService.Remote = null;
            GalleryMlService.ReleaseRemoteIdentity();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task 動画は貸す側で変換しできた動画だけを元の動画の隣へ保存する(bool broken, bool mp4)
    {
        using var storage = new AppStorageScope();
        using var files = new VideoFiles(_directory.Combine("ml"));
        var folder = _directory.Combine("videos");
        Directory.CreateDirectory(folder);
        var source = Path.Combine(folder, "movie.mp4");
        var content = RandomNumberGenerator.GetBytes(700_000);
        await File.WriteAllBytesAsync(source, content);
        byte[] result = [.. broken ? new byte[8] : mp4 ? [0, 0, 0, 32, .. "ftyp"u8] : (byte[])[0x1A, 0x45, 0xDF, 0xA3], .. content];
        byte[]? received = null;
        bool? asAnime = null;
        var identity = GalleryMlService.GetRemoteIdentity();
        using var host = StartHost(isAllowed: id => id == identity.Id, planVideo: async (path, options, token) =>
        {
            received = await File.ReadAllBytesAsync(path, token);
            asAnime = options.Anime;
            return PlanOf(path, options.Anime);
        }, convertVideo: async (_, output, progress, token) =>
        {
            progress.Report(new(VideoEnhancePhase.Processing, 0.5, TimeSpan.FromSeconds(90), OnCpu: true));
            await File.WriteAllBytesAsync(output, result, token);
            return true;
        });
        var seen = new List<VideoEnhanceProgress>();
        var progress = new ImmediateProgress<VideoEnhanceProgress>(seen.Add);
        try
        {
            await using var job = await VideoEnhanceService.SendAsync(source, PeerOf(host), null, new(Anime: true, mp4, MlDenoise.Strong), progress, CancellationToken.None).WaitAsync(Limit);
            Assert.Equal("1920×1080 30 fps", job.Summary.Size);
            Assert.Equal("3840×2160 60 fps", job.Summary.OutputSize);
            Assert.False(job.LowSpace);
            var receiving = VideoEnhanceService.ReceiveAsync(source, job, progress, CancellationToken.None).WaitAsync(Limit);
            if (broken)
            {
                Assert.Equal(RemoteMlError.Failed, (await Assert.ThrowsAsync<RemoteMlException>(() => receiving)).Error);
                Assert.Equal([source], Directory.GetFiles(folder));
            }
            else
            {
                var saved = await receiving;
                Assert.Equal(Path.Combine(folder, "movie.ML-denoise2-x2-60fps" + (mp4 ? ".mp4" : ".mkv")), saved.Path);
                Assert.True(saved.IsIncomplete);
                Assert.Equal(result, await File.ReadAllBytesAsync(saved.Path));
                Assert.Equal(2, Directory.GetFiles(folder).Length);
            }
        }
        finally
        {
            GalleryMlService.ReleaseRemoteIdentity();
        }

        Assert.Equal(content, received);
        Assert.True(asAnime);
        Assert.Contains(seen, value => value is { Phase: VideoEnhancePhase.Processing, OnCpu: true, Computer: not null });
        Assert.Equal(
            [VideoEnhancePhase.Connecting, VideoEnhancePhase.Sending, VideoEnhancePhase.Receiving],
            seen.Select(value => value.Phase).Distinct().Where(phase => phase is not (VideoEnhancePhase.Preparing or VideoEnhancePhase.Processing or VideoEnhancePhase.Queued)));
        await files.WaitUntilEmptyAsync();
    }

    [Fact]
    public async Task 変換できない動画は理由がそのまま伝わる()
    {
        using var files = new VideoFiles(_directory.Combine("ml"));
        using var host = StartHost(planVideo: (_, _, _) => throw new VideoEnhanceException("Text.VideoEnhance.NotNeeded"));

        var error = await Assert.ThrowsAsync<VideoEnhanceException>(() => SendVideoAsync(host));

        Assert.Equal("Text.VideoEnhance.NotNeeded", error.Key);
        await files.WaitUntilEmptyAsync();
    }

    [Fact]
    public async Task 貸す側の別の通信が切れても任せた側には失敗の理由が届く()
    {
        using var files = new VideoFiles(_directory.Combine("ml"));
        using var host = StartHost(planVideo: (_, _, _) => Task.FromException<VideoEnhancePlan>(new IOException("download", new System.Net.Sockets.SocketException())));

        var error = await Assert.ThrowsAsync<RemoteMlException>(() => SendVideoAsync(host));

        Assert.Equal(RemoteMlError.Failed, error.Error);
        Assert.Contains("download", error.Message);
    }

    [Fact]
    public async Task 許可していない相手の動画は受け取らない()
    {
        using var files = new VideoFiles(_directory.Combine("ml"));
        using var host = StartHost(isAllowed: _ => false);

        Assert.Equal(RemoteMlError.NotPaired, (await Assert.ThrowsAsync<RemoteMlException>(() => SendVideoAsync(host))).Error);
        Assert.False(Directory.Exists(files.Remote));
    }

    [Theory]
    [InlineData("client")]
    [InlineData("revoke")]
    [InlineData("shutdown")]
    public async Task 動画の変換は途中でやめると止まり受け取った動画も残さない(string stoppedBy)
    {
        using var files = new VideoFiles(_directory.Combine("ml"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource();
        using var host = StartHost(acquire: _ => Task.FromResult<IDisposable>(new Slot(released.SetResult)), convertVideo: async (_, output, _, token) =>
        {
            await File.WriteAllTextAsync(output, "x", token);
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return false;
        });
        using var cancellation = new CancellationTokenSource();
        await using var job = await SendVideoAsync(host);
        var running = job.ReceiveAsync(_directory.Combine("out.mkv"), null, cancellation.Token).WaitAsync(Limit);
        await started.Task.WaitAsync(Limit);
        Assert.Equal(2, Directory.GetFiles(files.Remote).Length);

        if (stoppedBy == "client")
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            await job.DisposeAsync();
        }
        else
        {
            if (stoppedBy == "revoke") host.Revoke(_client.Id);
            else
            {
                VideoEnhanceService.Shutdown();
                Assert.Empty(Directory.GetFiles(files.Remote));
            }

            Assert.Equal(RemoteMlError.Disconnected, (await Assert.ThrowsAsync<RemoteMlException>(() => running)).Error);
        }

        await released.Task.WaitAsync(Limit);
        await files.WaitUntilEmptyAsync();
    }

    [Fact]
    public async Task つながらなければこのPCで処理すると添えて確認する()
    {
        using var storage = new AppStorageScope();
        using var files = new VideoFiles(_directory.Combine("ml"));
        var source = _directory.Combine("movie.mp4");
        await File.WriteAllTextAsync(source, "x");
        GalleryMlService.Remote = new RemoteMlPeer { Id = _host.Id, Name = "GPU-PC", Address = "127.0.0.1:1" };
        GalleryMlService.FallbackToLocal = true;
        GalleryMlService.Enabled = true;
        var asked = new List<string>();
        var viewModel = new Kiriha.ViewModels.VideoEnhanceViewModel
        {
            ConfirmRequested = (_, message) =>
            {
                asked.Add(message);
                return Task.FromResult(asked.Count == 1);
            },
        };
        try
        {
            await viewModel.ToggleCommand.ExecuteAsync(source).WaitAsync(Limit);

            Assert.Equal(2, asked.Count);
            Assert.Contains("GPU-PC", asked[0]);
            Assert.StartsWith(LocalizationService.Text("Text.VideoEnhance.Fallback", "GPU-PC"), asked[1]);
            Assert.False(viewModel.IsBusy);
        }
        finally
        {
            GalleryMlService.Enabled = false;
            GalleryMlService.Remote = null;
            GalleryMlService.ReleaseRemoteIdentity();
        }
    }

    [Theory]
    [InlineData(1080, "movie.ML-1080p-x2.mp4")]
    [InlineData(720, "movie.ML-720p-x3.mp4")]
    [InlineData(0, null)]
    public async Task 高画質化の要らない動画は縮小する大きさを選ぶと縮小して変換する(int chosen, string? saved)
    {
        using var storage = new AppStorageScope();
        using var files = new VideoFiles(_directory.Combine("ml"));
        var folder = _directory.Combine("videos");
        Directory.CreateDirectory(folder);
        var source = Path.Combine(folder, "movie.mp4");
        await File.WriteAllTextAsync(source, "x");
        var identity = GalleryMlService.GetRemoteIdentity();
        var requested = new List<int>();
        using var host = StartHost(isAllowed: id => id == identity.Id, planVideo: (path, options, _) =>
        {
            requested.Add(options.Shrink);
            return Task.FromResult(VideoEnhanceService.CreatePlan(path, VideoEnhanceService.ParseProbe(
                """{"streams":[{"index":0,"codec_type":"video","width":3840,"height":2160,"pix_fmt":"yuv420p","r_frame_rate":"60/1","avg_frame_rate":"60/1"}],"format":{"duration":"2"}}"""),
                options.Anime, -1, options.Shrink));
        }, convertVideo: async (_, output, _, token) =>
        {
            await File.WriteAllBytesAsync(output, [0, 0, 0, 32, .. "ftyp"u8], token);
            return false;
        });
        GalleryMlService.Remote = PeerOf(host);
        GalleryMlService.Enabled = true;
        var notices = new List<string>();
        var viewModel = new Kiriha.ViewModels.VideoEnhanceViewModel
        {
            ConfirmRequested = (_, _) => Task.FromResult(true),
            ShrinkRequested = (_, _) => Task.FromResult(chosen),
            NoticeRequested = (_, message) =>
            {
                notices.Add(message);
                return Task.CompletedTask;
            },
        };
        try
        {
            await viewModel.ToggleCommand.ExecuteAsync(source).WaitAsync(Limit);

            Assert.Equal(chosen == 0 ? [0] : [0, chosen], requested);
            Assert.Equal(saved is null ? [] : [LocalizationService.Text("Text.VideoEnhance.Saved", saved)], notices);
            Assert.Equal(saved is null ? ["movie.mp4"] : [saved, "movie.mp4"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
            Assert.False(viewModel.IsBusy);
        }
        finally
        {
            GalleryMlService.Enabled = false;
            GalleryMlService.Remote = null;
            GalleryMlService.ReleaseRemoteIdentity();
        }
    }

    [Fact]
    public async Task 決まった大きさと強さ以外の要求は動画を受け取る前に断る()
    {
        using var files = new VideoFiles(_directory.Combine("ml"));
        using var host = StartHost();

        await Assert.ThrowsAnyAsync<Exception>(() => SendVideoAsync(host, shrink: 1));
        await Assert.ThrowsAnyAsync<Exception>(() => SendVideoAsync(host, denoise: (MlDenoise)3));

        Assert.False(Directory.Exists(files.Remote));
    }

    [Theory]
    [InlineData(0, false, 2)]
    [InlineData(1080, false, 3)]
    [InlineData(1080, true, 4)]
    [InlineData(720, false, 5)]
    [InlineData(720, true, 5)]
    [InlineData(0, false, 6, 1)]
    [InlineData(720, true, 6, 2)]
    public void 前の版が知らない指定のある動画の要求は前の版と混ざらない版にする(int shrink, bool mp4, int version, int denoise = 0)
    {
        Assert.Equal(version, RemoteMlProtocol.VideoRequestVersion(new(Anime: false, mp4, (MlDenoise)denoise, shrink)));
        Assert.True(RemoteMlProtocol.IsVideoVersionSupported(version, shrink));
        Assert.Equal(shrink != 720, RemoteMlProtocol.IsVideoVersionSupported(RemoteMlProtocol.VideoMp4Version, shrink));
    }

    private Task<RemoteMlClient.RemoteVideoJob> SendVideoAsync(RemoteMlHost host, int shrink = 0, MlDenoise denoise = MlDenoise.None)
        => RemoteMlClient.SendVideoAsync(_client, PeerOf(host), new MemoryStream(new byte[600_000]), 600_000, new(Anime: false, Mp4: false, denoise, shrink), null,
            CancellationToken.None).WaitAsync(Limit);

    private static VideoEnhancePlan PlanOf(string path, bool anime)
        => VideoEnhanceService.CreatePlan(path, VideoEnhanceService.ParseProbe(
            """{"streams":[{"index":0,"codec_type":"video","width":1920,"height":1080,"pix_fmt":"yuv420p","r_frame_rate":"30/1","avg_frame_rate":"30/1"}],"format":{"duration":"2"}}"""),
            anime, -1);

    private sealed class VideoFiles : IDisposable
    {
        public VideoFiles(string directory)
        {
            Directory.CreateDirectory(directory);
            VideoEnhanceFiles.DirectoryOverride = directory;
            Remote = Path.Combine(directory, "remote");
        }

        public string Remote { get; }

        public async Task WaitUntilEmptyAsync()
        {
            using var limit = new CancellationTokenSource(Limit);
            while (Directory.GetFiles(Remote).Length > 0) await Task.Delay(20, limit.Token);
        }

        public void Dispose() => VideoEnhanceFiles.DirectoryOverride = null;
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Red);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class StalledStream : MemoryStream
    {
        public TaskCompletionSource Reached { get; } = new();
        public TaskCompletionSource Resume { get; } = new();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reached.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            Write(buffer.Span);
        }
    }

    private sealed class Slot(Action released) : IDisposable
    {
        public void Dispose() => released();
    }

    [Fact]
    public async Task 前のアプリがポートを離すまで待受を試し直す()
    {
        var attempts = 0;
        using var host = await RemoteMlHost.StartAsync(
            () => ++attempts < 3 ? throw new SocketException((int)SocketError.AddressAlreadyInUse) : StartHost(),
            () => true, attempts: 5, TimeSpan.Zero);
        Assert.Equal(3, attempts);
    }

    [Theory]
    [InlineData(SocketError.AddressAlreadyInUse, true, 2)]
    [InlineData(SocketError.AddressAlreadyInUse, false, 1)]
    [InlineData(SocketError.NetworkDown, true, 1)]
    public async Task 待受の試し直しは回数と要否と原因で止まる(SocketError error, bool wanted, int expected)
    {
        var attempts = 0;
        await Assert.ThrowsAsync<SocketException>(() => RemoteMlHost.StartAsync(
            () =>
            {
                attempts++;
                throw new SocketException((int)error);
            },
            () => wanted, attempts: 2, TimeSpan.Zero));
        Assert.Equal(expected, attempts);
    }
}
