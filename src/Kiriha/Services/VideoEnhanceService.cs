using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiriha.Services;

internal static partial class VideoEnhanceService
{
    private const int MaximumSide = 4096;
    private const long MaximumPixels = 4096L * 2304;

    private const double MaximumPlausibleRate = 240;

    private const double CompressionEstimate = 0.25;

    private const double Mp4BitsPerPixel = 0.15;

    private const long ReservedBytes = 2L * 1024 * 1024 * 1024;

    private static readonly Lock StateLock = new();
    private static CancellationTokenSource? _job;
    private static Task _running = Task.CompletedTask;

    private static readonly List<(CancellationTokenSource Cancellation, Task Work)> Served = [];

    private static readonly SemaphoreSlim ConversionGate = new(1, 1);

    public static bool IsRunning
    {
        get { lock (StateLock) return _job is not null; }
    }

    public static void Cancel()
    {
        lock (StateLock) _job?.Cancel();
    }

    private static long? _shutdownStarted;

    public static void Shutdown()
    {
        Task running;
        TimeSpan elapsed;
        lock (StateLock)
        {
            elapsed = Stopwatch.GetElapsedTime(_shutdownStarted ??= Stopwatch.GetTimestamp());
            _job?.Cancel();
            foreach (var (cancellation, _) in Served.ToArray()) cancellation.Cancel();
            running = Task.WhenAll([_running, GalleryMlService.CancelForShutdown(), .. Served.Select(item => item.Work)]);
        }

        var remaining = TimeSpan.FromSeconds(10) - elapsed;
        try { running.Wait(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero); }
        catch (AggregateException) { }
        if (running.IsCompleted) lock (StateLock) _shutdownStarted = null;
    }

