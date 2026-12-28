using System.ComponentModel;
using System.Reflection;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

[CollectionDefinition(NetworkAuthenticationCollection.Name, DisableParallelization = true)]
public sealed class NetworkAuthenticationCollectionDefinition;

/// <summary>認証の確認の差し替えはプロセス全体に効くので、差し替えるテストは他のテストと並べない。</summary>
internal static class NetworkAuthenticationCollection
{
    public const string Name = "NetworkAuthentication";
}

[Collection(NetworkAuthenticationCollection.Name)]
public sealed class NetworkAuthenticationErrorTests : IDisposable
{
    private readonly int[] _originalDelays = DirectoryObservationService.RestartDelaysMilliseconds;
    private readonly Func<string, FileAttributes> _originalReadAttributes = NetworkAuthenticationError.ReadAttributes;

    private readonly Func<string, bool> _originalIsLocalRoot = NetworkAuthenticationError.IsLocalRoot;
    private readonly Func<string, string?> _originalReadLinkTarget = NetworkAuthenticationError.ReadLinkTarget;

    // 一時フォルダーのドライブを、共有のルートとして扱わせる。
    public NetworkAuthenticationErrorTests()
    {
        DirectoryObservationService.RestartDelaysMilliseconds = [100];
        NetworkAuthenticationError.IsLocalRoot = _ => false;
    }

    public void Dispose()
    {
        DirectoryObservationService.RestartDelaysMilliseconds = _originalDelays;
        NetworkAuthenticationError.ReadAttributes = _originalReadAttributes;
        NetworkAuthenticationError.IsLocalRoot = _originalIsLocalRoot;
        NetworkAuthenticationError.ReadLinkTarget = _originalReadLinkTarget;
    }

    private static IOException LogonFailure(int code = 1326) => new("認証の拒否", unchecked((int)0x80070000) | code);

    [Theory]
    [InlineData(1326, true)]
    [InlineData(1330, true)]
    [InlineData(1909, true)]
    [InlineData(5, false)]
    [InlineData(53, false)]
    [InlineData(64, false)]
    public void 認証の拒否だけを見分けること(int code, bool expected)
    {
        Assert.Equal(expected, NetworkAuthenticationError.GetCode(LogonFailure(code)) == code);
        Assert.Equal(expected, NetworkAuthenticationError.GetCode(new Win32Exception(code)) == code);
    }

    [Fact]
    public async Task 認証が拒否されたら同じルートの再試行を一度で止め利用者の操作後に全て再開すること()
    {
        using var scope = new AppStorageScope();
        var paths = new[] { "first", "second", "third" }.Select(name => Path.Combine(scope.Directory, name)).ToArray();
        var reloads = paths.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var accepting = false;
        var subscriptions = paths.Select((path, index) =>
        {
            Directory.CreateDirectory(path);
            return DirectoryObservationService.Subscribe(path, batch =>
            {
                if (Volatile.Read(ref accepting) && batch.NeedsFullReload) reloads[index].TrySetResult();
            });
        }).ToArray();
        try
        {
            Assert.DoesNotContain(null, subscriptions);
            var attempts = 0;
            NetworkAuthenticationError.ReadAttributes = _ =>
            {
                Interlocked.Increment(ref attempts);
                throw LogonFailure();
            };
            RaiseError(paths[0], LogonFailure(64));
            RaiseError(paths[1], LogonFailure(64));

            await Task.Delay(1000);
            Assert.Equal(1, Volatile.Read(ref attempts));

            // 止まっている間に届いたエラーでは、同じ共有の別のフォルダーでも再試行を始めない。
            RaiseError(paths[0], LogonFailure(64));
            RaiseError(paths[2], LogonFailure(64));
            await Task.Delay(400);
            Assert.Equal(1, Volatile.Read(ref attempts));

            NetworkAuthenticationError.ReadAttributes = _originalReadAttributes;
            Volatile.Write(ref accepting, true);
            DirectoryObservationService.ResumeAfterAuthentication(paths[1]);
            await Task.WhenAll(reloads.Select(reload => reload.Task)).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            foreach (var subscription in subscriptions) subscription?.Dispose();
        }
    }

