// 他のスレッドが先に Dispatcher.UIThread を作らないよう、どのテストより前に UI スレッドを起こす。
[assembly: Xunit.AssemblyFixture(typeof(Kiriha.Tests.UiThreadOwner))]

namespace Kiriha.Tests;

public sealed class UiThreadOwner
{
    public UiThreadOwner() => _ = UiThread.Instance;
}

/// <summary>
/// Avalonia の変換オブジェクトは、最初に Dispatcher.UIThread に触れたスレッドしか操作できない。
/// 専用の 1 スレッドへ集めて実行し、await の続きも同じスレッドへ戻す。
/// 複数の移動・読み直しが重なるテストでも、本番と同じく続きを直列に走らせるために使う。
/// </summary>
internal sealed class UiThread
{
    public static readonly UiThread Instance = new();

    private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly Context _context;

    private UiThread()
    {
        _context = new Context(_queue);
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(_context);
            // このスレッドを Dispatcher.UIThread の持ち主にして、テストが投稿された処理を回せるようにする。
            _ = Avalonia.Threading.Dispatcher.UIThread;
            ready.Set();
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        })
        { IsBackground = true, Name = "テスト用 UI スレッド" };
        thread.Start();
        ready.Wait();
    }

    public Task Run(Func<Task> body)
    {
        var completion = new TaskCompletionSource();
        _queue.Add((_ =>
        {
            Task running;
            try { running = body(); }
            catch (Exception ex) { completion.SetException(ex); return; }

            running.ContinueWith(
                task =>
                {
                    if (task.IsFaulted) completion.SetException(task.Exception!.InnerExceptions);
                    else if (task.IsCanceled) completion.SetCanceled();
                    else completion.SetResult();
                },
                TaskScheduler.Default);
        }, null));
        return completion.Task;
    }

    private sealed class Context(System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> queue)
        : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => queue.Add((d, state));
    }
}
