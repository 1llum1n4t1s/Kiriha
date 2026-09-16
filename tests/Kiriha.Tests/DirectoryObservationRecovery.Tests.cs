using System.Collections.Concurrent;
using System.Diagnostics;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class DirectoryObservationRecoveryTests
{
    [Fact]
    public async Task 復帰待ちの最後の購読を解除したら監視を再開しないこと()
    {
        using var scope = new AppStorageScope();
        var watched = Path.Combine(scope.Directory, "watched");
        Directory.CreateDirectory(watched);
        using var log = new WatcherLog(watched);
        var notifications = new ConcurrentQueue<DirectoryChangeBatch>();
        using var subscription = DirectoryObservationService.Subscribe(watched, notifications.Enqueue);
        Assert.NotNull(subscription);
        Directory.Delete(watched);
        await log.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        subscription.Dispose();
        Directory.CreateDirectory(watched);
        await File.WriteAllTextAsync(Path.Combine(watched, "after-dispose.txt"), "解除後");
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Null(ObservationProbe.Find(watched));
        Assert.Empty(notifications);
        Assert.DoesNotContain(log.Messages, message => message.Contains("フォルダー監視を再開"));
    }

    [Fact]
    public async Task 監視先の削除中はエラーを繰り返さず再作成後に共有監視が復帰すること()
    {
        using var scope = new AppStorageScope();
        var watched = Path.Combine(scope.Directory, "watched");
        Directory.CreateDirectory(watched);
        using var log = new WatcherLog(watched);
        var firstReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var createdFile = Path.Combine(watched, "after-recovery.txt");
        using var first = DirectoryObservationService.Subscribe(watched, batch =>
        {
            if (batch.NeedsFullReload) firstReload.TrySetResult();
            if (batch.Changes.Any(change => change.FullPath == createdFile)) changed.TrySetResult();
        });
        using var second = DirectoryObservationService.Subscribe(watched, batch =>
        {
            if (batch.NeedsFullReload) secondReload.TrySetResult();
        });
        Assert.NotNull(first);
        Assert.NotNull(second);

        // 実際の Windows 監視から削除エラーを受け取り、2 回の再試行を跨いで確認する。
        Directory.Delete(watched);
        await log.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromSeconds(7));
        Assert.DoesNotContain(log.Messages, message => message.Contains("フォルダー監視を再開できませんでした"));

        Directory.CreateDirectory(watched);
        await Task.WhenAll(firstReload.Task, secondReload.Task).WaitAsync(TimeSpan.FromSeconds(20));
        await File.WriteAllTextAsync(createdFile, "復帰後の変更");
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class WatcherLog : TraceListener
    {
        private readonly string _path;
        public ConcurrentQueue<string> Messages { get; } = new();
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WatcherLog(string path)
        {
            _path = path;
            Trace.Listeners.Add(this);
        }

        public override void Write(string? message) => WriteLine(message);
        public override void WriteLine(string? message)
        {
            if (message is null || !message.Contains(_path, StringComparison.Ordinal)) return;
            Messages.Enqueue(message);
            if (message.Contains("フォルダー監視でエラーが発生しました")) Stopped.TrySetResult();
        }

        protected override void Dispose(bool disposing)
        {
            Trace.Listeners.Remove(this);
            base.Dispose(disposing);
        }
    }
}
