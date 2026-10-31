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

            // 呼び出し側（一覧）は列挙済みのサイズで先に弾くが、そこを通らない経路や
            // 列挙後に差し替えられた場合に備えて、実ファイルのサイズでもう一度見る。
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                return null;
            }

            // pdfium もネイティブ側から managed ストリームを読み返すため、
            // 途中の I/O 例外でプロセスが落ちないようメモリへ読み切ってから渡す（ImageDecodeService 参照）。
            // FileInfo の確認後にダウンロード等で伸びても、64 MiB を超えて配列化しない。
            // maxBytesExclusive なので +1 とし、従来どおり 64 MiB ちょうどは許可する。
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

            // 幅だけ指定すると、極端に縦長のページでは小さな PDF でも巨大な画像になる。
            // 通常ページの指定幅を保ちつつ、辺長と総画素数の両方を描画前に制限する。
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
                    // PDFtoImage は両辺指定時には比率を調整しないため、上で計算済みの寸法を渡す。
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
            // 破損・暗号化 PDF などは呼び出し側で通常アイコンへフォールバックする。
            return null;
        }
    }
}
