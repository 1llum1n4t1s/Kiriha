using System.Runtime.InteropServices;
using System.Text;
using Microsoft.ML.OnnxRuntime;

namespace Kiriha.Services;

/// <summary>コマの寸法。推論には、辺を 64 の倍数へ広げた <see cref="PaddedWidth"/>×<see cref="PaddedHeight"/> を使う。</summary>
internal readonly record struct VideoFrameLayout(int Width, int Height, int PaddedWidth, int PaddedHeight)
{
    public int PlaneSize => PaddedWidth * PaddedHeight;

    public static VideoFrameLayout Create(int width, int height, bool align)
        => align ? new(width, height, Align(width), Align(height)) : new(width, height, width, height);

    private static int Align(int value) => (value + 63) / 64 * 64;
}

/// <summary>モデルの出力を受け取る。値は呼び出しの間だけ有効。</summary>
internal delegate void VideoModelOutput(ReadOnlySpan<float> output);

/// <summary>GPU での推論の失敗。同じ GPU を使うセッションを全部作り直すと続けられることがある。</summary>
internal sealed class VideoGpuException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>GPU（DirectML）か CPU で推論するセッション。GPU の失敗は <see cref="VideoGpuException"/> で伝える。</summary>
internal sealed class VideoModelSession : IDisposable
{
    private readonly string _name;
    private readonly InferenceSession _session;
    private readonly IReadOnlyList<string> _outputs;
    private readonly bool _gpu;

    /// <param name="scale">4 倍の出力（名前は output）を、面積の平均で何倍（2 か 3）に縮めて受け取るか。縮めなければ null。</param>
    public VideoModelSession(string path, bool gpu, int? scale = null)
    {
        _name = Path.GetFileName(path);
        _gpu = gpu;
        var model = SplitGridSamples(File.ReadAllBytes(path));
        if (scale is { } value) model = [.. model, .. value == 3 ? ThreeQuartersGraph() : HalvingGraph];
        using var options = new SessionOptions();
        try
        {
            if (gpu)
            {
                options.EnableMemoryPattern = false;
                options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                options.AppendExecutionProvider_DML(GpuAdapters.FindPreferred().Index);
            }

            _session = new InferenceSession(model, options);
            _outputs = scale is null ? _session.OutputNames : [ShrunkOutput];
        }
        catch (OnnxRuntimeException ex) when (gpu)
        {
            throw new VideoGpuException($"{_name}: {ex.Message}", ex);
        }
    }

    private const string ShrunkOutput = "kiriha_shrunk";

    /// <summary>
    /// ONNX のモデルの末尾に足すと、出力を半分に縮める演算（AveragePool）と、その結果の出力が加わるバイト列。
    /// 縮めるのも GPU で行い、GPU から受け取る量を 1/4 にするため。Protocol Buffers は、つないだバイト列を 1 つのメッセージに
    /// まとめて読むので、元のモデルを解析しなくても足せる。
    /// </summary>
    private static readonly byte[] HalvingGraph = Field(7,
    [
        .. Field(1, [.. Field(1, "output"u8), .. Field(2, Encoding.UTF8.GetBytes(ShrunkOutput)), .. Field(4, "AveragePool"u8),
            .. Pair("kernel_shape"u8, 2), .. Pair("strides"u8, 2)]),
        .. ShrunkOutputInfo(),
    ]);

