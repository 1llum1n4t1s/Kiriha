using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Kiriha.Services;

internal static class ImageDecodeService
{
    internal const long MaxFileBytes = 64 * 1024 * 1024;

    internal const long MaxLargePngBytes = int.MaxValue;

    internal const long MaxSourcePixels = 128L * 1024 * 1024;

    internal static readonly long MaxStreamedPngPixels = Array.MaxLength / 4;

    internal const long MaxDecodedPixels = 16L * 1024 * 1024;

    private const int RetryDelayMilliseconds = 150;

    public static Bitmap? TryDecodeToWidth(string path, int width, CancellationToken token = default,
        bool fitToPixelLimit = false)
    {
        if (TryReadAllBytesCore(path, MaxFileBytes + 1, token, out var denied) is not { } bytes)
        {
            return denied is not null ? null : TryDecodeLargePng(path, width, token, fitToPixelLimit);
        }

        try
        {
            var source = TryReadPixelSize(bytes);
            if (source is null && LooksLikeSupportedImage(bytes))
            {
                return null;
            }

            var target = fitToPixelLimit ? Math.Min(width, 2560) : width;
            if (source is { } sourceSize)
            {
                if (!IsSourceSizeAllowed(sourceSize) && IsPng(bytes))
                {
                    return TryDecodeLargePng(path, width, token, fitToPixelLimit);
                }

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
            return orientation <= 1 ? bitmap : ApplyOrientation(bitmap, orientation);
        }
        catch (Exception ex)
        {
            Logger.Log($"画像をデコードできませんでした: {path} ({ex.GetType().Name}: {ex.Message})", LogLevel.Debug);
            return null;
        }
    }

    internal static bool TryGetLargePngSourceSize(long length, ReadOnlySpan<byte> header, out PixelSize source)
    {
        source = default;
        if (length > MaxLargePngBytes || header.Length < PngHeaderBytes
            || !IsPng(header) || !header[4..8].SequenceEqual("\r\n\x1a\n"u8)
            || ReadBigEndian32(header[8..12]) != 13
            || !header[12..16].SequenceEqual("IHDR"u8)
            || TryReadPixelSize(header) is not { } size || size.Width > MaxSourcePixels
            || !IsPixelCountAllowed(size, PngRowReader.SupportsFormat(header) ? MaxStreamedPngPixels : MaxSourcePixels))
        {
            return false;
        }

        source = size;
        return true;
    }

    private const int PngHeaderBytes = 29;

    private static Bitmap? TryDecodeLargePng(string path, int width, CancellationToken token, bool fitToPixelLimit)
    {
        if (token.IsCancellationRequested) return null;

        try
        {
            using var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[PngHeaderBytes];
            if (guard.Length > MaxLargePngBytes) return null;
            guard.ReadExactly(header);
            if (!TryGetLargePngSourceSize(guard.Length, header, out var source)
                || !TryGetDecodeTargetSize(source, width, out var target, fitToPixelLimit))
            {
                Logger.Log($"大容量 PNG の寸法か形式に対応していないためデコードしません: {path} ({TryReadPixelSize(header)})", LogLevel.Debug);
                return null;
            }

            if (guard.Length <= MaxFileBytes && IsSourceSizeAllowed(source)) return null;

            using var stream = new SKFileStream(path);
            if (!stream.IsValid || token.IsCancellationRequested) return null;
            using var codec = SKCodec.Create(stream);
            if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png
                || codec.Info.Width != source.Width || codec.Info.Height != source.Height)
            {
                return null;
            }

            var result = new WriteableBitmap(target, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            try
            {
                bool success;
                using (var buffer = result.Lock())
                {
                    success = IsSourceSizeAllowed(source)
                        ? DecodeWhole(codec, source, target, buffer, token)
                        : DecodeByRows(guard, header, source, target, buffer.Address, buffer.RowBytes, token);
                }

                if (!success)
                {
                    result.Dispose();
                    if (!token.IsCancellationRequested)
                        Logger.Log($"大容量 PNG の画素を読めませんでした: {path} ({source})", LogLevel.Debug);
                    return null;
                }

                return (int)codec.EncodedOrigin <= 1 ? result : ApplyOrientation(result, (int)codec.EncodedOrigin);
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

    internal static unsafe bool DecodeByRows(Stream png, ReadOnlySpan<byte> header, PixelSize source, PixelSize target,
        nint pixels, int rowBytes, CancellationToken token)
    {
        using var reader = PngRowReader.TryOpen(png, header);
        if (reader is null) return false;
        var downscaler = new ScanlineDownscaler(source, target);
        var row = new uint[source.Width];
        var stride = rowBytes / 4;
        var destination = new Span<uint>((void*)pixels, checked(stride * target.Height));
        for (var y = 0; y < source.Height; y++)
        {
            if (token.IsCancellationRequested) return false;
            reader.ReadPremultipliedBgra(row);
            downscaler.AddRow(row, destination, stride);
        }

        return true;
    }

    private static bool DecodeWhole(SKCodec codec, PixelSize source, PixelSize target, ILockedFramebuffer buffer,
        CancellationToken token)
    {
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
            return false;
        }

        using var destination = new SKPixmap(
            new SKImageInfo(target.Width, target.Height, SKColorType.Bgra8888, SKAlphaType.Premul),
            buffer.Address, buffer.RowBytes);
        return !token.IsCancellationRequested
            && decoded.ScalePixels(destination, new SKSamplingOptions(SKFilterMode.Linear));
    }

    internal static PixelSize? TryReadPixelSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 24 && IsPng(bytes))
        {
            return CreatePixelSize(ReadBigEndian32(bytes[16..20]), ReadBigEndian32(bytes[20..24]));
        }

        if (bytes.Length >= 10 && IsGif(bytes))
        {
            return CreatePixelSize(bytes[6] | (bytes[7] << 8), bytes[8] | (bytes[9] << 8));
        }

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

    internal static bool IsSourceSizeAllowed(PixelSize size)
        => IsPixelCountAllowed(size, MaxSourcePixels);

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

    private static PixelSize? ReadJpegSize(ReadOnlySpan<byte> bytes)
    {
        var offset = 2;
        while (offset < bytes.Length)
        {
            if (bytes[offset] != 0xFF)
            {
                return null;
            }

            while (offset < bytes.Length && bytes[offset] == 0xFF)
            {
                offset++;
            }

            if (offset >= bytes.Length)
            {
                return null;
            }

            var marker = bytes[offset++];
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

    private static PixelSize? ReadWebPSize(ReadOnlySpan<byte> bytes)
    {
        var chunk = bytes[12..16];
        if (chunk is [(byte)'V', (byte)'P', (byte)'8', (byte)'X'])
        {
            return CreatePixelSize(
                (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1,
                (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1);
        }

        if (chunk is [(byte)'V', (byte)'P', (byte)'8', (byte)' '])
        {
            return CreatePixelSize(
                (bytes[26] | (bytes[27] << 8)) & 0x3FFF,
                (bytes[28] | (bytes[29] << 8)) & 0x3FFF);
        }

        if (chunk is [(byte)'V', (byte)'P', (byte)'8', (byte)'L'])
        {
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

    private static unsafe Bitmap ApplyOrientation(Bitmap source, int orientation)
    {
        try
        {
            if (source.Format is not { BitsPerPixel: 32 } format)
            {
                return source;
            }

            var alphaFormat = source.AlphaFormat ?? AlphaFormat.Premul;
            var size = source.PixelSize;
            var width = size.Width;
            var height = size.Height;
            var swap = orientation >= 5;
            var destSize = swap ? new PixelSize(height, width) : size;

            if (!PixelOrientation.NeedsTransform(orientation))
            {
                return source;
            }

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
            Logger.Log($"Exif の向きを適用できませんでした: {ex.Message}", LogLevel.Debug);
            return source;
        }
    }

    public static byte[]? TryReadAllBytes(string path, CancellationToken token = default)
        => TryReadAllBytesCore(path, maxBytesExclusive: null, token, out _);

    public static byte[]? TryReadAllBytes(string path, long maxBytesExclusive, CancellationToken token = default)
        => maxBytesExclusive > 0
            ? TryReadAllBytesCore(path, maxBytesExclusive, token, out _)
            : null;

    public static byte[]? ReadAllBytesUnlessDenied(string path, long maxBytesExclusive, CancellationToken token)
    {
        var bytes = TryReadAllBytesCore(path, maxBytesExclusive, token, out var denied);
        if (denied is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(denied);
        return bytes;
    }

    private static byte[]? TryReadAllBytesCore(string path, long? maxBytesExclusive, CancellationToken token, out Exception? denied)
    {
        denied = null;
        try
        {
            return ReadAllBytes(path, maxBytesExclusive);
        }
        catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is null)
        {
            Logger.Log($"画像ファイルを読み込めませんでした（再試行します）: {path} ({ex.Message})", LogLevel.Debug);
        }
        catch (Exception ex)
        {
            denied = NetworkAuthenticationError.GetCode(ex) is not null ? ex : null;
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
            denied = NetworkAuthenticationError.GetCode(ex) is not null ? ex : null;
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
        return stream.ReadByte() == -1 ? bytes : null;
    }
}
