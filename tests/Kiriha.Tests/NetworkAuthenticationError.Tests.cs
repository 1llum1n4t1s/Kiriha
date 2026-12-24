using System.ComponentModel;
using System.Reflection;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class NetworkAuthenticationErrorTests : IDisposable
{
    private readonly int[] _originalDelays = DirectoryObservationService.RestartDelaysMilliseconds;
    private readonly Func<string, FileAttributes> _originalReadAttributes = NetworkAuthenticationError.ReadAttributes;

    private readonly Func<string, bool> _originalIsLocalRoot = NetworkAuthenticationError.IsLocalRoot;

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
        Assert.Throws<IOException>(() => TabViewModel.ResolveChanges(scope.Directory, changes, new ShellOptions()));
        Assert.Equal(2, attempts);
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
