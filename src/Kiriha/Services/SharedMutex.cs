using System.Diagnostics;

namespace Kiriha.Services;

internal sealed class SharedMutex(string name) : IDisposable
{
    private static readonly TimeSpan OpenRetryInterval = TimeSpan.FromMilliseconds(50);

    private Mutex? _mutex;

    public bool TryAcquire(TimeSpan timeout)
    {
        var waiting = Stopwatch.StartNew();
        while (!TryOpen())
        {
            var left = timeout - waiting.Elapsed;
            if (left <= TimeSpan.Zero) return false;
            Thread.Sleep(left < OpenRetryInterval ? left : OpenRetryInterval);
        }

        var remaining = timeout - waiting.Elapsed;
        try
        {
            return _mutex!.WaitOne(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    public void Release() => _mutex!.ReleaseMutex();

    public void Dispose() => _mutex?.Dispose();

    private bool TryOpen()
    {
        try
        {
            _mutex ??= new Mutex(initiallyOwned: false, name);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
