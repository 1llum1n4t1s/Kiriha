using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class DirectoryObservationRecoveryTests : IDisposable
{
    private readonly int[] _originalRestartDelays = DirectoryObservationService.RestartDelaysMilliseconds;

    public DirectoryObservationRecoveryTests()
        => DirectoryObservationService.RestartDelaysMilliseconds = [200, 400, 800, 1600, 3000];

    public void Dispose()
        => DirectoryObservationService.RestartDelaysMilliseconds = _originalRestartDelays;

    [Fact]
    public async Task 大小だけの改名は新しい表記で配信すること()
    {
        using var scope = new AppStorageScope();
        var path = Path.Combine(scope.Directory, "renamed");
        Directory.CreateDirectory(path);
        var delivered = new TaskCompletionSource<DirectoryChangeBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = DirectoryObservationService.Subscribe(path, batch =>
        {
            if (batch.Changes.Count > 0) delivered.TrySetResult(batch);
        });
        var observation = ObservationProbe.Find(path)!;
        var record = observation.GetType().GetMethod("Record", BindingFlags.Instance | BindingFlags.NonPublic)!;

        record.Invoke(observation, [DirectoryChangeKind.Deleted, Path.Combine(path, "memo.txt")]);
        record.Invoke(observation, [DirectoryChangeKind.Created, Path.Combine(path, "MEMO.txt")]);

        var change = Assert.Single((await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10))).Changes);
        Assert.Equal(Path.Combine(path, "MEMO.txt"), change.FullPath);
    }

    [Fact]
    public void 再試行中に作り直した監視は再試行側が閉じないこと()
    {
        using var scope = new AppStorageScope();
        var path = Path.Combine(scope.Directory, "rebuilt");
        Directory.CreateDirectory(path);
        var source = DirectoryObservationService.CreateSource;
        DirectoryObservationService.RestartDelaysMilliseconds = [20];
        var watchers = new ConcurrentQueue<FakeWatcher>();
        Action<Exception>? fail = null;
        DirectoryObservationService.CreateSource = (target, record, error, reload) =>
        {
            if (target != path) return source(target, record, error, reload);
            fail = error;
            var watcher = new FakeWatcher();
            watchers.Enqueue(watcher);
            return watcher;
        };
        try
        {
            Action<DirectoryChangeBatch> callback = _ => { };
            using var subscription = DirectoryObservationService.Subscribe(path, callback)!;
            var gate = (Lock)typeof(DirectoryObservationService)
                .GetField("Gate", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            using (gate.EnterScope())
            {
                fail!(new IOException("瞬断"));
                Thread.Sleep(500);
                DirectoryObservationService.Rebuild(subscription);
            }

            Thread.Sleep(500);

            Assert.False(watchers.Last().Disposed);
        }
        finally { DirectoryObservationService.CreateSource = source; }
    }

    [Fact]
    public void ポーリング監視を作り直したら取りこぼしがあり得ると返すこと()
    {
        using var scope = new AppStorageScope();
        var path = Path.Combine(scope.Directory, "polled");
        Directory.CreateDirectory(path);
        var source = DirectoryObservationService.CreateSource;
        DirectoryObservationService.CreateSource = (target, record, error, reload) =>
            target == path ? DirectoryPollingSource.Subscribe(target, record, error) : source(target, record, error, reload);
        try
        {
            using var subscription = DirectoryObservationService.Subscribe(path, _ => { })!;

            Assert.True(DirectoryObservationService.Rebuild(subscription));
        }
        finally { DirectoryObservationService.CreateSource = source; }
    }

    private sealed class FakeWatcher : IDisposable
    {
        public volatile bool Disposed;

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void 名前変更の片側が欠けたら既知側を配信し共有先を再列挙すること()
    {
        using var scope = new AppStorageScope();
        var firstPath = Path.Combine(scope.Directory, "first");
        var secondPath = Path.Combine(scope.Directory, "second");
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        var changes = new List<(DirectoryChangeKind Kind, string Path)>();
        var errors = new List<Exception>();
        var firstReloads = 0;
        var secondReloads = 0;
        var testThread = Environment.CurrentManagedThreadId;
        bool IsSynthetic() => Environment.CurrentManagedThreadId == testThread;
        using var first = DirectoryChangeSource.Subscribe(firstPath, (kind, path) => { if (IsSynthetic()) changes.Add((kind, path)); },
            errors.Add, () => { if (IsSynthetic()) firstReloads++; });
        using var second = DirectoryChangeSource.Subscribe(secondPath, (_, _) => { }, errors.Add, () => { if (IsSynthetic()) secondReloads++; });
        var watcher = GetWatcher(first);
        Assert.Same(watcher, GetWatcher(second));
        var canonical = ((ValueTuple<string, string>)typeof(DirectoryChangeSource)
            .GetMethod("ResolveDirectory", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [firstPath])!).Item1;
        var relative = Path.Combine(Path.GetRelativePath(watcher.Path, canonical), "known.txt");

        var missingOld = new RenamedEventArgs(WatcherChangeTypes.Renamed, watcher.Path, relative, null);
        Assert.Equal(watcher.Path, missingOld.OldFullPath);
        RaiseWatcherEvent(watcher, "OnRenamed", missingOld);
        var missingNew = new RenamedEventArgs(WatcherChangeTypes.Renamed, watcher.Path, null, relative);
        Assert.Equal(watcher.Path, missingNew.FullPath);
        RaiseWatcherEvent(watcher, "OnRenamed", missingNew);

        Assert.Equal([(DirectoryChangeKind.Created, Path.Combine(firstPath, "known.txt")),
            (DirectoryChangeKind.Deleted, Path.Combine(firstPath, "known.txt"))], changes);
        Assert.Equal(2, firstReloads);
        Assert.Equal(2, secondReloads);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task バッファ溢れ後は共有監視を維持し全購読先を再列挙して変更を受け取ること()
    {
        using var scope = new AppStorageScope();
        var firstPath = Path.Combine(scope.Directory, "first");
        var secondPath = Path.Combine(scope.Directory, "second");
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        var firstReload = new TaskCompletionSource<DirectoryChangeBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var createdFile = Path.Combine(firstPath, "after-overflow.txt");
        var beforeOverflow = DateTime.MaxValue;
        var lastReloadTicks = 0L;
        using var first = DirectoryObservationService.Subscribe(firstPath, batch =>
        {
            if (batch.NeedsFullReload) Volatile.Write(ref lastReloadTicks, batch.LastEventUtc.Ticks);
            if (batch.NeedsFullReload && batch.LastEventUtc >= beforeOverflow) firstReload.TrySetResult(batch);
            if (batch.Changes.Any(change => change.FullPath == createdFile)) changed.TrySetResult();
        });
        using var second = DirectoryObservationService.Subscribe(secondPath, batch =>
        {
            if (batch.NeedsFullReload) secondReload.TrySetResult();
        });
        Assert.NotNull(first);
        Assert.NotNull(second);
        var firstSource = GetObservationSource(firstPath);
        var secondSource = GetObservationSource(secondPath);
        var watcher = GetWatcher(firstSource);
        Assert.Same(watcher, GetWatcher(secondSource));

        beforeOverflow = DateTime.UtcNow;
        RaiseWatcherEvent(watcher, "OnError", new ErrorEventArgs(new InternalBufferOverflowException()));
        await Task.WhenAll(firstReload.Task, secondReload.Task).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.InRange((await firstReload.Task).LastEventUtc, beforeOverflow, DateTime.UtcNow);
        Assert.Same(firstSource, GetObservationSource(firstPath));
        Assert.Same(secondSource, GetObservationSource(secondPath));
        Assert.True(watcher.EnableRaisingEvents);
        await WriteUntilDeliveredAsync(createdFile, "溢れ後の変更", changed.Task, () => Volatile.Read(ref lastReloadTicks));
    }

    private static async Task WriteUntilDeliveredAsync(string path, string content, Task delivered, Func<long> lastReloadTicks)
    {
        var elapsed = Stopwatch.StartNew();
        var writtenTicks = DateTime.UtcNow.Ticks;
        await File.WriteAllTextAsync(path, content);
        while (!delivered.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (lastReloadTicks() >= writtenTicks)
            {
                writtenTicks = DateTime.UtcNow.Ticks;
                await File.AppendAllTextAsync(path, "追記");
            }
            await Task.WhenAny(delivered, Task.Delay(50));
        }
        Assert.True(delivered.IsCompleted, "変更が 10 秒以内に配信されませんでした。");
    }

    private static object GetObservationSource(string path)
    {
        var observation = ObservationProbe.Find(path)!;
        return observation.GetType().GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(observation)!;
    }

    private static FileSystemWatcher GetWatcher(object source)
    {
        var owner = source.GetType().GetProperty("Owner")!.GetValue(source)!;
        return (FileSystemWatcher)owner.GetType().GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
    }

    private static void RaiseWatcherEvent(FileSystemWatcher watcher, string method, EventArgs args)
        => typeof(FileSystemWatcher).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(watcher, [args]);

    [Fact]
    public async Task 削除通知を失っても監視先の再作成で再列挙すること()
    {
        using var scope = new AppStorageScope();
        var watched = Path.Combine(scope.Directory, "parent", "watched");
        Directory.CreateDirectory(watched);
        var missingReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoredReload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = DirectoryObservationService.Subscribe(watched, batch =>
        {
            if (!batch.NeedsFullReload) return;
            if (Directory.Exists(watched)) restoredReload.TrySetResult();
            else missingReload.TrySetResult();
        });
        Assert.NotNull(subscription);
        var source = GetObservationSource(watched);
        var watcher = GetWatcher(source);

        watcher.EnableRaisingEvents = false;
        Directory.Delete(Path.GetDirectoryName(watched)!, recursive: true);
        watcher.EnableRaisingEvents = true;
        RaiseWatcherEvent(watcher, "OnError", new ErrorEventArgs(new InternalBufferOverflowException()));
        await missingReload.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Directory.CreateDirectory(watched);
        await restoredReload.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Same(source, GetObservationSource(watched));
    }

    [Fact]
    public async Task 復帰待ちの最後の購読を解除したら監視を再開しないこと()
    {
        using var scope = new AppStorageScope();
        var watched = Path.Combine(scope.Directory, "watched");
        Directory.CreateDirectory(watched);
        using var log = new WatcherLog(watched);
        var notifications = new ConcurrentQueue<DirectoryChangeBatch>();
        var unsubscribed = false;
        using var subscription = DirectoryObservationService.Subscribe(watched, batch =>
        {
            if (Volatile.Read(ref unsubscribed)) notifications.Enqueue(batch);
        });
        Assert.NotNull(subscription);
        Directory.Delete(watched);
        await log.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        subscription.Dispose();
        Volatile.Write(ref unsubscribed, true);
        Directory.CreateDirectory(watched);
        await File.WriteAllTextAsync(Path.Combine(watched, "after-dispose.txt"), "解除後");
        await Task.Delay(TimeSpan.FromMilliseconds(500));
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
        var lastReloadTicks = 0L;
        using var first = DirectoryObservationService.Subscribe(watched, batch =>
        {
            if (batch.NeedsFullReload) Volatile.Write(ref lastReloadTicks, batch.LastEventUtc.Ticks);
            if (batch.NeedsFullReload) firstReload.TrySetResult();
            if (batch.Changes.Any(change => change.FullPath == createdFile)) changed.TrySetResult();
        });
        using var second = DirectoryObservationService.Subscribe(watched, batch =>
        {
            if (batch.NeedsFullReload) secondReload.TrySetResult();
        });
        Assert.NotNull(first);
        Assert.NotNull(second);

        Directory.Delete(watched);
        await log.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromMilliseconds(700));
        Assert.DoesNotContain(log.Messages, message => message.Contains("フォルダー監視を再開できませんでした"));

        Directory.CreateDirectory(watched);
        await Task.WhenAll(firstReload.Task, secondReload.Task).WaitAsync(TimeSpan.FromSeconds(20));
        await WriteUntilDeliveredAsync(createdFile, "復帰後の変更", changed.Task, () => Volatile.Read(ref lastReloadTicks));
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
