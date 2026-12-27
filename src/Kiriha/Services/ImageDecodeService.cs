using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Kiriha.Services;

/// <summary>
/// 画像の読み込みと、安全なデコードのための窓口。
///
/// Bitmap.DecodeToWidth(FileStream) のようにファイルストリームを直接渡すと、Skia の
/// ネイティブコードから managed ストリームの Read がコールバックされる（SKManagedStream）。
/// そこで I/O 例外が投げられると、ネイティブフレームを越えて巻き戻すことができず、
/// 呼び出し側の try/catch には届かないまま未処理例外としてプロセスが即死する。
/// Google ドライブなどの仮想ドライブでは実体取得の瞬断で「ファンクションが間違っています」
/// （ERROR_INVALID_FUNCTION）「セマフォがタイムアウトしました」（ERROR_SEM_TIMEOUT）が実際に発生し、
/// 画像フォルダーの閲覧中にクラッシュする事例があった。
///
/// 先に読み切っておけば I/O 失敗は通常の managed 例外として捕捉でき、デコードは読み取りが
/// 失敗しない MemoryStream 上で行われるため、この経路でプロセスが落ちることはなくなる。
/// 64 MiB を超える PNG は例外として Skia のネイティブファイルストリームを使う。
/// managed I/O のコールバックを伴わず、別の読み取りハンドルでサイズと変更禁止を保つ。
/// </summary>
internal static class ImageDecodeService
{
    /// <summary>ギャラリー・プレビューでメモリへ読み切る画像の上限。</summary>
    internal const long MaxFileBytes = 64 * 1024 * 1024;

    /// <summary>ネイティブストリームで読む大容量 PNG のファイルサイズ上限。</summary>
    internal const long MaxLargePngBytes = 512L * 1024 * 1024;

    /// <summary>
    /// ヘッダー上の元画像として許容する最大画素数。32bpp 換算で 512 MiB までにそろえ、
    /// PNG 回転経路の展開前上限と同じ規模にする。
    /// </summary>
    internal const long MaxSourcePixels = 128L * 1024 * 1024;

    /// <summary>
    /// 表示用にデコードする最大画素数。縦横比が極端な画像で指定幅が小さくても高さだけが
    /// 膨らむケースを、実際のビットマップ確保前に止める。
    /// </summary>
    internal const long MaxDecodedPixels = 16L * 1024 * 1024;

    /// <summary>クラウド同期ドライブの瞬断向けに 1 回だけ置く待ち時間。</summary>
    private const int RetryDelayMilliseconds = 150;

    /// <summary>指定幅でデコードする。通常はメモリへ読み切り、大容量 PNG はネイティブ I/O を使う。
    /// 読み取りに失敗したら null。
    /// Skia は Exif の Orientation を見ないため、ここで向きを適用してエクスプローラーの
    /// サムネイル（シェル経由なので向きが効いている）と表示を揃える。
    /// <paramref name="sharpen"/> はギャラリーの大画面表示だけで立てる（一覧のサムネイルに
    /// 掛けても効果が見えないうえ、枚数分の処理時間がそのままスクロールの重さになる）。
    /// <paramref name="fitToPixelLimit"/> は高解像度のギャラリー用。画素数上限を超える要求を
    /// 拒否する代わりに、上限内に収まる解像度へ縮小する。</summary>
    public static Bitmap? TryDecodeToWidth(string path, int width, CancellationToken token = default, bool sharpen = false,
        bool fitToPixelLimit = false)
    {
        // 一覧時の事前サイズ確認後にファイルが伸びた場合や、サイズ確認を通らない
        // ギャラリー / プレビュー経路でも、巨大な managed 配列を作らない。
        if (TryReadAllBytesCore(path, MaxFileBytes + 1, token, out var denied) is not { } bytes)
        {
            // 共有の認証が拒否されたときは、同じファイルを開き直して試行を重ねない
            return denied ? null : TryDecodeLargePng(path, width, token, sharpen, fitToPixelLimit);
        }

        try
        {
            var source = TryReadPixelSize(bytes);
            if (source is null && LooksLikeSupportedImage(bytes))
            {
                // PNG / JPEG / GIF / BMP / WebP のヘッダーが壊れていて寸法を得られない場合は、
                // コーデックへ渡して巨大な確保を試させず、通常の Try* 失敗として扱う。
                return null;
            }

            // 寸法ヘッダーを読めない形式には無制限の幅を渡さない。
            var target = fitToPixelLimit ? Math.Min(width, 2560) : width;
            if (source is { } sourceSize)
            {
                if (!IsSourceSizeAllowed(sourceSize)
                    || !TryGetDecodeTargetSize(sourceSize, width, out var targetSize, fitToPixelLimit))
                {
                    Logger.Log($"画像の寸法が上限を超えるためデコードしません: {path} ({sourceSize.Width}x{sourceSize.Height})", LogLevel.Debug);
                    return null;
                }

                target = targetSize.Width;
            }

            Bitmap bitmap;
            using (var stream = new MemoryStream(bytes, writable: false))
            {
                // 元より大きい幅を要求すると、デコード時に一度引き伸ばした上で描画時にもう一度
                // 拡大されることになり、ぼけるだけでメモリも余計に食う（横 500px の画像を
                // 2560 幅で持つと 1 枚 26MB）。元の幅が分かる形式では、それを超えない幅で頼む。
                bitmap = Bitmap.DecodeToWidth(stream, target);
            }

            var decodedSize = bitmap.PixelSize;
            if (!IsDecodedSizeAllowed(decodedSize))
            {
                bitmap.Dispose();
                Logger.Log($"デコード結果の寸法が上限を超えるため破棄します: {path} ({decodedSize.Width}x{decodedSize.Height})", LogLevel.Debug);
                return null;
            }

            var orientation = ExifOrientationService.ReadOrientation(bytes);
            var oriented = orientation <= 1 ? bitmap : ApplyOrientation(bitmap, orientation);
            return sharpen ? ContrastAdaptiveSharpenService.Apply(oriented) : oriented;
        }
        catch (Exception ex)
        {
            // 破損画像・非対応形式などで Bitmap.DecodeToWidth が投げるデコード例外はここで止める。
            // メソッド名が Try* である以上、呼び出し側は「失敗時は null」という契約を前提に
            // catch を省略しうる（PdfThumbnailService.TryGetThumbnail と同じ形に揃える）。
            Logger.Log($"画像をデコードできませんでした: {path} ({ex.GetType().Name}: {ex.Message})", LogLevel.Debug);
            return null;
        }
    }

