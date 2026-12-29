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

/// <summary>GPU（DirectML）で推論し、使えないときは CPU でやり直すセッション。</summary>
internal sealed class VideoModelSession : IDisposable
{
    private readonly string _path;
    private InferenceSession _session;
    private bool _gpu;

    public VideoModelSession(string path)
    {
        _path = path;
        try
        {
            _session = Open(path, gpu: true);
            _gpu = true;
        }
        catch (OnnxRuntimeException ex)
        {
            Logger.Log($"GPU を使えないため CPU で動画を処理します: {ex.Message}", LogLevel.Warning);
            _session = Open(path, gpu: false);
        }
    }

    private static InferenceSession Open(string path, bool gpu)
    {
        using var options = new SessionOptions();
        if (gpu)
        {
            // DirectML はメモリパターンと並列実行に対応しない。
            options.EnableMemoryPattern = false;
            options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            options.AppendExecutionProvider_DML(GpuAdapters.FindPreferred().Index);
        }

        return new InferenceSession(path, options);
    }

    /// <summary>1 入力 1 出力のモデルを実行し、出力を <paramref name="consume"/> へ渡す。</summary>
    public void Run(float[] input, long[] shape, long expectedLength, Action<OrtValue> consume, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var value = OrtValue.CreateTensorValueFromMemory(input, shape);
            using var options = new RunOptions();
            using var registration = cancellationToken.Register(() => options.Terminate = true);
            try
            {
                using var results = _session.Run(options, _session.InputNames, [value], _session.OutputNames);
                if (results[0].GetTensorDataAsSpan<float>().Length != expectedLength)
                    throw new InvalidDataException($"{Path.GetFileName(_path)}: unexpected output size");
                consume(results[0]);
                return;
            }
            catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (OnnxRuntimeException ex) when (_gpu)
            {
                Logger.LogException($"GPU での動画処理に失敗したため、CPU で続けます（{Path.GetFileName(_path)}）", ex);
                _session.Dispose();
                _gpu = false;
                _session = Open(_path, gpu: false);
            }
        }
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>Real-ESRGAN の 4 倍出力を縮めて、コマを 2 倍に拡大する。</summary>
internal sealed class VideoUpscaler : IDisposable
{
    /// <summary>タイルの周囲に足す幅。畳み込み 34 段ぶんの参照範囲を覆う。</summary>
    private const int Margin = 36;

    private readonly VideoModelSession _session;
    private readonly int _width, _height, _columns, _rows, _contentWidth, _contentHeight, _tileWidth, _tileHeight;
    private readonly float[] _tile;

    public VideoUpscaler(string model, int width, int height, int maximumContent)
    {
        _width = width;
        _height = height;
        _columns = (width - 1) / maximumContent + 1;
        _rows = (height - 1) / maximumContent + 1;
        _contentWidth = (width - 1) / _columns + 1;
        _contentHeight = (height - 1) / _rows + 1;
        // 寸法が変わるたびに GPU の準備をやり直さないよう、全タイルを同じ大きさにする。
        _tileWidth = _contentWidth + Margin * 2;
        _tileHeight = _contentHeight + Margin * 2;
        _tile = new float[3 * _tileWidth * _tileHeight];
        _session = new VideoModelSession(model);
    }

    /// <param name="source">R・G・B の面を順に並べた 0～1 の値。</param>
    /// <param name="destination"><paramref name="layout"/> の寸法の面を 3 枚並べたもの。</param>
    public unsafe void Run(float[] source, float[] destination, VideoFrameLayout layout, CancellationToken cancellationToken)
    {
        for (var row = 0; row < _rows; row++)
        for (var column = 0; column < _columns; column++)
        {
            int left = column * _contentWidth, top = row * _contentHeight;
            for (var channel = 0; channel < 3; channel++)
            {
                for (var y = 0; y < _tileHeight; y++)
                {
                    var from = (channel * _height + Math.Clamp(top + y - Margin, 0, _height - 1)) * _width;
                    var to = (channel * _tileHeight + y) * _tileWidth;
                    for (var x = 0; x < _tileWidth; x++)
                        _tile[to + x] = source[from + Math.Clamp(left + x - Margin, 0, _width - 1)];
                }
            }

            int contentWidth = Math.Min(_contentWidth, _width - left), contentHeight = Math.Min(_contentHeight, _height - top);
            _session.Run(_tile, [1, 3, _tileHeight, _tileWidth], 48L * _tileWidth * _tileHeight, output =>
            {
                fixed (float* pointer = output.GetTensorDataAsSpan<float>())
                {
                    var result = (nint)pointer;
                    var stride = _tileWidth * 4;
                    Parallel.For(0, contentHeight * 2 * 3, line =>
                    {
                        var (channel, y) = Math.DivRem(line, contentHeight * 2);
                        var first = (float*)result + (long)(channel * _tileHeight * 4 + Margin * 4 + y * 2) * stride + Margin * 4;
                        var second = first + stride;
                        var to = (channel * layout.PaddedHeight + top * 2 + y) * layout.PaddedWidth + left * 2;
                        for (var x = 0; x < contentWidth * 2; x++)
                        {
                            destination[to + x] = Math.Clamp(
                                (first[x * 2] + first[x * 2 + 1] + second[x * 2] + second[x * 2 + 1]) * 0.25f, 0f, 1f);
                        }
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

    public VideoInterpolator(string model, VideoFrameLayout layout)
    {
        _layout = layout;
        int width = layout.PaddedWidth, height = layout.PaddedHeight, size = layout.PlaneSize;
        // 入力の面: 前のコマ 3、後のコマ 3、時刻 1、座標 2、画素幅 2。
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
        _session = new VideoModelSession(model);
    }

    public void Run(float[] previous, float[] next, float[] destination, CancellationToken cancellationToken)
    {
        var length = _layout.PlaneSize * 3;
        Array.Copy(previous, _input, length);
        Array.Copy(next, 0, _input, length, length);
        _session.Run(_input, [1, 11, _layout.PaddedHeight, _layout.PaddedWidth], length,
            output => output.GetTensorDataAsSpan<float>().CopyTo(destination), cancellationToken);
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
