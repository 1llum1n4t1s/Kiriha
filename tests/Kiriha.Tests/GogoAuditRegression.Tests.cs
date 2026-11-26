using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

public sealed class GogoAuditRegressionTests
{
    [Fact]
    public void 競合した新規フォルダーは別名で作成すること()
    {
        using var temp = new TempDirectory("unique-directory");
        var existing = temp.CreateSubDirectory("新しいフォルダー");
        var marker = Path.Combine(existing, "other-process.txt");
        File.WriteAllText(marker, "keep");

        var created = TabViewModel.CreateUniqueDirectory(temp.Root, "新しいフォルダー");

        Assert.Equal(temp.Combine("新しいフォルダー (2)"), created);
        Assert.True(Directory.Exists(created));
        Assert.Equal("keep", File.ReadAllText(marker));
    }
}
