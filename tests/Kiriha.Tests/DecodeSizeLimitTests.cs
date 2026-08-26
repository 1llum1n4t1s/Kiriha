using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class DecodeSizeLimitTests
{
    [Fact]
    public void 上限を超える画像は全体をメモリへ読み込まないこと()
    {
        using var temp = new TempDirectory("decode-limit");
        var path = temp.Combine("large.png");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.SetLength(ImageDecodeService.MaxFileBytes + 1);
        }

        Assert.Null(ImageDecodeService.TryDecodeToWidth(path, 32));
    }
}
