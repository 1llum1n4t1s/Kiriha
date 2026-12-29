using System.Reflection;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// ルート単位で共有する <see cref="DirectoryChangeSource"/>。
/// cccc 判定: SubscribeCore=6・ResolveDirectory=6・Subscription.Deliver=6 はテストを書く。
/// Subscribe=3 は低いため直接は書かず、SubscribeCore を通して確かめる。RootWatcher の各メソッド（max 1〜4）も同様に省く。
/// 権限拒否のポーリング切り替えと、取得競合で監視が停止した場合の分岐は、実環境で再現できないため未テスト。
/// </summary>
/// <remarks>
/// 監視はボリューム全体を見るため、無関係な実イベントも別スレッドから届く。
/// 合成イベントはテストのスレッドへ同期配信されるので、記録はそのスレッドからの呼び出しだけに絞る。
/// </remarks>
[Collection(AppStorageCollection.Name)]
public sealed class DirectoryChangeSourceTests
{
    /// <summary>
    /// 先に走った別のテストが、閉じていない購読を残して終わることがある。
    /// 残った購読が同じボリュームの監視を握り続けると「最後の購読を解除したら監視を閉じる」検証が崩れるため、
    /// 各テストの前に、登録済みの監視が無くなるまで閉じる。
    /// </summary>
    public DirectoryChangeSourceTests()
        => Assert.True(SpinWait.SpinUntil(() => DrainRoots() == 0, TimeSpan.FromSeconds(15)), "残った監視を閉じ切れません");