    /// <summary>
    /// <see cref="HalvingGraph"/> と同じ方法で、出力（RGB）を 3/4 に縮める演算を足すバイト列。4×4 画素ごとに、重なる面積で重みを付けた
    /// 3×3 画素の値を畳み込み（Conv）で求め、DepthToSpace で縦横に並べる。
    /// </summary>
    private static byte[] ThreeQuartersGraph()
    {
        float[][] weights = [[0.75f, 0.25f, 0, 0], [0, 0.5f, 0.5f, 0], [0, 0, 0.25f, 0.75f]];
        var kernels = new List<float>();
        for (var channel = 0; channel < 3; channel++)
            foreach (var vertical in weights)
            foreach (var horizontal in weights)
            foreach (var y in vertical)
            foreach (var x in horizontal)
                kernels.Add(y * x);

        return Field(7,
        [
            .. Field(1, [.. Field(1, "output"u8), .. Field(1, "kiriha_weights"u8), .. Field(2, "kiriha_blocks"u8), .. Field(4, "Conv"u8),
                .. Pair("kernel_shape"u8, 4), .. Pair("strides"u8, 4), .. Integer("group"u8, 3)]),
            .. Field(1, [.. Field(1, "kiriha_blocks"u8), .. Field(2, Encoding.UTF8.GetBytes(ShrunkOutput)), .. Field(4, "DepthToSpace"u8),
                .. Integer("blocksize"u8, 3), .. Field(5, [.. Field(1, "mode"u8), .. Field(4, "CRD"u8), 0xA0, 1, 3])]),
            .. Field(5, [0x08, 27, 0x08, 1, 0x08, 4, 0x08, 4, 0x10, 1, .. Field(8, "kiriha_weights"u8),
                .. Field(9, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(kernels)))]),
            .. ShrunkOutputInfo(),
        ]);
    }

    private static byte[] ShrunkOutputInfo() => Field(12, [.. Field(1, Encoding.UTF8.GetBytes(ShrunkOutput)), .. Field(2, Field(1, [0x08, 1]))]);

    /// <summary>同じ値が 2 つ並ぶ属性（ints は 8 番、種類は 20 番で INTS = 7）。</summary>
    private static byte[] Pair(ReadOnlySpan<byte> name, byte value) => Field(5, [.. Field(1, name), 0x40, value, 0x40, value, 0xA0, 1, 7]);

    /// <summary>整数の属性（i は 3 番、種類は INT = 2）。</summary>
    private static byte[] Integer(ReadOnlySpan<byte> name, byte value) => Field(5, [.. Field(1, name), 0x18, value, 0xA0, 1, 2]);

    /// <summary>参照する位置の表を、縦に何等分して画素を集めるか。</summary>
    internal const int GridParts = 4;

    /// <summary>
    /// モデルの GridSample（参照する位置の表に従って画素を集める演算）を、表を縦に <see cref="GridParts"/> 等分した GridSample と、
    /// 結果をつなぐ演算に置き換える。DirectML の GridSample は、表の値が 2^24 個を超えると、超えた分で違う位置を読む
    /// （float で数えられる整数の上限と一致する）。RIFE の表は画素数の 4 倍なので、約 420 万画素を超えるコマの補間が崩れる。
    /// 4 等分なら約 1,678 万画素まで収まる。表は別々の画素を指すので、分けても結果は変わらない。
    /// </summary>
    internal static byte[] SplitGridSamples(byte[] model)
    {
        var number = 0;
        return Rewrite(model, (field, graph) => field != 7 ? null : Field(7, Rewrite(graph,
            (part, node) => part == 1 && IsGridSample(node) ? SplitGridSample(node, $"kiriha_grid{number++}") : null)));
    }

    private static bool IsGridSample(byte[] node)
    {
        var found = false;
        Rewrite(node, (field, content) =>
        {
            found |= field == 4 && content.AsSpan().SequenceEqual("GridSample"u8);
            return null;
        });
        return found;
    }

    private static byte[] SplitGridSample(byte[] node, string name)
    {
        List<byte[]> inputs = [], outputs = [];
        var rest = Rewrite(node, (field, content) =>
        {
            if (field == 1) inputs.Add(content);
            if (field == 2) outputs.Add(content);
            return field is 1 or 2 or 3 ? [] : null;
        });
        var grids = Enumerable.Range(0, GridParts).Select(part => Encoding.UTF8.GetBytes($"{name}_{part}")).ToArray();
        var results = Enumerable.Range(0, GridParts).Select(part => Encoding.UTF8.GetBytes($"{name}_{part}_out")).ToArray();
        return
        [
            .. Field(1, [.. Field(1, inputs[1]), .. grids.SelectMany(grid => Field(2, grid)), .. Field(4, "Split"u8), .. Integer("axis"u8, 1)]),
            .. grids.Zip(results).SelectMany(pair => Field(1, [.. Field(1, inputs[0]), .. Field(1, pair.First), .. Field(2, pair.Second), .. rest])),
            .. Field(1, [.. results.SelectMany(result => Field(1, result)), .. Field(2, outputs[0]), .. Field(4, "Concat"u8), .. Integer("axis"u8, 2)]),
        ];
    }

    /// <summary>
    /// Protocol Buffers のメッセージの項目を順に見て、長さつきの項目を <paramref name="replace"/> の返すバイト列に置き換える。null ならそのまま写す。
    /// </summary>
    private static byte[] Rewrite(byte[] message, Func<int, byte[], byte[]?> replace)
    {
        using var result = new MemoryStream(message.Length);
        for (var position = 0; position < message.Length;)
        {
            var start = position;
            var tag = ReadNumber(message, ref position);
            byte[]? replaced = null;
            switch (tag & 7)
            {
                case 0: ReadNumber(message, ref position); break;
                case 1: position += 8; break;
                case 2:
                    var length = checked((int)ReadNumber(message, ref position));
                    replaced = replace((int)(tag >> 3), message.AsSpan(position, length).ToArray());
                    position += length;
                    break;
                case 5: position += 4; break;
                default: throw new InvalidDataException("ONNX のモデルを読み取れません。");
            }

            result.Write(replaced ?? message.AsSpan(start, position - start));
        }

        return result.ToArray();
    }

    private static ulong ReadNumber(byte[] message, ref int position)
    {
        ulong value = 0;
        for (var shift = 0; ; shift += 7)
        {
            var part = message[position++];
            value |= (ulong)(part & 127) << shift;
            if (part < 128) return value;
        }
    }

    /// <summary>長さつきの Protocol Buffers の項目。</summary>
    internal static byte[] Field(int number, ReadOnlySpan<byte> content)
    {
        var header = new List<byte> { (byte)(number << 3 | 2) };
        var length = content.Length;
        for (; length > 127; length >>= 7) header.Add((byte)(length & 127 | 128));
        return [.. header, (byte)length, .. content];
    }

    /// <summary>1 入力 1 出力のモデルを実行し、出力を <paramref name="consume"/> へ渡す。</summary>
    /// <param name="imageLength">入力の先頭から、画像の値が並ぶ長さ。</param>
    public void Run(float[] input, int imageLength, long[] shape, long expectedLength, VideoModelOutput consume, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var value = OrtValue.CreateTensorValueFromMemory(input, shape);
        using var options = new RunOptions();
        using var registration = cancellationToken.Register(() => options.Terminate = true);
        try
        {
            using var results = _session.Run(options, _session.InputNames, [value], _outputs);
            var output = results[0].GetTensorDataAsSpan<float>();
            if (output.Length != expectedLength) throw new InvalidDataException($"{_name}: unexpected output size");
            if (_gpu && IsLost(input.AsSpan(0, imageLength), output)) throw new VideoGpuException($"{_name}: 出力が空です。");
            consume(output);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OnnxRuntimeException ex) when (_gpu)
        {
            throw new VideoGpuException($"{_name}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// GPU の応答が止まると、失敗にならずに全て 0 の出力が返ることがある。入力がほぼ真っ黒なら、出力が 0 でもおかしくない。
    /// </summary>
    internal static bool IsLost(ReadOnlySpan<float> image, ReadOnlySpan<float> output)
        => !output.ContainsAnyExcept(0f) && image.ContainsAnyExceptInRange(-0.02f, 0.02f);

    public void Dispose() => _session.Dispose();
}

/// <summary>
/// GPU の失敗から立ち直らせながらモデルを動かす。応答が止まった GPU は、使っているセッションを全部破棄するまで作り直せないため、
/// 拡大と補間をまとめて <typeparamref name="T"/> で持つ。作り直すたびにタイルを小さくし、続けて失敗したら CPU に切り替える。
/// </summary>
internal sealed class VideoModelRunner<T>(Func<int, bool, T> open, int tile) : IDisposable where T : class, IDisposable
{
    internal const int MaximumFailures = 3;

    /// <summary>これだけ続けて成功したら、それまでの失敗を数えない。長い動画で、まれな失敗の積み重ねを CPU への切り替えにしない。</summary>
    internal const int ForgetAfter = 300;

    private T? _models;
    private int _failures, _successes;

    public bool OnGpu { get; private set; } = true;

    /// <summary><paramref name="work"/> は、失敗すると最初からやり直す。</summary>
    public void Run(Action<T> work, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                work(_models ??= open(tile, OnGpu));
                if (++_successes >= ForgetAfter) _failures = 0;
                return;
            }
            catch (VideoGpuException ex) when (OnGpu)
            {
                _models?.Dispose();
                _models = null;
                _successes = 0;
                tile = tile > 960 ? 960 : 448;
                OnGpu = ++_failures < MaximumFailures;
                Logger.LogException(OnGpu
                    ? $"GPU での動画処理に失敗したため、GPU を準備し直します（{_failures} 回目）"
                    : "GPU での動画処理に続けて失敗したため、CPU で続けます", ex);
            }
        }
    }

    public void Dispose() => _models?.Dispose();
}

