using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Kiriha.Services;

/// <summary>
/// 動画を AI で拡大し、コマの間を補って、可逆圧縮の別ファイル（FFV1 の MKV）へ保存する。元の動画は変更しない。
/// 読み書きは別プロセスの ffmpeg に任せ、画素は無圧縮のままパイプで受け渡す（途中で圧縮し直さない）。
/// </summary>
internal static partial class VideoEnhanceService
{
    /// <summary>作るコマの大きさの上限（DCI 4K）。これを超えると、補間に要る GPU メモリが一般的な量を超える。</summary>
    private const int MaximumSide = 4096;
    private const long MaximumPixels = 4096L * 2304;

    /// <summary>これを超えるコマ数は、時刻の単位が書かれているだけで実際の値ではない。</summary>
    private const double MaximumPlausibleRate = 240;

    /// <summary>無圧縮の RGB に対する FFV1 の大きさの目安。拡大した絵は滑らかなので、普通の動画より縮む。</summary>
    private const double CompressionEstimate = 0.25;

    /// <summary>変換中に残しておく空き容量。使い切ると Windows やほかのアプリが止まる。</summary>
    private const long ReservedBytes = 2L * 1024 * 1024 * 1024;

    private static readonly Lock StateLock = new();
    private static CancellationTokenSource? _job;
    private static Task _running = Task.CompletedTask;

    public static bool IsRunning
    {
        get { lock (StateLock) return _job is not null; }
    }

    /// <summary>進行中の変換を中止する。</summary>
    public static void Cancel()
    {
        lock (StateLock) _job?.Cancel();
    }

    /// <summary>終了時に、ffmpeg を止めて書きかけのファイルを消すまで待つ。</summary>
    public static void Shutdown()
    {
        Task running;
        lock (StateLock)
        {
            _job?.Cancel();
            running = _running;
        }

        try { running.Wait(TimeSpan.FromSeconds(10)); }
        catch (AggregateException) { }
    }

    /// <summary>必要なファイルを取得して検証する。</summary>
    public static Task PrepareAsync(IProgress<VideoEnhanceProgress>? progress, CancellationToken cancellationToken)
        => RunJobAsync(async token =>
        {
            await VideoEnhanceFiles.EnsureAsync(
                progress is null ? null : new ImmediateProgress<double>(value => progress.Report(new(VideoEnhancePhase.Downloading, value))),
                token).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    /// <summary>
    /// 入力として開いてよい形式。拡張子を偽ったプレイリスト（DASH・concat など）は、書かれた別のファイルや
    /// 共有を開いて認証情報を送ってしまうので、中身が動画そのものの形式だけに限る。
    /// </summary>
    private static readonly string[] InputLimits =
        ["-protocol_whitelist", "file,pipe", "-format_whitelist", "mov,matroska,avi,asf,mpegts,mpeg,mpegvideo"];

    /// <summary>ffprobe の出力の読み取り。テストで実際の ffprobe を動かさないよう差し替えられる。</summary>
    internal static Func<string, IEnumerable<string>, CancellationToken, Task<string>> ReadProbeAsync { get; set; }
        = FfmpegProcess.ReadOutputAsync;

    /// <summary>動画の情報を読み、何をどう変換するかを決める。</summary>
    public static Task<VideoEnhancePlan> PlanAsync(string path, bool anime, CancellationToken cancellationToken)
        => RunJobAsync(token => ReadPlanAsync(path, anime, token), cancellationToken);

    private static async Task<VideoEnhancePlan> ReadPlanAsync(string path, bool anime, CancellationToken cancellationToken)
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
            // ブラウザーの録画などは、長さもコマ数も書かれていないので数える。TS・PS は、つなぎ合わせたものだと
            // 書かれた長さが実際と大きく違い、途中で切れたかを見分けられない。
            var times = await ReadProbeAsync(VideoEnhanceFiles.Ffprobe,
                ["-v", "error", .. InputLimits, "-select_streams", info.StreamIndex.ToString(CultureInfo.InvariantCulture),
                    "-show_entries", "packet=dts_time,pts_time", "-print_format", "csv=p=0", "file:" + source],
                cancellationToken).ConfigureAwait(false);
            info = MeasureTiming(info, times);
        }

        // 断る動画では、音声と字幕の試し保存をしない。
        _ = ChooseProcessing(info);
        info = info with { Extras = await ResolveExtrasAsync(source, info.Extras, cancellationToken).ConfigureAwait(false) };
        return CreatePlan(source, info, anime, FreeBytes(source));
    }

