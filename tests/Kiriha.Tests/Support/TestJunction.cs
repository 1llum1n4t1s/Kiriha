using Xunit;

namespace Kiriha.Tests;

internal static class TestJunction
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static void Create(string link, string target)
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = "/d /v:off /c mklink /J \"%KIRIHA_TEST_LINK%\" \"%KIRIHA_TEST_TARGET%\" >nul",
        };
        start.Environment["KIRIHA_TEST_LINK"] = link;
        start.Environment["KIRIHA_TEST_TARGET"] = target;
        using var process = System.Diagnostics.Process.Start(start)!;
        if (!process.WaitForExit(Timeout))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"ジャンクションの作成が {Timeout.TotalSeconds} 秒以内に終わりませんでした: {link}");
        }

        Assert.Equal(0, process.ExitCode);
    }
}
