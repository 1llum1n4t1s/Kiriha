using System.Reflection;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;
using SysEntry = System.IO.Enumeration.FileSystemEntry;
using static Kiriha.Tests.TestWait;

namespace Kiriha.Tests;

[Collection(NetworkAuthenticationCollection.Name)]
public sealed class TabViewModelShareDenialTests : IDisposable
{
    private readonly Func<string, FileAttributes> _originalReadAttributes = NetworkAuthenticationError.ReadAttributes;
    private readonly Func<string, bool> _originalIsLocalRoot = NetworkAuthenticationError.IsLocalRoot;
    private readonly AppStorageScope _storage = new();
    private readonly TempDirectory _temp = new("share-denial");
    private int _attempts;

    public TabViewModelShareDenialTests() => FileUndoService.ClearForTests();

    public void Dispose()
    {
        NetworkAuthenticationError.ReadAttributes = _originalReadAttributes;
        NetworkAuthenticationError.ClearDenial(_temp.Root);
        NetworkAuthenticationError.IsLocalRoot = _originalIsLocalRoot;
        FileUndoService.ClearForTests();
        _temp.Dispose();
        _storage.Dispose();
    }

    private static IOException Failure(int code) => new("失敗", unchecked((int)0x80070000) | code);

    private void Deny(Func<string, bool>? denied = null)
    {
        NetworkAuthenticationError.IsLocalRoot = _ => false;
        NetworkAuthenticationError.ReadAttributes = path =>
        {
            if (!(denied?.Invoke(path) ?? path.StartsWith(_temp.Root, StringComparison.OrdinalIgnoreCase)))
                return _originalReadAttributes(path);
            Interlocked.Increment(ref _attempts);
            throw Failure(1326);
        };
    }

    private int Attempts => Volatile.Read(ref _attempts);

    private static async Task<TabViewModel> OpenAsync(string folder)
    {
        var tab = new TabViewModel(folder, new ShellOptions());
        await tab.NavigateToAsync(folder, record: false);
        return tab;
    }

