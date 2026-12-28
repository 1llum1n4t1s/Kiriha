using System.Threading.Channels;
using Kiriha.Models;
using SysEntry = System.IO.Enumeration.FileSystemEntry;

namespace Kiriha.Services;

/// <summary>一致した列挙の 1 件から一覧の行を作る処理。走査スレッドから呼ばれる。</summary>
internal delegate FileSystemEntry SearchEntryFactory(ref SysEntry entry);

/// <summary>
/// 実行中の再帰検索。見つかった行は <see cref="Results"/> へ見つかった順に流れる。
/// </summary>
internal sealed class RecursiveSearchRun
{
    internal RecursiveSearchRun(ChannelReader<FileSystemEntry> results, Task<bool> completion)
    {
        Results = results;
        Completion = completion;
    }

    /// <summary>見つかった行。走査が終わる（または失敗する）と閉じられ、失敗は読み取り側へ例外で伝わる。</summary>
    public ChannelReader<FileSystemEntry> Results { get; }

    /// <summary>走査の完了。結果が上限に達して打ち切ったときだけ true。ルートが無いなどの失敗は例外になる。</summary>
    public Task<bool> Completion { get; }
}

/// <summary>
/// サブフォルダーを含む名前検索を、複数のワーカーで並列に走査する。
/// フォルダーごとの仕事を共有の待ち行列へ積み、空いたワーカーが取っていく（rg と同じ考え方）。
/// 結果は見つかった順にチャネルへ流すので、呼び出し側は全件が揃う前から表示できる。
/// </summary>
internal static class RecursiveSearchWalker
{
    /// <summary>結果の上限。これを超える 1001 件目を見た時点で打ち切る。</summary>
    internal const int MaxResults = 1000;

    /// <summary>
    /// 走査に使うワーカー数の既定値。ローカルのディスクでは論理コア数（上限 8）、
    /// 共有（UNC と割り当て済みドライブ）では遅延が支配的で並列を増やしても得にくいため 2 に抑える。
    /// </summary>
    internal static int DefaultWorkerCount(string root)
        => NetworkAuthenticationError.GetShareRoot(root) is not null
            ? 2
            : Math.Clamp(Environment.ProcessorCount, 2, 8);

    /// <summary>
    /// 検索を始める。<paramref name="query"/> は <see cref="SearchNameMatcher"/> で照合する（部分一致。「*」「?」を含めば名前全体へのワイルドカード）。
    /// 隠し属性は <paramref name="showHidden"/> が false のときだけ除外し、システム属性は常に除外する
    /// （除外したフォルダーの中へは潜らない）。再解析ポイント（ジャンクション・シンボリックリンク）の先へは潜らない。
    /// </summary>
    internal static RecursiveSearchRun Start(
        string root,
        string query,
        bool showHidden,
        SearchEntryFactory factory,
        int? workerCount,
        CancellationToken token)
    {
        var channel = Channel.CreateUnbounded<FileSystemEntry>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        var completion = Task.Run(
            // 既定値の判定はドライブの種類を問い合わせるので、呼び出し元（UI スレッド）では行わない。
            () => RunAsync(root, query, showHidden, factory,
                Math.Max(1, workerCount ?? DefaultWorkerCount(root)), channel.Writer, token),
            CancellationToken.None);

        // 読み取り側が結果の通路で失敗を受け取って終わるとき、Completion の例外が誰にも観測されないままにならないようにする。
        _ = completion.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return new RecursiveSearchRun(channel.Reader, completion);
    }

    private sealed class State
    {
        /// <summary>まだ走査が終わっていないフォルダーの数。0 になれば全体の終わり。</summary>
        public int PendingDirectories;

        /// <summary>これまでに一致した件数（上限を超えた分も数える）。</summary>
        public int Found;

        /// <summary>上限に達して打ち切ったか（0 / 1）。</summary>
        public int Truncated;
    }

