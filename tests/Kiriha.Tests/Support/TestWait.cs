namespace Kiriha.Tests;

internal static class TestWait
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    internal static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Limit;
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