    /// <summary>コマごとの時刻（1 行に「pts,dts」。無い値は N/A）から、長さと一定のコマ数を決める。</summary>
    internal static VideoSourceInfo MeasureTiming(VideoSourceInfo info, string times)
    {
        double start = double.NaN, first = 0, last = 0, previous = 0, spans = 0;
        long count = 0, segments = 0;
        foreach (var line in times.AsSpan().EnumerateLines())
        {
            // 並べ替えのあるコマは pts が前後する。どちらか片方しか無い形式もある。
            var comma = line.IndexOf(',');
            var hasTime = Parse(comma < 0 ? line : line[..comma], out var time);
            var hasOrder = Parse(comma < 0 ? line : line[(comma + 1)..].TrimEnd(','), out var order);
            if (!hasTime && !hasOrder) continue;
            if (!hasTime) time = order;
            if (!hasOrder) order = time;
            // つなぎ目で時刻が飛ぶところは、ffmpeg が続きとして直すのと同じように、飛んだ分を数えない。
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

    /// <summary>
    /// 音声と字幕を MKV へ保存できるか、1 本ずつ実際に試して決める。そのまま写せない音声は伸長した PCM（音は同じ）にし、
    /// それもできないものは除く。
    /// </summary>
    private static async Task<IReadOnlyList<VideoExtraStream>> ResolveExtrasAsync(string source, IReadOnlyList<VideoExtraStream> extras,
        CancellationToken cancellationToken)
    {
        var result = new List<VideoExtraStream>();
        foreach (var extra in extras)
        {
            string? chosen = null;
            string?[] candidates = extra.IsAudio ? ["copy", extra.LosslessEncoder] : [extra.Encoder];
            foreach (var encoder in candidates.OfType<string>())
            {
                if (!await CanStoreAsync(source, extra, encoder, cancellationToken).ConfigureAwait(false)) continue;
                chosen = encoder;
                break;
            }

            result.Add(extra with { Encoder = chosen });
        }

        return result;
    }

    private static async Task<bool> CanStoreAsync(string source, VideoExtraStream extra, string encoder, CancellationToken cancellationToken)
    {
        try
        {
            // TS の AAC などは、最初のデータを読むまで写せるかが決まらない。字幕は末尾まで現れないことがあるので読まない。
            await FfmpegProcess.ReadOutputAsync(VideoEnhanceFiles.Ffmpeg,
                ["-hide_banner", "-nostdin", "-v", "error", .. InputLimits, "-i", "file:" + source,
                    "-map", $"0:{extra.Index}", "-c", encoder, .. extra.IsAudio ? (string[])["-frames:a", "1"] : ["-t", "0"],
                    "-f", "matroska", "-y", "NUL"], cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (IOException ex)
        {
            // 共有の切断や認証の拒否を「保存できない形式」と取り違えないよう、元のファイルを開けることを確かめる。
            await Task.Run(() => EnsureReadable(source), cancellationToken).ConfigureAwait(false);
            Logger.Log($"MKV へ保存できない形式です（{extra.Codec} → {encoder}）: {ex.Message}", LogLevel.Warning);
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

    internal static VideoEnhancePlan CreatePlan(string source, VideoSourceInfo info, bool anime, long freeBytes)
    {
        var (scale, interpolate) = ChooseProcessing(info);
        return new VideoEnhancePlan(source, info, anime, scale, interpolate, freeBytes);
    }

    /// <summary>拡大の倍率と補間の有無を決める。変換できないか、どちらも要らなければ断る。</summary>
    private static (int Scale, bool Interpolate) ChooseProcessing(VideoSourceInfo info)
    {
        if (info.IsUnsupported) throw new VideoEnhanceException("Text.VideoEnhance.Unsupported");
        if (!Fits(info.Width, info.Height)) throw new VideoEnhanceException("Text.VideoEnhance.TooLarge");
        var scale = Fits(info.Width * 2, info.Height * 2) ? 2 : 1;
        // 30 fps までを 2 倍（最大 60 fps）にする。60 fps の動画は、もう十分に滑らか。
        var interpolate = info.Rate.Value <= 31;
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
                // MP4 の字幕だけは MKV に同じ形式が無いため、文字の字幕へ置き換える。
                extras.Add(new VideoExtraStream(stream.GetProperty("index").GetInt32(), type == "audio", codec,
                    codec == "mov_text" ? "srt" : "copy", Text(stream, "sample_fmt")));
            }

            // 曲のジャケットなどの静止画は、動画として扱わない。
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
                // 容器の指定による切り抜きは、ffmpeg が読み取るときに済ませる。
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
        // MKV の映像の長さは、タグにだけ書かれている。
        if (duration <= 0 && TimeSpan.TryParse(Tag(v, "DURATION").Split('.')[0], CultureInfo.InvariantCulture, out var tagged))
            duration = tagged.TotalSeconds;
        if (duration <= 0 && hasFormat) duration = Seconds(container, "duration");
        // MKV の長さは終わりの時刻のことも実際の長さのこともあり、途中から始まる動画では当てにならないので数えさせる。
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
            // HDR は明るさの情報を、透明度つきは透明度を失うので、劣化させるより断る。
            // WebM の透明度は画素の形式に現れず、タグにだけ書かれる。色の規格が扱えないものは、色が変わってしまう。
            IsUnsupported: dolbyVision || transfer is "smpte2084" or "arib-std-b67" || HasAlpha(format)
                || Tag(v, "alpha_mode") == "1" || (matrix is null && !isRgb), extras, startTime, formatName is "mpegts" or "mpeg");

        static string? Known(string value, string[] names) => names.Contains(value) ? value : null;
    }

    // ffmpeg の setparams が受け付ける名前だけを引き継ぐ。それ以外を渡すと、変換を始められない。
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

    /// <summary>色の深さ。作業と保存も同じ深さで行い、階調を減らさない。</summary>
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

    /// <summary>YUV から RGB へ戻すときの規格。書かれていない動画は、再生ソフトと同じく大きさから決める。</summary>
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

    /// <summary>
    /// 一定のコマ数へそろえるときの値。スマートフォンの動画などはコマの間隔が揺れるため、
    /// 平均に近い代表値か、平均を下回らない標準の値を使って、コマを捨てないようにする。
    /// </summary>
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

    /// <summary>計画どおりに変換し、保存先のパスを返す。</summary>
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
            // UI スレッドへ戻らずに進めて、終了時に UI スレッドから待てるようにする。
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
        // 確認している間に差し替えられた実行ファイルやモデルを使わないよう、直前にも確かめる。
        await VideoEnhanceFiles.EnsureAsync(null, cancellationToken).ConfigureAwait(false);
        NetworkAuthenticationError.ThrowIfDenied(plan.Source, automatic: false);
        using var awake = new SleepBlocker("Kiriha: video enhancement");
        var temporary = GalleryMlService.TemporaryPath(plan.Source);
        var pending = RememberTemporary(temporary);
        try
        {
            var isIncomplete = await ProcessFramesAsync(plan, memoryMode, temporary, progress, cancellationToken).ConfigureAwait(false);
            progress?.Report(new(VideoEnhancePhase.Processing, 1));
            await using (var stream = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                if (stream.Length == 0) throw ReadFailure("動画の出力が空です。");
                stream.Flush(flushToDisk: true);
            }

            var label = "ML" + (plan.Scale == 2 ? "-x2" : "")
                + (plan.Interpolate ? "-" + plan.OutputRate.Display + "fps" : "");
            return new(GalleryMlService.PublishFile(temporary, plan.Source, label, ".mkv", cancellationToken), isIncomplete);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(temporary, ex))
        {
            throw;
        }
        finally
        {
            // 消せなかったものは控えに残し、次の起動で消す。
            if (DeleteTemporary(pending)) ForgetTemporary(pending);
        }
    }

    /// <summary>
    /// 大きなタイルを使う GPU の専用メモリの下限。1080p から 4K への拡大と補間を合わせた実測は約 8.4 GB で、
    /// 足りないと GPU の応答が止まり、CPU での処理に変わってしまう。
    /// </summary>
    private const long LargeTileMemory = 10L << 30;

    /// <summary>全部のコマを変換する。元の動画を最後まで読めなかったと見られるときは true を返す。</summary>
    private static async Task<bool> ProcessFramesAsync(VideoEnhancePlan plan, string memoryMode, string output,
        IProgress<VideoEnhanceProgress>? progress, CancellationToken cancellationToken)
    {
        var info = plan.Info;
        var bits = info.BitDepth;
        var bytesPerSample = bits == 8 ? 1 : 2;
        var sourceLayout = VideoFrameLayout.Create(info.Width, info.Height, align: plan.Scale == 1 && plan.Interpolate);
        var layout = VideoFrameLayout.Create(plan.OutputWidth, plan.OutputHeight, align: plan.Interpolate);
        var rawInput = new byte[checked(info.Width * info.Height * 3 * bytesPerSample)];
        var previousRaw = new byte[rawInput.Length];
        var outputBytes = checked(plan.OutputWidth * plan.OutputHeight * 3 * bytesPerSample);
        var source = new float[checked(sourceLayout.PlaneSize * 3)];
        var current = new float[checked(layout.PlaneSize * 3)];
        var previous = plan.Interpolate ? new float[current.Length] : [];
        var middle = plan.Interpolate ? new float[current.Length] : [];
        float[] previousThumbnail = [];

        using var decoder = new FfmpegProcess(VideoEnhanceFiles.Ffmpeg, DecodeArguments(plan), readsInput: false, writesOutput: true);
        using var encoder = new FfmpegProcess(VideoEnhanceFiles.Ffmpeg, EncodeArguments(plan, output), readsInput: true, writesOutput: false);
        using var upscaler = plan.Scale == 2
            ? new VideoUpscaler(VideoEnhanceFiles.Upscaling(plan.Anime), info.Width, info.Height,
                GalleryMlService.NormalizeMemoryMode(memoryMode) switch
                {
                    "Low" => 448,
                    "High" when GpuAdapters.FindPreferred().DedicatedBytes >= LargeTileMemory => 2048,
                    _ => 960,
                })
            : null;
        using var interpolator = plan.Interpolate ? new VideoInterpolator(VideoEnhanceFiles.Interpolation, layout) : null;

        await using var writer = new FrameWriter(encoder, outputBytes);
        var total = Math.Max(1, (long)Math.Round(info.Duration * info.Rate.Value));
        var clock = Stopwatch.StartNew();
        var lastCheck = TimeSpan.Zero;
        long frames = 0;
        while (await decoder.ReadFrameAsync(rawInput, cancellationToken).ConfigureAwait(false))
        {
            var repeated = frames > 0 && rawInput.AsSpan().SequenceEqual(previousRaw);
            if (repeated)
            {
                // 同じ絵が続くところは、計算せずに同じコマを繰り返す。
                if (plan.Interpolate) await writer.RepeatAsync(cancellationToken).ConfigureAwait(false);
                await writer.RepeatAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                float[] thumbnail;
                var hasMiddle = false;
                // 演算の順番は 1 コマごとに取り、長い変換の間も画像の超解像や貸し出しを挟めるようにする。
                using (await GalleryMlService.AcquireComputeAsync(cancellationToken).ConfigureAwait(false))
                {
                    var target = upscaler is null ? current : source;
                    VideoFrameMath.Load(rawInput, info.Width, info.Height, bits, target, sourceLayout);
                    thumbnail = VideoFrameMath.Thumbnail(target, sourceLayout);
                    upscaler?.Run(source, current, layout, cancellationToken);
                    if (interpolator is not null)
                    {
                        VideoFrameMath.FillPadding(current, layout);
                        if (frames > 0 && !VideoFrameMath.IsSceneChange(previousThumbnail, thumbnail))
                        {
                            interpolator.Run(previous, current, middle, cancellationToken);
                            hasMiddle = true;
                        }
                    }
                }

                if (interpolator is not null && frames > 0)
                {
                    if (hasMiddle) await writer.WriteAsync(buffer => VideoFrameMath.Store(middle, layout, bits, buffer), cancellationToken).ConfigureAwait(false);
                    else await writer.RepeatAsync(cancellationToken).ConfigureAwait(false);
                }

                var frame = current;
                await writer.WriteAsync(buffer => VideoFrameMath.Store(frame, layout, bits, buffer), cancellationToken).ConfigureAwait(false);
                previousThumbnail = thumbnail;
                if (interpolator is not null) (previous, current) = (current, previous);
                (previousRaw, rawInput) = (rawInput, previousRaw);
            }

            frames++;
            var remaining = Math.Max(0, total - frames);
            progress?.Report(new(VideoEnhancePhase.Processing, Math.Min(0.999, (double)frames / total),
                frames >= 5 ? clock.Elapsed / frames * remaining : null));
            if (clock.Elapsed - lastCheck > TimeSpan.FromSeconds(5))
            {
                lastCheck = clock.Elapsed;
                CheckFreeSpace(output, frames, remaining);
            }
        }

        await decoder.CompleteAsync(cancellationToken).ConfigureAwait(false);
        if (frames == 0) throw ReadFailure("動画からコマを読み取れませんでした。");
        // 最後のコマの後ろには補う相手が無いので、同じコマを足して元の長さに合わせる。
        if (plan.Interpolate) await writer.RepeatAsync(cancellationToken).ConfigureAwait(false);
        await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
        await encoder.CompleteAsync(cancellationToken).ConfigureAwait(false);
        // 途中で切れた動画でも ffmpeg は成功で終わるので、コマの数で見分ける。
        if (!IsIncomplete(frames, total, info.Rate.Value)) return false;
        Logger.Log($"動画のコマ数が見込みより少なくなりました（{frames}/{total}）: {plan.Source}", LogLevel.Warning);
        return true;
    }

    /// <summary>見込みより 1 % と 2 秒のどちらも超えて少ないか。音声が少し長いだけの動画は含めない。</summary>
    internal static bool IsIncomplete(long frames, long expected, double rate) => expected - frames > Math.Max(expected * 0.01, rate * 2);

    private static VideoEnhanceException ReadFailure(string detail)
    {
        Logger.Log(detail, LogLevel.Error);
        return new VideoEnhanceException("Text.VideoEnhance.ReadFailed");
    }

    /// <summary>何時間も進めてから容量不足で失敗しないよう、足りなくなると分かった時点で止める。</summary>
    private static void CheckFreeSpace(string output, long frames, long remaining)
    {
        var free = FreeBytes(output);
        if (free < 0) return;
        var needed = frames >= 60 ? (double)new FileInfo(output).Length / frames * remaining : 0;
        if (free < ReservedBytes || needed > free * 1.5) throw new VideoEnhanceException("Text.VideoEnhance.NoSpace");
    }

    internal static string[] DecodeArguments(VideoEnhancePlan plan)
    {
        var info = plan.Info;
        var filters = new StringBuilder();
        if (info.Interlaced) filters.Append("bwdif=mode=send_frame:deint=all,");
        filters.Append($"scale=w={info.Width}:h={info.Height}");
        if (!info.IsRgb) filters.Append($":in_color_matrix={info.Matrix}");
        filters.Append($":flags=lanczos+accurate_rnd+full_chroma_int+full_chroma_inp,format={PixelFormat(info.BitDepth)}");
        // -copyts は使わない。つなぎ合わせた TS の時刻の飛びが直されなくなり、後半が失われる。
        return ["-hide_banner", "-nostdin", "-v", "error", .. InputLimits, "-i", "file:" + plan.Source,
            "-map", $"0:{info.StreamIndex}", "-vf", filters.ToString(),
            // 一定の間隔へは出力側でそろえる。fps フィルターは、途中で寸法や色の情報が変わると作り直され、
            // それまでの経過時間を同じ絵で埋め直してしまう。
            "-fps_mode", "cfr", "-r", info.Rate.ToString(), "-f", "rawvideo", "pipe:1", .. AlignmentOutput(info, input: 0)];
    }

    /// <summary>
    /// TS・PS で、映像と音声をそろえるための捨てる出力。ffmpeg は使うストリームだけを見て、先頭を 0 に詰め、つなぎ目の時刻の
    /// 飛びを直す。映像を読む側と音声を写す側で補正が食い違わないよう、どちらにも同じ組を読ませる。
    /// </summary>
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
        var color = "setparams=range=pc:colorspace=gbr"
            + (info.Primaries is null ? "" : ":color_primaries=" + info.Primaries)
            + (info.Transfer is null ? "" : ":color_trc=" + info.Transfer)
            + $",setsar={info.SampleAspect}";
        List<string> arguments = ["-hide_banner", "-v", "error", "-protocol_whitelist", "file,pipe",
            "-f", "rawvideo", "-pixel_format", PixelFormat(info.BitDepth), "-video_size", $"{plan.OutputWidth}x{plan.OutputHeight}",
            "-framerate", plan.OutputRate.ToString(), "-i", "pipe:0",
            .. InputLimits, "-i", "file:" + plan.Source, "-map_metadata", "1", "-map_chapters", "1", "-map", "0:v:0",
            // 音声・字幕・添付は作り直さずに写す。
            "-c", "copy", "-c:v", "ffv1", "-level", "3", "-coder", "range_def", "-context", "0", "-g", "1", "-slices", "16", "-slicecrc", "1",
            // FFV1 の 8 bit の RGB は bgr0 だけ。並べ替えるだけなので値は変わらない。
            "-vf", color, "-pix_fmt", info.BitDepth == 8 ? "bgr0" : PixelFormat(info.BitDepth)];
        var number = 0;
        foreach (var extra in info.Extras)
        {
            if (extra.Encoder is null) continue;
            arguments.AddRange(["-map", $"1:{extra.Index}", $"-c:{++number}", extra.Encoder]);
        }

        arguments.AddRange(["-map", "1:t?", "-f", "matroska", "-y", "file:" + output, .. AlignmentOutput(info, input: 1)]);
        return [.. arguments];
    }

    private static string PixelFormat(int bits) => bits == 8 ? "gbrp" : $"gbrp{bits}le";

    internal static long EstimateBytes(VideoEnhancePlan plan)
        => (long)((double)plan.OutputWidth * plan.OutputHeight * 3 * plan.Info.BitDepth / 8
                  * plan.OutputRate.Value * plan.Info.Duration * CompressionEstimate);

    /// <summary>容量が足りずに途中で止まる見込みか。確認の画面で知らせる。</summary>
    internal static bool MayRunOutOfSpace(VideoEnhancePlan plan)
        => plan.FreeBytes >= 0 && EstimateBytes(plan) + ReservedBytes > plan.FreeBytes;

    /// <summary>保存先の空き容量。分からなければ -1。</summary>
    private static long FreeBytes(string path)
    {
        if (Path.GetDirectoryName(path) is not { } directory) return -1;
        if (GetDiskFreeSpaceEx(directory.TrimEnd('\\') + "\\", out var available, out _, out _)) return (long)Math.Min(available, long.MaxValue);
        // 共有への認証の拒否は「分からない」に変えず、続けて試さないように止める。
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
    private static string? _activeTemporary;

    /// <summary>
    /// 書きかけの場所を控え、控えた行を返す。強制終了で数十 GB のファイルが残ったとき、次の起動で消すため。
    /// 同じドライブ文字に別の USB が挿さっていても見分けられるよう、「ボリュームの番号|パス」の形で書く。
    /// </summary>
    private static string RememberTemporary(string path)
    {
        var entry = VolumeSerial(path) + "|" + path;
        lock (PendingLock)
        {
            _activeTemporary = entry;
            UpdatePending(lines => lines.Add(entry));
        }

        return entry;
    }

    /// <summary>ボリュームの番号。分からなければ空。</summary>
    internal static string VolumeSerial(string path)
        => Path.GetPathRoot(path) is { Length: > 0 } root
           && GetVolumeInformation(root.TrimEnd('\\') + "\\", 0, 0, out var serial, out _, out _, 0, 0)
            ? serial.ToString("X8", CultureInfo.InvariantCulture) : "";

    private static void ForgetTemporary(string entry)
    {
        lock (PendingLock) UpdatePending(lines => lines.RemoveAll(line => line == entry));
    }

    /// <summary>控えを書き換える。<see cref="PendingLock"/> の中で呼ぶ。</summary>
    private static void UpdatePending(Action<List<string>> change)
    {
        try
        {
            var lines = File.Exists(PendingFile) ? File.ReadAllLines(PendingFile).ToList() : [];
            change(lines);
            if (lines.Count == 0) File.Delete(PendingFile);
            else File.WriteAllLines(PendingFile, lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log($"変換中の動画の場所を控えられませんでした: {ex.Message}", LogLevel.Warning);
        }
    }

    /// <summary>書きかけを消す。もう無いと確かめられたときも true。圏外などで分からなければ false。</summary>
    private static bool DeleteTemporary(string entry)
    {
        var separator = entry.IndexOf('|');
        var path = entry[(separator + 1)..];
        if (NetworkAuthenticationError.HasRecentAccessDenial(path)) return false;
        // 控えたときと違うボリュームなら、書きかけはここには無い。元のものが戻るまで控えを残す。
        if (separator > 0 && VolumeSerial(path) != entry[..separator]) return false;
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NetworkAuthenticationError.RecordAccessDenial(path, ex);
            Logger.Log($"書きかけの動画を削除できませんでした: {ex.Message}", LogLevel.Warning);
            // フォルダーごと消された後なら、控えを残しても消すものが無い。ドライブや共有が無いだけのときは残す。
            return ex is DirectoryNotFoundException && NetworkAuthenticationError.GetAccessRoot(path) is null
                && Directory.Exists(Path.GetPathRoot(path));
        }
    }

    /// <summary>前回の強制終了などで残った、書きかけの動画を消す。</summary>
    internal static void CleanLeftover()
    {
        try
        {
            string[] entries;
            lock (PendingLock)
            {
                if (!File.Exists(PendingFile)) return;
                entries = [.. File.ReadAllLines(PendingFile).Where(entry => !IsRunning || entry != _activeTemporary)];
            }

            foreach (var entry in entries)
            {
                // 控えが壊れていても、この機能が作る名前のファイル以外は消さない。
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
            Logger.Log($"前回の書きかけの動画を片付けられませんでした: {ex.Message}", LogLevel.Warning);
        }
    }

    /// <summary>計算と書き込みを並行させるため、2 枚の領域を交互に使って ffmpeg へ渡す。</summary>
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

        /// <summary>直前と同じコマをもう一度書く。</summary>
        public async Task RepeatAsync(CancellationToken cancellationToken)
        {
            await _pending.ConfigureAwait(false);
            _pending = encoder.WriteFrameAsync(_last, cancellationToken);
        }

        public Task CompleteAsync(CancellationToken cancellationToken) => _pending.WaitAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            // 失敗は書き込みを待つ側で伝わっている。ここでは領域を使い終わるのだけを待つ。
            encoder.Stop();
            try { await _pending.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
        }
    }

    /// <summary>窓を出さずに動かす ffmpeg / ffprobe。破棄すると止める。</summary>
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

        /// <summary>1 コマ読む。終わりなら false。</summary>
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
                // 書き込めないのは ffmpeg が先に終わったとき。理由は ffmpeg の出力にある。
                await CompleteAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>入力を閉じて終了を待ち、失敗なら ffmpeg の示した理由を伝える。</summary>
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

/// <summary>分数で表す値（コマ数、画素の縦横比）。</summary>
internal readonly record struct VideoRational(long Numerator, long Denominator)
{
    public bool IsValid => Numerator > 0 && Denominator > 0;
    public double Value => (double)Numerator / Denominator;

    /// <summary>画面とファイル名に出す値。端数は 2 桁まで。</summary>
    public string Display => Value.ToString("0.##", CultureInfo.InvariantCulture);

    public static VideoRational Parse(string text)
        => text.Split('/') is [var numerator, var denominator]
           && long.TryParse(numerator, CultureInfo.InvariantCulture, out var n)
           && long.TryParse(denominator, CultureInfo.InvariantCulture, out var d) ? new(n, d) : default;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Numerator}/{Denominator}");
}

/// <summary>変換する動画の性質。寸法と縦横比は、回転の指定を反映した後のもの。</summary>
internal sealed record VideoSourceInfo(int StreamIndex, int Width, int Height, int BitDepth, double Duration, VideoRational Rate,
    VideoRational SampleAspect, bool Interlaced, bool IsRgb, string Matrix, string? Primaries, string? Transfer, bool IsUnsupported,
    IReadOnlyList<VideoExtraStream> Extras, double StartTime, bool IsTransport);

/// <summary>映像と一緒に保存する音声・字幕。</summary>
/// <param name="Encoder">保存の形式。そのまま写すなら copy、保存できなければ null。</param>
internal sealed record VideoExtraStream(int Index, bool IsAudio, string Codec, string? Encoder, string SampleFormat)
{
    /// <summary>伸長した値をそのまま持てる PCM。</summary>
    public string LosslessEncoder => SampleFormat switch
    {
        "u8" or "u8p" or "s16" or "s16p" => "pcm_s16le",
        "flt" or "fltp" => "pcm_f32le",
        "dbl" or "dblp" => "pcm_f64le",
        // ディスクの 20・24 bit の音声は、32 bit の入れ物に伸長される。
        _ => Codec is "pcm_bluray" or "pcm_dvd" ? "pcm_s24le" : "pcm_s32le",
    };
}

/// <param name="IsIncomplete">元の動画を最後まで読み取れなかったと見られるか。</param>
internal sealed record VideoEnhanceResult(string Path, bool IsIncomplete);

/// <summary>動画をどう変換するか。</summary>
internal sealed record VideoEnhancePlan(string Source, VideoSourceInfo Info, bool Anime, int Scale, bool Interpolate, long FreeBytes)
{
    public int OutputWidth => Info.Width * Scale;
    public int OutputHeight => Info.Height * Scale;
    public VideoRational OutputRate => Interpolate ? new(Info.Rate.Numerator * 2, Info.Rate.Denominator) : Info.Rate;
}

internal enum VideoEnhancePhase
{
    Downloading,
    Processing,
}

internal sealed record VideoEnhanceProgress(VideoEnhancePhase Phase, double Fraction, TimeSpan? Remaining = null);

/// <summary>利用者へ理由を伝える失敗。</summary>
internal sealed class VideoEnhanceException(string key) : InvalidOperationException(LocalizationService.Text(key))
{
    public string Key { get; } = key;
}