    private static async Task<bool> RunAsync(
        string root,
        string query,
        bool showHidden,
        SearchEntryFactory factory,
        int workerCount,
        ChannelWriter<FileSystemEntry> output,
        CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var state = new State { PendingDirectories = 1 };
        try
        {
            // ルートが無い・切断されているときは、無言で 0 件にせず失敗として伝える。
            // 認証の拒否は「無い」に変えず、理由のまま伝える。
            if (!NetworkAuthenticationError.DirectoryExists(root))
            {
                throw new DirectoryNotFoundException(root);
            }

            var directories = Channel.CreateUnbounded<string>();
            directories.Writer.TryWrite(root);

            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = showHidden ? FileAttributes.System : FileAttributes.Hidden | FileAttributes.System,
            };

            var workers = new Task[workerCount];
            for (var i = 0; i < workers.Length; i++)
            {
                workers[i] = Task.Run(
                    () => WorkAsync(directories, state, query, factory, options, output, stop),
                    CancellationToken.None);
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            output.TryComplete();
            return Volatile.Read(ref state.Truncated) == 1;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && Volatile.Read(ref state.Truncated) == 1)
        {
            // 上限に達して自分で止めた場合。呼び出し側の取り消しとは区別する。
            output.TryComplete();
            return true;
        }
        catch (Exception ex)
        {
            output.TryComplete(ex);
            throw;
        }
    }

    private static async Task WorkAsync(
        Channel<string> directories,
        State state,
        string query,
        SearchEntryFactory factory,
        EnumerationOptions options,
        ChannelWriter<FileSystemEntry> output,
        CancellationTokenSource stop)
    {
        var stopToken = stop.Token;
        await foreach (var directory in directories.Reader.ReadAllAsync(stopToken).ConfigureAwait(false))
        {
            try
            {
                ScanDirectory(directory, directories.Writer, state, query, factory, options, output, stop);
            }
            finally
            {
                // 子フォルダーの積み込み（ScanDirectory 内）は、自分の完了より先に数えてある。
                if (Interlocked.Decrement(ref state.PendingDirectories) == 0)
                {
                    directories.Writer.TryComplete();
                }
            }
        }
    }

    private static void ScanDirectory(
        string directory,
        ChannelWriter<string> directories,
        State state,
        string query,
        SearchEntryFactory factory,
        EnumerationOptions options,
        ChannelWriter<FileSystemEntry> output,
        CancellationTokenSource stop)
    {
        var stopToken = stop.Token;
        var matcher = new SearchNameMatcher(query);
        try
        {
            // SysEntry は FindNextFile 由来のメタデータをそのまま返すので、FileInfo / DirectoryInfo の
            // プロパティアクセスと違って追加の I/O を伴わず、途中で消えたファイルでも例外になりにくい。
            // 名前が一致しない通常ファイルは、ここで除外して文字列も行も作らない。
            var entries = new System.IO.Enumeration.FileSystemEnumerable<(FileSystemEntry? Hit, string? Child)>(
                directory,
                (ref SysEntry e) =>
                {
                    var child = IsTraversableDirectory(ref e) ? e.ToFullPath() : null;
                    var hit = matcher.IsMatch(e.FileName) ? factory(ref e) : null;
                    return (hit, child);
                },
                options)
            {
                ShouldIncludePredicate = (ref SysEntry e) =>
                {
                    stopToken.ThrowIfCancellationRequested();
                    return IsTraversableDirectory(ref e) || matcher.IsMatch(e.FileName);
                },
            };

            foreach (var (hit, child) in entries)
            {
                if (child is not null)
                {
                    Interlocked.Increment(ref state.PendingDirectories);
                    directories.TryWrite(child);
                }

                if (hit is null)
                {
                    continue;
                }

                if (Interlocked.Increment(ref state.Found) > MaxResults)
                {
                    // ちょうど上限件数の完全走査を「打ち切り」と誤表示しないよう、超える 1 件を見た時点で打ち切る。
                    Volatile.Write(ref state.Truncated, 1);
                    stop.Cancel();
                    return;
                }

                output.TryWrite(hit);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
        {
            // 残りのフォルダーでも認証を繰り返すとアカウントがロックされ得るため、検索ごと止める。
            stop.Cancel();
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 走査の途中で消えた・読めなくなったフォルダーは、その配下だけ飛ばして続ける。
        }
    }

    /// <summary>潜ってよいフォルダーか。ジャンクションやシンボリックリンクの先へは潜らない（循環や巨大なリンク先で終わらなくなるため）。</summary>
    private static bool IsTraversableDirectory(ref SysEntry e)
        => e.IsDirectory && (e.Attributes & FileAttributes.ReparsePoint) == 0;
}
