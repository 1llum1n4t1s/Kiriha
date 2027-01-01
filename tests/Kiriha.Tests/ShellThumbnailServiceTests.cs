using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed partial class ShellThumbnailServiceTests
{
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    [Theory]
    [InlineData(true, 0, 0, 0, 0, 10, 20, 30, 255)]
    [InlineData(true, 64, 0, 128, 128)]
    [InlineData(false, 10, 20, 30, 255, 0, 0, 0, 255)]
    [InlineData(false, 10, 20, 30, 0, 0, 0, 0, 0)]
    [InlineData(false, 0, 0, 0, 0)]
    [InlineData(false, 0, 0, 0, 0, 200, 0, 0, 100)]
    public void サムネイルの透過は乗算済みのアルファがあるときだけ保つ(bool expected, params int[] pixels)
        => Assert.Equal(expected, ShellThumbnailService.HasTransparency(pixels.Select(value => (byte)value).ToArray()));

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

    [Theory]
    [InlineData("plain")]
    [InlineData("desktop.ini")]
    [InlineData("drive")]
    public void TryGetSystemIconIndex_属性の照会を省いてもフォルダーの番号は変わらない(string kind)
    {
        using var temp = new TempFolder();
        var path = kind == "drive" ? Path.GetPathRoot(temp.Path)! : temp.Path;
        if (kind == "desktop.ini")
        {
            var ini = Path.Combine(path, "desktop.ini");
            File.WriteAllText(ini, "[.ShellClassInfo]\r\nIconResource=C:\\Windows\\System32\\shell32.dll,12\r\n", System.Text.Encoding.Unicode);
            File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        }

        var initializeResult = CoInitializeEx(0, 0);
        try
        {
            Assert.Equal(WaitForIconIndex(path, 0x00000800), WaitForIconIndex(path, 0));
        }
        finally
        {
            if (initializeResult >= 0) CoUninitialize();
        }
    }

    private static int WaitForIconIndex(string path, uint flags)
    {
        var index = 0;
        Assert.True(SpinWait.SpinUntil(
            () => ShellThumbnailService.TryGetSystemIconIndex(path, 0, flags, out index, out _, out _), TimeSpan.FromSeconds(10)));
        return index;
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("Kiriha.Tests.Icon.").FullName;

        public void Dispose()
        {
            foreach (var entry in new DirectoryInfo(Path).EnumerateFileSystemInfos()) entry.Attributes = FileAttributes.Normal;
            File.SetAttributes(Path, FileAttributes.Directory);
            Directory.Delete(Path, recursive: true);
        }
    }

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
