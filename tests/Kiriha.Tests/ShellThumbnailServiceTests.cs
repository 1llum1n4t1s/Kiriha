using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed partial class ShellThumbnailServiceTests
{
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    [Theory]
    [InlineData(16, 1)]
    [InlineData(17, 0)]
    [InlineData(32, 0)]
    [InlineData(33, 2)]
    [InlineData(48, 2)]
    [InlineData(49, 4)]
    [InlineData(256, 4)]
    public void SelectImageListSize_ChoosesSmallestSuitableList(int requestedSize, int expected)
        => Assert.Equal(expected, ShellThumbnailService.SelectImageListSize(requestedSize));

    [Fact]
    public async Task TryGetSystemIconIndex_ConcurrentExtensionQueries_AllSucceed()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(taskIndex => Task.Run(() =>
        {
            var initializeResult = CoInitializeEx(0, 0);
            var shouldUninitialize = initializeResult >= 0;
            try
            {
                var succeeded = initializeResult >= 0 || initializeResult == RpcEChangedMode;
                var iconIndex = -1;
                nint imageList = 0;
                if (succeeded)
                {
                    succeeded = ShellThumbnailService.TryGetSystemIconIndex(
                        ".txt",
                        fileAttributes: 0x00000080,
                        additionalFlags: 0x00000010,
                        out iconIndex,
                        out _,
                        out imageList);
                }

                return (initializeResult, succeeded, iconIndex, imageList);
            }
            finally
            {
                if (shouldUninitialize)
                {
                    CoUninitialize();
                }
            }
        })));

        Assert.All(results, result =>
        {
            Assert.True(
                result.initializeResult >= 0 || result.initializeResult == RpcEChangedMode,
                $"COM の初期化に失敗しました: 0x{result.initializeResult:X8}");
            Assert.True(result.succeeded, "拡張子アイコンの照会が再試行後も失敗しました。");
            Assert.True(result.iconIndex >= 0);
            Assert.NotEqual(0, result.imageList);
        });
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();
}
