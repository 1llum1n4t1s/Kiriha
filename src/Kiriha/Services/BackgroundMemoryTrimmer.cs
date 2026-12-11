using System.Runtime;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace Kiriha.Services;

/// <summary>
/// メインウィンドウが非アクティブになったまま、アプリのどのウィンドウも前面に来ないで一定時間たったら、
/// マネージドヒープを圧縮して作業セットを OS へ返す。
///
/// タスクマネージャーなど他のアプリを見ている間や、トレイ・最小化で待機している間に、
/// 一度膨らんだ作業セット（直前の操作で触ったページ）が居座り続けるのを防ぐ。
/// 実測では非アクティブ時の作業セットが 380MB から 4MB まで下がり、復帰して操作すると 166MB（15 秒後 128MB）まで戻る。
/// 戻るのは触ったページだけである。
///
/// 動画・スライドショーの再生中（<c>isBusy</c>）は整理しない。デコーダーとフレームバッファーのページまで追い出して、
/// 再生が止まるのを避けるため。ギャラリー超解像の処理中も同様に整理しない。
/// ファイル操作など、それ以外の裏の処理中は作業セットが一時的に落ち、再フォールトで少し遅くなる（制約）。
///
/// 判定とタイマーは UI スレッドで動かす（<see cref="DispatcherTimer"/>）。実際の GC と作業セット整理だけをスレッドプールで実行する。
/// </summary>
internal sealed partial class BackgroundMemoryTrimmer : IDisposable
{
    /// <summary>非アクティブになってから整理を始めるまでの待ち時間。短い切り替えで整理が走らないようにする。</summary>
    internal static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(20);

    private readonly DispatcherTimer _timer;
    private readonly Func<bool> _isAppForeground;
    private readonly Func<bool> _isBusy;
    private readonly Action _trim;
    private bool _disposed;
    private int _trimming;

    /// <param name="isBusy">動画・スライドショーなど、整理を見送る処理が動いているか（UI スレッドで評価する）。</param>
    public BackgroundMemoryTrimmer(Func<bool>? isBusy = null, Func<bool>? isAppForeground = null, Action? trim = null, TimeSpan? delay = null)
    {
        _isBusy = isBusy ?? (() => false);
        _isAppForeground = isAppForeground ?? IsOwnProcessForeground;
        _trim = trim ?? TrimNow;
        _timer = new DispatcherTimer { Interval = delay ?? IdleDelay };
        _timer.Tick += OnTick;
    }

    /// <summary>メインウィンドウが非アクティブになった。待ち時間の後に整理する。</summary>
    public void OnDeactivated()
    {
        if (_disposed)
        {
            return;
        }

        // 再開で待ち時間を測り直す
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>メインウィンドウが前面に戻った。予約済みの整理を取り消す。</summary>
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

        // 一度止める。見送るときだけ下で再び動かす（UI スレッド上の処理なので、取り消しと競合しない）。
        _timer.Stop();

        try
        {
            if (_isAppForeground() || _isBusy())
            {
                // ビューアーなど別ウィンドウを操作中、または動画再生中は整理しない。もう少し待って見直す。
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
                    // 整理に失敗しても動作には影響しない。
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

    /// <summary>ヒープを圧縮して解放し、作業セットを OS へ返す。</summary>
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
