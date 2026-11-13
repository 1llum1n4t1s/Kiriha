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

        // 補助プロセスは標準入力で正常終了させ、応答しなければ強制終了する（FileLockHolder.Dispose）。
        using var other = FileLockHolder.Start(foreign);
        var targetUsers = RestartManagerProcesses.Find([target]);
        Assert.DoesNotContain(targetUsers, process => process.ProcessId == other.Id);
        Assert.Contains(RestartManagerProcesses.Find([foreign]), process => process.ProcessId == other.Id);

        using var matching = FileLockHolder.Start(target);
        targetUsers = RestartManagerProcesses.Find([target]);
        Assert.Contains(targetUsers, process => process.ProcessId == matching.Id
            && process.CreationTime == matching.Process.StartTime.ToUniversalTime().ToFileTimeUtc());
        Assert.DoesNotContain(targetUsers, process => process.ProcessId == other.Id);
    }
}
