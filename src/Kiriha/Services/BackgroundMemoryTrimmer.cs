using System.Runtime;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace Kiriha.Services;

internal sealed partial class BackgroundMemoryTrimmer : IDisposable
{
    internal static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(20);

    private readonly DispatcherTimer _timer;
    private readonly Func<bool> _isAppForeground;
    private readonly Func<bool> _isBusy;
    private readonly Action _trim;
    private bool _disposed;
    private int _trimming;

    public BackgroundMemoryTrimmer(Func<bool>? isBusy = null, Func<bool>? isAppForeground = null, Action? trim = null, TimeSpan? delay = null)
    {
        _isBusy = isBusy ?? (() => false);
        _isAppForeground = isAppForeground ?? IsOwnProcessForeground;
        _trim = trim ?? TrimNow;
        _timer = new DispatcherTimer { Interval = delay ?? IdleDelay };
        _timer.Tick += OnTick;
    }

    public void OnDeactivated()
    {
        if (_disposed)
        {
            return;
        }

        _timer.Stop();
        _timer.Start();
    }

    public void OnActivated()
    {
        if (_disposed)
        {
            return;
        }

        _timer.Stop();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _timer.Stop();

        try
        {
            if (_isAppForeground() || _isBusy())
            {
                _timer.Start();
                return;
            }

            if (Interlocked.Exchange(ref _trimming, 1) == 1)
            {
                return;
            }

            _ = Task.Run(() =>
            {
                try
                {
                    _trim();
                }
                catch (Exception ex)
                {
                    Logger.LogException("バックグラウンドのメモリ整理に失敗しました", ex);
                }
                finally
                {
                    Volatile.Write(ref _trimming, 0);
                }
            });
        }
        catch (Exception ex)
        {
            Logger.LogException("バックグラウンドのメモリ整理に失敗しました", ex);
        }
    }

    internal static void TrimNow()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _ = K32EmptyWorkingSet(GetCurrentProcess());
    }

    private static bool IsOwnProcessForeground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0)
        {
            return false;
        }

        _ = GetWindowThreadProcessId(hwnd, out var processId);
        return processId == (uint)Environment.ProcessId;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool K32EmptyWorkingSet(nint process);
}
