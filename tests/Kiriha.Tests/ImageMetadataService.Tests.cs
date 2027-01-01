using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class ImageMetadataServiceTests
{
    [Fact]
    public void Read_ReturnsAnEmptyListForAMissingFile()
    {
        using var temp = new TempDirectory("metadata-missing");

        Assert.Empty(ImageMetadataService.Read(temp.Combine("missing.jpg")));
    }

    [Fact]
    public void Read_ReturnsAnEmptyListForAFileWithoutMetadata()
    {
        using var temp = new TempDirectory("metadata-empty");
        var path = temp.Combine("empty.jpg");
        File.WriteAllBytes(path, []);

        Assert.Empty(ImageMetadataService.Read(path));
    }
}
