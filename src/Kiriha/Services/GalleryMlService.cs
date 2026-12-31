using System.Runtime.InteropServices;
using LlmChamber.SuperResolution;
using SkiaSharp;

namespace Kiriha.Services;

/// <summary>ギャラリーの元画像を超解像し、元画像と既存の出力を残して別の PNG へ保存する。</summary>
internal static class GalleryMlService
{
    /// <summary>利用者が始めた超解像は、どの PC で演算するかによらず同時に 1 件だけ。</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>
    /// この PC での演算は同時に 1 件だけ（別の PC から受けた分も含む）。別の PC に任せている間は持たない。
    /// 持ったまま待つと、互いに貸し合う 2 台が同時に任せたとき、どちらも相手を待ち続ける。
    /// </summary>
    private static readonly SemaphoreSlim ComputeGate = new(1, 1);
    private static string _model = "RealEsrgan";
    private static readonly object StateLock = new();
    private static bool _enabled;
    private static int _strengthPercent = 100;
    private static string _memoryMode = "Normal";
    private static MlDenoise _denoise;
    private static CancellationTokenSource? _activeJob;
    private static Task _running = Task.CompletedTask;
    private static int _heldJobs;
    private static RemoteMlPeer? _remote;
    private static string? _remoteFoundAddress;
    private static bool _fallbackToLocal = true;

    /// <summary>自分の超解像か動画の高画質化、別の PC から受けた演算の実行中か。確認の表示や結果の送信など、その前後も含む。</summary>
    public static bool IsProcessing
    {
        get
        {
            if (VideoEnhanceService.IsRunning) return true;
            lock (StateLock) return _activeJob is not null || _heldJobs > 0;
        }
    }

    /// <summary>返した値を破棄するまで処理中として扱う。演算の順番は取らない。</summary>
    internal static IDisposable HoldProcessing()
    {
        lock (StateLock) _heldJobs++;
        return new ProcessingHold();
    }

    /// <summary>演算を任せる PC。null ならこの PC で演算する。</summary>
    public static RemoteMlPeer? Remote
    {
        get { lock (StateLock) return _remote; }
        set { lock (StateLock) _remote = value; }
    }

    /// <summary><see cref="Remote"/> を前に探して見つけた住所。登録した住所の次に試す。</summary>
    public static string? RemoteFoundAddress
    {
        get { lock (StateLock) return _remoteFoundAddress; }
        set { lock (StateLock) _remoteFoundAddress = value; }
    }

    /// <summary>任せる PC につながらないとき、この PC で演算するか。</summary>
    public static bool FallbackToLocal
    {
        get { lock (StateLock) return _fallbackToLocal; }
        set { lock (StateLock) _fallbackToLocal = value; }
    }

    /// <summary>この PC を相手に示す鍵。初めて使うときに作る。</summary>
    internal static RemoteMlIdentity GetRemoteIdentity()
    {
        lock (IdentityLock)
        {
            var directory = AppStoragePaths.Directory;
            if (_identity is null || _identityDirectory != directory)
            {
                _identity?.Dispose();
                _identity = null;
                _identity = RemoteMlIdentity.LoadOrCreate(directory);
                _identityDirectory = directory;
            }

            return _identity;
        }
    }

    /// <summary>終了時に鍵を放す。放さないと、Windows が読み込み用に作った鍵のファイルが起動のたびに残る。</summary>
    internal static void ReleaseRemoteIdentity()
    {
        lock (IdentityLock)
        {
            _identity?.Dispose();
            _identity = null;
        }
    }

    private static readonly Lock IdentityLock = new();
    private static RemoteMlIdentity? _identity;
    private static string? _identityDirectory;

