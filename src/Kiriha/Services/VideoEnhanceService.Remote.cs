namespace Kiriha.Services;

internal static partial class VideoEnhanceService
{
    public static Task<(long Length, long FreeBytes)> InspectAsync(string path, int shrink, CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            var source = Path.GetFullPath(path);
            using var stream = OpenSource(source);
            if (ImageMetadataService.ReadVideoFrame(source) is { } frame) ChooseProcessing(frame.Width, frame.Height, frame.Rate, shrink);
            return (stream.Length, FreeBytes(source));
        }, cancellationToken);

    public static Task<RemoteMlClient.RemoteVideoJob> SendAsync(string path, RemoteMlPeer remote, string? foundAddress, VideoEnhanceOptions options,
        IProgress<VideoEnhanceProgress>? progress, CancellationToken cancellationToken)
        => RunJobAsync(async token =>
        {
            var source = Path.GetFullPath(path);
            await using var stream = OpenSource(source);
            EnsureWritable(source);
            return await RemoteMlClient.SendVideoAsync(GalleryMlService.GetRemoteIdentity(), remote, stream, stream.Length, options,
                progress, token, foundAddress).ConfigureAwait(false);
        }, cancellationToken);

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

    internal static async Task<VideoEnhancePlan> PlanForRemoteAsync(string path, VideoEnhanceOptions options, IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        await VideoEnhanceFiles.EnsureAsync(progress, cancellationToken).ConfigureAwait(false);
        return await ReadPlanAsync(path, options, cancellationToken).ConfigureAwait(false);
    }

    internal static Task<bool> ConvertForRemoteAsync(VideoEnhancePlan plan, string output, IProgress<VideoEnhanceProgress> progress,
        CancellationToken cancellationToken)
        => ConvertCoreAsync(plan, GalleryMlService.MemoryMode, output, progress, cancellationToken);
}
