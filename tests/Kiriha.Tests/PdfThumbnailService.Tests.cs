using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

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