    /// <summary>大容量 PNG の署名・IHDR・ファイル長を、コーデックの確保前に検証する。</summary>
    internal static bool TryGetLargePngSourceSize(long length, ReadOnlySpan<byte> header, out PixelSize source)
    {
        source = default;
        if (length <= MaxFileBytes || length > MaxLargePngBytes || header.Length < 24
            || !IsPng(header) || !header[4..8].SequenceEqual("\r\n\x1a\n"u8)
            || ReadBigEndian32(header[8..12]) != 13
            || !header[12..16].SequenceEqual("IHDR"u8)
            || TryReadPixelSize(header) is not { } size || !IsSourceSizeAllowed(size))
        {
            return false;
        }

        source = size;
        return true;
    }

    private static Bitmap? TryDecodeLargePng(string path, int width, CancellationToken token, bool sharpen,
        bool fitToPixelLimit)
    {
        if (token.IsCancellationRequested) return null;

        try
        {
            // このハンドルは Skia に渡さない。FileShare.Read で読み取り中の書換・置換を防ぎ、
            // ネイティブストリームがヘッダー検証と同じファイルを読むことを保証する。
            using var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[24];
            if (guard.Length <= MaxFileBytes || guard.Length > MaxLargePngBytes) return null;
            guard.ReadExactly(header);
            if (!TryGetLargePngSourceSize(guard.Length, header, out var source)
                || !TryGetDecodeTargetSize(source, width, out var target, fitToPixelLimit))
            {
                return null;
            }

            using var stream = new SKFileStream(path);
            if (!stream.IsValid || token.IsCancellationRequested) return null;
            using var codec = SKCodec.Create(stream);
            if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png
                || codec.Info.Width != source.Width || codec.Info.Height != source.Height)
            {
                return null;
            }

            // PNG は縮小デコードをサポートしない場合がある。その場合も元画素数は上で制限済み。
            var scale = Math.Max((float)target.Width / source.Width, (float)target.Height / source.Height);
            var scaled = codec.GetScaledDimensions(scale);
            if (scaled.Width < target.Width || scaled.Height < target.Height
                || scaled.Width > source.Width || scaled.Height > source.Height)
            {
                scaled = new SKSizeI(source.Width, source.Height);
            }
            var decodeInfo = new SKImageInfo(scaled.Width, scaled.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var decoded = new SKBitmap(decodeInfo);
            if (decoded.GetPixels() == IntPtr.Zero || token.IsCancellationRequested
                || codec.GetPixels(decodeInfo, decoded.GetPixels()) != SKCodecResult.Success)
            {
                return null;
            }

            var result = new WriteableBitmap(target, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            try
            {
                bool success;
                using (var buffer = result.Lock())
                using (var destination = new SKPixmap(
                    new SKImageInfo(target.Width, target.Height, SKColorType.Bgra8888, SKAlphaType.Premul),
                    buffer.Address, buffer.RowBytes))
                {
                    success = !token.IsCancellationRequested
                        && decoded.ScalePixels(destination, new SKSamplingOptions(SKFilterMode.Linear));
                }

                if (!success) { result.Dispose(); return null; }

                var oriented = (int)codec.EncodedOrigin <= 1 ? result : ApplyOrientation(result, (int)codec.EncodedOrigin);
                return sharpen ? ContrastAdaptiveSharpenService.Apply(oriented) : oriented;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"大容量 PNG をデコードできませんでした: {path} ({ex.GetType().Name}: {ex.Message})", LogLevel.Debug);
            return null;
        }
    }

    /// <summary>画像ヘッダーから元の寸法を読む。対象はプレビュー対象の主要な形式だけ。</summary>
    internal static PixelSize? TryReadPixelSize(ReadOnlySpan<byte> bytes)
    {
        // PNG: 8 バイトの署名 + IHDR。
        if (bytes.Length >= 24 && IsPng(bytes))
        {
            return CreatePixelSize(ReadBigEndian32(bytes[16..20]), ReadBigEndian32(bytes[20..24]));
        }

        // GIF: "GIF8" + 論理画面寸法（リトルエンディアン 16bit）。
        if (bytes.Length >= 10 && IsGif(bytes))
        {
            return CreatePixelSize(bytes[6] | (bytes[7] << 8), bytes[8] | (bytes[9] << 8));
        }

        // BMP: "BM" の後ろの DIB ヘッダー。現行の BITMAPINFOHEADER 系は 32bit、
        // 旧 OS/2 の BITMAPCOREHEADER は 16bit なので、ヘッダーサイズで分ける。
        if (bytes.Length >= 26 && IsBmp(bytes))
        {
            var dibHeaderSize = ReadLittleEndian32(bytes[14..18]);
            if (dibHeaderSize == 12)
            {
                return CreatePixelSize(bytes[18] | (bytes[19] << 8), bytes[20] | (bytes[21] << 8));
            }

            if (dibHeaderSize < 40)
            {
                return null;
            }

            var width = ReadLittleEndian32(bytes[18..22]);
            var height = Math.Abs((long)ReadLittleEndian32(bytes[22..26]));
            return height <= int.MaxValue ? CreatePixelSize(width, (int)height) : null;
        }

        if (bytes.Length >= 30 && IsWebP(bytes))
        {
            return ReadWebPSize(bytes);
        }

        if (bytes.Length >= 2 && IsJpeg(bytes))
        {
            return ReadJpegSize(bytes);
        }

        return null;
    }

    /// <summary>元画像の自己申告寸法が、安全にデコードを始められる範囲か。</summary>
    internal static bool IsSourceSizeAllowed(PixelSize size)
        => IsPixelCountAllowed(size, MaxSourcePixels);

    /// <summary>指定幅へ縮小した結果が安全な画素数に収まるとき、その寸法を返す。</summary>
    internal static bool TryGetDecodeTargetSize(PixelSize source, int requestedWidth, out PixelSize target,
        bool fitToPixelLimit = false)
    {
        target = default;
        if (source.Width <= 0 || source.Height <= 0 || requestedWidth <= 0)
        {
            return false;
        }

        var targetWidth = Math.Min(requestedWidth, source.Width);
        if (fitToPixelLimit)
        {
            // 高解像度要求は、縦横比を保ったまま既存の画素数上限へ収める。
            // 高さの切り上げも含めて、上限を越えない最大幅を探す。
            var lower = 0;
            var upper = targetWidth;
            while (lower < upper)
            {
                var candidate = lower + (int)(((long)upper - lower + 1) / 2);
                var height = (((long)source.Height * candidate) + source.Width - 1) / source.Width;
                if ((long)candidate * height <= MaxDecodedPixels)
                {
                    lower = candidate;
                }
                else
                {
                    upper = candidate - 1;
                }
            }
            targetWidth = lower;
        }
        var targetHeight = (((long)source.Height * targetWidth) + source.Width - 1) / source.Width;
        if (targetHeight <= 0 || targetHeight > int.MaxValue)
        {
            return false;
        }

        target = new PixelSize(targetWidth, (int)targetHeight);
        return IsDecodedSizeAllowed(target);
    }

    private static bool IsDecodedSizeAllowed(PixelSize size)
        => IsPixelCountAllowed(size, MaxDecodedPixels);

    private static bool IsPixelCountAllowed(PixelSize size, long maximumPixels)
        => size.Width > 0
           && size.Height > 0
           && ((long)size.Width * size.Height) <= maximumPixels;

    /// <summary>JPEG のセグメントを辿って SOF（フレーム開始）の寸法を読む。</summary>
    private static PixelSize? ReadJpegSize(ReadOnlySpan<byte> bytes)
    {
        var offset = 2;
        while (offset < bytes.Length)
        {
            if (bytes[offset] != 0xFF)
            {
                return null;
            }

            // JPEG ではマーカーの前に FF を詰めることがある。FF の連続を 1 個のプレフィックスとして扱う。
            while (offset < bytes.Length && bytes[offset] == 0xFF)
            {
                offset++;
            }

            if (offset >= bytes.Length)
            {
                return null;
            }

            var marker = bytes[offset++];
            // スタンドアロンマーカー（長さを持たない）は読み飛ばす
            if (marker is 0x01 or (>= 0xD0 and <= 0xD9))
            {
                continue;
            }

            if (offset + 2 > bytes.Length)
            {
                return null;
            }

            var length = (bytes[offset] << 8) | bytes[offset + 1];
            if (length < 2 || offset + length > bytes.Length)
            {
                return null;
            }

            // SOF0〜SOF15（DHT=C4 / JPG=C8 / DAC=CC を除く）に画素数が入っている
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
            {
                if (length < 7)
                {
                    return null;
                }

                return CreatePixelSize(
                    (bytes[offset + 5] << 8) | bytes[offset + 6],
                    (bytes[offset + 3] << 8) | bytes[offset + 4]);
            }

            offset += length;
        }

        return null;
    }

    /// <summary>WebP の 3 形式（可逆 VP8L / 非可逆 VP8 / 拡張 VP8X）から寸法を読む。</summary>
    private static PixelSize? ReadWebPSize(ReadOnlySpan<byte> bytes)
    {
        var chunk = bytes[12..16];
        if (chunk is [(byte)'V', (byte)'P', (byte)'8', (byte)'X'])
        {
            // キャンバスの幅・高さ - 1 が各 3 バイトのリトルエンディアンで入っている。
            return CreatePixelSize(
                (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1,
                (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1);
        }

        if (chunk is [(byte)'V', (byte)'P', (byte)'8', (byte)' '])
        {
            // フレームヘッダー（3+3 バイト）の後、14bit ずつ幅・高さが入る。
            return CreatePixelSize(
                (bytes[26] | (bytes[27] << 8)) & 0x3FFF,
                (bytes[28] | (bytes[29] << 8)) & 0x3FFF);
        }

        if (chunk is [(byte)'V', (byte)'P', (byte)'8', (byte)'L'])
        {
            // 署名 0x2F の後、幅 - 1 は 14bit、高さ - 1 は残りの 14bit に入る。
            if (bytes[20] != 0x2F)
            {
                return null;
            }

            var width = ((bytes[21] | (bytes[22] << 8)) & 0x3FFF) + 1;
            var height = ((bytes[22] >> 6) | (bytes[23] << 2) | ((bytes[24] & 0x0F) << 10)) + 1;
            return CreatePixelSize(width, height);
        }

        return null;
    }

    private static int ReadBigEndian32(ReadOnlySpan<byte> bytes)
        => (bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];

    private static int ReadLittleEndian32(ReadOnlySpan<byte> bytes)
        => bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24);

    private static PixelSize? CreatePixelSize(int width, int height)
        => width > 0 && height > 0 ? new PixelSize(width, height) : null;

    private static bool LooksLikeSupportedImage(ReadOnlySpan<byte> bytes)
        => IsPng(bytes) || IsGif(bytes) || IsBmp(bytes) || IsWebP(bytes) || IsJpeg(bytes);

    private static bool IsPng(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 4
           && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

    private static bool IsGif(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 3 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F';

    private static bool IsBmp(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M';

    private static bool IsWebP(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 12
           && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
           && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';

    private static bool IsJpeg(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xD8;

    /// <summary>Exif の Orientation（2〜8）に従って画素を並べ替えた新しいビットマップを返す。
    /// 元のビットマップはここで破棄する。</summary>
    private static unsafe Bitmap ApplyOrientation(Bitmap source, int orientation)
    {
        try
        {
            // 32bpp 以外（インデックスカラー等）は画素を 1 語として扱えないので、向きを諦めて元をそのまま出す。
            if (source.Format is not { BitsPerPixel: 32 } format)
            {
                return source;
            }

            var alphaFormat = source.AlphaFormat ?? AlphaFormat.Premul;
            var size = source.PixelSize;
            var width = size.Width;
            var height = size.Height;
            // 5〜8 は 90 度成分を含むので縦横が入れ替わる。
            var swap = orientation >= 5;
            var destSize = swap ? new PixelSize(height, width) : size;

            // 向きの対象外なら、何も作らず元をそのまま出す。
            if (!PixelOrientation.NeedsTransform(orientation))
            {
                return source;
            }

            // 元画像の全画素を置く一時領域。大きな managed 配列は LOH に載り GC まで残るので、
            // ネイティブメモリへ確保して使い終えたらすぐ OS へ返す。
            var pixelCount = checked(width * height);
            var byteCount = checked(pixelCount * 4);
            var pixels = (uint*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)byteCount);
            WriteableBitmap result;
            try
            {
                source.CopyPixels(new PixelRect(size), (nint)pixels, byteCount, width * 4);

                result = new WriteableBitmap(destSize, source.Dpi, format, alphaFormat);
                try
                {
                    using var buffer = result.Lock();
                    var stride = buffer.RowBytes / 4;
                    PixelOrientation.TryTransform(
                        new ReadOnlySpan<uint>(pixels, pixelCount),
                        new Span<uint>((void*)buffer.Address, stride * destSize.Height),
                        width,
                        height,
                        orientation,
                        stride);
                }
                catch
                {
                    result.Dispose();
                    throw;
                }
            }
            finally
            {
                System.Runtime.InteropServices.NativeMemory.Free(pixels);
            }

            source.Dispose();
            return result;
        }
        catch (Exception ex)
        {
            // 向きの適用に失敗しても、回転していない画像を出せる方がましなので元をそのまま返す。
            Logger.Log($"Exif の向きを適用できませんでした: {ex.Message}", LogLevel.Debug);
            return source;
        }
    }

    /// <summary>ファイル全体をメモリへ読み込む。失敗したら（1 回だけ再試行したうえで）null を返す。</summary>
    public static byte[]? TryReadAllBytes(string path, CancellationToken token = default)
        => TryReadAllBytesCore(path, maxBytesExclusive: null, token, out _);

    /// <summary>
    /// 指定上限未満のファイルだけを全読み込みする。長さ確認後にファイルが増えた場合も、
    /// 上限ぶんを超えて配列を拡張せず null を返す。
    /// </summary>
    public static byte[]? TryReadAllBytes(string path, long maxBytesExclusive, CancellationToken token = default)
        => maxBytesExclusive > 0
            ? TryReadAllBytesCore(path, maxBytesExclusive, token, out _)
            : null;

    private static byte[]? TryReadAllBytesCore(string path, long? maxBytesExclusive, CancellationToken token, out bool denied)
    {
        denied = false;
        try
        {
            return ReadAllBytes(path, maxBytesExclusive);
        }
        catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is null)
        {
            // 仮想ドライブの実体取得失敗は一時的なことがあるため、少し待って 1 回だけ読み直す
            Logger.Log($"画像ファイルを読み込めませんでした（再試行します）: {path} ({ex.Message})", LogLevel.Debug);
        }
        catch (Exception ex)
        {
            denied = NetworkAuthenticationError.GetCode(ex) is not null;
            Logger.Log($"画像ファイルを読み込めませんでした: {path} ({ex.Message})", LogLevel.Debug);
            return null;
        }

        if (token.IsCancellationRequested)
        {
            return null;
        }

        Thread.Sleep(RetryDelayMilliseconds);
        if (token.IsCancellationRequested)
        {
            return null;
        }

        try
        {
            return ReadAllBytes(path, maxBytesExclusive);
        }
        catch (Exception ex)
        {
            denied = NetworkAuthenticationError.GetCode(ex) is not null;
            Logger.Log($"画像ファイルを読み込めませんでした（再試行後）: {path} ({ex.Message})", LogLevel.Debug);
            return null;
        }
    }

    private static byte[]? ReadAllBytes(string path, long? maxBytesExclusive)
    {
        if (maxBytesExclusive is null)
        {
            return File.ReadAllBytes(path);
        }

        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.SequentialScan);
        var length = stream.Length;
        if (length < 0 || length >= maxBytesExclusive || length > Array.MaxLength)
        {
            return null;
        }

        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        stream.ReadExactly(bytes);
        // 長さ確認後に追記されたファイルを、確認時点の長さで切って回転しない。
        return stream.ReadByte() == -1 ? bytes : null;
    }
}
