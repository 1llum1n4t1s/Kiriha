namespace Kiriha.Tests;

/// <summary>
/// 非同期に反映される状態を待つ共通の補助。<c>using static Kiriha.Tests.TestWait;</c> で
/// <see cref="WaitUntilAsync"/> を直接呼ぶ。
/// </summary>
internal static class TestWait
{
    /// <summary>条件が満たされるまで 10 ms 間隔で見る。15 秒で満たされなければ <paramref name="what"/> を添えて失敗させる。</summary>
    internal static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new Xunit.Sdk.XunitException($"時間内に満たされませんでした: {what}");
            }

            await Task.Delay(10);
        }
    }
}
