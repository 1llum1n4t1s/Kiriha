using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>メタ情報の取得失敗経路。シェルのプロパティ値の整形は環境（ロケール・ハンドラー）に依存するため扱わない。</summary>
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
