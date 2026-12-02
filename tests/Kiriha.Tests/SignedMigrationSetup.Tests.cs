using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class SignedMigrationSetupTests
{
    [Fact]
    public void UnsignedInstallerCannotBeExecuted()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Root, "Setup.exe");
        File.WriteAllText(path, "not a signed installer");
        Assert.Throws<IOException>(() => SignedMigrationSetup.Verify(path, new Version(1, 1, 21), Architecture.X64));
    }

    [Fact]
    public void 署名が有効でも発行者が一致しなければ拒否する()
    {
        // 実行中の .NET ホスト（dotnet.exe）は Microsoft の Authenticode 署名を持つ。本アプリの発行者ではない。
        var host = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
        Assert.True(File.Exists(host), $"署名付きの dotnet.exe が見つかりません: {host}");

        var error = Assert.Throws<IOException>(() => SignedMigrationSetup.Verify(host, new Version(1, 1, 21), Architecture.X64));

        Assert.Equal("移行用Setupの発行者が一致しません。", error.Message);
    }
}