    [Fact]
    public void 控えから投げた拒否は控え直さない()
    {
        using var temp = new TempDirectory("denial-reuse");
        NetworkAuthenticationError.IsLocalRoot = _ => false;
        var denials = (System.Collections.IDictionary)typeof(NetworkAuthenticationError)
            .GetField("Denials", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var root = Path.GetPathRoot(temp.Root)!;
        try
        {
            NetworkAuthenticationError.RecordDenial(temp.Root, LogonFailure());
            var recorded = denials[root];
            var reused = Assert.ThrowsAny<IOException>(
                () => NetworkAuthenticationError.ThrowIfDenied(temp.Root, automatic: true));

            Assert.True(NetworkAuthenticationError.RecordDenial(temp.Root, reused));
            Assert.Same(recorded, denials[root]);
        }
        finally { NetworkAuthenticationError.ClearDenial(temp.Root); }
    }

    [Fact]
    public async Task 再帰検索は開始フォルダーの認証の拒否を理由のまま返すこと()
    {
        using var temp = new TempDirectory("walker-denied");
        NetworkAuthenticationError.ReadAttributes = _ => throw LogonFailure();

        var run = RecursiveSearchWalker.Start(temp.Root, "a", false,
            (ref System.IO.Enumeration.FileSystemEntry _) => null!, 1, CancellationToken.None);

        var error = await Assert.ThrowsAsync<IOException>(() => run.Completion);
        Assert.Equal(1326, NetworkAuthenticationError.GetCode(error));
    }

    [Fact]
    public void 共有の再帰検索は割り当て済みドライブでも二並列にすること()
        => Assert.Equal(2, RecursiveSearchWalker.DefaultWorkerCount(@"Z:\folder"));

    [Fact]
    public async Task 監視のエラー自体が認証の拒否なら一度も再試行しないこと()
    {
        using var scope = new AppStorageScope();
        var path = Path.Combine(scope.Directory, "watched");
        Directory.CreateDirectory(path);
        using var subscription = DirectoryObservationService.Subscribe(path, _ => { });
        Assert.NotNull(subscription);
        var attempts = 0;
        NetworkAuthenticationError.ReadAttributes = _ => { Interlocked.Increment(ref attempts); throw LogonFailure(); };
        RaiseError(path, new Win32Exception(1909));
        await Task.Delay(500);
        Assert.Equal(0, Volatile.Read(ref attempts));
    }

    [Fact]
    public void 宛先への認証が拒否されたら一度の確認で操作を止めること()
    {
        using var scope = new AppStorageScope();
        var source = Path.Combine(scope.Directory, "source.txt");
        var destination = Path.Combine(scope.Directory, "destination");
        File.WriteAllText(source, "内容");
        Directory.CreateDirectory(destination);
        var attempts = 0;
        NetworkAuthenticationError.ReadAttributes = _ => { attempts++; throw LogonFailure(); };

        var result = FileOperationService.CopyOrMove([source], destination, move: false);

        Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
        Assert.Equal(1326, result.NativeErrorCode);
        Assert.Equal(1, attempts);
        Assert.Empty(Directory.GetFileSystemEntries(destination));
    }

    [Fact]
    public async Task 再開後の確認を呼び出し元の同期コンテキストで行わないこと()
    {
        using var scope = new AppStorageScope();
        var path = Path.Combine(scope.Directory, "watched");
        Directory.CreateDirectory(path);
        using var subscription = DirectoryObservationService.Subscribe(path, _ => { });
        Assert.NotNull(subscription);
        RaiseError(path, LogonFailure());
        var probed = new TaskCompletionSource<SynchronizationContext?>(TaskCreationOptions.RunContinuationsAsynchronously);
        NetworkAuthenticationError.ReadAttributes = target =>
        {
            probed.TrySetResult(SynchronizationContext.Current);
            return _originalReadAttributes(target);
        };
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new MarkerContext());
            DirectoryObservationService.ResumeAfterAuthentication(path);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.IsNotType<MarkerContext>(await probed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void ローカルでは別のフォルダーの再試行を巻き込まないこと()
    {
        NetworkAuthenticationError.IsLocalRoot = _originalIsLocalRoot;
        NetworkAuthenticationError.ReadLinkTarget = _originalReadLinkTarget;
        Assert.Null(NetworkAuthenticationError.GetShareRoot(Path.GetTempPath()));
        Assert.Equal(@"\\server\share", NetworkAuthenticationError.GetShareRoot(@"\\server\share\folder"));
    }

    [Fact]
    public async Task 同じ共有の自動の読み込みは拒否を一度で共有し利用者の操作では確かめ直すこと()
    {
        using var scope = new AppStorageScope();
        var attempts = 0;
        NetworkAuthenticationError.ReadAttributes = _ =>
        {
            Interlocked.Increment(ref attempts);
            Thread.Sleep(50);
            throw LogonFailure();
        };
        await Task.WhenAll(Enumerable.Range(0, 20).Select(index => Task.Run(() =>
        {
            var error = Assert.Throws<IOException>(() =>
                NetworkAuthenticationError.ThrowIfDenied(Path.Combine(scope.Directory, $"tab{index}"), automatic: true));
            Assert.Equal(1326, NetworkAuthenticationError.GetCode(error));
        })));
        Assert.Equal(1, attempts);

        NetworkAuthenticationError.ReadAttributes = _originalReadAttributes;
        NetworkAuthenticationError.ThrowIfDenied(scope.Directory, automatic: false);
        // 通った後は、控えた拒否を自動の読み込みにも使わない。
        NetworkAuthenticationError.ThrowIfDenied(scope.Directory, automatic: true);
    }

    [Fact]
    public void 利用者の操作で認証が通ったら控えた拒否を自動の読み込みに使わないこと()
    {
        using var scope = new AppStorageScope();
        NetworkAuthenticationError.ReadAttributes = _ => throw LogonFailure();
        Assert.Throws<IOException>(() => NetworkAuthenticationError.ThrowIfDenied(scope.Directory, automatic: false));
        NetworkAuthenticationError.ReadAttributes = _originalReadAttributes;
        Assert.Throws<IOException>(() => NetworkAuthenticationError.ThrowIfDenied(scope.Directory, automatic: true));

        DirectoryObservationService.ResumeAfterAuthentication(scope.Directory);

        NetworkAuthenticationError.ThrowIfDenied(scope.Directory, automatic: true);
    }

    [Fact]
    public void 変更の反映中に認証が拒否されたら残りの項目を試さないこと()
    {
        using var scope = new AppStorageScope();
        var changes = Enumerable.Range(0, 50)
            .Select(index => new DirectoryChange(DirectoryChangeKind.Created, Path.Combine(scope.Directory, $"f{index}")))
            .ToList();
        var attempts = 0;
        NetworkAuthenticationError.ReadAttributes = path =>
        {
            attempts++;
            return path == scope.Directory ? FileAttributes.Directory : throw LogonFailure();
        };
        Assert.Throws<IOException>(() => TabViewModel.ResolveChanges(scope.Directory, changes, new ShellOptions(), out _));
        Assert.Equal(2, attempts);
    }

    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static void UseFakeShares()
        => NetworkAuthenticationError.IsLocalRoot = root => !root.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>架空のリンクだけを差し替え、読んだパスを控える。</summary>
    private static List<string> UseLinks(IReadOnlyDictionary<string, string> links)
    {
        var read = new List<string>();
        NetworkAuthenticationError.ReadLinkTarget = path =>
        {
            read.Add(path);
            return links.GetValueOrDefault(path);
        };
        return read;
    }

    private static string FakeFolder() => $@"C:\kiriha-test-{Guid.NewGuid():N}";

    private static bool IsAccessDenied(object? thumbnailScope, string path)
        => (bool)typeof(TabViewModel).GetMethod("IsAccessDenied", Hidden)!.Invoke(null, [thumbnailScope, path])!;

    [Fact]
    public void 拒否を控えた共有を指すリンクの事前判定はすべて止まること()
    {
        using var share = new DeniedShare();
        UseFakeShares();
        var folder = FakeFolder();
        var links = Enumerable.Range(0, 20).Select(index => Path.Combine(folder, $"link{index}")).ToArray();
        UseLinks(links.ToDictionary(link => link, _ => share.Root + @"\item"));
        NetworkAuthenticationError.RecordDenial(share.Root + @"\item", LogonFailure());

        Assert.All(links, link => Assert.True(IsAccessDenied(null, link)));
        Assert.Equal(0, share.Attempts);
        NetworkAuthenticationError.ClearDenial(share.Root);
    }

    [Fact]
    public void 拒否を控えた共有へのリンクの配下は項目のリンクを読まずに止まること()
    {
        using var share = new DeniedShare();
        UseFakeShares();
        var link = Path.Combine(FakeFolder(), "link");
        var read = UseLinks(new Dictionary<string, string> { [link] = share.Root + @"\item" });
        NetworkAuthenticationError.RecordDenial(share.Root + @"\item", LogonFailure());

        // 配下の項目のリンクを読むだけでも、リンク越しに共有へ触れる。
        Assert.All(Enumerable.Range(0, 20), index => Assert.True(IsAccessDenied(null, $@"{link}\{index}.png")));
        Assert.DoesNotContain(read, path => path.StartsWith(link + @"\", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, share.Attempts);
        NetworkAuthenticationError.ClearDenial(share.Root);
    }

    [Theory]
    [InlineData("a.png")]
    [InlineData(@"link\a.png")]
    public void 共有へのリンクを普通の項目に置き換えたら拒否を引き継がないこと(string relative)
    {
        using var share = new DeniedShare();
        UseFakeShares();
        var folder = FakeFolder();
        var item = Path.Combine(folder, relative);
        var links = new Dictionary<string, string>
        {
            [Path.Combine(folder, relative.Split('\\')[0])] = share.Root + @"\item",
        };
        UseLinks(links);
        NetworkAuthenticationError.RecordDenial(share.Root + @"\a.png", LogonFailure());
        Assert.True(IsAccessDenied(null, item));

        links.Clear();

        Assert.False(IsAccessDenied(null, item));
        NetworkAuthenticationError.ClearDenial(share.Root);
    }

    [Fact]
    public void 控えが無ければ項目の事前判定はリンクを読まないこと()
    {
        var denials = (System.Collections.IDictionary)typeof(NetworkAuthenticationError)
            .GetField("Denials", Hidden)!.GetValue(null)!;
        denials.Clear();
        UseFakeShares();
        var read = UseLinks(new Dictionary<string, string>());

        Assert.False(IsAccessDenied(null, Path.Combine(FakeFolder(), "plain.txt")));
        Assert.Empty(read);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ローカルを経由して共有に着くリンクも参照先の共有で確かめること(bool underJunction)
    {
        using var share = new DeniedShare();
        UseFakeShares();
        var folder = FakeFolder();
        var target = share.Root + @"\item";
        string path;
        if (underJunction)
        {
            path = folder + @"\junction\link";
            UseLinks(new Dictionary<string, string> { [folder + @"\junction"] = folder + @"\real", [path] = target });
        }
        else
        {
            path = folder + @"\first";
            UseLinks(new Dictionary<string, string> { [path] = folder + @"\second", [folder + @"\second"] = target });
        }

        Assert.Throws<IOException>(() => NetworkAuthenticationError.ThrowIfDenied(path, automatic: true));
        Assert.Equal(share.Root, NetworkAuthenticationError.GetAuthenticationRoot(path));
        NetworkAuthenticationError.ClearDenial(share.Root);
    }

    [Fact]
    public void 循環するリンクは上限で打ち切ること()
    {
        UseFakeShares();
        var folder = FakeFolder();
        var read = UseLinks(new Dictionary<string, string>
        {
            [folder + @"\a"] = folder + @"\b",
            [folder + @"\b"] = folder + @"\a",
        });

        NetworkAuthenticationError.ThrowIfDenied(folder + @"\a\child", automatic: true);

        Assert.Null(NetworkAuthenticationError.GetAuthenticationRoot(folder + @"\a"));
        Assert.InRange(read.Count, 1, 1000);
    }

    [Fact]
    public async Task 共有へのリンク自体の移動の取り消しと残存確認は参照先の拒否で止めないこと()
    {
        using var scope = new AppStorageScope();
        using var share = new DeniedShare();
        UseFakeShares();
        var link = Path.Combine(scope.Directory, "link");
        UseLinks(new Dictionary<string, string> { [link] = share.Root + @"\item" });
        Assert.Throws<IOException>(() => NetworkAuthenticationError.ThrowIfDenied(link, automatic: true));
        try
        {
            Assert.True(FileHistoryExecutor.IsConfirmedAbsent(link));

            var entry = new FileHistoryEntry(FileHistoryOperationKind.Moved, [], [],
                [new FileOperationTransfer(Path.Combine(scope.Directory, "original"), link)]);
            var result = await FileHistoryExecutor.ExecuteAsync(entry, undo: true);

            Assert.NotEqual(1326, result.OperationResult.NativeErrorCode);
        }
        finally { NetworkAuthenticationError.ClearDenial(share.Root); }
    }

    [Fact]
    public async Task リンクを張り替えて開き直すと監視が再開すること()
    {
        using var scope = new AppStorageScope();
        using var share = new DeniedShare();
        UseFakeShares();
        var path = Path.Combine(scope.Directory, "relinked");
        Directory.CreateDirectory(path);
        var links = new Dictionary<string, string> { [path] = share.Root + @"\item" };
        UseLinks(links);
        var source = DirectoryObservationService.CreateSource;
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepting = false;
        DirectoryObservationService.CreateSource = (target, record, error, reload) =>
        {
            if (target != path) return source(target, record, error, reload);
            if (!Volatile.Read(ref accepting)) throw LogonFailure();
            resumed.TrySetResult();
            return new NoWatcher();
        };
        try
        {
            using var subscription = DirectoryObservationService.Subscribe(path, _ => { });
            links.Clear();
            Volatile.Write(ref accepting, true);
            NetworkAuthenticationError.ThrowIfDenied(path, automatic: false);

            DirectoryObservationService.ResumeAfterAuthentication(path);

            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            DirectoryObservationService.CreateSource = source;
            NetworkAuthenticationError.ClearDenial(share.Root);
        }
    }

    [Fact]
    public void 認証を拒否する割り当て済みドライブは列挙を重ねても一度しか試さないこと()
    {
        var drive = new DriveInfo(@"Q:\");
        var attempts = 0;
        NetworkAuthenticationError.ReadAttributes = _ =>
        {
            attempts++;
            throw LogonFailure();
        };
        try
        {
            Assert.Throws<IOException>(() => FileSystemService.IsDriveReady(drive));
            Assert.Throws<IOException>(() => FileSystemService.IsDriveReady(drive));
            Assert.Equal(1, attempts);
        }
        finally
        {
            NetworkAuthenticationError.ClearDenial(drive.Name);
        }
    }

    private sealed class NoWatcher : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class MarkerContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
            => ThreadPool.QueueUserWorkItem(_ =>
            {
                SetSynchronizationContext(this);
                try { callback(state); }
                finally { SetSynchronizationContext(null); }
            });
    }

    private static void RaiseError(string path, Exception error)
    {
        var observation = ObservationProbe.Find(path)!;
        observation.GetType().GetMethod("OnWatcherError", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(observation, [observation, new ErrorEventArgs(error)]);
    }
}
