using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>自動更新の適用を待つ処理。表示先の選択はウィンドウ基盤が要るためここでは扱わない。</summary>
public sealed class UpdateDialogOwnerTests
{
    [Fact]
    public async Task 更新の適用はAIの処理が終わるまで待つこと()
    {
        var busy = true;
        var states = new List<bool>();
        var waiting = IdleUpdateManager.WaitUntilIdleAsync(
            () => Volatile.Read(ref busy), states.Add, TimeSpan.FromMilliseconds(10), CancellationToken.None);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);

        Volatile.Write(ref busy, false);
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([true, false], states.Distinct());
    }

    [Fact]
    public async Task ダイアログを閉じたら待つのをやめて適用しないこと()
    {
        using var closed = new CancellationTokenSource();
        var states = new List<bool>();
        var waiting = IdleUpdateManager.WaitUntilIdleAsync(
            () => true, states.Add, TimeSpan.FromMilliseconds(10), closed.Token);

        await closed.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal([true, false], states.Distinct());
    }
}
