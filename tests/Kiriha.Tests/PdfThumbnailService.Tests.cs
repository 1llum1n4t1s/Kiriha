using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// PDF サムネイルの失敗経路。描画の成功経路は Avalonia の Bitmap を要するため、ここでは扱わない。
/// いずれも例外を外へ出さず null を返すこと（一覧の描画を止めない）を確認する。
/// </summary>
public sealed class PdfThumbnailServiceTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void TryGetThumbnail_ReturnsNullForANonPositiveWidth(int width)
    {
        using var temp = new TempDirectory("pdf-width");
        var path = temp.Combine("a.pdf");
        File.WriteAllBytes(path, "%PDF-1.4"u8.ToArray());

        Assert.Null(PdfThumbnailService.TryGetThumbnail(path, width));
    }

    [Fact]
    public void TryGetThumbnail_ReturnsNullForAMissingFile()
    {
        using var temp = new TempDirectory("pdf-missing");

        Assert.Null(PdfThumbnailService.TryGetThumbnail(temp.Combine("missing.pdf"), 128));
    }

    [Fact]
    public void TryGetThumbnail_ReturnsNullForContentThatIsNotAPdf()
    {
        using var temp = new TempDirectory("pdf-garbage");
        var path = temp.Combine("garbage.pdf");
        File.WriteAllBytes(path, "this is not a pdf"u8.ToArray());

        Assert.Null(PdfThumbnailService.TryGetThumbnail(path, 128));
    }

    [Fact]
    public void TryGetThumbnail_ReturnsNullForAFileOverTheSizeLimitWithoutReadingIt()
    {
        using var temp = new TempDirectory("pdf-large");
        var path = temp.Combine("large.pdf");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.SetLength(PdfThumbnailService.MaxFileBytes + 1);
        }

        Assert.Null(PdfThumbnailService.TryGetThumbnail(path, 128));
    }
}
