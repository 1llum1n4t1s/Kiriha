using Avalonia.Media.Imaging;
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

    public static Bitmap? TryGetThumbnail(string path, int width)
    {
        try
        {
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

            using var pdfStream = new MemoryStream(bytes, writable: false);
            using var rendered = Conversion.ToImage(
                pdfStream,
                page: 0,
                leaveOpen: false,
                password: null,
                options: new RenderOptions
                {
                    Width = width,
                    Height = null,
                    WithAspectRatio = true,
                });
            using var image = SKImage.FromBitmap(rendered);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
            using var imageStream = encoded.AsStream();
            return new Bitmap(imageStream);
        }
        catch
        {
            // 破損・暗号化 PDF などは呼び出し側で通常アイコンへフォールバックする。
            return null;
        }
    }
}
