using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>Shell の解析が、認証を拒否した共有を項目の数だけ試さないことを確かめる。</summary>
[Collection(NetworkAuthenticationCollection.Name)]
public sealed class ShellParseTests
{
    [Fact]
    public void 解析が認証の拒否を返したら残りを解析せず2回目も始めないこと()
    {
        using var share = new DeniedShare();
        string[] paths = [share.Root + @"\a", share.Root + @"\b"];
        var calls = 0;
        int Deny(string path, out nint pidl)
        {
            calls++;
            pidl = 0;
            return unchecked((int)0x8007052E);
        }

        var first = ShellContextMenuService.ParsePaths(paths, Deny);
        var second = ShellContextMenuService.ParsePaths(paths, Deny);

        Assert.Equal(1326, first.DenialCode);
        Assert.Equal(1326, second.DenialCode);
        Assert.Equal(1, calls);
        Assert.False(ShellContextMenuService.HasShellTarget(paths));
    }

    [Fact]
    public void 解析が別のコードで失敗した共有は認証を1回確かめて打ち切ること()
    {
        using var share = new DeniedShare();
        var calls = 0;
        int Fail(string path, out nint pidl)
        {
            calls++;
            pidl = 0;
            return unchecked((int)0x80004005);
        }

        var result = ShellContextMenuService.ParsePaths([share.Root + @"\a", share.Root + @"\b"], Fail);

        Assert.Equal(1326, result.DenialCode);
        Assert.Equal(1, calls);
        Assert.Equal(1, share.Attempts);
    }

    [Fact]
    public void 実行中の操作は猶予を過ぎてから確認の対象になり終われば外れること()
    {
        var operations = new RunningOperations();
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var grace = TimeSpan.FromMilliseconds(500);

        using (operations.Begin(now))
        {
            Assert.True(operations.HasPending);
            Assert.False(operations.HasOlderThan(grace, now));
            Assert.True(operations.HasOlderThan(grace, now + System.Diagnostics.Stopwatch.Frequency));
        }

        Assert.False(operations.HasPending);
    }

    [Fact]
    public void 始まったばかりのファイル操作があっても更新の再起動は待つこと()
    {
        using var running = FileOperationService.Operations.Begin(System.Diagnostics.Stopwatch.GetTimestamp());

        Assert.True(IdleUpdateManager.IsBusyForRestart());
    }
}
