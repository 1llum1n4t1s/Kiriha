using System.Reflection;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;
using static Kiriha.Tests.TestWait;

namespace Kiriha.Tests;

[Collection(NetworkAuthenticationCollection.Name)]
public sealed class TabViewModelOperationsTests : IDisposable
{
    private readonly Func<string, FileAttributes> _originalReadAttributes = NetworkAuthenticationError.ReadAttributes;
    private readonly Func<string, bool> _originalIsLocalRoot = NetworkAuthenticationError.IsLocalRoot;

    public TabViewModelOperationsTests() => FileUndoService.ClearForTests();

    public void Dispose()
    {
        NetworkAuthenticationError.ReadAttributes = _originalReadAttributes;
        NetworkAuthenticationError.IsLocalRoot = _originalIsLocalRoot;
        FileUndoService.ClearForTests();
    }

    private static async Task<TabViewModel> OpenAsync(string folder, ShellOptions? options = null)
    {
        var tab = new TabViewModel(folder, options ?? new ShellOptions());
        await tab.NavigateToAsync(folder, record: false);
        return tab;
    }

    private static DirectoryChangeBatch Batch(params DirectoryChange[] changes) => new()
    {
        LastEventUtc = DateTime.UtcNow,
        NeedsFullReload = false,
        Changes = changes,
    };

    private static IOException LogonFailure() => new("認証の拒否", unchecked((int)0x8007052E));

    [Fact]
    public Task 変更の取得中に検索が始まったら反映を見送る() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("batch-search");
        temp.CreateFile("keep.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var added = temp.CreateFile("added.txt");
            using var searching = new ManualResetEventSlim();
            var releaseTimedOut = false;
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (path == added && !searching.Wait(TestWait.Limit)) Volatile.Write(ref releaseTimedOut, true);
                return _originalReadAttributes(path);
            };
            var apply = tab.ApplyDirectoryChangesAsync(Batch(new DirectoryChange(DirectoryChangeKind.Created, added)));
            tab.SearchText = "txt";
            searching.Set();
            await apply;

