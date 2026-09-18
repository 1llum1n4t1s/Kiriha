using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class AppStoragePathsTests
{
    [Fact]
    public void ログディレクトリもテスト用の保存先へ隔離されること()
    {
        using var scope = new AppStorageScope();

        Assert.Equal(Path.Combine(scope.Directory, "logs"), AppStoragePaths.LogsDirectory);
    }
}