    public static bool Enabled
    {
        get { lock (StateLock) return _enabled; }
        set
        {
            lock (StateLock)
            {
                _enabled = value;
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

    /// <summary>超解像の前にノイズを除く強さ。</summary>
    public static MlDenoise Denoise
    {
        get { lock (StateLock) return _denoise; }
        set { lock (StateLock) _denoise = value; }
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
        IProgress<GalleryMlProgress>? progress, CancellationToken cancellationToken)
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
            MlDenoise denoise;
            RemoteMlPeer? remote;
            string? foundAddress;
            bool fallbackToLocal;
            lock (StateLock)
            {
                if (!_enabled) throw new InvalidOperationException("ML超解像は無効です。");
                _activeJob = job;
                strength = _strengthPercent;
                memoryMode = _memoryMode;
                denoise = _denoise;
                remote = _remote;
                foundAddress = _remoteFoundAddress;
                fallbackToLocal = _fallbackToLocal;
            }
            Task<string> work;
            lock (StateLock)
            {
                _running = work = Task.Run(() => ProcessAsync(Path.GetFullPath(path), model, strength, denoise, memoryMode, remote, foundAddress,
                    fallbackToLocal, progress, job.Token), CancellationToken.None);
            }

            return await work.ConfigureAwait(false);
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

    /// <summary>終了時に進行中の処理を中止し、書きかけを消し終わるまで待てるように、その処理を返す。</summary>
    internal static Task CancelForShutdown()
    {
        lock (StateLock)
        {
            _activeJob?.Cancel();
            return _running;
        }
    }

    /// <summary>画面のスレッドの外で進める本体。終了時に画面のスレッドで待つので、続きを画面へ戻さない。</summary>
    private static async Task<string> ProcessAsync(string fullPath, string model, int strength, MlDenoise denoise, string memoryMode,
        RemoteMlPeer? remote, string? foundAddress, bool fallbackToLocal, IProgress<GalleryMlProgress>? progress, CancellationToken cancellationToken)
    {
        NetworkAuthenticationError.ThrowIfDenied(fullPath, automatic: false);
        using var temporary = new VideoEnhanceService.TemporaryFile(fullPath);
        try
        {
            return await ProcessCoreAsync(fullPath, temporary.Path, model, strength, denoise, memoryMode, remote, foundAddress,
                fallbackToLocal, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(temporary.Path, ex))
        {
            throw;
        }
    }

    private static async Task<string> ProcessCoreAsync(string fullPath, string temporary, string model, int strength, MlDenoise denoise,
        string memoryMode, RemoteMlPeer? remote, string? foundAddress, bool fallbackToLocal, IProgress<GalleryMlProgress>? progress,
        CancellationToken cancellationToken)
    {
        string? unreachable = null;
        if (remote is not null && strength != 0)
        {
            try
            {
                return await RunOnRemoteAsync(fullPath, temporary, remote, foundAddress, model, strength, denoise, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (RemoteMlException ex) when (ex.Error == RemoteMlError.Unreachable && fallbackToLocal)
            {
                Logger.Log($"{remote.Name} につながらないため、この PC で超解像します: {ex.InnerException?.Message}", LogLevel.Warning);
                unreachable = remote.Name;
            }
        }

        if (!await ComputeGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            progress?.Report(new GalleryMlProgress(GalleryMlPhase.Queued, Environment.MachineName, Completed: 1));
            await ComputeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            progress?.Report(new GalleryMlProgress(GalleryMlPhase.Preparing, null, Unreachable: unreachable));
            var input = ReadSource(fullPath, cancellationToken);
            var output = await ComputeAsync(input, model, strength, denoise, memoryMode,
                progress is null ? null : new ImmediateProgress<SuperResolutionProgress>(value => progress.Report(new GalleryMlProgress(
                    value.Stage == SuperResolutionStage.DownloadingModel ? GalleryMlPhase.Downloading : GalleryMlPhase.Processing,
                    null, value.DownloadFraction, value.CompletedTiles, value.TotalTiles, unreachable))), cancellationToken).ConfigureAwait(false);
            return SaveResult(fullPath, model, output, cancellationToken, denoise, temporary);
        }
        finally
        {
            ComputeGate.Release();
        }
    }

    /// <summary>ノイズの除去、推論、適用量に応じた通常補間との混合を行う。補間にもノイズを除いた画像を使う。</summary>
    private static async Task<SuperResolutionImage> ComputeAsync((byte[] Pixels, int Width, int Height) input, string model, int strength,
        MlDenoise denoise, string memoryMode, IProgress<SuperResolutionProgress>? progress, CancellationToken cancellationToken)
    {
        if (denoise != MlDenoise.None)
        {
            input.Pixels = await Task.Run(() => ImageDenoiser.Apply(input.Pixels, input.Width, input.Height, denoise, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        SuperResolutionImage? result = null;
        if (strength != 0)
        {
            using var session = new SuperResolutionSession(Options(model, memoryMode));
            result = await session.UpscaleAsync(input.Pixels, input.Width, input.Height, progress, cancellationToken).ConfigureAwait(false);
        }

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var output = result ?? new SuperResolutionImage(checked(input.Width * 4), checked(input.Height * 4),
                new byte[checked(input.Width * input.Height * 64)]);
            ApplyStrength(input.Pixels, input.Width, input.Height, output, strength, cancellationToken);
            return output;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>別の PC から受けた演算や動画の 1 コマぶんの演算の順番を、ほかの演算と合わせて取る。</summary>
    internal static async Task<IDisposable> AcquireComputeAsync(CancellationToken cancellationToken)
    {
        await ComputeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new ComputeSlot();
    }

    private sealed class ComputeSlot : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) ComputeGate.Release();
        }
    }

    private sealed class ProcessingHold : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            lock (StateLock) _heldJobs--;
        }
    }

    /// <summary>別の PC から受けた元画像を超解像し、PNG にして返す。分割の大きさはこの PC の設定に従う。</summary>
    internal static async Task<byte[]> ComputeForRemoteAsync(byte[] source, string model, int strength, MlDenoise denoise,
        IProgress<SuperResolutionProgress> progress, CancellationToken cancellationToken)
    {
        var input = await Task.Run(() => DecodeSource(source, cancellationToken), cancellationToken).ConfigureAwait(false);
        var image = await ComputeAsync(input, model, strength, denoise, MemoryMode, progress, cancellationToken).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            using var encoded = EncodePng(image);
            return encoded.ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>元画像のファイルを別の PC へ送り、できた PNG を元画像の隣へ保存する。</summary>
    private static async Task<string> RunOnRemoteAsync(string fullPath, string temporary, RemoteMlPeer remote, string? foundAddress, string model, int strength,
        MlDenoise denoise, IProgress<GalleryMlProgress>? progress, CancellationToken cancellationToken)
    {
        var bytes = ReadSourceBytes(fullPath, cancellationToken);
        var (width, height) = OrientedSize(bytes);
        var maximum = (long)width * height * 64 / 100 * 101 + 1024 * 1024;
        await RemoteMlClient.UpscaleAsync(GetRemoteIdentity(), remote, bytes, model, strength, maximum,
            () => new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true),
            progress, cancellationToken, foundAddress, denoise).ConfigureAwait(false);
        VerifyResult(temporary, checked(width * 4), checked(height * 4), remote.Name);
        return Publish(temporary, fullPath, model, denoise, cancellationToken);
    }

    /// <summary>受け取ったものが、期待した大きさの PNG かを確かめてから公開する。</summary>
    internal static void VerifyResult(string path, int width, int height, string computer)
    {
        Span<byte> header = stackalloc byte[24];
        using var stream = File.OpenRead(path);
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length
            || !header[..8].SequenceEqual(PngSignature)
            || !header[12..16].SequenceEqual("IHDR"u8)
            || ImageDecodeService.TryReadPixelSize(header) is not { } size || size.Width != width || size.Height != height)
            throw new RemoteMlException(RemoteMlError.Failed, computer, "受信した画像の形式または寸法が元画像と合いません。");
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>進み具合を、画面へ出す文言のキーと引数にする。</summary>
    internal static (string Key, object?[] Arguments) StatusText(string modelName, GalleryMlProgress value) => value.Phase switch
    {
        GalleryMlPhase.Preparing => ("Text.Status.MlPreparing", []),
        GalleryMlPhase.Connecting => ("Text.Status.MlConnecting", [value.Computer]),
        GalleryMlPhase.Queued => ("Text.Status.MlQueued", [value.Computer, value.Completed]),
        GalleryMlPhase.Sending => ("Text.Status.MlSending", [value.Computer, value.Fraction]),
        GalleryMlPhase.Receiving => ("Text.Status.MlReceiving", [value.Computer, value.Fraction]),
        GalleryMlPhase.Downloading when value.Computer is not null
            => ("Text.Status.MlRemoteDownloading", [value.Computer, modelName, value.Fraction]),
        GalleryMlPhase.Downloading => ("Text.Status.MlDownloading", [modelName, value.Fraction]),
        _ when value.Computer is not null
            => ("Text.Status.MlRemoteProcessing", [value.Computer, modelName, value.Completed, value.Total]),
        _ when value.Unreachable is not null
            => ("Text.Status.MlProcessingFallback", [value.Unreachable, value.Completed, value.Total]),
        _ => ("Text.Status.MlProcessing", [modelName, value.Completed, value.Total]),
    };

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
        => DecodeSource(ReadSourceBytes(path, cancellationToken), cancellationToken);

    private static byte[] ReadSourceBytes(string path, CancellationToken cancellationToken)
    {
        if (!SupportsPath(path)) throw new NotSupportedException("この画像形式は超解像に対応していません。");
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return ImageDecodeService.ReadAllBytesUnlessDenied(path, ImageDecodeService.MaxFileBytes + 1, cancellationToken)
                ?? throw new IOException("超解像する元画像を読み込めませんでした。");
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordDenial(path, ex))
        {
            throw;
        }
    }

    /// <summary>向きを直した後の寸法を、画素を展開せずに読む。</summary>
    private static (int Width, int Height) OrientedSize(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new IOException("元画像をデコードできませんでした。");
        CheckSourceSize(codec.Info);
        return (int)codec.EncodedOrigin >= 5 ? (codec.Info.Height, codec.Info.Width) : (codec.Info.Width, codec.Info.Height);
    }

    /// <summary>
    /// 4 倍にした画素が 1 つの配列に入らない画像を、展開と送信の前に断る。
    /// 小さなファイルでも寸法は巨大にできるので、展開すると PC 全体のメモリが足りなくなる。
    /// </summary>
    private static void CheckSourceSize(SKImageInfo info)
    {
        if ((long)info.Width * info.Height > Array.MaxLength / 64)
            throw new NotSupportedException(LocalizationService.Text("Text.Status.MlTooLarge", Array.MaxLength / 64 / 1_000_000));
    }

    private static (byte[] Pixels, int Width, int Height) DecodeSource(byte[] bytes, CancellationToken cancellationToken)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new IOException("元画像をデコードできませんでした。");
        var info = codec.Info;
        if (info.Width < 1 || info.Height < 1)
        {
            throw new IOException("元画像の寸法が不正です。");
        }

        CheckSourceSize(info);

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
        PixelOrientation.TryTransform(
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(source),
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result),
            width,
            height,
            orientation,
            outputWidth,
            cancellationToken);
        return (result, outputWidth, outputHeight);
    }

    internal static string SaveResult(string sourcePath, string model, SuperResolutionImage image,
        CancellationToken cancellationToken, MlDenoise denoise = MlDenoise.None, string? temporary = null)
    {
        CheckResult(image);
        var ownsTemporary = temporary is null;
        temporary ??= TemporaryPath(sourcePath);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (var encoded = EncodePng(image))
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoded.SaveTo(stream);
                stream.Flush(flushToDisk: true);
            }

            return Publish(temporary, sourcePath, model, denoise, cancellationToken);
        }
        finally
        {
            if (ownsTemporary) DeleteTemporary(temporary);
        }
    }

