using System.Diagnostics;
using Kiriha.Setup;
using Xunit;

namespace Kiriha.Tests;

public sealed class SetupProcessDiscoveryTests
{
    [Fact]
    public void FindsOnlyProcessesUsingTheSpecifiedFile()
    {
        using var temp = new TempDirectory();
        var target = Path.Combine(temp.Root, "target", "Update.exe");
        var foreign = Path.Combine(temp.Root, "other", "Update.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        File.WriteAllText(target, "target");
        File.WriteAllText(foreign, "other");

        using var other = StartFileHolder(foreign);
        try
        {
            var targetUsers = RestartManagerProcesses.Find([target]);
            Assert.DoesNotContain(targetUsers, process => process.ProcessId == other.Id);
            Assert.Contains(RestartManagerProcesses.Find([foreign]), process => process.ProcessId == other.Id);

            using var matching = StartFileHolder(target);
            try
            {
                targetUsers = RestartManagerProcesses.Find([target]);
                Assert.Contains(targetUsers, process => process.ProcessId == matching.Id
                    && process.CreationTime == matching.StartTime.ToUniversalTime().ToFileTimeUtc());
                Assert.DoesNotContain(targetUsers, process => process.ProcessId == other.Id);
            }
            finally { StopFileHolder(matching); }
        }
        finally { StopFileHolder(other); }
    }

    private static Process StartFileHolder(string file)
    {
        var ready = file + ".ready";
        var start = new ProcessStartInfo("pwsh.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        };
        start.Environment["KIRIHA_TEST_LOCK_PATH"] = file;
        start.Environment["KIRIHA_TEST_LOCK_READY"] = ready;
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "$f=[IO.File]::Open($env:KIRIHA_TEST_LOCK_PATH,'Open','ReadWrite','None');" +
            "try{[IO.File]::WriteAllText($env:KIRIHA_TEST_LOCK_READY,'ready');[Console]::ReadLine()|Out-Null}finally{$f.Dispose()}" })
            start.ArgumentList.Add(argument);
        var process = Process.Start(start) ?? throw new IOException("検証用プロセスを起動できません。");
        if (SpinWait.SpinUntil(() => File.Exists(ready) || process.HasExited, TimeSpan.FromSeconds(10)) && File.Exists(ready)) return process;
        StopFileHolder(process);
        process.Dispose();
        throw new IOException("検証用プロセスの準備が完了しませんでした。");
    }

    private static void StopFileHolder(Process process)
    {
        if (process.HasExited) return;
        process.StandardInput.WriteLine("finish");
        process.StandardInput.Close();
        if (!process.WaitForExit(10000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
    }
}