            await WaitUntilAsync(() => tab.HasSkippedChanges, "反映の見送り");
            Assert.False(Volatile.Read(ref releaseTimedOut));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 移動先の監視は列挙の結果を一覧へ出す前に始まる() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-before-list");
        var from = temp.CreateSubDirectory("from");
        var to = temp.CreateSubDirectory("to");
        var tab = await OpenAsync(from);
        bool? watched = null;
        tab.IsEditingPath = true;
        tab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TabViewModel.IsEditingPath)) watched ??= ObservationProbe.Find(to) is not null;
        };
        try
        {
            await tab.NavigateToAsync(to);

            Assert.True(watched);
            await WaitUntilAsync(() => !tab.NeedsShellRefreshBackup, "監視の切り替え");
            Assert.Null(ObservationProbe.Find(from));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 追い越された移動の監視は閉じる() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-superseded");
        var from = temp.CreateSubDirectory("from");
        var skipped = temp.CreateSubDirectory("skipped");
        var to = temp.CreateSubDirectory("to");
        var tab = await OpenAsync(from);
        try
        {
            var first = tab.NavigateToAsync(skipped);
            await tab.NavigateToAsync(to);
            await first;

            await WaitUntilAsync(() => ObservationProbe.Find(skipped) is null, "追い越された監視の終了");
            await WaitUntilAsync(() => ObservationProbe.Find(to) is not null, "移動先の監視");
        }
        finally { tab.Detach(); }
    });

    private static async Task PumpAsync(Func<bool>? until = null, int milliseconds = 1500)
    {
        Assert.True(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (until?.Invoke() != true && watch.ElapsedMilliseconds < (until is null ? milliseconds : TestWait.Limit.TotalMilliseconds))
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }

        if (until is not null) Assert.True(until());
    }

    [Fact]
    public Task 移動中に作られたファイルは移動先の一覧に出る() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("arrival-batch");
        var from = temp.CreateSubDirectory("from");
        var to = temp.CreateSubDirectory("to");
        var tab = await OpenAsync(from);
        tab.IsEditingPath = true;
        var created = false;
        tab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TabViewModel.IsEditingPath) || created) return;
            created = true;
            File.WriteAllText(Path.Combine(to, "late.txt"), "x");
        };
        try
        {
            await tab.NavigateToAsync(to);

            await PumpAsync(() => tab.Entries.Any(entry => entry.Name == "late.txt"));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 移動後の更新は自分の監視の作り直しで読み直さない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("refresh-once");
        var from = temp.CreateSubDirectory("from");
        var to = temp.CreateSubDirectory("to");
        var createSource = DirectoryObservationService.CreateSource;
        DirectoryObservationService.CreateSource = (path, changed, error, invalidated) =>
            createSource(path, changed, error, path == to ? () => { } : invalidated);
        var tab = await OpenAsync(from);
        try
        {
            await tab.NavigateToAsync(to);
            await PumpAsync(() => !tab.NeedsShellRefreshBackup);
            await PumpAsync(milliseconds: 500);

            for (var i = 0; i < 2; i++)
            {
                await tab.NavigateToAsync(to, record: false, forceRefresh: true);
                var started = tab.LastListLoadStartUtc;
                await PumpAsync();

                Assert.Equal(started, tab.LastListLoadStartUtc);
            }
        }
        finally
        {
            tab.Detach();
            DirectoryObservationService.CreateSource = createSource;
        }
    });

    [Fact]
    public Task ローカルのリンク先が認証を拒否したら列挙を試さない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("link-open-denied");
        var from = temp.CreateSubDirectory("from");
        var to = temp.CreateSubDirectory("to");
        var tab = await OpenAsync(from);
        try
        {
            var attempts = 0;
            var original = NetworkAuthenticationError.ReadAttributes;
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (path != to) return original(path);
                Interlocked.Increment(ref attempts);
                throw LogonFailure();
            };

            await tab.NavigateToAsync(to);

            Assert.Equal((from, 1), (tab.CurrentPath, attempts));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task リンク先の共有が拒否済みの間はタブを選び直しても試さない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("link-select-denied");
        var tab = await OpenAsync(temp.Root);
        var readLink = NetworkAuthenticationError.ReadLinkTarget;
        try
        {
            var attempts = 0;
            NetworkAuthenticationError.ReadLinkTarget = path => path == temp.Root ? @"\\server\share\dir" : readLink(path);
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (!path.StartsWith(temp.Root, StringComparison.OrdinalIgnoreCase)) return _originalReadAttributes(path);
                Interlocked.Increment(ref attempts);
                throw LogonFailure();
            };

            tab.EnsureCurrentPathAvailable();
            await PumpAsync(() => tab.StatusText.StartsWith(
                LocalizationService.Text("Text.Nav.OpenFailed").Split('{')[0], StringComparison.Ordinal));
            tab.EnsureCurrentPathAvailable();
            await Task.Delay(300);

            Assert.Equal(1, attempts);
        }
        finally
        {
            NetworkAuthenticationError.ClearDenial(temp.Root);
            NetworkAuthenticationError.ReadLinkTarget = readLink;
            tab.Detach();
        }
    });

    [Fact]
    public void 数値順で同じになる別の名前は元の順に依存しない()
    {
        foreach (var names in new[]
        {
            new[] { "a\u037F", "a" },
            ["a01", "a1"],
            ["1資料", "2資料", "10資料", "12資料", "11資料"],
            ["①資料", "②資料", "③資料"],
        })
        {
            Assert.Equal(
                names.OrderBy(NameSortKey.Create),
                names.Reverse<string>().OrderBy(NameSortKey.Create));
        }
    }

    [Fact]
    public void 大小だけが違う名前は同順で名前の無い項目は先頭になる()
    {
        Assert.Equal(0, NameSortKey.Create("Readme")!.CompareTo(NameSortKey.Create("README")));
        Assert.Equal([null, "a"], new string?[] { "a", null }.OrderBy(NameSortKey.Create));
    }

    [Fact]
    public void 名前の比較は推移的である() => CultureScope.With("ja-JP", () =>
    {
        string[] names =
        [
            "①", "②", "1", "2", "3", "10", "01", "a", "A", "a1", "a01", "a10", "a-2", "a 2", "a_2", "-a", " a",
            "ア", "アー", "アア", "ーア", "１", "１０", "²", "Ⅳ", "三", "a\u037F",
            "\u0E52", "\u0E51\u0E50", "\u0662", "\u0661\u0660", "\u06F2", "\u06F1\u06F0", "\u0968", "\u0967\u0966",
        ];
        var keys = names.Select(name => NameSortKey.Create(name)!).ToArray();

        for (var x = 0; x < keys.Length; x++)
        for (var y = 0; y < keys.Length; y++)
        {
            Assert.Equal(Math.Sign(keys[x].CompareTo(keys[y])), -Math.Sign(keys[y].CompareTo(keys[x])));
            for (var z = 0; z < keys.Length; z++)
            {
                if (keys[x].CompareTo(keys[y]) <= 0 && keys[y].CompareTo(keys[z]) <= 0)
                    Assert.True(keys[x].CompareTo(keys[z]) <= 0, $"{names[x]} <= {names[y]} <= {names[z]}");
            }
        }
    });

    [Theory]
    [InlineData(SortKeys.Modified)]
    [InlineData(SortKeys.Created)]
    [InlineData(SortKeys.Type)]
    [InlineData(SortKeys.Size)]
    [InlineData(SortKeys.Location)]
    public void 同じ値の行は名前の昇順に並ぶ(string key)
    {
        using var storage = new AppStorageScope();
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true) { SortKey = key, SortAscendingFlag = false };
        try
        {
            var entries = new List<FileSystemEntry> { Row("c"), Row("a"), Row("b") };

            Assert.Equal(["a", "b", "c"], tab.ApplySort(entries).Select(entry => entry.Name));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public void 名前順は数字を数値として比べる()
    {
        using var storage = new AppStorageScope();
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        try
        {
            var sorted = tab.ApplySort([Row("img10"), Row("img2"), Row("IMG1")]);

            Assert.Equal(["IMG1", "img2", "img10"], sorted.Select(entry => entry.Name));
        }
        finally { tab.Detach(); }
    }

    private static FileSystemEntry Row(string name) => new()
    {
        Name = name,
        DisplayName = name,
        FullPath = @"C:\Fake\" + name,
        IsDirectory = false,
    };

    [Fact]
    public Task 表示設定が変わっても設定タブの名前は変わらない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        var options = new ShellOptions();
        var tab = new TabViewModel("", options, isSettingsTab: true);
        try
        {
            var title = tab.Title;
            options.ShowHidden = !options.ShowHidden;
            await Task.Delay(300);

            Assert.Equal(title, tab.Title);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 選択中の項目の中身が変わったら選択の要約を作り直す() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("summary-update");
        var file = temp.CreateFile("a.txt", 4);
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SetSelection([tab.Entries.Single()]);
            File.WriteAllBytes(file, new byte[5000]);

            await tab.ApplyDirectoryChangesAsync(Batch(new DirectoryChange(DirectoryChangeKind.Updated, file)));

            Assert.Contains(FileSystemEntry.FormatSize(5000), tab.SelectionText);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 言語を切り替えると選択の要約も切り替わる() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("summary-locale");
        temp.CreateFile("a.txt", 4);
        var tab = await OpenAsync(temp.Root);
        var resolver = LocalizationService.ResolverOverride;
        try
        {
            LocalizationService.ResolverOverride = key => key == "Text.Status.ItemsSelected" ? "old {0}" : null;
            tab.SetSelection([tab.Entries.Single()]);
            Assert.StartsWith("old 1", tab.SelectionText);

            LocalizationService.ResolverOverride = key => key == "Text.Status.ItemsSelected" ? "new {0}" : null;
            typeof(TabViewModel).GetMethod("OnLocalizationChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(tab, [null, EventArgs.Empty]);

            Assert.StartsWith("new 1", tab.SelectionText);
        }
        finally
        {
            LocalizationService.ResolverOverride = resolver;
            tab.Detach();
        }
    });

    [Fact]
    public Task 瞬断で属性を読めない行は一覧に残す() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("row-keep");
        var file = temp.CreateFile("a.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            File.Delete(file);
            var original = NetworkAuthenticationError.ReadAttributes;
            NetworkAuthenticationError.ReadAttributes = path => path == file
                ? throw new IOException("瞬断", unchecked((int)0x80070040))
                : original(path);

            await tab.ApplyDirectoryChangesAsync(Batch(new DirectoryChange(DirectoryChangeKind.Updated, file)));

            Assert.Equal(("a.txt", true), (Assert.Single(tab.Entries).Name, tab.HasSkippedChanges));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public void 項目固有の失敗はその項目だけ飛ばして残りを反映する()
    {
        using var temp = new TempDirectory("row-skip");
        var bad = temp.Combine("bad");
        var next = temp.CreateFile("next.txt");
        NetworkAuthenticationError.ReadAttributes = path => path == bad
            ? throw new IOException("パラメーターが間違っています", unchecked((int)0x80070057))
            : _originalReadAttributes(path);

        var resolved = TabViewModel.ResolveChanges(
            temp.Root,
            [new DirectoryChange(DirectoryChangeKind.Updated, bad), new DirectoryChange(DirectoryChangeKind.Updated, next)],
            new ShellOptions(),
            out var incomplete);

        Assert.Equal((next, false), (Assert.Single(resolved).Change.FullPath, incomplete));
    }

    [Fact]
    public Task 監視の開始で認証を拒否されたら認証が通った後に再開する() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-denied");
        var source = DirectoryObservationService.CreateSource;
        var attempts = 0;
        DirectoryObservationService.CreateSource = (path, record, error, reload) =>
            path == temp.Root && Interlocked.Increment(ref attempts) == 1
                ? throw LogonFailure()
                : source(path, record, error, reload);
        var reloaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var subscription = DirectoryObservationService.Subscribe(
                temp.Root, batch => reloaded.TrySetResult(batch.NeedsFullReload));
            Assert.NotNull(subscription);

            NetworkAuthenticationError.ClearDenial(temp.Root);
            DirectoryObservationService.ResumeAfterAuthentication(temp.Root);

            Assert.True(await reloaded.Task.WaitAsync(TestWait.Limit));
            Assert.Equal(2, attempts);
        }
        finally
        {
            DirectoryObservationService.CreateSource = source;
            NetworkAuthenticationError.ClearDenial(temp.Root);
        }
    });

    [Fact]
    public Task 認証を拒否した共有はタブを選び直しても一度しか試さない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("select-denied");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var attempts = 0;
            NetworkAuthenticationError.IsLocalRoot = _ => false;
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (!path.StartsWith(temp.Root, StringComparison.OrdinalIgnoreCase)) return _originalReadAttributes(path);
                Interlocked.Increment(ref attempts);
                throw LogonFailure();
            };

            tab.EnsureCurrentPathAvailable();
            await WaitUntilAsync(
                () => tab.StatusText.StartsWith(LocalizationService.Text("Text.Nav.OpenFailed").Split('{')[0], StringComparison.Ordinal),
                "失敗の表示");
            tab.EnsureCurrentPathAvailable();
            await Task.Delay(300);

            Assert.Equal(1, attempts);
        }
        finally
        {
            NetworkAuthenticationError.ClearDenial(temp.Root);
            tab.Detach();
        }
    });

    [Fact]
    public Task フォルダーの集計は認証の拒否で残りを試さない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("size-denied");
        temp.CreateSubDirectory("a");
        temp.CreateSubDirectory("b");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var attempts = 0;
            NetworkAuthenticationError.IsLocalRoot = _ => false;
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (!path.StartsWith(temp.Root, StringComparison.OrdinalIgnoreCase)) return _originalReadAttributes(path);
                Interlocked.Increment(ref attempts);
                throw LogonFailure();
            };

            tab.SetSelection([.. tab.Entries]);

            await WaitUntilAsync(() => Volatile.Read(ref attempts) == 1, "集計前の確認");
            await Task.Delay(300);
            Assert.Equal(1, attempts);
        }
        finally
        {
            NetworkAuthenticationError.ClearDenial(temp.Root);
            tab.Detach();
        }
    });

    [Fact]
    public Task 読み直しに失敗したら元に戻した件数で上書きしない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("undo-reload-failed");
        var source = temp.Combine("x.txt");
        var moved = Path.Combine(temp.CreateSubDirectory("to"), "x.txt");
        File.WriteAllText(moved, "x");
        FileUndoService.RecordCompletedTransfers([new FileOperationTransfer(source, moved)], move: true);
        var current = temp.CreateSubDirectory("current");
        var tab = await OpenAsync(current);
        try
        {
            tab.IsPinned = true;
            Directory.Delete(current);

            await tab.UndoLastOperationAsync();

            Assert.True(File.Exists(source));
            Assert.StartsWith(LocalizationService.Text("Text.Nav.OpenFailed").Split('{')[0], tab.StatusText);
        }
        finally { tab.Detach(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task 選択中のファイルの中身が変わったらプレビューを取り直す(bool reload) => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("preview-update");
        var file = temp.Combine("a.txt");
        File.WriteAllText(file, "before");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SetPreviewEnabled(true);
            tab.SelectedEntry = tab.Entries.Single();
            await WaitUntilAsync(() => tab.PreviewText == "before", "最初のプレビュー");
            File.WriteAllText(file, "after the change");

            if (reload) tab.ReloadForExternalChange();
            else await tab.ApplyDirectoryChangesAsync(Batch(new DirectoryChange(DirectoryChangeKind.Updated, file)));

            await WaitUntilAsync(() => tab.PreviewText == "after the change", "取り直したプレビュー");
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 検索結果を場所で並べてもフォルダーの並べ替えは変わらない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("sort-location");
        temp.CreateFile("a.txt");
        using var settings = new FolderViewSettingsService();
        var tab = new TabViewModel(temp.Root, new ShellOptions(), folderViewSettings: settings, initialViewSettings: null);
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false);
            tab.SetSort(SortKeys.Modified, false);
            tab.SearchText = "a";

            tab.SortByColumnCommand.Execute(SortKeys.Location);

            Assert.True(settings.TryGet(temp.Root, out var saved));
            Assert.Equal((SortKeys.Modified, false), (saved.SortKey, saved.SortAscending));

            tab.SearchText = "";
            tab.ApplyFilter();

            Assert.Equal((SortKeys.Modified, false), (tab.SortKey, tab.SortAscendingFlag));
        }
        finally { tab.Detach(); }
    });
}