    public static Task PrepareAsync(IProgress<VideoEnhanceProgress>? progress, CancellationToken cancellationToken)
        => RunJobAsync(async token =>
        {
            await VideoEnhanceFiles.EnsureAsync(
                progress is null ? null : new ImmediateProgress<double>(value => progress.Report(new(VideoEnhancePhase.Downloading, value))),
                token).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    private static readonly string[] InputLimits =
        ["-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,avi,asf,mpegts,mpeg,mpegvideo"];

    internal static Func<string, IEnumerable<string>, CancellationToken, Task<string>> ReadProbeAsync { get; set; }
        = FfmpegProcess.ReadOutputAsync;

    public static Task<VideoEnhancePlan> PlanAsync(string path, VideoEnhanceOptions options, CancellationToken cancellationToken)
        => RunJobAsync(token => ReadPlanAsync(path, options, token), cancellationToken);

    private static async Task<VideoEnhancePlan> ReadPlanAsync(string path, VideoEnhanceOptions options, CancellationToken cancellationToken)
    {
        var source = Path.GetFullPath(path);
        NetworkAuthenticationError.ThrowIfDenied(source, automatic: false);
        var json = await ReadProbeAsync(VideoEnhanceFiles.Ffprobe,
            ["-v", "error", .. InputLimits, "-print_format", "json", "-show_streams", "-show_format", "file:" + source],
            cancellationToken).ConfigureAwait(false);
        var info = ParseProbe(json);
        if (info.IsUnsupported) throw new VideoEnhanceException("Text.VideoEnhance.Unsupported");
        if (info.IsTransport || info.Duration <= 0 || !info.Rate.IsValid || info.Rate.Value > MaximumPlausibleRate)
        {
            var times = await ReadProbeAsync(VideoEnhanceFiles.Ffprobe,
                ["-v", "error", .. InputLimits, "-select_streams", info.StreamIndex.ToString(CultureInfo.InvariantCulture),
                    "-show_entries", "packet=dts_time,pts_time", "-print_format", "csv=p=0", "file:" + source],
                cancellationToken).ConfigureAwait(false);
            info = MeasureTiming(info, times);
        }

        _ = ChooseProcessing(info.Width, info.Height, info.Rate.Value, options.Shrink);
        info = info with { Extras = await ResolveExtrasAsync(source, info.Extras, options.Mp4, cancellationToken).ConfigureAwait(false) };
        return CreatePlan(source, info, options.Anime, FreeBytes(source), options.Shrink, options.Mp4, options.Denoise);
    }

    internal static VideoSourceInfo MeasureTiming(VideoSourceInfo info, string times)
    {
        double start = double.NaN, first = 0, last = 0, previous = 0, spans = 0;
        long count = 0, segments = 0;
        foreach (var line in times.AsSpan().EnumerateLines())
        {
            var comma = line.IndexOf(',');
            var hasTime = Parse(comma < 0 ? line : line[..comma], out var time);
            var hasOrder = Parse(comma < 0 ? line : line[(comma + 1)..].TrimEnd(','), out var order);
            if (!hasTime && !hasOrder) continue;
            if (!hasTime) time = order;
            if (!hasOrder) order = time;
            if (segments == 0 || (info.IsTransport && (order < previous - 1 || order > previous + 10)))
            {
                spans += last - first;
                first = last = time;
                segments++;
            }

            if (double.IsNaN(start)) start = time;
            if (segments == 1) start = Math.Min(start, time);
            first = Math.Min(first, time);
            last = Math.Max(last, time);
            previous = order;
            count++;
        }

        spans += last - first;
        if (count <= segments || spans <= 0) throw new VideoEnhanceException("Text.VideoEnhance.Unsupported");
        var rate = info.Rate.IsValid && info.Rate.Value <= MaximumPlausibleRate ? info.Rate
            : ChooseRate(default, new VideoRational((long)Math.Round((count - segments) / spans * 1000), 1000), info.Interlaced);
        return info with { Rate = rate, Duration = Math.Max(0, start - info.StartTime) + spans + segments / rate.Value };

        static bool Parse(ReadOnlySpan<char> text, out double value)
            => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static async Task<IReadOnlyList<VideoExtraStream>> ResolveExtrasAsync(string source, IReadOnlyList<VideoExtraStream> extras,
        bool mp4, CancellationToken cancellationToken)
    {
        var result = new List<VideoExtraStream>();
        foreach (var extra in extras)
        {
            string? chosen = null;
            foreach (var encoder in StoreCandidates(extra, mp4))
            {
                if (!await CanStoreAsync(source, extra, encoder, mp4, cancellationToken).ConfigureAwait(false)) continue;
                chosen = encoder;
                break;
            }

            result.Add(extra with { Encoder = chosen });
        }

        return result;
    }

    internal static string[] StoreCandidates(VideoExtraStream extra, bool mp4) => (extra.IsAudio, mp4) switch
    {
        (true, true) => extra is { Codec: "aac" or "mp3", SampleRate: <= 48000, Channels: <= 6 } ? ["copy", Mp4AudioEncoder] : [Mp4AudioEncoder],
        (true, false) => ["copy", extra.LosslessEncoder],
        (false, true) => ["mov_text"],
        (false, false) => extra.Encoder is { } encoder ? [encoder] : [],
    };

    private const string Mp4AudioEncoder = "aac";

    private const string Mp4AudioFormat = "aformat=sample_rates=48000|44100|32000|24000|22050|16000|12000|11025|8000"
        + ":channel_layouts=mono|stereo|3.0|4.0|5.0|5.1";

    private static async Task<bool> CanStoreAsync(string source, VideoExtraStream extra, string encoder, bool mp4, CancellationToken cancellationToken)
    {
        try
        {
            await FfmpegProcess.ReadOutputAsync(VideoEnhanceFiles.Ffmpeg,
                ["-hide_banner", "-nostdin", "-v", "error", .. InputLimits, "-i", "file:" + source,
                    "-map", $"0:{extra.Index}", "-c", encoder, .. extra.IsAudio ? (string[])["-frames:a", "1"] : ["-t", "0"],
                    .. mp4 && encoder == Mp4AudioEncoder ? (string[])["-af", Mp4AudioFormat] : [],
                    "-f", mp4 ? "mp4" : "matroska", "-y", "NUL"], cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (IOException ex)
        {
            await Task.Run(() => EnsureReadable(source), cancellationToken).ConfigureAwait(false);
            Logger.Log($"{(mp4 ? "MP4" : "MKV")} へ保存できない形式です（{extra.Codec} → {encoder}）: {ex.Message}", LogLevel.Warning);
            return false;
        }
    }

    private static void EnsureReadable(string path)
    {
        NetworkAuthenticationError.ThrowIfDenied(path, automatic: false);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _ = stream.ReadByte();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NetworkAuthenticationError.RecordDenial(path, ex);
            throw;
        }
    }

    internal static VideoEnhancePlan CreatePlan(string source, VideoSourceInfo info, bool anime, long freeBytes, int shrink = 0,
        bool mp4 = false, MlDenoise denoise = MlDenoise.None)
    {
        if (info.IsUnsupported) throw new VideoEnhanceException("Text.VideoEnhance.Unsupported");
        var (scale, interpolate) = ChooseProcessing(info.Width, info.Height, info.Rate.Value, shrink);
        var (width, height) = Shrink(info.Width, info.Height, shrink);
        return new VideoEnhancePlan(source, info with { Width = width, Height = height }, anime, scale, interpolate, freeBytes)
        {
            Mp4 = mp4,
            Denoise = denoise,
            ShrunkFrom = width == info.Width && height == info.Height ? null : (info.Width, info.Height),
        };
    }

    internal static readonly int[] ShrinkSizes = [1080, SmallShrinkSize];

    internal const int SmallShrinkSize = 720;

    internal static (int Width, int Height) Shrink(int width, int height, int size)
    {
        if (size == 0) return (width, height);
        var ratio = Math.Min(size * 16 / 9d / Math.Max(width, height), (double)size / Math.Min(width, height));
        return ratio >= 1 ? (width, height) : (Even(width * ratio), Even(height * ratio));

        static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);
    }

    private static (int Scale, bool Interpolate) ChooseProcessing(int sourceWidth, int sourceHeight, double rate, int shrink)
    {
        (sourceWidth, sourceHeight) = Shrink(sourceWidth, sourceHeight, shrink);
        if (!Fits(sourceWidth, sourceHeight)) throw new VideoEnhanceException("Text.VideoEnhance.TooLarge");
        var scale = shrink == SmallShrinkSize ? 3 : Fits(sourceWidth * 2, sourceHeight * 2) ? 2 : 1;
        var interpolate = rate <= 31;
        if (scale == 1 && !interpolate) throw new VideoEnhanceException("Text.VideoEnhance.NotNeeded");
        return (scale, interpolate);

        static bool Fits(int width, int height)
            => Math.Max(width, height) <= MaximumSide && (long)width * height <= MaximumPixels;
    }

    internal static VideoSourceInfo ParseProbe(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        JsonElement? video = null;
        var hasFormat = root.TryGetProperty("format", out var container);
        var startTime = hasFormat ? Seconds(container, "start_time") : 0;
        var formatName = hasFormat ? Text(container, "format_name") : "";
        var extras = new List<VideoExtraStream>();
        foreach (var stream in root.GetProperty("streams").EnumerateArray())
        {
            var type = Text(stream, "codec_type");
            if (type is "audio" or "subtitle")
            {
                var codec = Text(stream, "codec_name");
                extras.Add(new VideoExtraStream(stream.GetProperty("index").GetInt32(), type == "audio", codec,
                    codec == "mov_text" ? "srt" : "copy", Text(stream, "sample_fmt"),
                    int.TryParse(Text(stream, "sample_rate"), CultureInfo.InvariantCulture, out var sampleRate) ? sampleRate : 0,
                    Number(stream, "channels")));
            }

            if (type != "video" || video is not null
                || (stream.TryGetProperty("disposition", out var disposition)
                    && disposition.TryGetProperty("attached_pic", out var attached) && attached.GetInt32() == 1)) continue;
            video = stream;
        }

        if (video is not { } v || !v.TryGetProperty("width", out var w) || !v.TryGetProperty("height", out var h)
            || w.GetInt32() < 16 || h.GetInt32() < 16)
            throw new VideoEnhanceException("Text.VideoEnhance.Unsupported");

        int width = w.GetInt32(), height = h.GetInt32();
        var format = Text(v, "pix_fmt");
        var transfer = Text(v, "color_transfer");
        var rotated = false;
        var dolbyVision = false;
        if (v.TryGetProperty("side_data_list", out var sideData))
        {
            foreach (var item in sideData.EnumerateArray())
            {
                if (item.TryGetProperty("rotation", out var rotation))
                    rotated = Math.Abs((int)Math.Round(rotation.GetDouble())) % 180 == 90;
                dolbyVision |= Text(item, "side_data_type").Contains("DOVI", StringComparison.Ordinal);
                width -= Number(item, "crop_left") + Number(item, "crop_right");
                height -= Number(item, "crop_top") + Number(item, "crop_bottom");
            }
        }

        if (width < 16 || height < 16) throw new VideoEnhanceException("Text.VideoEnhance.Unsupported");
        var aspect = VideoRational.Parse(Text(v, "sample_aspect_ratio").Replace(':', '/'));
        if (!aspect.IsValid) aspect = new VideoRational(1, 1);
        if (rotated)
        {
            (width, height) = (height, width);
            aspect = new VideoRational(aspect.Denominator, aspect.Numerator);
        }

        var interlaced = Text(v, "field_order") is "tt" or "bb" or "tb" or "bt";
        var duration = Seconds(v, "duration");
        if (duration <= 0 && TimeSpan.TryParse(Tag(v, "DURATION").Split('.')[0], CultureInfo.InvariantCulture, out var tagged))
            duration = tagged.TotalSeconds;
        if (duration <= 0 && hasFormat) duration = Seconds(container, "duration");
        if (formatName.StartsWith("matroska", StringComparison.Ordinal) && startTime > 1) duration = 0;

        var real = VideoRational.Parse(Text(v, "r_frame_rate"));
        var average = VideoRational.Parse(Text(v, "avg_frame_rate"));
        var isRgb = format.StartsWith("gbr", StringComparison.Ordinal) || format.Contains("rgb", StringComparison.Ordinal)
            || format.Contains("bgr", StringComparison.Ordinal);
        var matrix = Matrix(Text(v, "color_space"), v.GetProperty("width").GetInt32(), v.GetProperty("height").GetInt32());
        return new VideoSourceInfo(v.GetProperty("index").GetInt32(), width, height, BitDepth(format), duration,
            real.IsValid || average.IsValid ? ChooseRate(real, average, interlaced) : default,
            aspect, interlaced, isRgb, matrix ?? "bt709",
            Known(Text(v, "color_primaries"), KnownPrimaries), Known(transfer, KnownTransfers),
            IsUnsupported: dolbyVision || transfer is "smpte2084" or "arib-std-b67" || HasAlpha(format)
                || Tag(v, "alpha_mode") == "1" || (matrix is null && !isRgb), extras, startTime, formatName is "mpegts" or "mpeg");

        static string? Known(string value, string[] names) => names.Contains(value) ? value : null;
    }

    private static readonly string[] KnownPrimaries =
        ["bt709", "bt470m", "bt470bg", "smpte170m", "smpte240m", "film", "bt2020", "smpte428", "smpte431", "smpte432", "ebu3213"];
    private static readonly string[] KnownTransfers =
        ["bt709", "bt470m", "bt470bg", "smpte170m", "smpte240m", "linear", "log100", "log316", "iec61966-2-4", "bt1361e",
         "iec61966-2-1", "bt2020-10", "bt2020-12", "smpte428"];

    private static string Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string Tag(JsonElement stream, string name)
        => stream.TryGetProperty("tags", out var tags)
            ? tags.EnumerateObject().FirstOrDefault(tag => tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is
                { Value.ValueKind: JsonValueKind.String } found ? found.Value.GetString() ?? "" : ""
            : "";

    private static int Number(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;

    private static double Seconds(JsonElement element, string name)
        => double.TryParse(Text(element, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
           && double.IsFinite(value) ? value : 0;

    private static bool HasAlpha(string format)
        => format.StartsWith("yuva", StringComparison.Ordinal) || format.StartsWith("gbrap", StringComparison.Ordinal)
           || format.StartsWith("ya", StringComparison.Ordinal)
           || format.Contains("rgba", StringComparison.Ordinal) || format.Contains("bgra", StringComparison.Ordinal)
           || format is "argb" or "abgr" or "pal8" || format.StartsWith("ayuv", StringComparison.Ordinal) || format == "vuya";

    private static int BitDepth(string format)
    {
        if (format.Contains("p010", StringComparison.Ordinal) || format.Contains("p210", StringComparison.Ordinal)
            || format.Contains("p410", StringComparison.Ordinal) || format.Contains("2rgb10", StringComparison.Ordinal)
            || format.Contains("2bgr10", StringComparison.Ordinal) || format.StartsWith("y210", StringComparison.Ordinal)
            || format.StartsWith("xv30", StringComparison.Ordinal) || format.StartsWith("v30x", StringComparison.Ordinal)) return 10;
        if (format.Contains("p9", StringComparison.Ordinal) || format.Contains("p10", StringComparison.Ordinal)
            || format.StartsWith("gray9", StringComparison.Ordinal) || format.StartsWith("gray10", StringComparison.Ordinal)) return 10;
        if (format.Contains("p12", StringComparison.Ordinal) || format.Contains("p012", StringComparison.Ordinal)
            || format.StartsWith("gray12", StringComparison.Ordinal) || format.StartsWith("y212", StringComparison.Ordinal)
            || format.StartsWith("xv36", StringComparison.Ordinal)) return 12;
        var multiByte = format.EndsWith("le", StringComparison.Ordinal) || format.EndsWith("be", StringComparison.Ordinal);
        return multiByte && !format.StartsWith("rgb5", StringComparison.Ordinal) && !format.StartsWith("bgr5", StringComparison.Ordinal) ? 16 : 8;
    }

    private static string? Matrix(string value, int width, int height) => value switch
    {
        "bt709" or "fcc" or "smpte240m" => value,
        "smpte170m" or "bt470bg" => "bt601",
        "bt2020nc" or "bt2020c" => "bt2020",
        "" or "unknown" or "reserved" => width >= 1280 || height >= 720 ? "bt709" : "bt601",
        _ => null,
    };

    private static readonly VideoRational[] StandardRates =
        [new(24000, 1001), new(24, 1), new(25, 1), new(30000, 1001), new(30, 1), new(50, 1), new(60000, 1001), new(60, 1)];

    internal static VideoRational ChooseRate(VideoRational real, VideoRational average, bool interlaced)
    {
        if (!average.IsValid) average = real;
        if (!average.IsValid) throw new VideoEnhanceException("Text.VideoEnhance.Unsupported");
        if (real.IsValid && !interlaced
            && (Math.Abs(real.Value / average.Value - 1) < 0.05 || (real.Value <= 31 && real.Value > average.Value))) return real;
        foreach (var rate in StandardRates)
        {
            if (rate.Value >= average.Value * 0.995) return rate;
        }

        return average;
    }

    public static Task<VideoEnhanceResult> RunAsync(VideoEnhancePlan plan, string memoryMode, IProgress<VideoEnhanceProgress>? progress,
        CancellationToken cancellationToken)
        => RunJobAsync(token => ConvertAsync(plan, memoryMode, progress, token), cancellationToken);

    private static async Task<T> RunJobAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var job = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<T> task;
        lock (StateLock)
        {
            if (_job is not null) throw new VideoEnhanceException("Text.VideoEnhance.Busy");
            _job = job;
            _running = task = Task.Run(() => work(job.Token), CancellationToken.None);
        }

        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            lock (StateLock) _job = null;
        }
    }

    private static async Task<VideoEnhanceResult> ConvertAsync(VideoEnhancePlan plan, string memoryMode, IProgress<VideoEnhanceProgress>? progress,
        CancellationToken cancellationToken)
    {
        NetworkAuthenticationError.ThrowIfDenied(plan.Source, automatic: false);
        using var awake = new SleepBlocker("Kiriha: video enhancement");
        using var temporary = new TemporaryFile(plan.Source);
        try
        {
            if (!await ConversionGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                progress?.Report(new(VideoEnhancePhase.Queued, 0, Computer: Environment.MachineName, Position: 1));
                await ConversionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                progress?.Report(new(VideoEnhancePhase.Preparing, 0));
            }

            bool isIncomplete;
            try { isIncomplete = await ConvertCoreAsync(plan, memoryMode, temporary.Path, progress, cancellationToken).ConfigureAwait(false); }
            finally { ConversionGate.Release(); }
            progress?.Report(new(VideoEnhancePhase.Processing, 1));
            return new(Publish(temporary.Path, plan.Source, plan.Summary, cancellationToken), isIncomplete);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(temporary.Path, ex))
        {
            throw;
        }
    }

    private static async Task<bool> ConvertCoreAsync(VideoEnhancePlan plan, string memoryMode, string output,
        IProgress<VideoEnhanceProgress>? progress, CancellationToken cancellationToken)
    {
        await VideoEnhanceFiles.EnsureAsync(null, cancellationToken).ConfigureAwait(false);
        var isIncomplete = await ProcessFramesAsync(plan, memoryMode, output, progress, cancellationToken).ConfigureAwait(false);
        return new FileInfo(output).Length > 0 ? isIncomplete : throw ReadFailure("動画の出力が空です。");
    }

    private static string Publish(string temporary, string source, VideoEnhanceSummary summary, CancellationToken cancellationToken)
    {
        using (var stream = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) stream.Flush(flushToDisk: true);
        return GalleryMlService.PublishFile(temporary, source, summary.Label, summary.Mp4 ? ".mp4" : ".mkv", cancellationToken);
    }

    private const long LargeTileMemory = 10L << 30;

    private static async Task<bool> ProcessFramesAsync(VideoEnhancePlan plan, string memoryMode, string output,
        IProgress<VideoEnhanceProgress>? progress, CancellationToken cancellationToken)
    {
        var info = plan.Info;
        var bits = info.BitDepth;
        var bytesPerSample = bits == 8 ? 1 : 2;
        var sourceLayout = VideoFrameLayout.Create(info.Width, info.Height, align: plan.Scale == 1 && plan.Interpolate);
        var layout = VideoFrameLayout.Create(plan.OutputWidth, plan.OutputHeight, align: plan.Interpolate);
        var outputBytes = checked(plan.OutputWidth * plan.OutputHeight * 3 * bytesPerSample);
        var spare = new float[checked(sourceLayout.PlaneSize * 3)];
        var frameLength = checked(layout.PlaneSize * 3);
        var upscaled = plan.Scale > 1 ? new float[frameLength] : [];
        var previous = plan.Interpolate ? new float[frameLength] : [];
        var middle = plan.Interpolate ? new float[frameLength] : [];
        float[] previousThumbnail = [];

        using var decoder = new FfmpegProcess(VideoEnhanceFiles.Ffmpeg, DecodeArguments(plan), readsInput: false, writesOutput: true);
        using var encoder = new FfmpegProcess(VideoEnhanceFiles.Ffmpeg, EncodeArguments(plan, output), readsInput: true, writesOutput: false);
        using var runner = new VideoModelRunner<VideoModels>(
            (tile, gpu) => VideoModels.Open(plan.Scale > 1 ? VideoEnhanceFiles.Upscaling(plan.Anime) : null, plan.Scale,
                plan.Interpolate ? VideoEnhanceFiles.Interpolation : null, info.Width, info.Height, layout, tile, gpu),
            GalleryMlService.NormalizeMemoryMode(memoryMode) switch
            {
                "Low" => 448,
                "High" when GpuAdapters.FindPreferred().DedicatedBytes >= LargeTileMemory => 2048,
                _ => 960,
            });

        await using var writer = new FrameWriter(encoder, outputBytes);
        using var need = new ConversionNeed(output, EstimateBytes(plan));
        var total = Math.Max(1, (long)Math.Round(info.Duration * info.Rate.Value));
        var clock = Stopwatch.StartNew();
        var lastCheck = TimeSpan.Zero;
        long frames = 0;
        await using var reader = new FrameReader(decoder, info, sourceLayout, needsThumbnail: plan.Interpolate, cancellationToken);
        reader.Start(new float[spare.Length]);
        while (await reader.TakeAsync().ConfigureAwait(false) is { } input)
        {
            if (input.IsRepeated)
            {
                reader.Start(input.Pixels);
                if (plan.Interpolate) await writer.RepeatAsync(cancellationToken).ConfigureAwait(false);
                await writer.RepeatAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                reader.Start(spare);
                var current = plan.Scale == 1 ? input.Pixels : upscaled;
                var hasMiddle = false;
                using (await GalleryMlService.AcquireComputeAsync(cancellationToken).ConfigureAwait(false))
                {
                    var interpolates = plan.Interpolate && frames > 0 && !VideoFrameMath.IsSceneChange(previousThumbnail, input.Thumbnail);
                    var before = previous;
                    runner.Run(models =>
                    {
                        models.Upscaler?.Run(input.Pixels, current, layout, cancellationToken);
                        if (models.Interpolator is not { } interpolator) return;
                        VideoFrameMath.FillPadding(current, layout);
                        if (interpolates) interpolator.Run(before, current, middle, cancellationToken);
                    }, cancellationToken);
                    hasMiddle = interpolates;
                }

                if (plan.Interpolate && frames > 0)
                {
                    if (hasMiddle) await writer.WriteAsync(buffer => VideoFrameMath.Store(middle, layout, bits, buffer), cancellationToken).ConfigureAwait(false);
                    else await writer.RepeatAsync(cancellationToken).ConfigureAwait(false);
                }

                await writer.WriteAsync(buffer => VideoFrameMath.Store(current, layout, bits, buffer), cancellationToken).ConfigureAwait(false);
                previousThumbnail = input.Thumbnail;
                spare = input.Pixels;
                if (plan.Interpolate)
                {
                    if (plan.Scale == 1) spare = previous;
                    else upscaled = previous;
                    previous = current;
                }
            }

            frames++;
            var remaining = Math.Max(0, total - frames);
            progress?.Report(new(VideoEnhancePhase.Processing, Math.Min(0.999, (double)frames / total),
                frames >= 5 ? clock.Elapsed / frames * remaining : null, OnCpu: !runner.OnGpu));
            if (clock.Elapsed - lastCheck > TimeSpan.FromSeconds(5))
            {
                lastCheck = clock.Elapsed;
                CheckFreeSpace(output, frames, remaining, need);
            }
        }

        await decoder.CompleteAsync(cancellationToken).ConfigureAwait(false);
        if (frames == 0) throw ReadFailure("動画からコマを読み取れませんでした。");
        if (plan.Interpolate) await writer.RepeatAsync(cancellationToken).ConfigureAwait(false);
        await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
        await encoder.CompleteAsync(cancellationToken).ConfigureAwait(false);
        if (!IsIncomplete(frames, total, info.Rate.Value)) return false;
        Logger.Log($"動画のコマ数が見込みより少なくなりました（{frames}/{total}）: {plan.Source}", LogLevel.Warning);
        return true;
    }

    internal static bool IsIncomplete(long frames, long expected, double rate) => expected - frames > Math.Max(expected * 0.01, rate * 2);

    private static VideoEnhanceException ReadFailure(string detail)
    {
        Logger.Log(detail, LogLevel.Error);
        return new VideoEnhanceException("Text.VideoEnhance.ReadFailed");
    }

    private static void CheckFreeSpace(string output, long frames, long remaining, ConversionNeed need)
    {
        var needed = frames >= 60 ? (double)new FileInfo(output).Length / frames * remaining : 0;
        if (frames >= 60) need.Bytes = (long)needed;
        var free = FreeBytes(output);
        if (free < 0) return;
        if (free < ReservedBytes || needed > free * 1.5) throw new VideoEnhanceException("Text.VideoEnhance.NoSpace");
    }

    internal static string[] DecodeArguments(VideoEnhancePlan plan)
    {
        var info = plan.Info;
        var filters = new StringBuilder();
        if (info.Interlaced) filters.Append("bwdif=mode=send_frame:deint=all,");
        if (plan.Denoise != MlDenoise.None)
        {
            if (plan.ShrunkFrom is not null)
            {
                filters.Append($"scale=w={info.Width}:h={info.Height}:flags=lanczos+accurate_rnd+full_chroma_int+full_chroma_inp,");
                if (!info.IsRgb) filters.Append(info.BitDepth == 8 ? "format=yuv444p," : $"format=yuv444p{info.BitDepth}le,");
            }

            filters.Append("scdet,").Append(plan.Denoise == MlDenoise.Strong ? "fftdnoiz=sigma=8," : "fftdnoiz=sigma=4,");
        }

        filters.Append($"scale=w={info.Width}:h={info.Height}");
        if (!info.IsRgb) filters.Append($":in_color_matrix={info.Matrix}");
        filters.Append($":flags=lanczos+accurate_rnd+full_chroma_int+full_chroma_inp,format={PixelFormat(info.BitDepth)}");
        return ["-hide_banner", "-nostdin", "-v", "error", .. InputLimits, "-i", "file:" + plan.Source,
            "-map", $"0:{info.StreamIndex}", "-vf", filters.ToString(),
            "-fps_mode", "cfr", "-r", info.Rate.ToString(), "-f", "rawvideo", "pipe:1", .. AlignmentOutput(info, input: 0)];
    }

    private static IEnumerable<string> AlignmentOutput(VideoSourceInfo info, int input)
        => !info.IsTransport ? [] :
        [
            "-map", $"{input}:{info.StreamIndex}",
            .. info.Extras.Where(extra => extra.Encoder is not null).SelectMany(extra => (string[])["-map", $"{input}:{extra.Index}"]),
            "-c", "copy", "-f", "null", "NUL",
        ];

    internal static string[] EncodeArguments(VideoEnhancePlan plan, string output)
    {
        var info = plan.Info;
        var color = (plan.Mp4 ? Mp4Filter(plan) : "setparams=range=pc:colorspace=gbr")
            + (info.Primaries is null ? "" : ":color_primaries=" + info.Primaries)
            + (info.Transfer is null ? "" : ":color_trc=" + info.Transfer)
            + $",setsar={info.SampleAspect}";
        List<string> arguments = ["-hide_banner", "-v", "error", "-protocol_whitelist", "file,pipe",
            "-f", "rawvideo", "-pixel_format", PixelFormat(info.BitDepth), "-video_size", $"{plan.OutputWidth}x{plan.OutputHeight}",
            "-framerate", plan.OutputRate.ToString(), "-i", "pipe:0",
            .. InputLimits, "-i", "file:" + plan.Source, "-map_metadata", "1", "-map_chapters", "1", "-map", "0:v:0",
            "-c", "copy", "-vf", color, .. plan.Mp4
                ? (string[])["-c:v", "libx265", "-preset", "medium", "-crf", "16", "-tag:v", "hvc1", "-x265-params", "log-level=error",
                    "-g", Math.Max(1, (int)Math.Round(plan.OutputRate.Value * 2)).ToString(CultureInfo.InvariantCulture), "-pix_fmt", Mp4PixelFormat(info)]
                : ["-c:v", "ffv1", "-level", "3", "-coder", "range_def", "-context", "0", "-g", "1", "-slices", "16", "-slicecrc", "1",
                    "-pix_fmt", info.BitDepth == 8 ? "bgr0" : PixelFormat(info.BitDepth)]];
        var number = 0;
        foreach (var extra in info.Extras)
        {
            if (extra.Encoder is null) continue;
            arguments.AddRange(["-map", $"1:{extra.Index}", $"-c:{++number}", extra.Encoder]);
            if (plan.Mp4 && extra.Encoder == Mp4AudioEncoder) arguments.AddRange([$"-b:{number}", "320k", $"-filter:{number}", Mp4AudioFormat]);
        }

        arguments.AddRange([.. plan.Mp4 ? (string[])["-f", "mp4"] : ["-map", "1:t?", "-f", "matroska"], "-y", "file:" + output, .. AlignmentOutput(info, input: 1)]);
        return [.. arguments];
    }

    private static string Mp4Filter(VideoEnhancePlan plan)
    {
        var crop = plan.OutputWidth % 2 == 0 && plan.OutputHeight % 2 == 0 ? "" : "crop=trunc(iw/2)*2:trunc(ih/2)*2:0:0,";
        return crop + "scale=out_color_matrix=bt709:out_range=tv:flags=lanczos+accurate_rnd+full_chroma_int+full_chroma_inp,format=" + Mp4PixelFormat(plan.Info) + ","
            + "setparams=range=tv:colorspace=bt709";
    }

    private static string Mp4PixelFormat(VideoSourceInfo info) => info.BitDepth == 8 ? "yuv420p" : "yuv420p10le";

    private static string PixelFormat(int bits) => bits == 8 ? "gbrp" : $"gbrp{bits}le";

    private static long EstimateBytes(VideoEnhancePlan plan)
        => (long)((double)plan.OutputWidth * plan.OutputHeight * plan.OutputRate.Value * plan.Info.Duration / 8
                  * (plan.Mp4 ? Mp4BitsPerPixel : 3 * plan.Info.BitDepth * CompressionEstimate));

    internal static VideoEnhanceSummary Summarize(VideoEnhancePlan plan)
        => new(plan.Info.Width, plan.Info.Height, plan.Info.Rate.Value, plan.Scale, plan.Interpolate, EstimateBytes(plan),
            plan.Info.Extras.Any(extra => extra.Encoder is null), plan.ShrunkFrom?.Width ?? 0, plan.ShrunkFrom?.Height ?? 0, plan.Mp4, plan.Denoise);

    internal static bool MayRunOutOfSpace(long estimatedBytes, long freeBytes)
        => freeBytes >= 0 && estimatedBytes + ReservedBytes > freeBytes;

    internal static void EnsureRoom(string path, long length, bool spareForConversion)
    {
        if (length == 0) return;
        var free = FreeBytes(path);
        var needed = spareForConversion && _conversionNeed is { } need && need.Volume == VolumeSerial(path) ? need.Bytes : 0;
        if (!HasRoom(length, free, needed, spareForConversion)) throw new VideoEnhanceException("Text.VideoEnhance.NoSpace");
    }

    internal static bool HasRoom(long length, long freeBytes, long conversionBytes, bool spareForConversion)
        => freeBytes < 0 || length <= freeBytes - conversionBytes - (spareForConversion ? 2 : 1) * ReservedBytes;

    private static volatile ConversionNeed? _conversionNeed;

    private sealed class ConversionNeed : IDisposable
    {
        private long _bytes;

        public ConversionNeed(string output, long bytes)
        {
            Volume = NetworkAuthenticationError.GetAccessRoot(output) is null ? VolumeSerial(output) : "";
            _bytes = bytes;
            _conversionNeed = this;
        }

        public string Volume { get; }

        public long Bytes
        {
            get => Interlocked.Read(ref _bytes);
            set => Interlocked.Exchange(ref _bytes, value);
        }

        public void Dispose() => _conversionNeed = null;
    }

    private static long FreeBytes(string path)
    {
        if (Path.GetDirectoryName(path) is not { } directory) return -1;
        if (GetDiskFreeSpaceEx(directory.TrimEnd('\\') + "\\", out var available, out _, out _)) return (long)Math.Min(available, long.MaxValue);
        var error = new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        if (NetworkAuthenticationError.RecordAccessDenial(path, error)) throw error;
        return -1;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformation(string root, nint name, uint nameLength, out uint serial, out uint maximumComponent,
        out uint flags, nint fileSystemName, uint fileSystemNameLength);

    private static string PendingFile => Path.Combine(VideoEnhanceFiles.Directory, "pending.txt");
    private static readonly Lock PendingLock = new();

    private static readonly HashSet<string> ActiveTemporaries = [];

    internal sealed class TemporaryFile : IDisposable
    {
        private readonly string _entry;

        public TemporaryFile(string sourcePath)
        {
            Path = GalleryMlService.TemporaryPath(sourcePath);
            _entry = VolumeSerial(Path) + "|" + Path;
            if (NetworkAuthenticationError.HasRecentAccessDenial(Path)) NetworkAuthenticationError.ThrowIfAccessDenied(Path, automatic: true);
            lock (PendingLock)
            {
                ActiveTemporaries.Add(_entry);
                UpdatePending(lines => lines.Add(_entry));
            }
        }

        public string Path { get; }

        public static TemporaryFile ForRemote()
        {
            var directory = System.IO.Path.Combine(VideoEnhanceFiles.Directory, "remote");
            System.IO.Directory.CreateDirectory(directory);
            return new TemporaryFile(System.IO.Path.Combine(directory, "video"));
        }

        public void Dispose()
        {
            if (DeleteTemporary(_entry)) ForgetTemporary(_entry);
            lock (PendingLock) ActiveTemporaries.Remove(_entry);
        }
    }

    internal static string VolumeSerial(string path)
    {
        if (Path.GetPathRoot(path) is not { Length: > 0 } root) return "";
        if (GetVolumeInformation(root.TrimEnd('\\') + "\\", 0, 0, out var serial, out _, out _, 0, 0))
            return serial.ToString("X8", CultureInfo.InvariantCulture);
        NetworkAuthenticationError.RecordAccessDenial(path, new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        return "";
    }

    private static void ForgetTemporary(string entry)
    {
        lock (PendingLock) UpdatePending(lines => lines.RemoveAll(line => line == entry));
    }

    private static void UpdatePending(Action<List<string>> change)
    {
        try
        {
            var lines = File.Exists(PendingFile) ? File.ReadAllLines(PendingFile).ToList() : [];
            change(lines);
            if (lines.Count == 0) File.Delete(PendingFile);
            else
            {
                AtomicFile.WriteAllBytes(PendingFile, System.Text.Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, lines) + Environment.NewLine));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log($"変換中のファイルの場所を控えられませんでした: {ex.Message}", LogLevel.Warning);
        }
    }

    private static bool DeleteTemporary(string entry)
    {
        var separator = entry.IndexOf('|');
        var path = entry[(separator + 1)..];
        if (NetworkAuthenticationError.HasRecentAccessDenial(path)) return false;
        if (separator > 0 && VolumeSerial(path) != entry[..separator]) return false;
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NetworkAuthenticationError.RecordAccessDenial(path, ex);
            Logger.Log($"書きかけのファイルを削除できませんでした: {ex.Message}", LogLevel.Warning);
            return ex is DirectoryNotFoundException && NetworkAuthenticationError.GetAccessRoot(path) is null
                && Directory.Exists(Path.GetPathRoot(path));
        }
    }

    internal static void CleanLeftover()
    {
        try
        {
            string[] entries;
            lock (PendingLock)
            {
                if (!File.Exists(PendingFile)) return;
                entries = [.. File.ReadAllLines(PendingFile).Where(entry => !ActiveTemporaries.Contains(entry))];
            }

            foreach (var entry in entries)
            {
                var path = entry[(entry.IndexOf('|') + 1)..];
                if (!Path.IsPathFullyQualified(path) || !GalleryMlService.IsTemporaryName(Path.GetFileName(path)))
                {
                    ForgetTemporary(entry);
                    continue;
                }

                try { NetworkAuthenticationError.ThrowIfAccessDenied(path, automatic: true); }
                catch (IOException) { continue; }

                if (DeleteTemporary(entry)) ForgetTemporary(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Logger.Log($"前回の書きかけのファイルを片付けられませんでした: {ex.Message}", LogLevel.Warning);
        }
    }

    private sealed record InputFrame(float[] Pixels, float[] Thumbnail, bool IsRepeated);

    private sealed class FrameReader(FfmpegProcess decoder, VideoSourceInfo info, VideoFrameLayout layout, bool needsThumbnail,
        CancellationToken cancellationToken) : IAsyncDisposable
    {
        private byte[] _raw = new byte[checked(info.Width * info.Height * 3 * (info.BitDepth == 8 ? 1 : 2))];
        private byte[] _previous = [];
        private Task<InputFrame?> _pending = Task.FromResult<InputFrame?>(null);

        public void Start(float[] pixels) => _pending = Task.Run(() => ReadAsync(pixels), CancellationToken.None);

        public Task<InputFrame?> TakeAsync() => _pending;

        private async Task<InputFrame?> ReadAsync(float[] pixels)
        {
            if (!await decoder.ReadFrameAsync(_raw, cancellationToken).ConfigureAwait(false)) return null;
            if (_raw.AsSpan().SequenceEqual(_previous)) return new(pixels, [], IsRepeated: true);
            VideoFrameMath.Load(_raw, info.Width, info.Height, info.BitDepth, pixels, layout);
            (_previous, _raw) = (_raw, _previous.Length == 0 ? new byte[_raw.Length] : _previous);
            return new(pixels, needsThumbnail ? VideoFrameMath.Thumbnail(pixels, layout) : [], IsRepeated: false);
        }

        public async ValueTask DisposeAsync()
        {
            if (!_pending.IsCompleted) decoder.Stop();
            try { await _pending.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
        }
    }

    private sealed class FrameWriter(FfmpegProcess encoder, int length) : IAsyncDisposable
    {
        private byte[] _next = new byte[length];
        private byte[] _last = new byte[length];
        private Task _pending = Task.CompletedTask;

        public async Task WriteAsync(Action<byte[]> fill, CancellationToken cancellationToken)
        {
            fill(_next);
            await _pending.ConfigureAwait(false);
            (_next, _last) = (_last, _next);
            _pending = encoder.WriteFrameAsync(_last, cancellationToken);
        }

        public async Task RepeatAsync(CancellationToken cancellationToken)
        {
            await _pending.ConfigureAwait(false);
            _pending = encoder.WriteFrameAsync(_last, cancellationToken);
        }

        public Task CompleteAsync(CancellationToken cancellationToken) => _pending.WaitAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            encoder.Stop();
            try { await _pending.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
        }
    }

    private sealed class FfmpegProcess : IDisposable
    {
        private const int ErrorLimit = 4000;
        private readonly Process _process;
        private readonly Task<string> _errors;
        private readonly bool _readsInput;

        public FfmpegProcess(string executable, IEnumerable<string> arguments, bool readsInput, bool writesOutput)
        {
            _readsInput = readsInput;
            _process = Process.Start(TrustedProcessLauncher.CreatePipedStartInfo(executable, arguments, VideoEnhanceFiles.Directory,
                           readsInput, writesOutput))
                       ?? throw new InvalidOperationException($"プロセスを起動できませんでした: {executable}");
            try { _process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            _errors = ReadErrorsAsync(_process.StandardError);
        }

        public static async Task<string> ReadOutputAsync(string executable, IEnumerable<string> arguments, CancellationToken cancellationToken)
        {
            using var process = new FfmpegProcess(executable, arguments, readsInput: false, writesOutput: true);
            var text = await process._process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await process.CompleteAsync(cancellationToken).ConfigureAwait(false);
            return text;
        }

        public async Task<bool> ReadFrameAsync(byte[] frame, CancellationToken cancellationToken)
        {
            var read = await _process.StandardOutput.BaseStream
                .ReadAtLeastAsync(frame, frame.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            if (read == frame.Length) return true;
            if (read == 0) return false;
            await CompleteAsync(cancellationToken).ConfigureAwait(false);
            throw ReadFailure("動画のコマが途中で切れました。");
        }

        public async Task WriteFrameAsync(byte[] frame, CancellationToken cancellationToken)
        {
            try
            {
                await _process.StandardInput.BaseStream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException) when (!cancellationToken.IsCancellationRequested)
            {
                await CompleteAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }

        public async Task CompleteAsync(CancellationToken cancellationToken)
        {
            if (_readsInput)
            {
                try { _process.StandardInput.Close(); }
                catch (IOException) { }
            }

            await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var errors = await _errors.ConfigureAwait(false);
            if (_process.ExitCode != 0)
                throw new IOException(errors.Length > 0 ? errors : $"{Path.GetFileName(_process.StartInfo.FileName)}: exit code {_process.ExitCode}");
            if (errors.Length > 0) Logger.Log($"ffmpeg: {errors}", LogLevel.Warning);
        }

        private static async Task<string> ReadErrorsAsync(StreamReader reader)
        {
            var text = new StringBuilder();
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (text.Length < ErrorLimit) text.AppendLine(line);
            }

            return text.ToString().Trim();
        }

        public void Stop()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(5000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Logger.Log($"ffmpeg を止められませんでした: {ex.Message}", LogLevel.Warning);
            }
        }

        public void Dispose()
        {
            Stop();
            _process.Dispose();
        }
    }
}

internal readonly record struct VideoRational(long Numerator, long Denominator)
{
    public bool IsValid => Numerator > 0 && Denominator > 0;
    public double Value => (double)Numerator / Denominator;

    public string Display => Format(Value);

    public static string Format(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    public static VideoRational Parse(string text)
        => text.Split('/') is [var numerator, var denominator]
           && long.TryParse(numerator, CultureInfo.InvariantCulture, out var n)
           && long.TryParse(denominator, CultureInfo.InvariantCulture, out var d) ? new(n, d) : default;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Numerator}/{Denominator}");
}

internal sealed record VideoSourceInfo(int StreamIndex, int Width, int Height, int BitDepth, double Duration, VideoRational Rate,
    VideoRational SampleAspect, bool Interlaced, bool IsRgb, string Matrix, string? Primaries, string? Transfer, bool IsUnsupported,
    IReadOnlyList<VideoExtraStream> Extras, double StartTime, bool IsTransport);

internal sealed record VideoExtraStream(int Index, bool IsAudio, string Codec, string? Encoder, string SampleFormat,
    int SampleRate = 0, int Channels = 0)
{
    public string LosslessEncoder => SampleFormat switch
    {
        "u8" or "u8p" or "s16" or "s16p" => "pcm_s16le",
        "flt" or "fltp" => "pcm_f32le",
        "dbl" or "dblp" => "pcm_f64le",
        _ => Codec is "pcm_bluray" or "pcm_dvd" ? "pcm_s24le" : "pcm_s32le",
    };
}

internal sealed record VideoEnhanceResult(string Path, bool IsIncomplete);

internal sealed record VideoEnhanceOptions(bool Anime, bool Mp4, MlDenoise Denoise = MlDenoise.None, int Shrink = 0);

internal sealed record VideoEnhancePlan(string Source, VideoSourceInfo Info, bool Anime, int Scale, bool Interpolate, long FreeBytes)
{
    public bool Mp4 { get; init; }

    public MlDenoise Denoise { get; init; }

    public (int Width, int Height)? ShrunkFrom { get; init; }

    public int OutputWidth => Info.Width * Scale;
    public int OutputHeight => Info.Height * Scale;
    public VideoRational OutputRate => Interpolate ? new(Info.Rate.Numerator * 2, Info.Rate.Denominator) : Info.Rate;
    public VideoEnhanceSummary Summary => VideoEnhanceService.Summarize(this);
}

internal sealed record VideoEnhanceSummary(int Width, int Height, double Rate, int Scale, bool Interpolate, long EstimatedBytes, bool TracksDropped,
    int OriginalWidth = 0, int OriginalHeight = 0, bool Mp4 = false,
    MlDenoise Denoise = MlDenoise.None)
{
    private bool IsShrunk => OriginalWidth > 0;

    [JsonIgnore]
    public string Size => IsShrunk
        ? $"{OriginalWidth}×{OriginalHeight} {VideoRational.Format(Rate)} fps → {Width}×{Height}"
        : $"{Width}×{Height} {VideoRational.Format(Rate)} fps";

    [JsonIgnore]
    public string OutputSize => $"{Width * Scale}×{Height * Scale} {VideoRational.Format(OutputRate)} fps";

    [JsonIgnore]
    public string Label => "ML" + (IsShrunk ? $"-{Math.Min(Width, Height)}p" : "")
        + Denoise.Label()
        + (Scale > 1 ? $"-x{Scale}" : "") + (Interpolate ? "-" + VideoRational.Format(OutputRate) + "fps" : "");

    [JsonIgnore]
    public bool IsValid => Width is > 0 and <= ushort.MaxValue && Height is > 0 and <= ushort.MaxValue && Rate is > 0 and < 1e6
        && Scale is (1 or 2 or 3) && EstimatedBytes >= 0
        && OriginalWidth is >= 0 and <= ushort.MaxValue && OriginalHeight is >= 0 and <= ushort.MaxValue
        && Denoise is >= MlDenoise.None and <= MlDenoise.Strong;

    private double OutputRate => Interpolate ? Rate * 2 : Rate;
}

internal enum VideoEnhancePhase
{
    Preparing,
    Connecting,
    Sending,
    Downloading,
    Queued,
    Processing,
    Receiving,
}

internal sealed record VideoEnhanceProgress(VideoEnhancePhase Phase, double Fraction, TimeSpan? Remaining = null, string? Computer = null,
    int Position = 0, bool OnCpu = false);

internal sealed class VideoEnhanceException(string key) : InvalidOperationException(LocalizationService.Text(key))
{
    public string Key { get; } = key;
}