    /// <returns>閉じた監視の数。</returns>
    private static int DrainRoots()
    {
        var type = typeof(DirectoryChangeSource);
        var gate = (Lock)type.GetField("Gate", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var roots = (System.Collections.IDictionary)type.GetField("Roots", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var leaked = new List<object>();
        lock (gate)
        {
            foreach (System.Collections.DictionaryEntry entry in roots) leaked.Add(entry.Value!);
            roots.Clear();
        }

        foreach (var watcher in leaked)
        {
            watcher.GetType().GetMethod("DisposeWatcher")!.Invoke(watcher, null);
        }

        return leaked.Count;
    }

    private sealed class Recorder
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;
        private bool IsSynthetic => Environment.CurrentManagedThreadId == _thread;

        public List<(DirectoryChangeKind Kind, string Path)> Changes { get; } = [];
        public List<Exception> Errors { get; } = [];
        public int Invalidations { get; private set; }

        public IDisposable Subscribe(string path) => DirectoryChangeSource.Subscribe(
            path,
            (kind, changed) => { if (IsSynthetic) Changes.Add((kind, changed)); },
            error => { if (IsSynthetic) Errors.Add(error); },
            () => { if (IsSynthetic) Invalidations++; });
    }

    private static FileSystemWatcher GetWatcher(IDisposable subscription)
    {
        var owner = subscription.GetType().GetProperty("Owner")!.GetValue(subscription)!;
        return (FileSystemWatcher)owner.GetType().GetField("_watcher", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
    }

    private static void Raise(FileSystemWatcher watcher, string method, WatcherChangeTypes type, string directory, string name)
        => typeof(FileSystemWatcher).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(watcher, [new FileSystemEventArgs(type, directory, name)]);

    [Fact]
    public void 直下の作成と更新と削除を要求したパス基準で通知すること()
    {
        using var temp = new TempDirectory("change-source");
        var watched = temp.CreateSubDirectory("watched");
        var recorder = new Recorder();
        using var subscription = recorder.Subscribe(watched);
        var canonical = DirectoryChangeSource.ResolveDirectory(watched).Directory;
        var watcher = GetWatcher(subscription);

        Raise(watcher, "OnCreated", WatcherChangeTypes.Created, canonical, "a.txt");
        Raise(watcher, "OnChanged", WatcherChangeTypes.Changed, canonical, "b.txt");
        Raise(watcher, "OnDeleted", WatcherChangeTypes.Deleted, canonical, "c.txt");

        Assert.Equal([
            (DirectoryChangeKind.Created, Path.Combine(watched, "a.txt")),
            (DirectoryChangeKind.Updated, Path.Combine(watched, "b.txt")),
            (DirectoryChangeKind.Deleted, Path.Combine(watched, "c.txt")),
        ], recorder.Changes);
    }

    [Fact]
    public async Task 属性だけの変更も通知すること()
    {
        using var temp = new TempDirectory("change-source");
        var file = temp.CreateFile("a.txt");
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = DirectoryChangeSource.Subscribe(
            temp.Root,
            (kind, path) =>
            {
                if (kind == DirectoryChangeKind.Updated && path == file) changed.TrySetResult();
            },
            _ => { },
            () => { });

        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.Hidden);

        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void 孫以下の変更は通知しないこと()
    {
        using var temp = new TempDirectory("change-source");
        var watched = temp.CreateSubDirectory("watched");
        var recorder = new Recorder();
        using var subscription = recorder.Subscribe(watched);
        var canonical = DirectoryChangeSource.ResolveDirectory(watched).Directory;

        Raise(GetWatcher(subscription), "OnCreated", WatcherChangeTypes.Created, Path.Combine(canonical, "sub"), "deep.txt");

        Assert.Empty(recorder.Changes);
    }

    [Fact]
    public void 兄弟フォルダーの変更は通知しないこと()
    {
        using var temp = new TempDirectory("change-source");
        var watched = temp.CreateSubDirectory("watched");
        temp.CreateSubDirectory("sibling");
        var recorder = new Recorder();
        using var subscription = recorder.Subscribe(watched);
        var canonical = DirectoryChangeSource.ResolveDirectory(watched).Directory;
        var sibling = Path.Combine(Path.GetDirectoryName(canonical)!, "sibling");

        Raise(GetWatcher(subscription), "OnCreated", WatcherChangeTypes.Created, sibling, "x.txt");

        Assert.Empty(recorder.Changes);
    }

    [Fact]
    public void 対象自身の削除は購読へエラーとして通知すること()
    {
        using var temp = new TempDirectory("change-source");
        var watched = temp.CreateSubDirectory("watched");
        var recorder = new Recorder();
        using var subscription = recorder.Subscribe(watched);
        var canonical = DirectoryChangeSource.ResolveDirectory(watched).Directory;

        Raise(GetWatcher(subscription), "OnDeleted", WatcherChangeTypes.Deleted,
            Path.GetDirectoryName(canonical)!, Path.GetFileName(canonical));

        var error = Assert.IsType<DirectoryNotFoundException>(Assert.Single(recorder.Errors));
        Assert.Equal($"監視中のフォルダーが移動または削除されました: {watched}", error.Message);
    }

    [Fact]
    public void 祖先の削除は購読へエラーとして通知すること()
    {
        using var temp = new TempDirectory("change-source");
        var watched = Directory.CreateDirectory(Path.Combine(temp.CreateSubDirectory("parent"), "watched")).FullName;
        var recorder = new Recorder();
        using var subscription = recorder.Subscribe(watched);
        var canonical = DirectoryChangeSource.ResolveDirectory(watched).Directory;
        var parent = Path.GetDirectoryName(canonical)!;

        Raise(GetWatcher(subscription), "OnDeleted", WatcherChangeTypes.Deleted,
            Path.GetDirectoryName(parent)!, Path.GetFileName(parent));

        Assert.IsType<DirectoryNotFoundException>(Assert.Single(recorder.Errors));
    }

    [Fact]
    public void エラー通知後は同じ購読へ二重に通知しないこと()
    {
        using var temp = new TempDirectory("change-source");
        var watched = temp.CreateSubDirectory("watched");
        var recorder = new Recorder();
        using var subscription = recorder.Subscribe(watched);
        var canonical = DirectoryChangeSource.ResolveDirectory(watched).Directory;
        var watcher = GetWatcher(subscription);
        var parent = Path.GetDirectoryName(canonical)!;
        var leaf = Path.GetFileName(canonical);
        Raise(watcher, "OnDeleted", WatcherChangeTypes.Deleted, parent, leaf);

        Raise(watcher, "OnDeleted", WatcherChangeTypes.Deleted, parent, leaf);

        Assert.Single(recorder.Errors);
    }

    [Fact]
    public void 対象自身の再作成は再列挙を依頼し差分としては通知しないこと()
    {
        using var temp = new TempDirectory("change-source");
        var watched = temp.CreateSubDirectory("watched");
        var recorder = new Recorder();
        using var subscription = recorder.Subscribe(watched);
        var canonical = DirectoryChangeSource.ResolveDirectory(watched).Directory;

        Raise(GetWatcher(subscription), "OnCreated", WatcherChangeTypes.Created,
            Path.GetDirectoryName(canonical)!, Path.GetFileName(canonical));

        Assert.Equal(1, recorder.Invalidations);
        Assert.Empty(recorder.Changes);
    }

    [Fact]
    public void 祖先の再作成も再列挙を依頼すること()
    {
        using var temp = new TempDirectory("change-source");
        var watched = Directory.CreateDirectory(Path.Combine(temp.CreateSubDirectory("parent"), "watched")).FullName;
        var recorder = new Recorder();
        using var subscription = recorder.Subscribe(watched);
        var parent = Path.GetDirectoryName(DirectoryChangeSource.ResolveDirectory(watched).Directory)!;

        Raise(GetWatcher(subscription), "OnCreated", WatcherChangeTypes.Created,
            Path.GetDirectoryName(parent)!, Path.GetFileName(parent));

        Assert.Equal(1, recorder.Invalidations);
    }

    [Fact]
    public void 購読を解除した後は通知しないこと()
    {
        using var temp = new TempDirectory("change-source");
        var watched = temp.CreateSubDirectory("watched");
        var recorder = new Recorder();
        var subscription = recorder.Subscribe(watched);
        var canonical = DirectoryChangeSource.ResolveDirectory(watched).Directory;
        var watcher = GetWatcher(subscription);
        subscription.Dispose();

        Raise(watcher, "OnCreated", WatcherChangeTypes.Created, canonical, "late.txt");

        Assert.Empty(recorder.Changes);
    }

    [Fact]
    public void 同じボリュームの購読は監視を共有し片方を解除しても残る側の監視を止めないこと()
    {
        using var temp = new TempDirectory("change-source");
        var first = new Recorder().Subscribe(temp.CreateSubDirectory("first"));
        using var second = new Recorder().Subscribe(temp.CreateSubDirectory("second"));
        var watcher = GetWatcher(second);
        Assert.Same(watcher, GetWatcher(first));

        first.Dispose();

        Assert.True(watcher.EnableRaisingEvents);
    }

    [Fact]
    public void 最後の購読を解除したら監視を閉じ次の購読は新しい監視を作ること()
    {
        using var temp = new TempDirectory("change-source");
        var watched = temp.CreateSubDirectory("watched");
        var first = new Recorder().Subscribe(watched);
        var closed = GetWatcher(first);
        first.Dispose();
        using var second = new Recorder().Subscribe(watched);

        Assert.NotSame(closed, GetWatcher(second));
        Assert.Throws<ObjectDisposedException>(() => closed.EnableRaisingEvents = true);
    }

    [Fact]
    public void エラー通知した購読は監視から外れ最後なら監視を閉じること()
    {
        using var temp = new TempDirectory("change-source");
        var watched = temp.CreateSubDirectory("watched");
        var failing = new Recorder();
        using var subscription = failing.Subscribe(watched);
        var canonical = DirectoryChangeSource.ResolveDirectory(watched).Directory;
        var failed = GetWatcher(subscription);
        Raise(failed, "OnDeleted", WatcherChangeTypes.Deleted, Path.GetDirectoryName(canonical)!, Path.GetFileName(canonical));
        using var next = new Recorder().Subscribe(watched);

        Assert.NotSame(failed, GetWatcher(next));
    }

    [Fact]
    public void 存在しないフォルダーの購読は失敗すること()
    {
        using var temp = new TempDirectory("change-source");

        Assert.ThrowsAny<IOException>(() => new Recorder().Subscribe(temp.Combine("missing")));
    }

    [Fact]
    public void ファイルの購読は拒否すること()
    {
        using var temp = new TempDirectory("change-source");
        var file = temp.CreateFile("file.txt");

        var error = Assert.Throws<DirectoryNotFoundException>(() => new Recorder().Subscribe(file));

        Assert.Equal($"監視対象のフォルダーが存在しません: {file}", error.Message);
    }

    [Fact]
    public void ResolveDirectoryはローカルをボリュームのGUID名へ解決すること()
    {
        using var temp = new TempDirectory("change-source");
        var watched = temp.CreateSubDirectory("watched");

        var (directory, root) = DirectoryChangeSource.ResolveDirectory(watched);

        Assert.Matches(@"^\\\\\?\\Volume\{[0-9a-fA-F-]{36}\}\\$", root);
        Assert.Equal(Path.Combine(root, Path.GetRelativePath(Path.GetPathRoot(watched)!, watched)), directory);
    }

    [Fact]
    public void ResolveDirectoryはジャンクションを実体の同じ名前へ解決すること()
    {
        using var temp = new TempDirectory("change-source");
        var target = temp.CreateSubDirectory("target");
        var link = temp.Combine("link");
        TestJunction.Create(link, target);

        var resolved = DirectoryChangeSource.ResolveDirectory(link);

        Assert.Equal(DirectoryChangeSource.ResolveDirectory(target), resolved);
    }
}
