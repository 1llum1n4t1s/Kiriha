using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed partial class ShellThumbnailServiceTests
{
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    [Fact]
    public void SelectSystemIconIndex_GenericActual_UsesRegisteredExtension()
    {
        var selected = ShellThumbnailService.SelectSystemIconIndex(
            actualIndex: 7,
            extensionIndex: 19,
            genericIndex: 7,
            isFolderOrDrive: false,
            prefersActualItemIcon: false);

        Assert.Equal(19, selected);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SelectSystemIconIndex_ItemSpecificActual_KeepsActual(
        bool isFolderOrDrive,
        bool prefersActualItemIcon)
    {
        var selected = ShellThumbnailService.SelectSystemIconIndex(
            actualIndex: 7,
            extensionIndex: 19,
            genericIndex: 7,
            isFolderOrDrive,
            prefersActualItemIcon);

        Assert.Equal(7, selected);
    }

    [Fact]
    public void SelectSystemIconIndex_DistinctActual_KeepsActual()
    {
        var selected = ShellThumbnailService.SelectSystemIconIndex(
            actualIndex: 23,
            extensionIndex: 19,
            genericIndex: 7,
            isFolderOrDrive: false,
            prefersActualItemIcon: false);

        Assert.Equal(23, selected);
    }

    [Fact]
    public void SelectSystemIconIndex_MissingActual_UsesRegisteredExtension()
    {
        var selected = ShellThumbnailService.SelectSystemIconIndex(
            actualIndex: null,
            extensionIndex: 19,
            genericIndex: null,
            isFolderOrDrive: false,
            prefersActualItemIcon: false);

        Assert.Equal(19, selected);
    }

    [Theory]
    [InlineData(".exe")]
    [InlineData(".LNK")]
    [InlineData(".ico")]
    [InlineData(".url")]
    public void UsesPerItemIcon_ItemSpecificFormats_ReturnsTrue(string extension)
        => Assert.True(ShellThumbnailService.UsesPerItemIcon(extension));

    [Theory]
    [InlineData(0x20000000u, true)]
    [InlineData(0x20400000u, false)]
    [InlineData(0x00400000u, false)]
    public void IsShellFolder_StreamBackedShellItemsRemainFiles(uint attributes, bool expected)
        => Assert.Equal(expected, ShellThumbnailService.IsShellFolder(attributes));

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