/// <summary>1 本の動画に使うモデル。</summary>
internal sealed class VideoModels(VideoUpscaler? upscaler, VideoInterpolator? interpolator) : IDisposable
{
    public VideoUpscaler? Upscaler => upscaler;

    public VideoInterpolator? Interpolator => interpolator;

    public static VideoModels Open(string? upscaling, int scale, string? interpolation, int width, int height, VideoFrameLayout layout, int tile, bool gpu)
    {
        var upscaler = upscaling is null ? null : new VideoUpscaler(upscaling, scale, width, height, tile, gpu);
        try
        {
            return new VideoModels(upscaler, interpolation is null ? null : new VideoInterpolator(interpolation, layout, gpu));
        }
        catch
        {
            upscaler?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        upscaler?.Dispose();
        interpolator?.Dispose();
    }
}

/// <summary>Real-ESRGAN の 4 倍出力を縮めて、コマを 2 倍か 3 倍に拡大する。</summary>
internal sealed class VideoUpscaler : IDisposable
{
    /// <summary>タイルの周囲に足す幅。畳み込み 34 段ぶんの参照範囲を覆う。</summary>
    private const int Margin = 36;

    private readonly VideoModelSession _session;
    private readonly int _scale, _width, _height, _columns, _rows, _contentWidth, _contentHeight, _tileWidth, _tileHeight;
    private readonly float[] _tile;

