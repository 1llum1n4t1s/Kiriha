namespace Kiriha.Services;

/// <summary>許可した PC から動画を受け取って高画質化し、できた動画を返す。</summary>
internal sealed partial class RemoteMlHost
{
    /// <summary>送り終えた後、相手の利用者が確認の画面に答えるまで待つ時間。過ぎたら、受け取った動画を消して諦める。</summary>
    private static readonly TimeSpan VideoStartTimeout = TimeSpan.FromMinutes(30);

    /// <summary>動画は何時間もかかるので、画像の順番待ちとは分ける。演算は 1 コマごとに画像と交代する。</summary>
    private readonly RemoteMlQueue _videoQueue = new();

    private async Task RunVideoAsync(RemoteMlChannel channel, RemoteMlMessage request, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        if (request.Length <= 0) throw new InvalidDataException("元の動画の大きさが不正です。");
        if (request.Shrink != 0 && !VideoEnhanceService.ShrinkSizes.Contains(request.Shrink)) throw new InvalidDataException("縮小する大きさが不正です。");
        if (!request.Denoise.IsKnown()) throw new InvalidDataException("ノイズを除く強さが不正です。");
        using var awake = new SleepBlocker("Kiriha: video enhancement");
        using var held = GalleryMlService.HoldProcessing();

        Task<RemoteMlMessage>? next = null;
        try
        {
            using var output = VideoEnhanceService.TemporaryFile.ForRemote();
            bool isIncomplete;
            using (var source = VideoEnhanceService.TemporaryFile.ForRemote())
            {
                VideoEnhanceService.EnsureRoom(source.Path, request.Length, spareForConversion: true);
                await channel.SendAsync(new RemoteMlMessage { Kind = "ready" }, token).ConfigureAwait(false);
                next = channel.ReceiveAsync(token);
                if ((await next.WaitAsync(SourceStartTimeout, token).ConfigureAwait(false)).Kind != "source")
                    throw new InvalidDataException("元の動画が届きませんでした。");
                await using (var file = new FileStream(source.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true))
                    await channel.ReceiveDataAsync(file, request.Length,
                        fraction => VideoEnhanceService.EnsureRoom(source.Path, (long)(request.Length * (1 - fraction)), spareForConversion: true), token).ConfigureAwait(false);

                next = channel.ReceiveAsync(token);
                var plan = await PlanVideoAsync(channel, source.Path, request, next, token).ConfigureAwait(false);
                await channel.SendAsync(new RemoteMlMessage
                {
                    Kind = "plan", Video = plan.Summary,
                    LowSpace = VideoEnhanceService.MayRunOutOfSpace(plan.Summary.EstimatedBytes, plan.FreeBytes),
                }, token).ConfigureAwait(false);
                if ((await next.WaitAsync(VideoStartTimeout, token).ConfigureAwait(false)).Kind != "start")
                    throw new InvalidDataException("開始の指示が届きませんでした。");

                next = channel.ReceiveAsync(token);
                isIncomplete = await ConvertVideoAsync(channel, plan, output.Path, next, cancellation).ConfigureAwait(false);
            }

            await using var result = new FileStream(output.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await channel.SendAsync(new RemoteMlMessage { Kind = "result", Length = result.Length, Incomplete = isIncomplete }, token).ConfigureAwait(false);
            await channel.SendDataAsync(result, result.Length, null, token).ConfigureAwait(false);
            await WaitForCloseAsync(next, seconds: 60).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !RemoteMlProtocol.IsDisconnect(ex))
        {
            if (ex is not (VideoEnhanceException or TimeoutException)) Logger.LogException("別の PC から受けた動画の高画質化に失敗しました", ex);
            await channel.SendAsync(new RemoteMlMessage
            {
                Kind = "error", Error = (ex is TimeoutException ? RemoteMlError.Disconnected : RemoteMlError.Failed).ToString(),
                Reason = (ex as VideoEnhanceException)?.Key, Detail = ex.Message,
            }, token).ConfigureAwait(false);
            await WaitForCloseAsync(next is { IsCompleted: false } ? next : DrainAsync()).ConfigureAwait(false);
        }

        async Task<RemoteMlMessage> DrainAsync()
        {
            await channel.DrainAsync(token).ConfigureAwait(false);
            return new RemoteMlMessage();
        }
    }

    private async Task<VideoEnhancePlan> PlanVideoAsync(RemoteMlChannel channel, string source, RemoteMlMessage request, Task<RemoteMlMessage> next,
        CancellationToken cancellationToken)
    {
        var downloading = new RemoteMlLatestSender(channel, cancellationToken);
        try
        {
            return await RunWhileConnectedAsync(token => _options.PlanVideoAsync(source,
                new VideoEnhanceOptions(request.Model == "Anime", request.Mp4, request.Denoise, request.Shrink),
                new ImmediateProgress<double>(value => downloading.Post(new RemoteMlMessage { Kind = "download", Fraction = value })), token),
                next, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await downloading.CompleteAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> ConvertVideoAsync(RemoteMlChannel channel, VideoEnhancePlan plan, string output, Task<RemoteMlMessage> next,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var sender = new RemoteMlLatestSender(channel, token);
        try
        {
            using var place = _videoQueue.Enter(position => sender.Post(new RemoteMlMessage { Kind = "queued", Position = position }));
            await WhileConnectedAsync(place.Turn, next, token).ConfigureAwait(false);
            var acquiring = _options.AcquireVideoAsync(token);
            if (!acquiring.IsCompleted) place.HeadIsWaiting();
            using var slot = await AcquireWhileConnectedAsync(acquiring, next, cancellation).ConfigureAwait(false);
            place.HeadIsRunning();
            sender.Post(new RemoteMlMessage { Kind = "progress" });
            return await RunWhileConnectedAsync(running => _options.ConvertVideoAsync(plan, output,
                new ImmediateProgress<VideoEnhanceProgress>(value => sender.Post(new RemoteMlMessage
                {
                    Kind = "progress", Fraction = value.Fraction, Remaining = value.Remaining?.TotalSeconds, OnCpu = value.OnCpu,
                })), running), next, token).ConfigureAwait(false);
        }
        finally
        {
            await sender.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 処理を進め、先に相手が閉じたら止める。止まり切るまで戻らないので、戻った後に一時ファイルを消せる。
    /// </summary>
    private static async Task<T> RunWhileConnectedAsync<T>(Func<CancellationToken, Task<T>> work, Task<RemoteMlMessage> next,
        CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var running = work(stop.Token);
        if (await Task.WhenAny(running, next).ConfigureAwait(false) != next)
        {
            try { return await running.ConfigureAwait(false); }
            catch (IOException ex) when (RemoteMlProtocol.IsDisconnect(ex))
            {
                throw new InvalidOperationException(ex.Message, ex);
            }
        }

        await stop.CancelAsync().ConfigureAwait(false);
        await ((Task)running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await next.ConfigureAwait(false);
        throw new InvalidDataException("処理の途中で想定しない通知を受信しました。");
    }
}
