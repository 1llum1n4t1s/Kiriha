namespace Kiriha.Services;

/// <summary>同一フォルダーの監視をタブ間で共有し、変更通知をまとめて配信する。</summary>
internal static class DirectoryObservationService
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Observation> Observations = new(WindowsPathIdentity.Instance);

    /// <summary>変更をまとめて配信するまでの待ち時間。最初のイベントから数えるので、
    /// 長いコピー中でもこの間隔で少しずつ画面へ反映される（イベントごとに延長しない）。</summary>
    private const int BatchDelayMilliseconds = 250;

    /// <summary>1 束で個別に配る変更の上限。これを超えたら全体の読み直しを依頼する
    /// （数千件の差分適用より再列挙の方が速く、監視バッファ溢れで取りこぼしている可能性も高い）。</summary>
    private const int MaxChangesPerBatch = 512;

    /// <summary>監視エラー後に作り直しを試みるまでの待ち時間（ミリ秒、試行ごと。末尾を繰り返す）。
    /// テストが短縮するためだけに差し替え可能にしており、製品の既定値は変えない。</summary>
    internal static int[] RestartDelaysMilliseconds = [2000, 4000, 8000, 16000, 30000];

    /// <summary>監視元の生成。テストが開始の失敗を起こすためだけに差し替え可能にしている。</summary>
    internal static Func<string, Action<DirectoryChangeKind, string>, Action<Exception>, Action, IDisposable> CreateSource =
        DirectoryChangeSource.Subscribe;

    /// <summary>認証の拒否で開始できなかった監視元が持つ、何もしない監視。</summary>
    private sealed class NoWatcher : IDisposable
    {
        public static readonly NoWatcher Instance = new();

        public void Dispose()
        {
        }
    }

    /// <summary>同じルートへの再試行を 1 件ずつにする。認証が拒否されたら、待っている残りを試さずに止める。</summary>
    private static readonly Dictionary<string, SemaphoreSlim> RestartTurns = new(WindowsPathIdentity.Instance);

    /// <summary>まとめて止める範囲。共有ならそのルート、ローカルなら他のフォルダーを巻き込まないよう自分自身。</summary>
    private static string GetRoot(string path) => NetworkAuthenticationError.GetAuthenticationRoot(path) ?? path;

    private static SemaphoreSlim GetRestartTurn(string root)
    {
        // ローカルは範囲が自分自身だけなので、控えを残さない。
        if (NetworkAuthenticationError.GetShareRoot(root) is null) return new SemaphoreSlim(1, 1);
        lock (Gate)
        {
            if (!RestartTurns.TryGetValue(root, out var turn))
            {
                turn = new SemaphoreSlim(1, 1);
                RestartTurns.Add(root, turn);
            }

            return turn;
        }
    }

    /// <summary>
    /// 認証の拒否で止めた監視を、同じルートの分と同じパスの分だけ再開する。利用者の操作で一覧を読めた（認証が通った）後に呼ぶ。
    /// 止めた監視が無ければ何もしない。
    /// </summary>
    public static void ResumeAfterAuthentication(string path)
    {
        NetworkAuthenticationError.ClearDenial(path);
        var root = GetRoot(path);
        lock (Gate)
        {
            foreach (var observation in Observations.Values.ToArray())
            {
                if (WindowsPathIdentity.Instance.Equals(observation.Root, root)) observation.Resume();
            }

            // リンクを張り替えると相手の共有が変わるので、読めたパス自体の監視はルートを問わず再開する。
            if (Observations.TryGetValue(path, out var same)) same.Resume();
        }
    }

    /// <summary>認証が拒否されたルートで、再試行中の監視をすべて止める。</summary>
    private static void SuspendRoot(string root, Observation origin, Exception error)
    {
        lock (Gate)
        {
            origin.Suspend();
            foreach (var observation in Observations.Values.ToArray())
            {
                if (observation.IsRestarting && WindowsPathIdentity.Instance.Equals(observation.Root, root))
                    observation.Suspend();
            }
        }

        Logger.Log(
            $"共有への認証が拒否されたため、フォルダー監視の自動再試行を止めました（手動の更新で再開します）: {root}: code={NetworkAuthenticationError.GetCode(error)}",
            LogLevel.Warning);
    }

    /// <summary>
    /// 変更通知を購読する。callback には「そのフォルダーで実際に何が起きたか」を渡す。
    /// 購読側は該当項目だけを更新でき、<see cref="DirectoryChangeBatch.NeedsFullReload"/> の
    /// ときだけ全体を読み直せばよい。
    /// </summary>
    public static IDisposable? Subscribe(string path, Action<DirectoryChangeBatch> callback)
    {
        try
        {
            // 既に見ているフォルダーなら I/O 無しで相乗りできる。
            lock (Gate)
            {
                if (Observations.TryGetValue(path, out var existing))
                {
                    existing.Callbacks.Add(callback);
                    return new Subscription(path, callback);
                }
            }

            // 実体パスの解決と共有ルート監視の用意は同期 I/O になる。切断中のネットワークパスでは SMB の
            // タイムアウトまで返らないため、Gate を握ったまま待つと、無関係なフォルダーを見ている
            // 他タブの Record / Unsubscribe まで巻き添えで止まる。生成は必ずロックの外で行う。
            Observation created;
            try
            {
                created = new Observation(path, suspended: false);
            }
            catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
            {
                // 監視の無い停止中の監視元として残し、利用者の操作で認証が通ったら再開できるようにする。
                NetworkAuthenticationError.RecordDenial(path, ex);
                Logger.LogException($"共有への認証が拒否されたため、フォルダー監視を保留しました: {path}", ex);
                created = new Observation(path, suspended: true);
            }

            Observation? redundant = null;
            try
            {
                lock (Gate)
                {
                    // 作っている間に他タブが同じフォルダーを見始めていたら、そちらへ相乗りして
                    // こちらは捨てる（監視インスタンスはパスごとに 1 つに保つ）。
                    if (Observations.TryGetValue(path, out var existing))
                    {
                        // 誰にも配らないうちに畳む。ハンドルを閉じるのはロックを出てから。
                        created.StopDelivery();
                        redundant = created;
                        existing.Callbacks.Add(callback);
                        return new Subscription(path, callback);
                    }

                    created.Callbacks.Add(callback);
                    Observations.Add(path, created);
                    return new Subscription(path, callback);
                }
            }
            finally
            {
                // 破棄も監視ハンドルを閉じる I/O なのでロックの外で行う。
                redundant?.Dispose();
            }
        }
        catch (Exception ex)
        {
            Logger.LogException($"フォルダー監視を開始できませんでした: {path}", ex);
            return null;
        }
    }

    /// <summary>
    /// 同じパスの監視を作り直し、購読者を引き継ぐ。監視は最初に解決した実体を見続けるため、手動の更新で
    /// ジャンクションの参照先の変更に追随する。<paramref name="requester"/>（自分の購読）は取り直し済みなので知らせない。
    /// 作り直せなければ、いまの監視を残す。同期 I/O を伴うので背景で呼ぶ。
    /// </summary>
    /// <returns>参照先が変わったか監視が止まっていて、依頼元の列挙より後の変更を取りこぼし得るか。</returns>
    public static bool Rebuild(IDisposable requester)
    {
        if (requester is not Subscription subscription) return false;
        Observation? observation;
        lock (Gate)
        {
            if (!Observations.TryGetValue(subscription.Path, out observation)) return false;
        }

        return observation.Rebuild(subscription.Callback);
    }

    private static void Unsubscribe(string path, Action<DirectoryChangeBatch> callback)
    {
        Observation? removed = null;
        try
        {
            lock (Gate)
            {
                if (!Observations.TryGetValue(path, out var observation)) return;
                observation.Callbacks.Remove(callback);
                if (observation.Callbacks.Count == 0)
                {
                    // 配信と再起動はロック下で止める。ハンドルを閉じるのはロックを出てから。
                    observation.StopDelivery();
                    Observations.Remove(path);
                    removed = observation;
                }
            }
        }
        finally
        {
            removed?.Dispose();
        }
    }

    private sealed class Observation : IDisposable
    {
        private readonly string _path;
        private IDisposable _watcher;
        /// <summary>監視が見ている実体のパス。</summary>
        private string? _target;
        private CancellationTokenSource? _debounce;
        private CancellationTokenSource? _restartCts;
        private long _watcherErrorGeneration;

        /// <summary>配信待ちの変更（パス→種類）。同じパスの重複は合流させる。</summary>
        private readonly Dictionary<string, DirectoryChangeKind> _pending = new(WindowsPathIdentity.Instance);
        private bool _pendingFullReload;
        private long _lastEventTicksUtc;
        private bool _disposed;

        /// <summary>認証の拒否で再試行を止めているか。Gate ロック下で読み書きする。</summary>
        private bool _suspended;

        /// <summary>認証の相手。リンクの参照先は変わり得るので、都度調べる。</summary>
        public string Root => GetRoot(_path);

        /// <summary>再試行中か。Gate ロック下で読むこと。</summary>
        public bool IsRestarting => _restartCts is not null;

        public List<Action<DirectoryChangeBatch>> Callbacks { get; } = [];

        public Observation(string path, bool suspended)
        {
            _path = path;
            _suspended = suspended;
            _watcher = suspended ? NoWatcher.Instance : CreateWatcher();
            _target = suspended ? null : ResolveTarget();
        }

        private string? ResolveTarget()
        {
            try
            {
                return DirectoryChangeSource.ResolveDirectory(_path).Directory;
            }
            catch (Exception)
            {
                // 分からなければ、作り直しのときに変わったものとして扱う。
                return null;
            }
        }

        public bool Rebuild(Action<DirectoryChangeBatch> requester)
        {
            long errorGeneration;
            lock (Gate)
            {
                if (_disposed || _suspended) return false;
                errorGeneration = _watcherErrorGeneration;
            }

            IDisposable fresh;
            try
            {
                fresh = CreateWatcher();
            }
            catch (Exception ex)
            {
                NetworkAuthenticationError.RecordDenial(_path, ex);
                Logger.LogException($"フォルダー監視を作り直せませんでした: {_path}", ex);
                return false;
            }

            var target = ResolveTarget();
            var missed = false;
            var stale = fresh;
            Action<DirectoryChangeBatch>[] others = [];
            CancellationTokenSource? restart = null;
            lock (Gate)
            {
                if (!_disposed && !_suspended && errorGeneration == _watcherErrorGeneration)
                {
                    stale = _watcher;
                    _watcher = fresh;
                    // 再試行中なら、この作り直しで目的を果たしている。
                    restart = _restartCts;
                    _restartCts = null;
                    restart?.Cancel();
                    // ポーリングは直前の一覧との差分しか通知せず、作り直すと未通知の変更が失われる。
                    missed = restart is not null || target is null || !WindowsPathIdentity.Instance.Equals(target, _target)
                             || DirectoryPollingSource.IsPolling(stale) || DirectoryPollingSource.IsPolling(fresh);
                    _target = target;
                    others = [.. Callbacks.Where(callback => callback != requester)];
                }
            }

            stale.Dispose();
            var batch = new DirectoryChangeBatch { LastEventUtc = DateTime.UtcNow, NeedsFullReload = true, Changes = [] };
            foreach (var callback in others) callback(batch);
            return missed;
        }

        /// <summary>再試行を止める。Gate ロック下で呼ぶこと。</summary>
        public void Suspend()
        {
            if (_disposed) return;
            _suspended = true;
            var restartCts = _restartCts;
            _restartCts = null;
            restartCts?.Cancel();
        }

        /// <summary>止めた再試行を始め直す。Gate ロック下で呼ぶこと。</summary>
        public void Resume()
        {
            if (_disposed || !_suspended) return;
            _suspended = false;
            var restartCts = new CancellationTokenSource();
            _restartCts = restartCts;
            // 呼び出し元は UI スレッド。そのまま始めると、待った後の同期 I/O も UI スレッドへ戻って画面が固まる。
            _ = Task.Run(() => RestartWatcherAsync(restartCts));
        }

        private IDisposable CreateWatcher()
            => CreateSource(_path, Record,error => OnWatcherError(this, new ErrorEventArgs(error)), RequestFullReload);

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            // 監視停止につながるエラー（ネットワーク瞬断等）では、作り直して復旧する。
            CancellationTokenSource restartCts;
            lock (Gate)
            {
                if (_disposed)
                {
                    return;
                }

                // 再開中のエラーも世代へ残す。停止済みの新しい購読を採用しないために使う。
                _watcherErrorGeneration++;
                if (_restartCts is not null || _suspended) return;
                // 同じ共有が既に認証を拒否しているなら、遅れて届いたこのエラーでも試さず、一緒に再開を待つ。
                if (Observations.Values.Any(other => other._suspended && WindowsPathIdentity.Instance.Equals(other.Root, Root)))
                {
                    _suspended = true;
                    return;
                }

                restartCts = new CancellationTokenSource();
                _restartCts = restartCts;
            }

            Logger.LogException($"フォルダー監視でエラーが発生しました: {_path}", e.GetException());
            if (NetworkAuthenticationError.GetCode(e.GetException()) is not null)
            {
                SuspendRoot(Root, this, e.GetException());
                restartCts.Dispose();
                return;
            }

            _ = RestartWatcherAsync(restartCts);
        }

        private async Task RestartWatcherAsync(CancellationTokenSource restartCts)
        {
            var delays = RestartDelaysMilliseconds;
            var token = restartCts.Token;
            var turn = GetRestartTurn(Root);
            (Type Type, int HResult)? lastFailure = null;
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    var delay = delays[Math.Min(attempt, delays.Length - 1)];
                    await Task.Delay(delay, token);
                    await turn.WaitAsync(token);
                    using var turnHolder = new RestartTurn(turn);
                    // 取り消しと順番の返却が続けて起きると、WaitAsync は取り消し済みでも順番を渡すことがある。
                    // 認証の拒否で止められた後にもう一度試さないよう、ここで確かめ直す。
                    token.ThrowIfCancellationRequested();
                    // 破棄も生成も同期 I/O になるため、Gate を握ったままでは行わない
                    // （握ると、無関係なフォルダーを見ている他タブの通知まで巻き添えで止まる）。
                    // ロックの外で作り直し、差し替えだけロック内で確定する。
                    IDisposable previous;
                    long errorGeneration;
                    lock (Gate)
                    {
                        // 待っている間に作り直されていたら、その監視は閉じない。
                        if (_disposed || !ReferenceEquals(_restartCts, restartCts)) return;
                        previous = _watcher;
                        errorGeneration = _watcherErrorGeneration;
                    }

                    IDisposable? fresh = null;
                    try
                    {
                        previous.Dispose();
                        // 削除・移動・切断中は復帰を待つ。存在しないパスで毎回 watcher を
                        // 生成すると ArgumentException を記録し続ける。I/O は Gate の外で行う。
                        if (!NetworkAuthenticationError.DirectoryExists(_path)) continue;
                        fresh = CreateWatcher();
                    }
                    catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
                    {
                        // 無効な資格情報で繰り返すとアカウントがロックされるため、利用者の操作まで試さない。
                        SuspendRoot(Root, this, ex);
                        return;
                    }
                    catch (Exception ex) when (
                        (ex is ArgumentException or IOException or UnauthorizedAccessException)
                        && !Directory.Exists(_path))
                    {
                        // 存在確認の直後に消えた場合も、同じ復帰待ちとして扱う。
                    }
                    catch (Exception ex)
                    {
                        var failure = (ex.GetType(), ex.HResult);
                        if (lastFailure != failure)
                        {
                            Logger.LogException($"フォルダー監視を再開できませんでした: {_path}", ex);
                            lastFailure = failure;
                        }
                    }

                    var restarted = false;
                    var disposed = false;
                    if (fresh is not null)
                    {
                        var target = ResolveTarget();
                        lock (Gate)
                        {
                            // 作り直している間に認証の拒否で止められた（または別の再開に替わった）なら採用しない。
                            disposed = _disposed || !ReferenceEquals(_restartCts, restartCts);
                            if (!disposed && errorGeneration == _watcherErrorGeneration)
                            {
                                _watcher = fresh;
                                _target = target;
                                // 採用後のエラーは新しい再開処理を起動できるよう、同じロックで解除する。
                                _restartCts = null;
                                restarted = true;
                            }
                        }

                        if (!restarted)
                        {
                            // 作り直している間に購読が全部消えていた。掴んだ分はここで閉じる。
                            fresh.Dispose();
                            if (disposed) return;
                            // 作成中に監視が止まった場合は、この再開処理で次の試行へ進む。
                            continue;
                        }
                    }

                    if (restarted)
                    {
                        Logger.Log($"フォルダー監視を再開しました: {_path}");
                        NetworkAuthenticationError.ClearDenial(_path);
                        // 停止中に見逃した変更は差分では埋められないため、全体の読み直しを依頼する
                        RequestFullReload();
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 購読解除時の停止は正常終了。
            }
            finally
            {
                lock (Gate)
                {
                    if (ReferenceEquals(_restartCts, restartCts))
                    {
                        _restartCts = null;
                    }
                }
                restartCts.Dispose();
            }
        }

        /// <summary>再試行の順番を、どの経路で抜けても返す。</summary>
        private readonly struct RestartTurn(SemaphoreSlim turn) : IDisposable
        {
            public void Dispose() => turn.Release();
        }

        /// <summary>差分では追随できないことが分かったので、次の配信で全体の読み直しを依頼する。</summary>
        private void RequestFullReload()
        {
            Interlocked.Exchange(ref _lastEventTicksUtc, DateTime.UtcNow.Ticks);
            lock (Gate)
            {
                if (_disposed) return;
                _pendingFullReload = true;
                _pending.Clear();
            }

            Schedule();
        }

        private void Record(DirectoryChangeKind kind, string fullPath)
        {
            Interlocked.Exchange(ref _lastEventTicksUtc, DateTime.UtcNow.Ticks);
            lock (Gate)
            {
                if (_disposed) return;
                if (!_pendingFullReload)
                {
                    Merge(kind, fullPath);
                    if (_pending.Count > MaxChangesPerBatch)
                    {
                        _pendingFullReload = true;
                        _pending.Clear();
                    }
                }
            }

            Schedule();
        }

        /// <summary>同じパスに対する複数のイベントを 1 件へ畳む。Gate ロック下で呼ぶこと。</summary>
        private void Merge(DirectoryChangeKind kind, string fullPath)
        {
            if (!_pending.TryGetValue(fullPath, out var existing))
            {
                _pending[fullPath] = kind;
                return;
            }

            // 大小だけの改名は同じキーになる。入れ直さないと旧名の表記のまま配られる。
            _pending.Remove(fullPath);
            _pending[fullPath] = (existing, kind) switch
            {
                // 作られた直後に消えた（一時ファイル等）なら、表示上は何も起きていない扱いでよい。
                // ただし取りこぼしを避けるため Deleted として配る（存在しなければ何もしないだけ）。
                (DirectoryChangeKind.Created, DirectoryChangeKind.Deleted) => DirectoryChangeKind.Deleted,
                // 消えた直後に同名で作られた（上書き保存）なら、行としては作り直しになる。
                (DirectoryChangeKind.Deleted, DirectoryChangeKind.Created) => DirectoryChangeKind.Created,
                // 追加された項目への書き込みは追加のまま（まだ画面に出ていないので更新にはならない）
                (DirectoryChangeKind.Created, DirectoryChangeKind.Updated) => DirectoryChangeKind.Created,
                _ => kind,
            };
        }

        /// <summary>配信タイマーを起動する（動作中なら何もしない）。イベントごとに延長しないので、
        /// 変更が続いている間も <see cref="BatchDelayMilliseconds"/> ごとに反映される。</summary>
        private void Schedule()
        {
            CancellationTokenSource cts;
            lock (Gate)
            {
                if (_disposed || _debounce is not null) return;
                cts = new CancellationTokenSource();
                _debounce = cts;
            }

            _ = NotifyAfterDelayAsync(cts.Token);
        }

        private async Task NotifyAfterDelayAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(BatchDelayMilliseconds, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            DirectoryChangeBatch batch;
            Action<DirectoryChangeBatch>[] callbacks;
            lock (Gate)
            {
                if (_disposed) return;
                _debounce?.Dispose();
                _debounce = null;
                batch = new DirectoryChangeBatch
                {
                    LastEventUtc = new DateTime(Interlocked.Read(ref _lastEventTicksUtc), DateTimeKind.Utc),
                    NeedsFullReload = _pendingFullReload,
                    Changes = _pending.Select(pair => new DirectoryChange(pair.Value, pair.Key)).ToList(),
                };
                _pending.Clear();
                _pendingFullReload = false;
                callbacks = Callbacks.ToArray();
            }

            if (!batch.NeedsFullReload && batch.Changes.Count == 0)
            {
                return;
            }

            foreach (var callback in callbacks) callback(batch);
        }

        /// <summary>
        /// 以降の配信と再起動を止める。Gate ロック下で呼ぶこと
        /// （<see cref="_disposed"/> をロック内で立てて、再起動処理との競合を断つ）。
        /// </summary>
        public void StopDelivery()
        {
            _disposed = true;
            _restartCts?.Cancel();
            _debounce?.Cancel();
            _debounce?.Dispose();
            _debounce = null;
        }

        /// <summary>
        /// 監視ハンドルを閉じる。ハンドルの解放は I/O なので、Gate の外で呼ぶこと。
        /// <see cref="StopDelivery"/> で _disposed を立てたあとは _watcher が差し替わらないため、
        /// ロック外から読んでも安全（差し替える側はロック内で _disposed を見て降りる）。
        /// </summary>
        public void Dispose() => _watcher.Dispose();
    }

    private sealed class Subscription(string path, Action<DirectoryChangeBatch> callback) : IDisposable
    {
        private int _disposed;
        public string Path => path;
        public Action<DirectoryChangeBatch> Callback => callback;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Unsubscribe(path, callback);
        }
    }
}
