namespace Kiriha.Services;

/// <summary>動画の高画質化を別の PC に任せる処理と、別の PC から受けた変換。</summary>
internal static partial class VideoEnhanceService
{
    /// <summary>
    /// 元の動画を読めることを確かめ、大きさと保存先の空き容量（分からなければ -1）を返す。
    /// 変換の要らない動画を何 GB も送ってから断ることが無いよう、Windows が寸法とフレームレートを読める形式はここで断る。
    /// </summary>
    public static Task<(long Length, long FreeBytes)> InspectAsync(string path, int shrink, CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            var source = Path.GetFullPath(path);
            using var stream = OpenSource(source);
            if (ImageMetadataService.ReadVideoFrame(source) is { } frame) ChooseProcessing(frame.Width, frame.Height, frame.Rate, shrink);
            return (stream.Length, FreeBytes(source));
        }, cancellationToken);

    /// <summary>元の動画を別の PC へ送り、変換の内容を受け取る。</summary>
    public static Task<RemoteMlClient.RemoteVideoJob> SendAsync(string path, RemoteMlPeer remote, string? foundAddress, bool anime, int shrink,
        bool mp4, IProgress<VideoEnhanceProgress>? progress, CancellationToken cancellationToken)
        => RunJobAsync(async token =>
        {
            var source = Path.GetFullPath(path);
            await using var stream = OpenSource(source);
            EnsureWritable(source);
            return await RemoteMlClient.SendVideoAsync(GalleryMlService.GetRemoteIdentity(), remote, stream, stream.Length, anime, shrink, mp4,
                progress, token, foundAddress).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>別の PC に変換させ、できた動画を元の動画の隣へ保存する。</summary>
    public static Task<VideoEnhanceResult> ReceiveAsync(string path, RemoteMlClient.RemoteVideoJob job, IProgress<VideoEnhanceProgress>? progress,
        CancellationToken cancellationToken)
        => RunJobAsync(async token =>
        {
            var source = Path.GetFullPath(path);
            NetworkAuthenticationError.ThrowIfDenied(source, automatic: false);
            using var temporary = new TemporaryFile(source);
            try
            {
                var isIncomplete = await job.ReceiveAsync(temporary.Path, progress, token).ConfigureAwait(false);
                VerifyResult(temporary.Path, job.Computer, job.Summary.Mp4);
                return new VideoEnhanceResult(Publish(temporary.Path, source, job.Summary, token), isIncomplete);
            }
            catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(temporary.Path, ex))
            {
                throw;
            }
        }, cancellationToken);

    /// <summary>受け取ったものが、保存する形式（MP4 か MKV）の形をしているかを確かめる。</summary>
    private static void VerifyResult(string path, string computer, bool mp4)
    {
        Span<byte> header = stackalloc byte[8];
        using var stream = File.OpenRead(path);
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length
            || !(mp4 ? header[4..].SequenceEqual("ftyp"u8) : header.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3])))
            throw new RemoteMlException(RemoteMlError.Failed, computer, "受信した動画の形式が正しくありません。");
    }

    private static FileStream OpenSource(string path)
    {
        NetworkAuthenticationError.ThrowIfDenied(path, automatic: false);
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordDenial(path, ex))
        {
            throw;
        }
    }

    /// <summary>何時間も待った後で保存できないと分かることが無いよう、送る前に保存先へ書けることを確かめる。</summary>
    private static void EnsureWritable(string source)
    {
        var path = GalleryMlService.TemporaryPath(source);
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(path, ex))
        {
            throw;
        }
    }

    /// <summary>この PC で動画を変換する順番を取る。</summary>
    internal static async Task<IDisposable> AcquireConversionAsync(CancellationToken cancellationToken)
    {
        await ConversionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new ConversionSlot();
    }

    private sealed class ConversionSlot : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) ConversionGate.Release();
        }
    }

    /// <summary>別の PC から受けた処理を進める。<see cref="Shutdown"/> が、止めて一時ファイルを消すまで待てるように覚えておく。</summary>
    internal static async Task ServeAsync(Func<Task> work, CancellationTokenSource cancellation)
    {
        (CancellationTokenSource, Task) item;
        lock (StateLock)
        {
            item = (cancellation, Task.Run(work, CancellationToken.None));
            Served.Add(item);
        }

        try
        {
            await item.Item2.ConfigureAwait(false);
        }
        finally
        {
            lock (StateLock) Served.Remove(item);
        }
    }

    /// <summary>別の PC から受けた動画の変換の内容を決める。足りないファイルがあれば取得する。</summary>
    internal static async Task<VideoEnhancePlan> PlanForRemoteAsync(string path, bool anime, int shrink, bool mp4, IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        await VideoEnhanceFiles.EnsureAsync(progress, cancellationToken).ConfigureAwait(false);
        return await ReadPlanAsync(path, anime, shrink, mp4, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>別の PC から受けた動画を変換する。分割の大きさはこの PC の設定に従う。</summary>
    internal static Task<bool> ConvertForRemoteAsync(VideoEnhancePlan plan, string output, IProgress<VideoEnhanceProgress> progress,
        CancellationToken cancellationToken)
        => ConvertCoreAsync(plan, GalleryMlService.MemoryMode, output, progress, cancellationToken);
}
