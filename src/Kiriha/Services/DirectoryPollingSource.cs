namespace Kiriha.Services;

/// <summary>ルートを監視できない権限構成で、列挙中だけフォルダーを開いて差分を通知する。</summary>
internal static class DirectoryPollingSource
{
    public static IDisposable Subscribe(string path, Action<DirectoryChangeKind, string> changed, Action<Exception> error)
    {
        // 初回の存在・権限確認に失敗した場合は、通常の購読失敗として呼び出し元へ返す。
        var snapshot = ReadSnapshot(path, CancellationToken.None);
        return new Subscription(path, snapshot, changed, error);
    }

    public static bool IsPolling(IDisposable source) => source is Subscription;

    private readonly record struct EntryState(FileAttributes Attributes, long Length, DateTime LastWriteUtc, DateTime CreationUtc);

    private static Dictionary<string, EntryState> ReadSnapshot(string path, CancellationToken cancellationToken)
    {
        var snapshot = new Dictionary<string, EntryState>(StringComparer.Ordinal);
        cancellationToken.ThrowIfCancellationRequested();
        // foreach の終了・例外・取消ですべて列挙子を閉じ、待機中はハンドルを残さない。
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            snapshot.Add(entry.Name, new EntryState(
                entry.Attributes, entry is FileInfo file ? file.Length : 0, entry.LastWriteTimeUtc, entry.CreationTimeUtc));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return snapshot;
    }

    private sealed class Subscription : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly string _path;
        private readonly Action<DirectoryChangeKind, string> _changed;
        private readonly Action<Exception> _error;
        private readonly CancellationTokenSource _cancellation = new();
        private bool _stopped;

        public Subscription(string path, Dictionary<string, EntryState> snapshot,
            Action<DirectoryChangeKind, string> changed, Action<Exception> error)
        {
            _path = path;
            _changed = changed;
            _error = error;
            _ = Task.Run(() => PollAsync(snapshot));
        }

        private async Task PollAsync(Dictionary<string, EntryState> previous)
        {
            var cancellationToken = _cancellation.Token;
            try
            {
                while (true)
                {
                    await Task.Delay(1000, cancellationToken);
                    var current = ReadSnapshot(_path, cancellationToken);
                    foreach (var entry in previous)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!current.ContainsKey(entry.Key)) Deliver(DirectoryChangeKind.Deleted, entry.Key);
                    }
                    foreach (var entry in current)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!previous.TryGetValue(entry.Key, out var old))
                            Deliver(DirectoryChangeKind.Created, entry.Key);
                        else if (old != entry.Value)
                            Deliver(DirectoryChangeKind.Updated, entry.Key);
                    }
                    previous = current;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 購読解除による終了は正常終了。
            }
            catch (Exception exception)
            {
                lock (_gate)
                {
                    if (!_stopped)
                    {
                        _stopped = true;
                        _error(exception);
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    _stopped = true;
                    _cancellation.Dispose();
                }
            }
        }

        private void Deliver(DirectoryChangeKind kind, string name)
        {
            lock (_gate)
            {
                // Dispose が戻った後には、取得済みの差分も通知しない。
                if (!_stopped) _changed(kind, Path.Combine(_path, name));
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_stopped) return;
                _stopped = true;
                _cancellation.Cancel();
            }
        }
    }
}
