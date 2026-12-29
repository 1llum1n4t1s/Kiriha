using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PDFtoImage;
using SkiaSharp;

namespace Kiriha.Services;

/// <summary>PDF の先頭ページを、環境の Shell 拡張に依存せずサムネイル化する。</summary>
internal static class PdfThumbnailService
{
    /// <summary>
    /// サムネイル化を諦めるファイルサイズ。pdfium へ渡す前に全体をメモリへ読み切る作りなので、
    /// 巨大なスキャン PDF が並んだフォルダーでは同時実行ぶんの巨大配列が積み上がる。
    /// 画像側の上限（32MB）より緩いのは、PDF は 1 ファイルが大きくなりやすい一方で
    /// 表示に使うのは先頭ページだけであり、実運用のスキャン PDF を取りこぼしたくないため。
    /// </summary>
    public const long MaxFileBytes = 64 * 1024 * 1024;

    private const int MaxRenderDimension = 4096;
    private const int MaxRenderPixels = 4_000_000;

    public static Bitmap? TryGetThumbnail(string path, int width)
    {
        try
        {
            if (width <= 0)
            {
                return null;
            }

            if (new FileInfo(path).Length > MaxFileBytes)
            {
                return null;
            }

            if (ImageDecodeService.TryReadAllBytes(path, MaxFileBytes + 1) is not { } bytes)
            {
                return null;
            }

            var pageSize = Conversion.GetPageSize(bytes, page: 0, password: null);
            if (!float.IsFinite(pageSize.Width) || !float.IsFinite(pageSize.Height)
                || pageSize.Width <= 0 || pageSize.Height <= 0)
            {
                return null;
            }

            var renderWidth = (double)Math.Min(width, MaxRenderDimension);
            var renderHeight = pageSize.Height / (double)pageSize.Width * renderWidth;
            var scale = Math.Min(1, Math.Min(MaxRenderDimension / renderHeight,
                Math.Sqrt(MaxRenderPixels / (renderWidth * renderHeight))));
            var boundedWidth = Math.Max(1, (int)(renderWidth * scale));
            var boundedHeight = Math.Max(1, (int)(renderHeight * scale));

            using var pdfStream = new MemoryStream(bytes, writable: false);
            using var rendered = Conversion.ToImage(
                pdfStream,
                page: 0,
                leaveOpen: false,
                password: null,
                options: new RenderOptions
                {
                    Width = boundedWidth,
                    Height = boundedHeight,
                    WithAspectRatio = true,
                });
            using var image = SKImage.FromBitmap(rendered);
            var size = new PixelSize(image.Width, image.Height);
            var result = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            try
            {
                bool success;
                using (var buffer = result.Lock())
                using (var destination = new SKPixmap(
                    new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul),
                    buffer.Address, buffer.RowBytes))
                {
                    success = image.ReadPixels(destination);
                }

                if (!success) { result.Dispose(); return null; }
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
        catch
        {
            return null;
        }
    }
}
