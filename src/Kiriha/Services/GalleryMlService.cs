using System.Runtime.InteropServices;
using LlmChamber.SuperResolution;
using SkiaSharp;

namespace Kiriha.Services;

/// <summary>ギャラリーの元画像を超解像し、元画像と既存の出力を残して別の PNG へ保存する。</summary>
internal static class GalleryMlService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string _model = "RealEsrgan";
    private static readonly object StateLock = new();
    private static bool _enabled;
    private static int _strengthPercent = 100;
    private static string _memoryMode = "Normal";
    private static CancellationTokenSource? _activeJob;

    public static bool IsProcessing
    {
        get { lock (StateLock) return _activeJob is not null; }
    }

    public static bool Enabled
    {
        get { lock (StateLock) return _enabled; }
        set
        {
            lock (StateLock)
            {
                _enabled = value;
                // OFFは新規実行を止め、進行中の推論もキャンセルする。取得済みモデルは残す。
                if (!value) _activeJob?.Cancel();
            }
        }
    }

    public static string Model
    {
        get => _model;
        set => _model = NormalizeModel(value);
    }

    internal static string NormalizeModel(string? model) => model is "RealHatGan" or "RealHatGanSharper" ? model : "RealEsrgan";

    public static string ModelDisplayName(string model) => model switch
    {
        "RealHatGan" => "Real-HAT-GAN",
        "RealHatGanSharper" => "Real-HAT-GAN Sharper",
        _ => "Real-ESRGAN",
    };

    public static int StrengthPercent
    {
        get { lock (StateLock) return _strengthPercent; }
        set { lock (StateLock) _strengthPercent = Math.Clamp(value, 0, 100); }
    }

    public static string MemoryMode
    {
        get { lock (StateLock) return _memoryMode; }
        set { lock (StateLock) _memoryMode = NormalizeMemoryMode(value); }
    }

    internal static string NormalizeMemoryMode(string? mode) => mode is "Low" or "High" ? mode : "Normal";

    public static bool SupportsPath(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif";

    internal static SuperResolutionOptions Options(string model, string? memoryMode = null) => new()
    {
        CacheDirectory = Path.Combine(AppStoragePaths.Directory, "ml-super-resolution"),
        Model = model switch
        {
            "RealHatGan" => SuperResolutionModel.RealHatGan,
            "RealHatGanSharper" => SuperResolutionModel.RealHatGanSharper,
            _ => SuperResolutionModel.RealEsrgan,
        },
        TileSize = NormalizeMemoryMode(memoryMode) switch { "Low" => 64, "High" => 256, _ => 128 },
        // 固定の画素数上限を設けず、配列長や利用可能なメモリの範囲で処理する。
        MaximumOutputPixels = long.MaxValue,
    };

    public static long ModelDownloadSizeBytes(string model)
    {
        using var session = new SuperResolutionSession(Options(model));
        return session.ModelDownloadSizeBytes;
    }

    public static async Task PrepareModelAsync(string model, IProgress<SuperResolutionProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var session = new SuperResolutionSession(Options(model));
        await session.EnsureModelAsync(progress, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> RunAsync(string path, string model,
        IProgress<SuperResolutionProgress>? progress, CancellationToken cancellationToken)
    {
        if (!await Gate.WaitAsync(0, cancellationToken))
        {
            throw new GalleryMlBusyException();
        }

        using var job = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            int strength;
            string memoryMode;
            lock (StateLock)
            {
                if (!_enabled) throw new InvalidOperationException("ML超解像は無効です。");
                _activeJob = job;
                // 実行開始時の設定を固定し、途中の設定変更は次回から適用する。
                strength = _strengthPercent;
                memoryMode = _memoryMode;
            }
            cancellationToken = job.Token;
            var fullPath = Path.GetFullPath(path);
            var options = Options(model, memoryMode);
            var input = await Task.Run(() => ReadSource(fullPath, cancellationToken), cancellationToken);
            SuperResolutionImage? result = null;
            if (strength != 0)
            {
                using var session = new SuperResolutionSession(options);
                result = await session.UpscaleAsync(input.Pixels, input.Width, input.Height, progress, cancellationToken);
            }
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var output = result ?? new SuperResolutionImage(checked(input.Width * 4), checked(input.Height * 4),
                    new byte[checked(input.Width * input.Height * 64)]);
                ApplyStrength(input.Pixels, input.Width, input.Height, output, strength, cancellationToken);
                return SaveResult(fullPath, model, output, cancellationToken);
            }, cancellationToken);
        }
        finally
        {
            lock (StateLock)
            {
                if (ReferenceEquals(_activeJob, job)) _activeJob = null;
            }
            Gate.Release();
        }
    }

    /// <summary>通常の4倍補間とML結果を混合する。全サイズの補間画像を別に確保せず、出力を更新する。</summary>
    internal static void ApplyStrength(byte[] source, int width, int height, SuperResolutionImage result,
        int strengthPercent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var strength = Math.Clamp(strengthPercent, 0, 100);
        if (strength == 100) return;
        if (width < 1 || height < 1 || (long)width * height * 4 != source.Length
            || result.Width != (long)width * 4 || result.Height != (long)height * 4
            || (long)result.Width * result.Height * 4 != result.Rgba32.Length)
            throw new InvalidDataException("超解像画像と元画像の寸法が一致しません。");

        var mlWeight = strength / 100f;
        var originalWeight = 1 - mlWeight;
        var target = result.Rgba32;
        for (var y = 0; y < result.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sy = (y + 0.5f) / 4 - 0.5f;
            var top = (int)MathF.Floor(sy);
            var fy = sy - top;
            var bottom = Math.Clamp(top + 1, 0, height - 1);
            top = Math.Clamp(top, 0, height - 1);
            for (var x = 0; x < result.Width; x++)
            {
                var sx = (x + 0.5f) / 4 - 0.5f;
                var left = (int)MathF.Floor(sx);
                var fx = sx - left;
                var right = Math.Clamp(left + 1, 0, width - 1);
                left = Math.Clamp(left, 0, width - 1);
                var a = (top * width + left) * 4;
                var b = (top * width + right) * 4;
                var c = (bottom * width + left) * 4;
                var d = (bottom * width + right) * 4;
                var wa = (1 - fx) * (1 - fy) * source[a + 3];
                var wb = fx * (1 - fy) * source[b + 3];
                var wc = (1 - fx) * fy * source[c + 3];
                var wd = fx * fy * source[d + 3];
                var originalAlpha = wa + wb + wc + wd;
                var offset = (y * result.Width + x) * 4;
                var mlAlpha = target[offset + 3] * mlWeight;
                var alpha = originalAlpha * originalWeight + mlAlpha;
                for (var channel = 0; channel < 3; channel++)
                {
                    // 透明な画素の隠れたRGBが縁へ混ざらないよう、乗算済みの色で補間・混合する。
                    var original = source[a + channel] * wa + source[b + channel] * wb
                        + source[c + channel] * wc + source[d + channel] * wd;
                    var value = alpha > 0
                        ? (original * originalWeight + target[offset + channel] * mlAlpha) / alpha : 0;
                    target[offset + channel] = (byte)Math.Clamp((int)MathF.Round(value), 0, 255);
                }
                target[offset + 3] = (byte)Math.Clamp((int)MathF.Round(alpha), 0, 255);
            }
        }
    }

    /// <summary>表示用の鮮鋭化・ガンマを通さず、元画像の寸法と向きを使う。</summary>
    internal static (byte[] Pixels, int Width, int Height) ReadSource(string path, CancellationToken cancellationToken)
    {
        if (!SupportsPath(path)) throw new NotSupportedException("この画像形式は超解像に対応していません。");
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = ImageDecodeService.TryReadAllBytes(path, ImageDecodeService.MaxFileBytes + 1, cancellationToken)
            ?? throw new IOException("超解像する元画像を読み込めませんでした。");
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new IOException("元画像をデコードできませんでした。");
        var info = codec.Info;
        if (info.Width < 1 || info.Height < 1)
        {
            throw new IOException("元画像の寸法が不正です。");
        }

        // コーデックには非乗算 RGBA を要求し、モデル入力と透明度の契約をそろえる。
        using var decoded = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var decodeResult = codec.GetPixels(decoded.Info, decoded.GetPixels());
        if (decodeResult != SKCodecResult.Success) throw new IOException($"元画像のデコードに失敗しました: {decodeResult}");
        var pixels = new byte[checked(info.Width * info.Height * 4)];
        Marshal.Copy(decoded.GetPixels(), pixels, 0, pixels.Length);
        cancellationToken.ThrowIfCancellationRequested();
        return Orient(pixels, info.Width, info.Height, (int)codec.EncodedOrigin, cancellationToken);
    }

    internal static (byte[] Pixels, int Width, int Height) Orient(byte[] source, int width, int height, int orientation,
        CancellationToken cancellationToken)
    {
        if (orientation <= 1 || orientation > 8) return (source, width, height);
        var outputWidth = orientation >= 5 ? height : width;
        var outputHeight = orientation >= 5 ? width : height;
        var result = new byte[source.Length];
        for (var y = 0; y < outputHeight; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < outputWidth; x++)
            {
                var (sx, sy) = orientation switch
                {
                    2 => (width - 1 - x, y),
                    3 => (width - 1 - x, height - 1 - y),
                    4 => (x, height - 1 - y),
                    5 => (y, x),
                    6 => (y, height - 1 - x),
                    7 => (width - 1 - y, height - 1 - x),
                    8 => (width - 1 - y, x),
                    _ => (x, y),
                };
                source.AsSpan((sy * width + sx) * 4, 4).CopyTo(result.AsSpan((y * outputWidth + x) * 4, 4));
            }
        }
        return (result, outputWidth, outputHeight);
    }

    internal static unsafe string SaveResult(string sourcePath, string model, SuperResolutionImage image,
        CancellationToken cancellationToken)
    {
        if (image.Width < 1 || image.Height < 1 || (long)image.Width * image.Height * 4 != image.Rgba32.Length)
            throw new InvalidDataException("超解像画像の寸法と画素数が一致しません。");
        var directory = Path.GetDirectoryName(Path.GetFullPath(sourcePath))
            ?? throw new IOException("元画像のフォルダーを特定できませんでした。");
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        if (stem.Length > 160) stem = stem[..160];
        var label = model switch
        {
            "RealHatGan" => "RealHATGAN",
            "RealHatGanSharper" => "RealHATGAN-Sharper",
            _ => "RealESRGAN",
        };
        var temporary = Path.Combine(directory, $".kiriha-ml-{Guid.NewGuid():N}.tmp");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            fixed (byte* buffer = image.Rgba32)
            {
                using var pixmap = new SKPixmap(new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888,
                    SKAlphaType.Unpremul), (nint)buffer, checked(image.Width * 4));
                using var encoded = pixmap.Encode(SKEncodedImageFormat.Png, 100)
                    ?? throw new IOException("超解像画像を PNG に変換できませんでした。");
                using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                encoded.SaveTo(stream);
                stream.Flush(flushToDisk: true);
            }

            // 完成した PNG だけを公開する。最終的な rename 自体で衝突を検出し、上書きしない。
            for (var number = 0; ; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var suffix = number == 0 ? "" : $" ({number})";
                var destination = Path.Combine(directory, $"{stem}.ML-{label}-x4{suffix}.png");
                try
                {
                    File.Move(temporary, destination, overwrite: false);
                    return destination;
                }
                catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
                {
                    // 別処理が直前に作った同名ファイルも残して次の番号へ進む。
                }
            }
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException ex) { Logger.Log($"超解像の一時ファイルを削除できませんでした: {ex.Message}", LogLevel.Debug); }
            catch (UnauthorizedAccessException ex) { Logger.Log($"超解像の一時ファイルを削除できませんでした: {ex.Message}", LogLevel.Debug); }
        }
    }
}

internal sealed class GalleryMlBusyException : InvalidOperationException;
