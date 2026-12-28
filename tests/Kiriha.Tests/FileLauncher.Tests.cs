using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class FileLauncherTests
{
    [Fact]
    public void 作業フォルダーは開くファイルのある場所にする()
    {
        using var temp = new TempDirectory("launch");
        var batch = temp.CreateFile("run.bat");

        var info = FileLauncher.CreateStartInfo(batch);

        Assert.Equal((batch, temp.Root, true), (info.FileName, info.WorkingDirectory, info.UseShellExecute));
    }
}
