using Microsoft.ML.OnnxRuntime;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>動画の高画質化: 動画の情報の読み取り、変換の計画、画素の変換、書きかけの片付け、開始前の確認。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class VideoEnhanceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("kiriha-video-").FullName;

    public VideoEnhanceTests() => VideoEnhanceFiles.DirectoryOverride = _root;

    public void Dispose()
    {
        VideoEnhanceFiles.DirectoryOverride = null;
        GalleryMlService.Enabled = false;
        Directory.Delete(_root, recursive: true);
    }

    private static string Probe(string video, string others = "", string format = "\"duration\":\"12.5\"")
        => """{"streams":[""" + others
            + """{"index":0,"codec_type":"video","width":1920,"height":1080,"r_frame_rate":"30/1","avg_frame_rate":"30/1",""" + video
            + """}],"format":{""" + format + "}}";

    [Theory]
    [InlineData("yuv420p", 8)]
    [InlineData("yuv420p10le", 10)]
    [InlineData("p010le", 10)]
    [InlineData("yuv422p12le", 12)]
    [InlineData("rgb48le", 16)]
    [InlineData("rgb565le", 8)]
    public void 色の深さは画素の形式から決まる(string format, int bits)
        => Assert.Equal(bits, VideoEnhanceService.ParseProbe(Probe($"\"pix_fmt\":\"{format}\"")).BitDepth);

    [Theory]
    [InlineData("smpte170m", "bt601")]
    [InlineData("bt470bg", "bt601")]
    [InlineData("bt2020nc", "bt2020")]
    [InlineData("bt709", "bt709")]
    [InlineData("unknown", "bt709")]
    public void 色の規格は書かれた値か大きさから決まる(string space, string expected)
        => Assert.Equal(expected, VideoEnhanceService.ParseProbe(Probe($"\"pix_fmt\":\"yuv420p\",\"color_space\":\"{space}\"")).Matrix);

    [Fact]
    public void 小さい動画の色の規格は書かれていなければSDの規格になる()
        => Assert.Equal("bt601", VideoEnhanceService.ParseProbe(
            """{"streams":[{"index":0,"codec_type":"video","width":640,"height":480,"pix_fmt":"yuv420p","r_frame_rate":"25/1","avg_frame_rate":"25/1"}]}""").Matrix);

    [Theory]
    [InlineData("\"pix_fmt\":\"yuv420p10le\",\"color_transfer\":\"smpte2084\"", true)]
    [InlineData("\"pix_fmt\":\"yuv420p10le\",\"color_transfer\":\"arib-std-b67\"", true)]
    [InlineData("\"pix_fmt\":\"yuva420p\"", true)]
    [InlineData("\"pix_fmt\":\"yuv420p\",\"tags\":{\"ALPHA_MODE\":\"1\"}", true)]
    [InlineData("\"pix_fmt\":\"yuv420p\",\"color_space\":\"ycgco\"", true)]
    [InlineData("\"pix_fmt\":\"gbrp\",\"color_space\":\"gbr\"", false)]
    [InlineData("\"pix_fmt\":\"yuv420p\",\"side_data_list\":[{\"side_data_type\":\"DOVI configuration record\"}]", true)]
    [InlineData("\"pix_fmt\":\"yuv420p\",\"color_transfer\":\"bt709\"", false)]
    public void 情報を失う動画は対応外と判定する(string video, bool unsupported)
        => Assert.Equal(unsupported, VideoEnhanceService.ParseProbe(Probe(video)).IsUnsupported);

    [Fact]
    public void 回転した動画は縦横と画素の比率を入れ替える()
    {
        var info = VideoEnhanceService.ParseProbe(Probe(
            "\"pix_fmt\":\"yuv420p\",\"sample_aspect_ratio\":\"4:3\",\"side_data_list\":[{\"rotation\":-90}]"));

        Assert.Equal((1080, 1920), (info.Width, info.Height));
        Assert.Equal(new VideoRational(3, 4), info.SampleAspect);
    }

    [Fact]
    public void 容器の切り抜きは回転より前に寸法へ反映する()
    {
        var info = VideoEnhanceService.ParseProbe(Probe(
            "\"pix_fmt\":\"yuv420p\",\"side_data_list\":[{\"rotation\":90},{\"crop_top\":4,\"crop_bottom\":4,\"crop_left\":10,\"crop_right\":0}]"));

        Assert.Equal((1072, 1910), (info.Width, info.Height));
    }

    [Theory]
    [InlineData("mpegts", true)]
    [InlineData("matroska,webm", false)]
    public void TSとPSだけは読む側と保存する側で同じ組を読む(string format, bool aligned)
    {
        var info = VideoEnhanceService.ParseProbe(Probe("\"pix_fmt\":\"yuv420p\"",
            others: "{\"index\":1,\"codec_type\":\"audio\",\"codec_name\":\"aac\"},{\"index\":2,\"codec_type\":\"subtitle\",\"codec_name\":\"ttml\"},",
            format: $"\"duration\":\"5\",\"format_name\":\"{format}\""));
        info = info with { Extras = [info.Extras[0], info.Extras[1] with { Encoder = null }] };
        var plan = VideoEnhanceService.CreatePlan(@"C:\v\a.ts", info, anime: false, -1);

        Assert.Equal(aligned ? ["-map", "0:0", "-map", "0:1", "-c", "copy", "-f", "null", "NUL"] : [],
            VideoEnhanceService.DecodeArguments(plan).SkipWhile(argument => argument != "pipe:1").Skip(1));
        Assert.Equal(aligned ? ["-map", "1:0", "-map", "1:1", "-c", "copy", "-f", "null", "NUL"] : [],
            VideoEnhanceService.EncodeArguments(plan, @"C:\v\out.tmp").SkipWhile(argument => argument != @"file:C:\v\out.tmp").Skip(1));
    }

    [Fact]
    public void つなぎ合わせたTSの長さは時刻の飛びを除いて数える()
    {
        var info = VideoEnhanceService.ParseProbe(Probe("\"pix_fmt\":\"yuv420p\",\"r_frame_rate\":\"25/1\",\"avg_frame_rate\":\"25/1\"",
            format: "\"duration\":\"100\",\"start_time\":\"1\",\"format_name\":\"mpegts\""));

        var measured = VideoEnhanceService.MeasureTiming(info, "1.04,1.00\r\n1.12,1.04\r\n1.08,1.08\r\n101.0,101.0\r\n101.04,101.04\r\n1.0,N/A\r\n1.04,1.04\r\n");

        Assert.Equal(0.04 + (7 * 0.04), measured.Duration, 6);
    }

    [Fact]
    public void 途中から始まるMKVの長さは使わず数えさせる()
        => Assert.Equal(0, VideoEnhanceService.ParseProbe(Probe("\"pix_fmt\":\"yuv420p\",\"tags\":{\"DURATION\":\"00:00:11.000\"}",
            format: "\"start_time\":\"5\",\"format_name\":\"matroska,webm\"")).Duration, 6);

    [Fact]
    public void 長さの書かれていない動画はコマの時刻から決める()
    {
        var info = VideoEnhanceService.ParseProbe(Probe("\"pix_fmt\":\"yuv420p\",\"r_frame_rate\":\"1000/1\",\"avg_frame_rate\":\"1000/1\"", format: ""));
        Assert.Equal(0, info.Duration);

        var measured = VideoEnhanceService.MeasureTiming(info, "0.000,\r\n0.040\r\nN/A\r\n0.120\r\n0.080\r\n");

        Assert.Equal("25/1", measured.Rate.ToString());
        Assert.Equal(0.16, measured.Duration, 6);
        Assert.Throws<VideoEnhanceException>(() => VideoEnhanceService.MeasureTiming(info, "0.000\r\n"));
    }

    [Theory]
    [InlineData(149, 300, true)]
    [InlineData(250, 300, false)]
    [InlineData(17900, 18000, false)]
    public void 最後まで読めなかったかをコマの数で見分ける(long frames, long expected, bool incomplete)
        => Assert.Equal(incomplete, VideoEnhanceService.IsIncomplete(frames, expected, 30));

    [Fact]
    public void ジャケット画像を飛ばして動画を選び字幕と長さも読む()
    {
        var info = VideoEnhanceService.ParseProbe(Probe("\"pix_fmt\":\"yuv420p\",\"field_order\":\"tt\"",
            """{"index":3,"codec_type":"video","width":500,"height":500,"disposition":{"attached_pic":1}},{"index":4,"codec_type":"subtitle","codec_name":"mov_text"},"""));

        Assert.Equal((0, 1920), (info.StreamIndex, info.Width));
        Assert.Equal([(4, false, "srt")], info.Extras.Select(extra => (extra.Index, extra.IsAudio, extra.Encoder)));
        Assert.Equal(12.5, info.Duration);
        Assert.True(info.Interlaced);
    }

    [Fact]
    public void ffmpegが受け付けない色の名前は引き継がない()
    {
        var info = VideoEnhanceService.ParseProbe(Probe(
            "\"pix_fmt\":\"yuv420p\",\"color_primaries\":\"bt709\",\"color_transfer\":\"bt1361\""));

        Assert.Equal("bt709", info.Primaries);
        Assert.Null(info.Transfer);
    }

    [Fact]
    public void 動画の無いファイルは対応外として断る()
    {
        var error = Assert.Throws<VideoEnhanceException>(() => VideoEnhanceService.ParseProbe("""{"streams":[{"index":0,"codec_type":"audio"}]}"""));

        Assert.Equal("Text.VideoEnhance.Unsupported", error.Key);
    }

    [Theory]
    [InlineData("30000/1001", "30000/1001", false, "30000/1001")]
    [InlineData("30/1", "28/1", false, "30/1")]
    [InlineData("90000/1", "2997/100", false, "30000/1001")]
    [InlineData("60/1", "2391/100", false, "24000/1001")]
    [InlineData("50/1", "25/1", true, "25/1")]
    [InlineData("0/0", "120/1", false, "120/1")]
    public void 一定のコマ数はコマを捨てない値になる(string real, string average, bool interlaced, string expected)
        => Assert.Equal(expected, VideoEnhanceService.ChooseRate(VideoRational.Parse(real), VideoRational.Parse(average), interlaced).ToString());

    [Fact]
    public void コマ数が分からない動画は断る()
        => Assert.Throws<VideoEnhanceException>(() => VideoEnhanceService.ChooseRate(default, default, false));

    [Theory]
    [InlineData("yuv420p", "bgr0")]
    [InlineData("yuv420p10le", "gbrp10le")]
    public void 保存は可逆で音声と字幕を写しMP4の字幕だけ置き換える(string format, string stored)
    {
        var info = VideoEnhanceService.ParseProbe(Probe($"\"pix_fmt\":\"{format}\"",
            """{"index":1,"codec_type":"subtitle","codec_name":"ass"},{"index":2,"codec_type":"subtitle","codec_name":"mov_text"},{"index":3,"codec_type":"audio","codec_name":"pcm_bluray","sample_fmt":"s32"},"""));
        info = info with { Extras = [info.Extras[0] with { Encoder = null }, info.Extras[1], info.Extras[2] with { Encoder = info.Extras[2].LosslessEncoder }] };
        var plan = VideoEnhanceService.CreatePlan(@"C:\v\a b.mp4", info, anime: false, -1);

        var arguments = VideoEnhanceService.EncodeArguments(plan, @"C:\v\out.tmp");

        Assert.Equal("ffv1", ValueOf("-c:v"));
        Assert.Equal("copy", ValueOf("-c"));
        Assert.Equal(stored, ValueOf("-pix_fmt"));
        Assert.Equal("60/1", ValueOf("-framerate"));
        Assert.Equal("srt", ValueOf("-c:1"));
        Assert.Equal("pcm_s24le", ValueOf("-c:2"));
        Assert.Contains("1:2", arguments);
        Assert.DoesNotContain("1:1", arguments);
        Assert.Contains(@"file:C:\v\a b.mp4", arguments);
        Assert.Equal(@"file:C:\v\out.tmp", arguments[^1]);

        string ValueOf(string name) => arguments[Array.IndexOf(arguments, name) + 1];
    }

    [Theory]
    [InlineData(1920, "aac", null)]
    [InlineData(4095, "copy", "crop=trunc(iw/2)*2:trunc(ih/2)*2:0:0,")]
    public void MP4はH265とAACで保存する(int width, string audio, string? crop)
    {
        var info = VideoEnhanceService.ParseProbe(Probe("\"pix_fmt\":\"yuv420p10le\"",
            """{"index":1,"codec_type":"audio","codec_name":"opus"},""")) with { Width = width };
        info = info with { Extras = [info.Extras[0] with { Encoder = audio }] };
        var plan = VideoEnhanceService.CreatePlan(@"C:\v\a.mkv", info, anime: false, -1, mp4: true);

        var arguments = VideoEnhanceService.EncodeArguments(plan, @"C:\v\out.tmp");

        Assert.Equal("libx265", ValueOf("-c:v"));
        Assert.Equal("hvc1", ValueOf("-tag:v"));
        Assert.Equal("yuv420p10le", ValueOf("-pix_fmt"));
        Assert.Equal("120", ValueOf("-g"));
        Assert.StartsWith((crop ?? "") + "scale=out_color_matrix=bt709:out_range=tv", ValueOf("-vf"));
        Assert.Equal(audio, ValueOf("-c:1"));
        Assert.Equal(audio == "aac", arguments.Contains("-b:1"));
        Assert.Equal(audio == "aac", arguments.Contains("-filter:1"));
        Assert.DoesNotContain("1:t?", arguments);
        Assert.Equal(["-f", "mp4", "-y", @"file:C:\v\out.tmp"], arguments[^4..]);

        string ValueOf(string name) => arguments[Array.IndexOf(arguments, name) + 1];
    }

    [Theory]
    [InlineData("aac", true, true, "copy,aac")]
    [InlineData("aac", true, true, "aac", 96000)]
    [InlineData("aac", true, true, "aac", 48000, 8)]
    [InlineData("ac3", true, true, "aac")]
    [InlineData("ac3", true, false, "copy,pcm_f32le")]
    [InlineData("ass", false, true, "mov_text")]
    [InlineData("ass", false, false, "copy")]
    public void 音声と字幕は保存の形式に合う順に試す(string codec, bool isAudio, bool mp4, string expected, int sampleRate = 48000, int channels = 6)
        => Assert.Equal(expected.Split(','), VideoEnhanceService.StoreCandidates(new VideoExtraStream(1, isAudio, codec, "copy", "fltp", sampleRate, channels), mp4));

    [Fact]
    public void 音声の周波数とチャンネル数を読み取る()
    {
        var info = VideoEnhanceService.ParseProbe(Probe("\"pix_fmt\":\"yuv420p\"",
            """{"index":1,"codec_type":"audio","codec_name":"aac","sample_rate":"96000","channels":8},"""));

        Assert.Equal((96000, 8), (info.Extras[0].SampleRate, info.Extras[0].Channels));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    [InlineData(16)]
    public void 画素は数値にして戻しても変わらない(int bits)
    {
        const int width = 37, height = 21;
        var raw = new byte[width * height * 3 * (bits == 8 ? 1 : 2)];
        new Random(1).NextBytes(raw);
        if (bits == 10)
            for (var i = 1; i < raw.Length; i += 2) raw[i] &= 3;
        var layout = VideoFrameLayout.Create(width, height, align: true);
        var frame = new float[layout.PlaneSize * 3];
        var result = new byte[raw.Length];

        VideoFrameMath.Load(raw, width, height, bits, frame, layout);
        VideoFrameMath.Store(frame, layout, bits, result);

        Assert.Equal(raw, result);
    }

    [Fact]
    public void 広げた部分は端の画素で埋まる()
    {
        var layout = new VideoFrameLayout(2, 2, 4, 3);
        var frame = new float[layout.PlaneSize * 3];
        for (var channel = 0; channel < 3; channel++)
        {
            var plane = channel * layout.PlaneSize;
            (frame[plane], frame[plane + 1], frame[plane + 4], frame[plane + 5]) = (1, 2, 3, 4 + channel);
        }

        VideoFrameMath.FillPadding(frame, layout);

        Assert.Equal([1, 2, 2, 2, 3, 4, 4, 4, 3, 4, 4, 4], frame[..12]);
        Assert.Equal([3, 6, 6, 6], frame[^4..]);
    }

    [Fact]
    public void 別の絵への切り替わりだけを場面の切り替わりとみなす()
    {
        var layout = VideoFrameLayout.Create(128, 96, align: false);
        var first = Thumbnail((x, y) => MathF.Sin(x * 0.1f) * 0.4f + 0.5f);
        var moved = Thumbnail((x, y) => MathF.Sin((x + 2) * 0.1f) * 0.4f + 0.5f);
        var other = Thumbnail((x, y) => MathF.Sin(y * 0.23f) * 0.4f + 0.5f);

        Assert.Equal(1, VideoFrameMath.Similarity(first, first), 6);
        Assert.False(VideoFrameMath.IsSceneChange(first, moved));
        Assert.True(VideoFrameMath.IsSceneChange(first, other));

        float[] Thumbnail(Func<int, int, float> pixel)
        {
            var frame = new float[layout.PlaneSize * 3];
            for (var i = 0; i < frame.Length; i++)
            {
                var index = i % layout.PlaneSize;
                frame[i] = pixel(index % layout.Width, index / layout.Width);
            }

            return VideoFrameMath.Thumbnail(frame, layout);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 強制終了で残った書きかけだけを消す(bool ours)
    {
        var path = ours ? GalleryMlService.TemporaryPath(Path.Combine(_root, "a.mp4")) : Path.Combine(_root, "大事.mp4");
        var pending = Path.Combine(_root, "pending.txt");
        File.WriteAllText(path, "x");
        File.WriteAllText(pending, path);

        VideoEnhanceService.CleanLeftover();
        VideoEnhanceService.CleanLeftover();

        Assert.Equal(!ours, File.Exists(path));
        Assert.False(File.Exists(pending));
    }

    [Fact]
    public void 変換用のフォルダーが無くても書きかけを控える()
    {
        VideoEnhanceFiles.DirectoryOverride = Path.Combine(_root, "missing");
        using var temporary = new VideoEnhanceService.TemporaryFile(Path.Combine(_root, "a.mp4"));
        Assert.EndsWith(temporary.Path, File.ReadAllText(Path.Combine(_root, "missing", "pending.txt")).TrimEnd());
    }

    private sealed class Models(Action disposed) : IDisposable
    {
        public void Dispose() => disposed();
    }

    [Fact]
    public void GPUの失敗は小さいタイルで準備し直して続ける()
    {
        var opened = new List<(int Tile, bool Gpu)>();
        var disposed = 0;
        using var runner = new VideoModelRunner<Models>((tile, gpu) =>
        {
            Assert.Equal(opened.Count, disposed);
            opened.Add((tile, gpu));
            return new Models(() => disposed++);
        }, 2048);
        var attempts = 0;
        void Work(Models _) { if (++attempts < 3) throw new VideoGpuException("lost"); }

        runner.Run(Work, TestContext.Current.CancellationToken);
        runner.Run(Work, TestContext.Current.CancellationToken);

        Assert.True(runner.OnGpu);
        Assert.Equal([(2048, true), (960, true), (448, true)], opened);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(VideoModelRunner<Models>.ForgetAfter, false)]
    public void GPUで続けて失敗したときだけCPUに切り替える(int successes, bool switches)
    {
        using var runner = new VideoModelRunner<Models>((_, _) => new Models(() => { }), 960);
        for (var failure = 0; failure < VideoModelRunner<Models>.MaximumFailures; failure++)
        {
            var failed = false;
            runner.Run(_ => { if (!failed) { failed = true; throw new VideoGpuException("lost"); } }, TestContext.Current.CancellationToken);
            for (var run = 1; run < successes; run++) runner.Run(_ => { }, TestContext.Current.CancellationToken);
        }

        Assert.Equal(!switches, runner.OnGpu);
    }

    [Fact]
    public void GPUの準備の失敗もやり直し中止したらやり直さない()
    {
        using var stop = new CancellationTokenSource();
        var opened = 0;
        using var runner = new VideoModelRunner<Models>((_, _) =>
        {
            opened++;
            stop.Cancel();
            throw new VideoGpuException("lost");
        }, 960);
        Assert.Throws<OperationCanceledException>(() => runner.Run(_ => { }, stop.Token));
        Assert.Equal(1, opened);
    }

    [Fact]
    public void 受け取りは進んでいる変換がこの後使う分を残せるときだけ続ける()
    {
        const long gb = 1L << 30;
        Assert.True(VideoEnhanceService.HasRoom(16 * gb, 50 * gb, 30 * gb, spareForConversion: true));
        Assert.False(VideoEnhanceService.HasRoom(17 * gb, 50 * gb, 30 * gb, spareForConversion: true));
        Assert.True(VideoEnhanceService.HasRoom(48 * gb, 50 * gb, 0, spareForConversion: false));
        Assert.True(VideoEnhanceService.HasRoom(48 * gb, -1, 30 * gb, spareForConversion: true));
    }

    [Theory]
    [InlineData(0.5f, 0f, true)]
    [InlineData(0f, 0f, false)]
    [InlineData(0.5f, 0.1f, false)]
    public void 絵があるのに出力が全て0なら失われたとみなす(float input, float output, bool lost)
        => Assert.Equal(lost, VideoModelSession.IsLost([0f, input], [0f, output]));

    [Theory]
    [InlineData(3840, 2160, 1080, 3840, 2160)]
    [InlineData(3840, 2160, 720, 3840, 2160)]
    [InlineData(2160, 3840, 720, 2160, 3840)]
    [InlineData(2880, 2160, 720, 2880, 2160)]
    public void 縮小した動画はどちらの大きさでも4Kで保存する(int width, int height, int shrink, int outputWidth, int outputHeight)
    {
        var info = VideoEnhanceService.ParseProbe(
            $$$"""{"streams":[{"index":0,"codec_type":"video","width":{{{width}}},"height":{{{height}}},"pix_fmt":"yuv420p","r_frame_rate":"60/1","avg_frame_rate":"60/1"}],"format":{"duration":"2"}}""");

        var plan = VideoEnhanceService.CreatePlan(@"C:\v\a.mp4", info, anime: false, -1, shrink);

        Assert.Equal((outputWidth, outputHeight), (plan.OutputWidth, plan.OutputHeight));
        Assert.True(plan.Summary.IsValid);
    }

    [Theory]
    [InlineData(0, 0, "scale=w=3840:h=2160:in")]
    [InlineData(0, 1, "scdet,fftdnoiz=sigma=4,scale=w=3840:h=2160:in")]
    [InlineData(720, 2, "scale=w=1280:h=720:flags=lanczos+accurate_rnd+full_chroma_int+full_chroma_inp,format=yuv444p,scdet,fftdnoiz=sigma=8,scale=w=1280:h=720:in")]
    public void ノイズは縮小の後で色を変える前に除く(int shrink, int denoise, string expected)
    {
        var info = VideoEnhanceService.ParseProbe(
            """{"streams":[{"index":0,"codec_type":"video","width":3840,"height":2160,"pix_fmt":"yuv420p","r_frame_rate":"30/1","avg_frame_rate":"30/1"}],"format":{"duration":"2"}}""");
        var plan = VideoEnhanceService.CreatePlan(@"C:\v\a.mp4", info, anime: false, -1, shrink, denoise: (MlDenoise)denoise);

        Assert.StartsWith(expected, VideoEnhanceService.DecodeArguments(plan).SkipWhile(argument => argument != "-vf").ElementAt(1));
    }

    [Fact]
    public void モデルの出力は2画素四方の平均で半分にして受け取れる()
    {
        using var session = new VideoModelSession(CreateIdentityModel(), gpu: false, scale: 2);
        float[] result = [];

        session.Run([1, 2, 5, 6, 3, 4, 7, 8], 8, [1, 1, 2, 4], 2, output => result = output.ToArray(), TestContext.Current.CancellationToken);

        Assert.Equal([2.5f, 6.5f], result);
    }

    [Fact]
    public void モデルの出力は面積の平均で4分の3にして受け取れる()
    {
        using var session = new VideoModelSession(CreateIdentityModel(), gpu: false, scale: 3);
        var input = new float[3 * 4 * 8];
        for (var y = 0; y < 4; y++)
        for (var x = 0; x < 8; x++)
        {
            input[y * 8 + x] = x;
            input[32 + y * 8 + x] = y;
            input[64 + y * 8 + x] = 1;
        }

        float[] result = [];

        session.Run(input, input.Length, [1, 3, 4, 8], 3 * 3 * 6, output => result = output.ToArray(), TestContext.Current.CancellationToken);

        float[] row = [0.25f, 1.5f, 2.75f, 4.25f, 5.5f, 6.75f];
        float[] expected = [.. row, .. row, .. row, .. Enumerable.Repeat(0.25f, 6), .. Enumerable.Repeat(1.5f, 6), .. Enumerable.Repeat(2.75f, 6),
            .. Enumerable.Repeat(1f, 18)];
        Assert.Equal(expected, result);
    }

    [Fact]
    public void 参照する位置の表を分けて集めても結果は変わらない()
    {
        var path = CreateGridSampleModel();
        var model = VideoModelSession.SplitGridSamples(File.ReadAllBytes(path));
        const int width = 4, height = 8;
        var image = Enumerable.Range(0, width * height).Select(value => (float)value).ToArray();
        var grid = new float[width * height * 2];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            grid[(y * width + x) * 2] = 1f - 2f * x / (width - 1);
            grid[(y * width + x) * 2 + 1] = 1f - 2f * y / (height - 1);
        }

        using var session = new InferenceSession(model);
        using var imageValue = OrtValue.CreateTensorValueFromMemory(image, [1, 1, height, width]);
        using var gridValue = OrtValue.CreateTensorValueFromMemory(grid, [1, height, width, 2]);
        using var options = new RunOptions();
        using var results = session.Run(options, ["image", "grid"], [imageValue, gridValue], ["output"]);

        Assert.Equal(VideoModelSession.GridParts, CountText(model, "GridSample"));
        Assert.Equal(1, CountText(File.ReadAllBytes(path), "GridSample"));
        Assert.Equal(image.Reverse(), results[0].GetTensorDataAsSpan<float>().ToArray().Select(value => MathF.Round(value, 3)));

        static int CountText(byte[] data, string text) => System.Text.Encoding.Latin1.GetString(data).Split(text).Length - 1;
    }

    /// <summary>image を grid の位置で読んで output に出すだけのモデル（opset 16、align_corners = 1）。</summary>
    private string CreateGridSampleModel()
    {
        byte[] tensor = [.. VideoModelSession.Field(2, VideoModelSession.Field(1, [0x08, 1]))];
        byte[] model =
        [
            0x08, 8, .. VideoModelSession.Field(8, [0x10, 16]),
            .. VideoModelSession.Field(7,
            [
                .. VideoModelSession.Field(1, [.. VideoModelSession.Field(1, "image"u8), .. VideoModelSession.Field(1, "grid"u8),
                    .. VideoModelSession.Field(2, "output"u8), .. VideoModelSession.Field(3, "sample"u8), .. VideoModelSession.Field(4, "GridSample"u8),
                    .. VideoModelSession.Field(5, [.. VideoModelSession.Field(1, "align_corners"u8), 0x18, 1, 0xA0, 1, 2])]),
                .. VideoModelSession.Field(2, "graph"u8),
                .. VideoModelSession.Field(11, [.. VideoModelSession.Field(1, "image"u8), .. tensor]),
                .. VideoModelSession.Field(11, [.. VideoModelSession.Field(1, "grid"u8), .. tensor]),
                .. VideoModelSession.Field(12, [.. VideoModelSession.Field(1, "output"u8), .. tensor]),
            ]),
        ];
        var path = Path.Combine(_root, "grid.onnx");
        File.WriteAllBytes(path, model);
        return path;
    }

    private string CreateIdentityModel()
    {
        byte[] tensor = [.. VideoModelSession.Field(2, VideoModelSession.Field(1, [0x08, 1]))];
        byte[] model =
        [
            0x08, 8, .. VideoModelSession.Field(8, [0x10, 13]),
            .. VideoModelSession.Field(7,
            [
                .. VideoModelSession.Field(1, [.. VideoModelSession.Field(1, "input"u8), .. VideoModelSession.Field(2, "output"u8),
                    .. VideoModelSession.Field(4, "Identity"u8)]),
                .. VideoModelSession.Field(2, "graph"u8),
                .. VideoModelSession.Field(11, [.. VideoModelSession.Field(1, "input"u8), .. tensor]),
                .. VideoModelSession.Field(12, [.. VideoModelSession.Field(1, "output"u8), .. tensor]),
            ]),
        ];
        var path = Path.Combine(_root, "identity.onnx");
        File.WriteAllBytes(path, model);
        return path;
    }

    [Fact]
    public void 消せない書きかけの控えは残しほかは片付ける()
    {
        var locked = GalleryMlService.TemporaryPath(Path.Combine(_root, "a.mp4"));
        var free = GalleryMlService.TemporaryPath(Path.Combine(_root, "b.mp4"));
        var gone = GalleryMlService.TemporaryPath(Path.Combine(_root, "無いフォルダー", "c.mp4"));
        var pending = Path.Combine(_root, "pending.txt");
        var serial = VideoEnhanceService.VolumeSerial(_root) + "|";
        Assert.NotEqual("|", serial);
        var elsewhere = "00000001|" + free;
        File.WriteAllLines(pending, [serial + locked, elsewhere, serial + free, serial + gone]);
        File.WriteAllText(free, "x");
        using (new FileStream(locked, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            VideoEnhanceService.CleanLeftover();

            Assert.Equal([serial + locked, elsewhere], File.ReadAllLines(pending));
            Assert.False(File.Exists(free));
        }

        VideoEnhanceService.CleanLeftover();

        Assert.False(File.Exists(locked));
        Assert.Equal([elsewhere], File.ReadAllLines(pending));
    }

    [Fact]
    public async Task 動画の情報の読み取りも中止と実行中の判定の対象になる()
    {
        var read = VideoEnhanceService.ReadProbeAsync;
        VideoEnhanceService.ReadProbeAsync = async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return "";
        };
        using var safety = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var planning = VideoEnhanceService.PlanAsync(Path.Combine(_root, "a.mp4"), new(Anime: false, Mp4: true), safety.Token);
            Assert.True(VideoEnhanceService.IsRunning);

            VideoEnhanceService.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => planning);
            Assert.False(safety.IsCancellationRequested);
            Assert.False(VideoEnhanceService.IsRunning);
        }
        finally
        {
            safety.Cancel();
            VideoEnhanceService.ReadProbeAsync = read;
        }
    }

    [Theory]
    [InlineData(8192, 4320, "30/1", "Text.VideoEnhance.TooLarge")]
    [InlineData(4096, 2160, "60/1", "Text.VideoEnhance.NotNeeded")]
    public async Task 断る動画は音声の試し保存より前に断る(int width, int height, string rate, string key)
    {
        var read = VideoEnhanceService.ReadProbeAsync;
        VideoEnhanceService.ReadProbeAsync = (_, _, _) => Task.FromResult(
            $$$"""{"streams":[{"index":0,"codec_type":"video","width":{{{width}}},"height":{{{height}}},"pix_fmt":"yuv420p","r_frame_rate":"{{{rate}}}","avg_frame_rate":"{{{rate}}}"},{"index":1,"codec_type":"audio","codec_name":"aac","sample_fmt":"fltp"}],"format":{"duration":"5"}}""");
        try
        {
            var error = await Assert.ThrowsAsync<VideoEnhanceException>(
                () => VideoEnhanceService.PlanAsync(Path.Combine(_root, "a.mp4"), new(Anime: false, Mp4: true), CancellationToken.None));

            Assert.Equal(key, error.Key);
        }
        finally
        {
            VideoEnhanceService.ReadProbeAsync = read;
        }
    }

    [Fact]
    public void ffmpegは親の終了と一緒に終わらせる()
        => Assert.True(TrustedProcessLauncher.CreatePipedStartInfo(
            Path.Combine(_root, "a.exe"), [], _root, redirectInput: false, redirectOutput: false).KillOnParentExit);

    [Fact]
    public async Task ダウンロードを断ると何もせず元に戻る()
    {
        GalleryMlService.Enabled = true;
        var asked = new List<string>();
        var viewModel = new VideoEnhanceViewModel
        {
            ConfirmRequested = (_, message) =>
            {
                asked.Add(message);
                return Task.FromResult(false);
            },
            NoticeRequested = (_, _) => throw new InvalidOperationException("知らせることは無い"),
        };

        await viewModel.ToggleCommand.ExecuteAsync(Path.Combine(_root, "a.mp4"));

        Assert.Single(asked);
        Assert.False(viewModel.IsBusy);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task 確認の表示中にもう一度押すと中止になり始まらない()
    {
        GalleryMlService.Enabled = true;
        var answer = new TaskCompletionSource<bool>();
        var viewModel = new VideoEnhanceViewModel { ConfirmRequested = (_, _) => answer.Task };
        var first = viewModel.ToggleCommand.ExecuteAsync(Path.Combine(_root, "a.mp4"));
        Assert.True(GalleryMlService.IsProcessing);
        Assert.True(viewModel.IsBusy);

        await viewModel.ToggleCommand.ExecuteAsync(Path.Combine(_root, "b.mp4"));
        answer.SetResult(true);
        await first;

        Assert.False(viewModel.IsBusy);
        Assert.Empty(Directory.GetFiles(_root, "*.exe"));
    }
}