    [Fact]
    public Task 改名先の確認が拒否されたら改名せず一度で止める() => UiThread.Instance.Run(async () =>
    {
        var file = _temp.CreateFile("a.txt");
        var tab = await OpenAsync(_temp.Root);
        try
        {
            var entry = Assert.Single(tab.Entries);
            Deny();

            Assert.Null(await tab.CommitRenameAsync(entry, "b.txt"));

            Assert.True(File.Exists(file));
            Assert.Equal(1, Attempts);
            Assert.True(NetworkAuthenticationError.HasRecentAccessDenial(file));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task ビューアーの改名先の確認が拒否されたら改名せず一度で止める() => UiThread.Instance.Run(async () =>
    {
        var file = _temp.CreateFile("a.jpg");
        using var viewer = new MediaViewerViewModel(_ => { });
        var entry = new FileSystemEntry { Name = "a.jpg", DisplayName = "a.jpg", FullPath = file, IsDirectory = false };
        viewer.Load([entry], 0);
        Deny();

        Assert.Null(await viewer.RenameAsync(entry, "b.jpg"));

        Assert.True(File.Exists(file));
        Assert.Equal(1, Attempts);
    });

    [Fact]
    public void 新規作成の空き名の確認が拒否されたら何も作らない()
    {
        Deny();

        Assert.Throws<IOException>(() => TabViewModel.CreateUniqueDirectory(_temp.Root, "folder"));
        NetworkAuthenticationError.ClearDenial(_temp.Root);
        Assert.Throws<IOException>(() => TabViewModel.CreateUniqueFile(_temp.Root, "file", ".txt"));

        Assert.Empty(Directory.EnumerateFileSystemEntries(_temp.Root));
        Assert.Equal(2, Attempts);
    }

    [Fact]
    public Task アドレスバーの確定は拒否されたら存在確認へ進まない() => UiThread.Instance.Run(async () =>
    {
        var target = _temp.CreateSubDirectory("sub");
        var tab = await OpenAsync(_temp.Root);
        try
        {
            var checks = 0;
            tab.AddressFileExists = path => { Interlocked.Increment(ref checks); return File.Exists(path); };
            Deny();
            tab.PathText = target;

            await tab.NavigateToPathTextAsync();
            await Task.Delay(200);

            Assert.Equal((0, 1), (checks, Attempts));
            Assert.Equal(_temp.Root, tab.CurrentPath);
            Assert.StartsWith(LocalizationService.Text("Text.Nav.OpenFailed").Split('{')[0], tab.StatusText);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task アドレスバーの自動検索は拒否を控えて繰り返し触れない() => UiThread.Instance.Run(async () =>
    {
        var tab = await OpenAsync(_temp.Root);
        try
        {
            Deny();
            tab.IsEditingPath = true;
            tab.PathText = "needle";
            await WaitUntilAsync(() => NetworkAuthenticationError.HasRecentDenial(_temp.Root), "拒否の控え");
            tab.PathText = "needles";
            await Task.Delay(800);

            Assert.Equal(1, Attempts);
            Assert.False(tab.IsSearchResults);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 変更の反映で拒否されたら控える() => UiThread.Instance.Run(async () =>
    {
        var tab = await OpenAsync(_temp.Root);
        try
        {
            var added = _temp.CreateFile("added.txt");
            Deny();

            await tab.ApplyDirectoryChangesAsync(new DirectoryChangeBatch
            {
                LastEventUtc = DateTime.UtcNow,
                NeedsFullReload = false,
                Changes = [new DirectoryChange(DirectoryChangeKind.Created, added)],
            });

            Assert.True(tab.HasSkippedChanges);
            Assert.True(NetworkAuthenticationError.HasRecentDenial(_temp.Root));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 元に戻すとやり直しで改名を知らせる() => UiThread.Instance.Run(async () =>
    {
        var before = _temp.Combine("before.txt");
        var after = _temp.CreateFile("after.txt");
        FileUndoService.RecordCompletedTransfers([new FileOperationTransfer(before, after)], move: true);
        var tab = await OpenAsync(_temp.Root);
        try
        {
            var renamed = new List<(string, string)>();
            tab.RenamedByHistory += (oldPath, newPath) => renamed.Add((oldPath, newPath));

            await tab.UndoLastOperationAsync();
            await tab.RedoLastOperationAsync();

            Assert.Equal([(after, before), (before, after)], renamed);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task ビューアーの元に戻すでも改名を知らせ別フォルダーへの移動は知らせない() => UiThread.Instance.Run(async () =>
    {
        var before = _temp.Combine("before.txt");
        var after = _temp.CreateFile("after.txt");
        var source = _temp.Combine("moved.txt");
        var destination = Path.Combine(_temp.CreateSubDirectory("to"), "moved.txt");
        File.WriteAllText(destination, "x");
        FileUndoService.RecordCompletedTransfers([new FileOperationTransfer(before, after)], move: true);
        FileUndoService.RecordCompletedTransfers([new FileOperationTransfer(source, destination)], move: true);
        using var viewer = new MediaViewerViewModel(_ => { });
        var renamed = new List<(string, string)>();
        viewer.RenamedByHistory += (oldPath, newPath) => renamed.Add((oldPath, newPath));

        await viewer.ExecuteHistoryAsync(undo: true);
        await viewer.ExecuteHistoryAsync(undo: true);

        Assert.True(File.Exists(source));
        Assert.Equal([(after, before)], renamed);
    });

    [Fact]
    public Task 移動後のフォルダーを確かめる間に別の場所へ移ったら追従しない() => UiThread.Instance.Run(async () =>
    {
        var folder = _temp.CreateSubDirectory("folder");
        var destination = _temp.CreateSubDirectory("to");
        var other = _temp.CreateSubDirectory("other");
        var tab = await OpenAsync(folder);
        try
        {
            using var reached = new ManualResetEventSlim();
            using var navigated = new ManualResetEventSlim();
            var releaseTimedOut = false;
            var moved = Path.Combine(destination, "folder");
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (path == moved && !reached.IsSet)
                {
                    reached.Set();
                    if (!navigated.Wait(TestWait.Limit)) Volatile.Write(ref releaseTimedOut, true);
                }

                return _originalReadAttributes(path);
            };

            var drop = tab.DropFilesAsync([folder], destination, move: true);
            await WaitUntilAsync(() => reached.IsSet, "移動先の確認");
            await tab.NavigateToAsync(other);
            navigated.Set();
            await drop;

            Assert.False(Volatile.Read(ref releaseTimedOut));
            Assert.Equal(other, tab.CurrentPath);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 移動後の確認が拒否されたら読み直して一度で止める() => UiThread.Instance.Run(async () =>
    {
        var folder = _temp.CreateSubDirectory("folder");
        var destination = _temp.CreateSubDirectory("to");
        var tab = await OpenAsync(folder);
        try
        {
            var moved = Path.Combine(destination, "folder");
            Deny(_ => Directory.Exists(moved));

            await tab.DropFilesAsync([folder], destination, move: true);

            Assert.Equal(1, Attempts);
            Assert.True(Directory.Exists(moved));
            Assert.Equal(folder, tab.CurrentPath);
            Assert.Equal(string.Format(LocalizationService.Text("Text.Nav.OpenFailed"), "失敗"), tab.StatusText);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 共有への移動後の確認が拒否されたら元の親へ移って知らせる() => UiThread.Instance.Run(async () =>
    {
        var folder = _temp.CreateSubDirectory("folder");
        var destination = _temp.CreateSubDirectory("to");
        var moved = Path.Combine(destination, "folder");
        var tab = await OpenAsync(folder);
        var readLinkTarget = NetworkAuthenticationError.ReadLinkTarget;
        try
        {
            NetworkAuthenticationError.ReadLinkTarget = path => path == destination ? @"\\kiriha-test\share" : readLinkTarget(path);
            Deny(path => path == moved);
            NetworkAuthenticationError.IsLocalRoot = _originalIsLocalRoot;

            await tab.DropFilesAsync([folder], destination, move: true);

            Assert.Equal(1, Attempts);
            Assert.Equal(_temp.Root, tab.CurrentPath);
            Assert.Equal(string.Format(LocalizationService.Text("Text.Nav.OpenFailed"), "失敗"), tab.StatusText);
        }
        finally
        {
            NetworkAuthenticationError.ClearDenial(destination);
            NetworkAuthenticationError.ReadLinkTarget = readLinkTarget;
            tab.Detach();
        }
    });

    [Theory]
    [InlineData("a.txt")]
    [InlineData("a.lnk")]
    public Task ショートカットの作成が拒否されたら一度で止める(string name) => UiThread.Instance.Run(async () =>
    {
        var file = _temp.CreateFile(name);
        var destination = _temp.CreateSubDirectory("to");
        var tab = await OpenAsync(_temp.Root);
        try
        {
            Deny();

            await tab.DropShortcutsAsync([file], destination);

            Assert.Equal(1, Attempts);
            Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
            Assert.True(tab.IsShowingOperationError);
        }
        finally { tab.Detach(); }
    });

    [Theory]
    [InlineData("a.txt")]
    [InlineData("a.lnk")]
    public void ショートカットの作成元が拒否されたら一度で止める(string name)
    {
        var source = _temp.CreateSubDirectory("from");
        var destination = _temp.CreateSubDirectory("to");
        string[] files = [Path.Combine(source, name), Path.Combine(source, "b.txt")];
        foreach (var file in files) File.WriteAllText(file, "x");
        Deny(path => path.StartsWith(source, StringComparison.OrdinalIgnoreCase));

        var result = ShellLinkService.Create(files, destination);

        Assert.Equal(1326, result.NativeErrorCode);
        Assert.Equal(1, Attempts);
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
    }

    [Fact]
    public Task 控えの無い拒否の後は共有を読み直さない() => UiThread.Instance.Run(async () =>
    {
        var tab = await OpenAsync(_temp.Root);
        try
        {
            Deny(_ => false);
            _temp.CreateFile("late.txt");
            var started = tab.LastListLoadStartUtc;

            await tab.ReloadAfterOperationAsync(operationError: 1326);
            Assert.Equal(started, tab.LastListLoadStartUtc);

            await tab.ReloadAfterOperationAsync();
            Assert.Contains(tab.Entries, entry => entry.Name == "late.txt");
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 表示中のリンク先が拒否されて移動も失敗したら親へ移らない() => UiThread.Instance.Run(async () =>
    {
        var folder = _temp.CreateSubDirectory("folder");
        var destination = _temp.CreateSubDirectory("to");
        var tab = await OpenAsync(folder);
        var readLinkTarget = NetworkAuthenticationError.ReadLinkTarget;
        try
        {
            NetworkAuthenticationError.ReadLinkTarget = path => path == folder ? @"\\kiriha-test\link" : readLinkTarget(path);
            Deny(path => path == folder);
            NetworkAuthenticationError.IsLocalRoot = _originalIsLocalRoot;

            await tab.DropFilesAsync([folder, _temp.Combine("missing.txt")], destination, move: true);

            Assert.Equal(1, Attempts);
            Assert.Equal(folder, tab.CurrentPath);
            Assert.True(tab.IsShowingOperationError);
        }
        finally
        {
            NetworkAuthenticationError.ClearDenial(folder);
            NetworkAuthenticationError.ReadLinkTarget = readLinkTarget;
            tab.Detach();
        }
    });

    [Fact]
    public Task 操作が拒否された後の読み直しは同じ共有を試さない() => UiThread.Instance.Run(async () =>
    {
        var file = _temp.CreateFile("a.txt");
        var destination = _temp.CreateSubDirectory("to");
        var tab = await OpenAsync(_temp.Root);
        try
        {
            Deny();

            await tab.DropFilesAsync([file], destination, move: true);

            Assert.Equal(1, Attempts);
            Assert.True(File.Exists(file));
            Assert.True(tab.IsShowingOperationError);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 一部が無くても表示中のフォルダーが移動したら追従する() => UiThread.Instance.Run(async () =>
    {
        var folder = _temp.CreateSubDirectory("folder");
        var destination = _temp.CreateSubDirectory("to");
        var tab = await OpenAsync(folder);
        try
        {
            await tab.DropFilesAsync([folder, _temp.Combine("missing.txt")], destination, move: true);

            Assert.Equal(Path.Combine(destination, "folder"), tab.CurrentPath);
            Assert.True(tab.IsShowingOperationError);
        }
        finally { tab.Detach(); }
    });

    [Theory]
    [InlineData("load")]
    [InlineData("search")]
    [InlineData("change")]
    public Task 読み込み中に変わった切り取りとアイコンの設定は一覧へ入れる前に付け直す(string kind) => UiThread.Instance.Run(async () =>
    {
        var file = _temp.CreateFile("a.txt");
        var field = typeof(ClipboardFileService).GetField("_cutPaths", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = field.GetValue(null);
        var options = new ShellOptions { IconSet = FileIconSet.Windows };
        var tab = new TabViewModel(_temp.Root, options);
        using var started = new ManualResetEventSlim();
        var releaseTimedOut = false;
        try
        {
            await tab.NavigateToAsync(_temp.Root, record: false);
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (!started.Wait(TestWait.Limit)) Volatile.Write(ref releaseTimedOut, true);
                return _originalReadAttributes(path);
            };
            if (kind == "search") tab.SearchText = "a.txt";

            var loading = kind switch
            {
                "load" => tab.NavigateToAsync(_temp.Root, record: false, forceRefresh: true),
                "search" => tab.SearchRecursiveAsync(),
                _ => tab.ApplyDirectoryChangesAsync(new DirectoryChangeBatch
                {
                    LastEventUtc = DateTime.UtcNow,
                    NeedsFullReload = false,
                    Changes = [new DirectoryChange(DirectoryChangeKind.Updated, file)],
                }),
            };

            started.Set();
            Thread.Sleep(500);
            field.SetValue(null, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { file });
            options.IconSet = FileIconSet.Material;
            await loading.WaitAsync(TestWait.Limit);
            Assert.False(Volatile.Read(ref releaseTimedOut));

            var entry = Assert.Single(tab.Entries);
            Assert.True(entry.IsCut);
            Assert.NotEqual("", entry.MaterialIconKey);
        }
        finally
        {
            field.SetValue(null, original);
            tab.Detach();
        }
    });

    private static FileSystemEntry Make(ref SysEntry e) => new()
    {
        Name = e.FileName.ToString(),
        DisplayName = e.FileName.ToString(),
        FullPath = e.ToFullPath(),
        IsDirectory = e.IsDirectory,
    };

    private async Task<List<string>> SearchAsync(SearchEntryFactory factory)
    {
        var run = RecursiveSearchWalker.Start(_temp.Root, "needle", false, factory, 1, CancellationToken.None);
        var names = new List<string>();
        await foreach (var entry in run.Results.ReadAllAsync()) names.Add(entry.Name);
        await run.Completion;
        return names;
    }

    [Fact]
    public async Task 検索のルートが拒否されたら控える()
    {
        Deny();

        var error = await Assert.ThrowsAsync<IOException>(() => SearchAsync(Make));

        Assert.Equal(1326, NetworkAuthenticationError.GetCode(error));
        Assert.True(NetworkAuthenticationError.HasRecentDenial(_temp.Root));
        Assert.Equal(1, Attempts);
    }

    [Fact]
    public async Task 検索の途中で切断されたら失敗にする()
    {
        _temp.CreateFile("needle.txt");

        await Assert.ThrowsAsync<IOException>(() => SearchAsync((ref SysEntry _) => throw Failure(64)));
    }

    [Fact]
    public async Task 検索の途中でルートが無くなったら失敗にする()
    {
        _temp.CreateFile("needle.txt");

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => SearchAsync((ref SysEntry _) =>
        {
            NetworkAuthenticationError.ReadAttributes = _ => throw new FileNotFoundException();
            throw new DirectoryNotFoundException();
        }));
    }

    [Fact]
    public async Task 検索の途中で消えた子フォルダーは飛ばして続ける()
    {
        var gone = _temp.CreateSubDirectory("gone");
        File.WriteAllText(Path.Combine(gone, "needle-gone.txt"), "x");
        _temp.CreateFile("needle.txt");

        var names = await SearchAsync((ref SysEntry e) =>
            e.FileName.ToString() == "needle-gone.txt" ? throw new DirectoryNotFoundException() : Make(ref e));

        Assert.Equal(["needle.txt"], names);
    }
}
