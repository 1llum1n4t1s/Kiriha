using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Kiriha.Services;

/// <summary>監視対象の祖先を移動できるよう、ハンドルはドライブまたは共有のルートだけに置く。</summary>
internal static partial class DirectoryChangeSource
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, RootWatcher> Roots = new(WindowsPathIdentity.Instance);

    public static IDisposable Subscribe(string path, Action<DirectoryChangeKind, string> changed, Action<Exception> error, Action invalidated)
    {
        try
        {
            return SubscribeCore(path, changed, error, invalidated);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
            || exception is Win32Exception { NativeErrorCode: 5 }
            || exception.HResult == unchecked((int)0x80070005))
        {
            // 子だけを列挙できる ACL でも、対象フォルダーを保持せず変更を追跡する。
            var subscription = DirectoryPollingSource.Subscribe(path, changed, error);
            Logger.Log($"ルート監視の権限がないため差分ポーリングを開始しました: {path}");
            return subscription;
        }
    }

    private static IDisposable SubscribeCore(string path, Action<DirectoryChangeKind, string> changed, Action<Exception> error, Action invalidated)
    {
        // 再解析ポイントを辿るハンドルはこの処理内で閉じ、監視対象には保持しない。
        var (directory, root) = ResolveDirectory(path);
        var subscription = new Subscription(path, directory, changed, error, invalidated);
        lock (Gate)
        {
            if (Roots.TryGetValue(root, out var existing))
            {
                existing.Add(subscription);
                return subscription;
            }
        }

        // ネットワーク切断中の開始・終了が、他のドライブの通知を止めないようにする。
        var created = new RootWatcher(root);
        var adopted = false;
        try
        {
            lock (Gate)
            {
                if (Roots.TryGetValue(root, out var existing))
                    existing.Add(subscription);
                else
                {
                    if (created.Stopped) throw new IOException("共有フォルダー監視の開始中に監視が停止しました。");
                    created.Add(subscription);
                    Roots.Add(root, created);
                    adopted = true;
                }
            }
            return subscription;
        }
        finally
        {
            if (!adopted) created.DisposeWatcher();
        }
    }

    private sealed class RootWatcher
    {
        private readonly string _root;
        private readonly FileSystemWatcher _watcher;
        private readonly HashSet<Subscription> _subscriptions = [];
        private int _watcherDisposed;
        public bool Stopped { get; private set; }

        public RootWatcher(string root)
        {
            _root = root;
            // FSW の存在確認は権限拒否を「無効なパス」へ変換するため、先に理由を保持する。
            _ = File.GetAttributes(root);
            _watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            _watcher.Created += (_, e) => Dispatch(DirectoryChangeKind.Created, e.FullPath);
            _watcher.Deleted += (_, e) => Dispatch(DirectoryChangeKind.Deleted, e.FullPath);
            _watcher.Changed += (_, e) => Dispatch(DirectoryChangeKind.Updated, e.FullPath);
            _watcher.Renamed += (_, e) =>
            {
                // 名前変更は旧名の削除と新名の作成として従来の差分合流へ渡す。
                if (!string.IsNullOrEmpty(e.OldName)) Dispatch(DirectoryChangeKind.Deleted, e.OldFullPath);
                if (!string.IsNullOrEmpty(e.Name)) Dispatch(DirectoryChangeKind.Created, e.FullPath);
                // 欠けた側の FullPath はルートになるため、差分として扱わず全購読を再列挙する。
                if (string.IsNullOrEmpty(e.OldName) || string.IsNullOrEmpty(e.Name)) Invalidate();
            };
            _watcher.Error += (_, e) =>
            {
                var exception = e.GetException();
                // Windows のバッファ溢れ後も監視は継続するが、失った通知は再列挙で補う。
                if (exception is InternalBufferOverflowException) Invalidate();
                else Fail(exception);
            };
            try
            {
                _watcher.EnableRaisingEvents = true;
            }
            catch
            {
                DisposeWatcher();
                throw;
            }
        }

        // Gate ロック下だけで所有関係を変更する。
        public void Add(Subscription subscription)
        {
            subscription.Owner = this;
            _subscriptions.Add(subscription);
        }

        public void Remove(Subscription subscription)
        {
            var stop = false;
            lock (Gate)
            {
                _subscriptions.Remove(subscription);
                if (!Stopped && _subscriptions.Count == 0)
                {
                    Stop();
                    stop = true;
                }
            }
            if (stop) DisposeWatcher();
        }

        private void Stop()
        {
            Stopped = true;
            if (Roots.TryGetValue(_root, out var current) && ReferenceEquals(current, this))
                Roots.Remove(_root);
        }

        private void Fail(Exception error)
        {
            Subscription[] subscriptions;
            lock (Gate)
            {
                if (Stopped) return;
                Stop();
                subscriptions = _subscriptions.ToArray();
                _subscriptions.Clear();
            }
            // 壊れた監視は再試行で再利用せず、ハンドルの終了とエラー配信もロック外で行う。
            DisposeWatcher();
            foreach (var subscription in subscriptions) subscription.Fail(error);
        }

        private void Dispatch(DirectoryChangeKind kind, string path)
        {
            Subscription[] subscriptions;
            lock (Gate)
            {
                if (Stopped) return;
                subscriptions = _subscriptions.ToArray();
            }
            foreach (var subscription in subscriptions) subscription.Deliver(kind, path);
        }

        private void Invalidate()
        {
            Subscription[] subscriptions;
            lock (Gate)
            {
                if (Stopped) return;
                subscriptions = _subscriptions.ToArray();
            }
            foreach (var subscription in subscriptions) subscription.Invalidate();
        }

        public void DisposeWatcher()
        {
            if (Interlocked.Exchange(ref _watcherDisposed, 1) == 0) _watcher.Dispose();
        }
    }

    private sealed class Subscription(
        string requestedPath, string directory, Action<DirectoryChangeKind, string> changed, Action<Exception> error, Action invalidated) : IDisposable
    {
        private int _stopped;
        public RootWatcher? Owner { get; set; }

        public void Deliver(DirectoryChangeKind kind, string path)
        {
            if (Volatile.Read(ref _stopped) != 0) return;
            // 対象の配下でも祖先でもない場所の通知は、文字列を作らずに除く。
            if (!path.StartsWith(directory, StringComparison.OrdinalIgnoreCase)
                && !directory.StartsWith(path, StringComparison.OrdinalIgnoreCase)) return;
            if (kind == DirectoryChangeKind.Deleted && IsSameOrAncestor(path, directory))
            {
                // 対象自身と祖先の移動・削除は、従来の再試行と復旧後の再列挙へ接続する。
                Fail(new DirectoryNotFoundException($"監視中のフォルダーが移動または削除されました: {requestedPath}"));
                return;
            }
            if (kind == DirectoryChangeKind.Created && IsSameOrAncestor(path, directory))
            {
                // 削除通知を失った場合も、対象や祖先の再作成時に空のフォルダーを含めて復旧する。
                invalidated();
                return;
            }
            if (WindowsPathIdentity.Instance.Equals(Path.GetDirectoryName(path), directory))
                changed(kind, Path.Combine(requestedPath, Path.GetFileName(path)));
        }

        public void Fail(Exception exception)
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
            Owner?.Remove(this);
            error(exception);
        }

        public void Invalidate()
        {
            if (Volatile.Read(ref _stopped) == 0) invalidated();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 0) Owner?.Remove(this);
        }
    }

    private static bool IsSameOrAncestor(string ancestor, string path)
    {
        var normalized = WindowsPathIdentity.Normalize(ancestor);
        return WindowsPathIdentity.Instance.Equals(normalized, path)
            || path.StartsWith(Path.EndsInDirectorySeparator(normalized) ? normalized : normalized + '\\', StringComparison.OrdinalIgnoreCase);
    }

    internal static (string Directory, string Root) ResolveDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path);
        // Exists はアクセス拒否も false に潰すため、権限拒否をポーリングへ渡せる属性取得を使う。
        if ((File.GetAttributes(fullPath) & FileAttributes.Directory) == 0)
            throw new DirectoryNotFoundException($"監視対象のフォルダーが存在しません: {path}");
        using var handle = CreateFile(fullPath, 0, 7, 0, 3, 0x02000000, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        string canonical;
        try
        {
            canonical = GetFinalPath(handle, 0);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode != 5)
        {
            // ドライブ文字を持たないボリュームには DOS 名が存在しない場合がある。
            canonical = GetFinalPath(handle, 1);
        }
        if (canonical.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            canonical = @"\\" + canonical[8..];
        else
            // ローカルは GUID 名へ統一し、ドライブ文字・ジャンクション・マウント別名でも共有する。
            canonical = GetFinalPath(handle, 1);
        canonical = WindowsPathIdentity.Normalize(canonical);
        var root = Path.GetPathRoot(canonical) ?? throw new IOException("監視対象のルートを解決できませんでした。");
        return (canonical, root);
    }

    private static unsafe string GetFinalPath(SafeFileHandle handle, uint flags)
    {
        var buffer = new char[32768];
        fixed (char* pointer = buffer)
        {
            var length = GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, flags);
            if (length == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (length >= buffer.Length) throw new PathTooLongException();
            return new string(pointer, 0, (int)length);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle handle, char* path, uint length, uint flags);

}