    public VideoUpscaler(string model, int scale, int width, int height, int maximumContent, bool gpu)
    {
        _scale = scale;
        _width = width;
        _height = height;
        _columns = (width - 1) / maximumContent + 1;
        _rows = (height - 1) / maximumContent + 1;
        _contentWidth = (width - 1) / _columns + 1;
        _contentHeight = (height - 1) / _rows + 1;
        _tileWidth = _contentWidth + Margin * 2;
        _tileHeight = _contentHeight + Margin * 2;
        _tile = new float[3 * _tileWidth * _tileHeight];
        _session = new VideoModelSession(model, gpu, scale);
    }

    /// <param name="source">R・G・B の面を順に並べた 0～1 の値。</param>
    /// <param name="destination"><paramref name="layout"/> の寸法の面を 3 枚並べたもの。</param>
    public unsafe void Run(float[] source, float[] destination, VideoFrameLayout layout, CancellationToken cancellationToken)
    {
        for (var row = 0; row < _rows; row++)
        for (var column = 0; column < _columns; column++)
        {
            int left = column * _contentWidth, top = row * _contentHeight;
            Parallel.For(0, _tileHeight * 3, line =>
            {
                var (channel, y) = Math.DivRem(line, _tileHeight);
                var from = (channel * _height + Math.Clamp(top + y - Margin, 0, _height - 1)) * _width;
                var to = line * _tileWidth;
                for (var x = 0; x < _tileWidth; x++)
                    _tile[to + x] = source[from + Math.Clamp(left + x - Margin, 0, _width - 1)];
            });

            int contentWidth = Math.Min(_contentWidth, _width - left), contentHeight = Math.Min(_contentHeight, _height - top);
            _session.Run(_tile, _tile.Length, [1, 3, _tileHeight, _tileWidth], 3L * _scale * _scale * _tileWidth * _tileHeight, output =>
            {
                fixed (float* pointer = output)
                {
                    var result = (nint)pointer;
                    var stride = _tileWidth * _scale;
                    Parallel.For(0, contentHeight * _scale * 3, line =>
                    {
                        var (channel, y) = Math.DivRem(line, contentHeight * _scale);
                        var from = (float*)result + (long)((channel * _tileHeight + Margin) * _scale + y) * stride + Margin * _scale;
                        var to = (channel * layout.PaddedHeight + top * _scale + y) * layout.PaddedWidth + left * _scale;
                        for (var x = 0; x < contentWidth * _scale; x++) destination[to + x] = Math.Clamp(from[x], 0f, 1f);
                    });
                }
            }, cancellationToken);
        }
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>RIFE で 2 コマのちょうど中間のコマを作る。</summary>
internal sealed class VideoInterpolator : IDisposable
{
    private readonly VideoModelSession _session;
    private readonly VideoFrameLayout _layout;
    private readonly float[] _input;

    public VideoInterpolator(string model, VideoFrameLayout layout, bool gpu)
    {
        _layout = layout;
        int width = layout.PaddedWidth, height = layout.PaddedHeight, size = layout.PlaneSize;
        _input = new float[checked(size * 11)];
        Array.Fill(_input, 0.5f, size * 6, size);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            _input[size * 7 + y * width + x] = -1f + 2f * x / (width - 1);
            _input[size * 8 + y * width + x] = -1f + 2f * y / (height - 1);
        }

        Array.Fill(_input, 2f / (width - 1), size * 9, size);
        Array.Fill(_input, 2f / (height - 1), size * 10, size);
        _session = new VideoModelSession(model, gpu);
    }

    public void Run(float[] previous, float[] next, float[] destination, CancellationToken cancellationToken)
    {
        var length = _layout.PlaneSize * 3;
        Parallel.Invoke(() => Array.Copy(previous, _input, length), () => Array.Copy(next, 0, _input, length, length));
        _session.Run(_input, length * 2, [1, 11, _layout.PaddedHeight, _layout.PaddedWidth], length,
            output => output.CopyTo(destination), cancellationToken);
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>コマの画素の変換と、場面の切り替わりの判定。</summary>
internal static class VideoFrameMath
{
    private const int ThumbnailSize = 32;

    /// <summary>ffmpeg の gbrp 系（G・B・R の面）を、R・G・B の面の 0～1 の値にする。</summary>
    public static unsafe void Load(byte[] raw, int width, int height, int bits, float[] destination, VideoFrameLayout layout)
    {
        var scale = 1f / ((1 << bits) - 1);
        Parallel.For(0, height * 3, line =>
        {
            var (plane, y) = Math.DivRem(line, height);
            var to = (((plane + 1) % 3) * layout.PaddedHeight + y) * layout.PaddedWidth;
            if (bits == 8)
            {
                var from = line * width;
                for (var x = 0; x < width; x++) destination[to + x] = raw[from + x] * scale;
            }
            else
            {
                fixed (byte* pointer = raw)
                {
                    var from = (ushort*)pointer + (long)line * width;
                    for (var x = 0; x < width; x++) destination[to + x] = from[x] * scale;
                }
            }
        });
    }

    /// <summary><see cref="Load"/> の逆。広げた部分は捨てる。</summary>
    public static unsafe void Store(float[] source, VideoFrameLayout layout, int bits, byte[] raw)
    {
        var (width, height) = (layout.Width, layout.Height);
        float maximum = (1 << bits) - 1;
        Parallel.For(0, height * 3, line =>
        {
            var (plane, y) = Math.DivRem(line, height);
            var from = (((plane + 1) % 3) * layout.PaddedHeight + y) * layout.PaddedWidth;
            if (bits == 8)
            {
                var to = line * width;
                for (var x = 0; x < width; x++) raw[to + x] = (byte)(Math.Clamp(source[from + x], 0f, 1f) * maximum + 0.5f);
            }
            else
            {
                fixed (byte* pointer = raw)
                {
                    var to = (ushort*)pointer + (long)line * width;
                    for (var x = 0; x < width; x++) to[x] = (ushort)(Math.Clamp(source[from + x], 0f, 1f) * maximum + 0.5f);
                }
            }
        });
    }

    /// <summary>広げた部分を端の画素で埋める。</summary>
    public static void FillPadding(float[] frame, VideoFrameLayout layout)
    {
        for (var channel = 0; channel < 3; channel++)
        {
            var plane = channel * layout.PlaneSize;
            if (layout.PaddedWidth > layout.Width)
            {
                for (var y = 0; y < layout.Height; y++)
                {
                    var row = plane + y * layout.PaddedWidth;
                    Array.Fill(frame, frame[row + layout.Width - 1], row + layout.Width, layout.PaddedWidth - layout.Width);
                }
            }

            var last = plane + (layout.Height - 1) * layout.PaddedWidth;
            for (var y = layout.Height; y < layout.PaddedHeight; y++)
                Array.Copy(frame, last, frame, plane + y * layout.PaddedWidth, layout.PaddedWidth);
        }
    }

    /// <summary>場面の比較に使う、明るさだけの縮小画像。</summary>
    public static float[] Thumbnail(float[] frame, VideoFrameLayout layout)
    {
        var result = new float[ThumbnailSize * ThumbnailSize];
        for (var ty = 0; ty < ThumbnailSize; ty++)
        for (var tx = 0; tx < ThumbnailSize; tx++)
        {
            int top = ty * layout.Height / ThumbnailSize, bottom = Math.Max(top + 1, (ty + 1) * layout.Height / ThumbnailSize);
            int left = tx * layout.Width / ThumbnailSize, right = Math.Max(left + 1, (tx + 1) * layout.Width / ThumbnailSize);
            double sum = 0;
            for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
            {
                var index = y * layout.PaddedWidth + x;
                sum += 0.2126 * frame[index] + 0.7152 * frame[layout.PlaneSize + index] + 0.0722 * frame[2 * layout.PlaneSize + index];
            }

            result[ty * ThumbnailSize + tx] = (float)(sum / ((bottom - top) * (right - left)));
        }

        return result;
    }

    /// <summary>場面が切り替わったか。別の場面どうしを補間すると、混ざった絵のコマができる。</summary>
    public static bool IsSceneChange(float[] first, float[] second) => Similarity(first, second) < 0.2;

    /// <summary>縮小画像どうしの構造の近さ（SSIM）。同じなら 1。</summary>
    internal static double Similarity(float[] first, float[] second)
    {
        const int window = 8, step = 4;
        const double c1 = 0.01 * 0.01, c2 = 0.03 * 0.03;
        double total = 0;
        var count = 0;
        for (var top = 0; top + window <= ThumbnailSize; top += step)
        for (var left = 0; left + window <= ThumbnailSize; left += step)
        {
            double a = 0, b = 0, aa = 0, bb = 0, ab = 0;
            for (var y = top; y < top + window; y++)
            for (var x = left; x < left + window; x++)
            {
                double p = first[y * ThumbnailSize + x], q = second[y * ThumbnailSize + x];
                a += p; b += q; aa += p * p; bb += q * q; ab += p * q;
            }

            const int n = window * window;
            a /= n; b /= n;
            var varianceA = aa / n - a * a;
            var varianceB = bb / n - b * b;
            var covariance = ab / n - a * b;
            total += (2 * a * b + c1) * (2 * covariance + c2) / ((a * a + b * b + c1) * (varianceA + varianceB + c2));
            count++;
        }

        return total / count;
    }
}