    private static void CheckResult(SuperResolutionImage image)
    {
        if (image.Width < 1 || image.Height < 1 || (long)image.Width * image.Height * 4 != image.Rgba32.Length)
            throw new InvalidDataException("超解像画像の寸法と画素数が一致しません。");
    }

    private static unsafe SKData EncodePng(SuperResolutionImage image)
    {
        CheckResult(image);
        fixed (byte* buffer = image.Rgba32)
        {
            using var pixmap = new SKPixmap(new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888,
                SKAlphaType.Unpremul), (nint)buffer, checked(image.Width * 4));
            return pixmap.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new IOException("超解像画像を PNG に変換できませんでした。");
        }
    }

    internal static string TemporaryPath(string sourcePath)
        => Path.Combine(DirectoryOf(sourcePath), $".kiriha-ml-{Guid.NewGuid():N}.tmp");

    /// <summary><see cref="TemporaryPath"/> が付ける名前か。</summary>
    internal static bool IsTemporaryName(string name)
        => name.StartsWith(".kiriha-ml-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal)
           && Guid.TryParseExact(name[11..^4], "N", out _);

    private static string DirectoryOf(string sourcePath)
        => Path.GetDirectoryName(Path.GetFullPath(sourcePath))
           ?? throw new IOException("元画像のフォルダーを特定できませんでした。");

    /// <summary>ディスクへ確定済みの PNG を、元画像の隣の正式な名前へ変える。</summary>
    private static string Publish(string temporary, string sourcePath, string model, MlDenoise denoise, CancellationToken cancellationToken)
    {
        var label = model switch
        {
            "RealHatGan" => "RealHATGAN",
            "RealHatGanSharper" => "RealHATGAN-Sharper",
            _ => "RealESRGAN",
        };
        return PublishFile(temporary, sourcePath, $"ML-{label}{denoise.Label()}-x4", ".png", cancellationToken);
    }

    /// <summary>完成した一時ファイルを、元のファイルの隣の「元の名前.ラベル」へ変える。既存のファイルは上書きしない。</summary>
    internal static string PublishFile(string temporary, string sourcePath, string label, string extension,
        CancellationToken cancellationToken)
    {
        var directory = DirectoryOf(sourcePath);
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        if (stem.Length > 160) stem = stem[..160];

        for (var number = 0; ; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var suffix = number == 0 ? "" : $" ({number})";
            var destination = Path.Combine(directory, $"{stem}.{label}{suffix}{extension}");
            try
            {
                File.Move(temporary, destination, overwrite: false);
                return destination;
            }
            catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is null)
            {
                if (!NetworkAuthenticationError.ItemExists(destination)) throw;
            }
        }
    }

    private static void DeleteTemporary(string temporary)
    {
        try { File.Delete(temporary); }
        catch (IOException ex) { Logger.Log($"超解像の一時ファイルを削除できませんでした: {ex.Message}", LogLevel.Debug); }
        catch (UnauthorizedAccessException ex) { Logger.Log($"超解像の一時ファイルを削除できませんでした: {ex.Message}", LogLevel.Debug); }
    }
}

internal enum GalleryMlPhase
{
    Preparing,
    Connecting,
    Queued,
    Sending,
    Downloading,
    Processing,
    Receiving,
}

/// <summary>超解像の進み具合。</summary>
/// <param name="Computer">任せた PC の名前。この PC での演算なら null。</param>
/// <param name="Completed">処理したタイルの数。順番待ちでは何番目か。</param>
/// <param name="Unreachable">つながらずこの PC での演算へ切り替えたとき、その相手の名前。</param>
internal sealed record GalleryMlProgress(GalleryMlPhase Phase, string? Computer, double Fraction = 0,
    int Completed = 0, int Total = 0, string? Unreachable = null);

internal sealed class GalleryMlBusyException : InvalidOperationException;
