using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>自動更新の確認で、無視した版の比較。表示先の選択はウィンドウ基盤が要るためここでは扱わない。</summary>
public sealed class UpdateDialogOwnerTests
{
    [Theory]
    [InlineData("v1.2.3", "1.2.3", true)]
    [InlineData(" 1.2.3 ", "V1.2.3", true)]
    [InlineData("1.2.4", "v1.2.3", false)]
    [InlineData("1.2.3", null, false)]
    [InlineData(null, "1.2.3", false)]
    public void 無視した版は接頭辞と空白を区別せず比べること(string? available, string? ignored, bool expected)
        => Assert.Equal(expected, UpdateService.IsIgnoredVersion(available, ignored));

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

        Assert.Equal([true, false], states);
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
        Assert.Equal([true, false], states);
    }
}
