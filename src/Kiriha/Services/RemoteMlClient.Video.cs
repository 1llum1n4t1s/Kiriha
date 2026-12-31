namespace Kiriha.Services;

/// <summary>動画の高画質化を別の PC に任せる側の通信。</summary>
internal static partial class RemoteMlClient
{
    /// <summary>元の動画を送り、相手が決めた変換の内容を受け取る。変換は <see cref="RemoteVideoJob.ReceiveAsync"/> で始まる。</summary>
    public static async Task<RemoteVideoJob> SendVideoAsync(RemoteMlIdentity identity, RemoteMlPeer peer, Stream source, long length,
        VideoEnhanceOptions options, IProgress<VideoEnhanceProgress>? progress, CancellationToken cancellationToken, string? foundAddress = null)
    {
        void Report(VideoEnhancePhase phase, double fraction = 0) => progress?.Report(new(phase, fraction, Computer: peer.Name));

        Report(VideoEnhancePhase.Connecting);
        var channel = await ConnectToPeerAsync(identity, peer, foundAddress, cancellationToken).ConfigureAwait(false);
        try
        {
            return await TranslateAsync(peer.Name, async () =>
            {
                await channel.SendAsync(new RemoteMlMessage
                {
                    Kind = "video", Version = RemoteMlProtocol.VideoRequestVersion(options),
                    Name = Environment.MachineName,
                    Model = options.Anime ? "Anime" : "General", Length = length, Shrink = options.Shrink, Mp4 = options.Mp4,
                    Denoise = options.Denoise,
                }, cancellationToken).ConfigureAwait(false);
                Expect(await ReceiveAsync(channel, peer.Name, cancellationToken).ConfigureAwait(false), "ready");
                await channel.SendAsync(new RemoteMlMessage { Kind = "source" }, cancellationToken).ConfigureAwait(false);
                var reply = await SendWhileListeningAsync(channel, peer.Name, source, length,
                    fraction => Report(VideoEnhancePhase.Sending, fraction), cancellationToken).ConfigureAwait(false);
                Report(VideoEnhancePhase.Preparing);
                while (true)
                {
                    var message = await reply.ConfigureAwait(false);
                    switch (message.Kind)
                    {
                        case "download":
                            Report(VideoEnhancePhase.Downloading, Math.Clamp(message.Fraction, 0, 1));
                            break;
                        case "plan" when message.Video is { IsValid: true } summary && summary.Mp4 == options.Mp4 && summary.Denoise == options.Denoise:
                            return new RemoteVideoJob(channel, peer.Name, summary, message.LowSpace);
                        default:
                            throw new InvalidDataException($"想定しない通知を受信しました: {message.Kind}");
                    }

                    reply = ReceiveAsync(channel, peer.Name, cancellationToken);
                }
            }).ConfigureAwait(false);
        }
        catch
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// 送りながら相手の返事も待つ。相手が途中で断ったとき（空き容量の不足など）に、送り終えるのを待たず、理由も取りこぼさない。
    /// 戻り値は、送り終えた後に届く次の返事。
    /// </summary>
    private static async Task<Task<RemoteMlMessage>> SendWhileListeningAsync(RemoteMlChannel channel, string computer, Stream source,
        long length, Action<double> progress, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var reply = ReceiveAsync(channel, computer, cancellationToken);
        _ = reply.ContinueWith(task => task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        var sending = channel.SendDataAsync(source, length, progress, stop.Token);
        try
        {
            if (await Task.WhenAny(sending, reply).ConfigureAwait(false) == sending
                || (reply.IsCompletedSuccessfully && (await reply.ConfigureAwait(false)).Kind is "download" or "plan"))
            {
                await sending.ConfigureAwait(false);
                return reply;
            }
        }
        catch (Exception ex) when (RemoteMlProtocol.IsDisconnect(ex))
        {
            await Task.WhenAny(reply, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken)).ConfigureAwait(false);
            if (!reply.IsCompleted) throw;
        }

        await stop.CancelAsync().ConfigureAwait(false);
        await sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await reply.ConfigureAwait(false);
        throw new InvalidDataException("動画を送り終える前に想定しない通知を受信しました。");
    }

    /// <summary>相手が示した理由を、この PC の言語の失敗にする。動画そのものの理由でなければ、どの PC で起きたかも添える。</summary>
    private static Exception? VideoFailure(string? key, string computer) => key switch
    {
        "Text.VideoEnhance.Unsupported" or "Text.VideoEnhance.TooLarge" or "Text.VideoEnhance.NotNeeded" or "Text.VideoEnhance.ReadFailed"
            => new VideoEnhanceException(key),
        "Text.VideoEnhance.NoSpace" or "Text.VideoEnhance.DownloadFailed"
            => new RemoteMlException(RemoteMlError.Failed, computer, LocalizationService.Text(key)),
        _ => null,
    };

    /// <summary>元の動画を送り終え、変換の開始を待っている状態。破棄すると接続を閉じ、相手は変換をやめて受け取った動画を消す。</summary>
    internal sealed class RemoteVideoJob(RemoteMlChannel channel, string computer, VideoEnhanceSummary summary, bool lowSpace) : IAsyncDisposable
    {
        public string Computer { get; } = computer;

        public VideoEnhanceSummary Summary { get; } = summary;

        /// <summary>相手の PC の空き容量が足りなくなる見込みか。</summary>
        public bool LowSpace { get; } = lowSpace;

        /// <summary>
        /// 変換を始めさせ、できた動画を <paramref name="output"/> へ受け取る。
        /// 相手が元の動画を最後まで読み取れなかったと見たときは true を返す。
        /// </summary>
        public Task<bool> ReceiveAsync(string output, IProgress<VideoEnhanceProgress>? progress, CancellationToken cancellationToken)
            => TranslateAsync(Computer, async () =>
            {
                void Report(VideoEnhancePhase phase, double fraction = 0, TimeSpan? remaining = null, int position = 0, bool onCpu = false)
                    => progress?.Report(new(phase, fraction, remaining, Computer, position, onCpu));

                Report(VideoEnhancePhase.Preparing);
                await channel.SendAsync(new RemoteMlMessage { Kind = "start" }, cancellationToken).ConfigureAwait(false);
                while (true)
                {
                    var message = await RemoteMlClient.ReceiveAsync(channel, Computer, cancellationToken).ConfigureAwait(false);
                    switch (message.Kind)
                    {
                        case "queued":
                            Report(VideoEnhancePhase.Queued, position: message.Position);
                            break;
                        case "progress":
                            Report(VideoEnhancePhase.Processing, Math.Clamp(message.Fraction, 0, 1),
                                message.Remaining is >= 0 and < 1e9 ? TimeSpan.FromSeconds(message.Remaining.Value) : null,
                                onCpu: message.OnCpu);
                            break;
                        case "result":
                            if (message.Length <= 0) throw new InvalidDataException("できた動画が空です。");
                            Report(VideoEnhancePhase.Receiving);
                            VideoEnhanceService.EnsureRoom(output, message.Length, spareForConversion: false);
                            await using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true))
                            {
                                await channel.ReceiveDataAsync(file, message.Length, fraction =>
                                {
                                    VideoEnhanceService.EnsureRoom(output, (long)(message.Length * (1 - fraction)), spareForConversion: false);
                                    Report(VideoEnhancePhase.Receiving, fraction);
                                }, cancellationToken).ConfigureAwait(false);
                            }

                            return message.Incomplete;
                        default:
                            throw new InvalidDataException($"想定しない通知を受信しました: {message.Kind}");
                    }
                }
            });

        public ValueTask DisposeAsync() => channel.DisposeAsync();
    }
}
