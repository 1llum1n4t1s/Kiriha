using System.Collections.Specialized;
using System.Reflection;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;
using static Kiriha.Tests.TestWait;

namespace Kiriha.Tests;

/// <summary>
/// タブの ViewModel（<see cref="TabViewModel"/>）の表示系以外。履歴つきの移動・先頭一致ジャンプ・選択の表示・
/// フォルダー監視の差分反映・絞り込みと再帰検索・名前の変更・新規フォルダー・ドロップ・ショートカット作成。
/// 一覧の差分更新は NavigationEntriesReset.Tests.cs、削除は PermanentDeleteFlow.Tests.cs、
/// アクセス権の取得は FolderAccessNavigationTests.cs、固定タブの利用不能は PinnedTabUnavailablePathTests.cs が担当する。
/// </summary>
[Collection(AppStorageCollection.Name)]
public sealed class TabViewModelNavigationTests : IDisposable
{
    public TabViewModelNavigationTests() => FileUndoService.ClearForTests();

    public void Dispose() => FileUndoService.ClearForTests();

    private static async Task<TabViewModel> OpenAsync(string folder)
    {
        var tab = new TabViewModel(folder, new ShellOptions());
        await tab.NavigateToAsync(folder, record: false);
        return tab;
    }

    private static string Listing(string folder)
        => string.Join(",", Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private static string EntryNames(TabViewModel tab)
        => string.Join(",", tab.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));

    private static FileSystemEntry Fake(string name, bool isDirectory = false, long? size = null) => new()
    {
        Name = name,
        DisplayName = name,
        FullPath = @"C:\Fake\" + name,
        IsDirectory = isDirectory,
        Size = size,
    };

    private static DirectoryChangeBatch Batch(params DirectoryChange[] changes) => new()
    {
        LastEventUtc = DateTime.UtcNow,
        NeedsFullReload = false,
        Changes = changes,
    };

    // ---- 履歴つきの移動（NavigateToCoreAsync / NavigateHistoryAsync） ----

    [Fact]
    public async Task 移動を記録すると戻るで元のフォルダーへ戻り進むで再び移動先へ進む()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-history");
        var a = temp.CreateSubDirectory("a");
        var b = temp.CreateSubDirectory("b");
        var tab = await OpenAsync(a);
        try
        {
            await tab.NavigateToAsync(b);
            Assert.True(tab.GoBackCommand.CanExecute(null));

            tab.GoBackCommand.Execute(null);
            await WaitUntilAsync(() => tab.CurrentPath == a && tab.GoForwardCommand.CanExecute(null), "戻る");
            Assert.False(tab.GoBackCommand.CanExecute(null));

            tab.GoForwardCommand.Execute(null);
            await WaitUntilAsync(() => tab.CurrentPath == b && tab.GoBackCommand.CanExecute(null), "進む");
            Assert.False(tab.GoForwardCommand.CanExecute(null));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 記録しない移動は戻る履歴に積まない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-no-record");
        var tab = await OpenAsync(temp.CreateSubDirectory("a"));
        try
        {
            await tab.NavigateToAsync(temp.CreateSubDirectory("b"), record: false);

            Assert.False(tab.GoBackCommand.CanExecute(null));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 同じフォルダーへの移動は戻る履歴に積まない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-same");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.NavigateToAsync(temp.Root);

            Assert.False(tab.GoBackCommand.CanExecute(null));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 新しい移動は進む履歴を捨てる()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-forward-clear");
        var a = temp.CreateSubDirectory("a");
        var tab = await OpenAsync(a);
        try
        {
            await tab.NavigateToAsync(temp.CreateSubDirectory("b"));
            tab.GoBackCommand.Execute(null);
            await WaitUntilAsync(() => tab.CurrentPath == a && tab.GoForwardCommand.CanExecute(null), "戻る");

            await tab.NavigateToAsync(temp.CreateSubDirectory("c"));

            Assert.False(tab.GoForwardCommand.CanExecute(null));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 複数段戻ると途中の階層は進む履歴へ移り同じ段数で元へ進める()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-steps");
        var folders = new[] { "a", "b", "c", "d" }.Select(name => temp.CreateSubDirectory(name)).ToArray();
        var tab = await OpenAsync(folders[0]);
        try
        {
            foreach (var folder in folders.Skip(1)) await tab.NavigateToAsync(folder);

            tab.GoHistorySteps(2, back: true);
            await WaitUntilAsync(() => tab.CurrentPath == folders[1] && tab.GoForwardCommand.CanExecute(null), "2 段戻る");

            tab.GoForwardCommand.Execute(null);
            await WaitUntilAsync(() => tab.CurrentPath == folders[2], "途中の階層へ進む");
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 存在しないフォルダーへの移動はPCへ移る()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-missing");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.NavigateToAsync(temp.Combine("missing"), record: false);

            Assert.Equal(FileSystemService.ComputerPath, tab.CurrentPath);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 移動すると選択の表示を消す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-clears-selection");
        temp.CreateFile("x.txt", 10);
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SetSelection([tab.Entries.Single()]);
            Assert.NotEqual("", tab.SelectionText);

            await tab.NavigateToAsync(temp.CreateSubDirectory("other"), record: false);

            Assert.Equal("", tab.SelectionText);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 固定タブは別階層への移動を所有元へ委譲して自身は動かない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-pinned");
        var a = temp.CreateSubDirectory("a");
        var b = temp.CreateSubDirectory("b");
        var tab = await OpenAsync(a);
        var requests = new List<TabNavigationRequest>();
        tab.PinnedNavigationRequested += requests.Add;
        tab.IsPinned = true;
        try
        {
            await tab.NavigateToAsync(b);

            Assert.Equal([new TabNavigationRequest(b, [a], [])], requests, TabNavigationRequestComparer.Instance);
            Assert.Equal(a, tab.CurrentPath);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 固定タブの履歴移動は移動先と移動後の履歴を所有元へ委譲する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-pinned-history");
        var a = temp.CreateSubDirectory("a");
        var tab = await OpenAsync(a);
        var requests = new List<TabNavigationRequest>();
        tab.PinnedNavigationRequested += requests.Add;
        tab.IsPinned = true;
        tab.RestoreNavigationHistory([@"C:\one", @"C:\two"], [@"C:\next"]);
        try
        {
            tab.GoHistorySteps(2, back: true);

            Assert.Equal([new TabNavigationRequest(@"C:\two", [], [@"C:\one", a, @"C:\next"])],
                requests, TabNavigationRequestComparer.Instance);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 上へは親フォルダーへ移り出てきたフォルダーを選択する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-up");
        var child = temp.CreateSubDirectory("child");
        var tab = await OpenAsync(child);
        try
        {
            await tab.GoUpCommand.ExecuteAsync(null);

            Assert.Equal(temp.Root, tab.CurrentPath);
            Assert.Equal(child, tab.SelectedEntry?.FullPath);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task PCでは上へ移動しない()
    {
        using var storage = new AppStorageScope();
        var tab = await OpenAsync(FileSystemService.ComputerPath);
        try
        {
            await tab.GoUpCommand.ExecuteAsync(null);

            Assert.Equal(FileSystemService.ComputerPath, tab.CurrentPath);
        }
        finally { tab.Detach(); }
    }

    private sealed class TabNavigationRequestComparer : IEqualityComparer<TabNavigationRequest>
    {
        public static readonly TabNavigationRequestComparer Instance = new();

        public bool Equals(TabNavigationRequest? x, TabNavigationRequest? y)
            => x is not null && y is not null && x.Path == y.Path
               && x.BackHistory.SequenceEqual(y.BackHistory) && x.ForwardHistory.SequenceEqual(y.ForwardHistory);

        public int GetHashCode(TabNavigationRequest obj) => obj.Path.GetHashCode();
    }

    // ---- 移動後のパスの追跡（ResolveMovedCurrentPath の移動しない経路） ----

    [Theory]
    [InlineData(@"C:\photos", @"C:\photos", @"D:\archive", false)]
    [InlineData(@"C:\photos", @"C:\other", @"D:\archive", true)]
    [InlineData(@"C:\photos", FileSystemService.ComputerPath, @"D:\archive", true)]
    public void 追跡しない場合はnullを返すこと(string source, string currentPath, string destination, bool move)
        => Assert.Null(TabViewModel.ResolveMovedCurrentPath([source], currentPath, destination, move));

    // ---- 先頭一致ジャンプ（TypeAheadSelect） ----

    [Fact]
    public async Task 打った文字列の先頭一致の行を選択する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("typeahead");
        foreach (var name in new[] { "apple.txt", "avocado.txt", "banana.txt" }) temp.CreateFile(name);
        var tab = await OpenAsync(temp.Root);
        try
        {
            Assert.True(tab.TypeAheadSelect("a"));
            Assert.Equal("apple.txt", tab.SelectedEntry?.Name);

            Assert.True(tab.TypeAheadSelect("v"));
            Assert.Equal("avocado.txt", tab.SelectedEntry?.Name);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 一秒以上空くと打ち直しとして扱う()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("typeahead-expire");
        foreach (var name in new[] { "apple.txt", "avocado.txt" }) temp.CreateFile(name);
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.TypeAheadSelect("a");
            await Task.Delay(1100);

            Assert.False(tab.TypeAheadSelect("v"));
            Assert.Equal("apple.txt", tab.SelectedEntry?.Name);
        }
        finally { tab.Detach(); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("\t")]
    [InlineData(" ")]
    public async Task 空文字と制御文字と打ち始めの空白は何もしない(string text)
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("typeahead-ignored");
        temp.CreateFile("apple.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            Assert.False(tab.TypeAheadSelect(text));
            Assert.Null(tab.SelectedEntry);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public void 設定タブでは先頭一致ジャンプをしない()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);

        Assert.False(tab.TypeAheadSelect("a"));
    }

    // ---- 選択の表示（SetSelection / SumFolderSizesAsync） ----

    [Fact]
    public void 選択が空ならステータスの選択表示を消す()
    {
        var tab = new TabViewModel(FileSystemService.ComputerPath, new ShellOptions());
        tab.SetSelection([Fake("a.txt", size: 1)]);

        tab.SetSelection([]);

        Assert.Equal(("", ""), (tab.SelectionText, tab.SelectionModifiedText));
    }

    [Fact]
    public void 複数選択はサイズの合計と内訳を表示し更新日時は出さない()
    {
        var tab = new TabViewModel(FileSystemService.ComputerPath, new ShellOptions());

        tab.SetSelection([Fake("a.txt", size: 1024), Fake("b.txt", size: 1024), Fake("dir", isDirectory: true)]);

        var expected = LocalizationService.Text("Text.Status.ItemsSelected", 3)
            + $" {FileSystemEntry.FormatSize(2048)}"
            + " " + LocalizationService.Text("Text.Status.Breakdown", 1, 2);
        Assert.Equal((expected, ""), (tab.SelectionText, tab.SelectionModifiedText));
    }

    // フォルダーの集計結果は Dispatcher.UIThread へ投稿されるため、Avalonia.Headless がないテストでは検証しない。

    // ---- フォルダー監視の差分反映（ApplyDirectoryChangeBatchAsync） ----

    [Fact]
    public async Task 外部で追加されたファイルは一覧へ加わる()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-add");
        temp.CreateFile("old.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var added = temp.CreateFile("new.txt");

            await tab.ApplyDirectoryChangeBatchAsync(Batch(new DirectoryChange(DirectoryChangeKind.Created, added)));

            Assert.Equal(["new.txt", "old.txt"], tab.Entries.Select(e => e.Name).Order());
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 外部で削除されたファイルは一覧と選択から消える()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-delete");
        var gone = temp.CreateFile("gone.txt");
        temp.CreateFile("stay.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var target = tab.Entries.Single(e => e.Name == "gone.txt");
            tab.SetSelection([target]);
            tab.SelectedEntry = target;
            File.Delete(gone);

            await tab.ApplyDirectoryChangeBatchAsync(Batch(new DirectoryChange(DirectoryChangeKind.Deleted, gone)));

            Assert.Equal(
                ("stay.txt", 0, true),
                (string.Join(",", tab.Entries.Select(e => e.Name)), tab.Selection.Count, tab.SelectedEntry is null));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 外部で内容が変わったファイルは行を作り直さず値だけ更新する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-update");
        var path = temp.CreateFile("data.bin", 10);
        var tab = await OpenAsync(temp.Root);
        try
        {
            var before = tab.Entries.Single();
            File.WriteAllBytes(path, new byte[500]);

            await tab.ApplyDirectoryChangeBatchAsync(Batch(new DirectoryChange(DirectoryChangeKind.Updated, path)));

            Assert.Equal((true, 500L), (ReferenceEquals(before, tab.Entries.Single()), tab.Entries.Single().Size));
        }
        finally { tab.Detach(); }
    }

    [Theory]
    [InlineData(SortKeys.Size, "a.bin,b.bin", "b.bin,a.bin")]
    [InlineData(SortKeys.Name, "a.bin,b.bin", "a.bin,b.bin")]
    public async Task 内容の更新は並べ替えの基準が変わったときだけ順序を変える(string sortKey, string before, string after)
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-sort");
        var first = temp.CreateFile("a.bin", 10);
        temp.CreateFile("b.bin", 20);
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SetSort(sortKey, ascending: true);
            Assert.Equal(before, string.Join(",", tab.Entries.Select(e => e.Name)));
            File.WriteAllBytes(first, new byte[500]);

            await tab.ApplyDirectoryChangeBatchAsync(Batch(new DirectoryChange(DirectoryChangeKind.Updated, first)));

            Assert.Equal(after, string.Join(",", tab.Entries.Select(e => e.Name)));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 削除のあとも残った行の更新は同じ行へ届く()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-remove");
        var gone = temp.CreateFile("a.bin", 10);
        var kept = temp.CreateFile("b.bin", 20);
        var tab = await OpenAsync(temp.Root);
        try
        {
            var row = tab.Entries.Single(e => e.Name == "b.bin");
            File.Delete(gone);
            await tab.ApplyDirectoryChangeBatchAsync(Batch(new DirectoryChange(DirectoryChangeKind.Deleted, gone)));
            File.WriteAllBytes(kept, new byte[500]);

            await tab.ApplyDirectoryChangeBatchAsync(Batch(new DirectoryChange(DirectoryChangeKind.Updated, kept)));

            Assert.Equal((true, 500L), (ReferenceEquals(row, tab.Entries.Single()), row.Size));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 読み直しの列挙中に見送った変更は完了後の読み直しで一覧へ出る()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-mark");
        temp.CreateFile("keep.txt");
        var tab = await OpenAsync(temp.Root);
        // 列挙の後・一覧の差し替え前に呼ばれる通知を、列挙中に届いた変更の代わりに使う
        void Mark(TabViewModel target)
        {
            if (!ReferenceEquals(target, tab)) return;
            temp.CreateFile("added.txt");
            target.HasSkippedChanges = true;
        }

        TabViewModel.DisplayRefreshStarting += Mark;
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false, forceRefresh: true);

            await WaitUntilAsync(() => EntryNames(tab) == "added.txt,keep.txt", "列挙中に届いた変更の反映");
            Assert.False(tab.HasSkippedChanges);
        }
        finally
        {
            TabViewModel.DisplayRefreshStarting -= Mark;
            tab.Detach();
        }
    }

    [Fact]
    public async Task 読み直しに失敗して同じフォルダーにとどまるときは検索中の変更の印を戻す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-mark-failed");
        var folder = temp.CreateSubDirectory("pinned");
        var tab = await OpenAsync(folder);
        try
        {
            tab.IsPinned = true;
            tab.HasSkippedChanges = true;
            Directory.Delete(folder);

            await tab.NavigateToAsync(folder, record: false);

            Assert.True(tab.HasSkippedChanges);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 検索中に見送った変更は検索を解除すると一覧へ出る()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-search-cleared");
        temp.CreateFile("keep.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SearchText = "keep";
            tab.ApplyFilter();
            temp.CreateFile("added.txt");
            tab.HasSkippedChanges = true;

            tab.SearchText = "";

            await WaitUntilAsync(() => EntryNames(tab) == "added.txt,keep.txt", "検索解除後の読み直し");
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 検索語を消した後の読み直しはアドレスバーで打ち直した文字を残す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-typing");
        temp.CreateFile("keep.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.IsEditingPath = true;
            tab.SearchText = "keep";
            tab.ApplyFilter();
            temp.CreateFile("added.txt");
            tab.HasSkippedChanges = true;

            tab.PathText = "";
            tab.PathText = @"next\";

            await WaitUntilAsync(() => EntryNames(tab) == "added.txt,keep.txt", "検索解除後の読み直し");
            Assert.Equal((true, @"next\"), (tab.IsEditingPath, tab.PathText));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 外部変更の読み直しは進行中の検索を打ち切らず解除後に変更を出す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-search-started");
        temp.CreateFile("keep.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            temp.CreateFile("added.txt");
            tab.SearchText = "keep";
            tab.ApplyFilter();
            tab.ReloadForExternalChange();

            await WaitUntilAsync(() => tab.HasSkippedChanges, "読み直しの見送り");
            Assert.Equal(("keep", "keep.txt"), (tab.SearchText, EntryNames(tab)));

            tab.SearchText = "";
            await WaitUntilAsync(() => EntryNames(tab) == "added.txt,keep.txt", "検索解除後の読み直し");
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task 移動の読み込み中に検索を解除しても移動に失敗したら見送った変更が一覧へ出る() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-failed-move");
        temp.CreateFile("keep.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SearchText = "keep";
            tab.ApplyFilter();
            temp.CreateFile("added.txt");
            tab.HasSkippedChanges = true;

            // 名前に使えない文字を含む場所は、PC への切り替えではなく移動の失敗になる
            var move = tab.NavigateToAsync(temp.Combine("bad|name"));
            tab.SearchText = "";
            await move;

            await WaitUntilAsync(() => EntryNames(tab) == "added.txt,keep.txt", "移動の失敗後の読み直し");
            Assert.Equal((temp.Root, false), (tab.CurrentPath, tab.HasSkippedChanges));
            Assert.StartsWith(LocalizationService.Text("Text.Nav.OpenFailed").Split('{')[0], tab.StatusText);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 変更の反映中に始まった移動が失敗しても変更は失われない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-batch-move");
        temp.CreateFile("keep.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var added = temp.CreateFile("added.txt");

            var apply = tab.ApplyDirectoryChangesAsync(Batch(new DirectoryChange(DirectoryChangeKind.Created, added)));
            var move = tab.NavigateToAsync(temp.Combine("bad|name"));
            await Task.WhenAll(apply, move);

            Assert.Equal("added.txt,keep.txt", EntryNames(tab));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 読み直しの列挙後に届いた差分は古い列挙結果で上書きされない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-stale-list");
        temp.CreateFile("keep.txt");
        var tab = await OpenAsync(temp.Root);
        // 列挙の後・一覧の差し替え前に差分が届き、差し替えより先に反映し終えた状況を作る
        void Arrive(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // 列挙の完了後、一覧を差し替える前にアドレスバーの編集が終わる。
            if (e.PropertyName != nameof(TabViewModel.IsEditingPath) || tab.IsEditingPath) return;
            var added = temp.CreateFile("added.txt");
            var context = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                tab.ApplyDirectoryChangesAsync(Batch(new DirectoryChange(DirectoryChangeKind.Created, added)))
                    .GetAwaiter().GetResult();
            }
            finally { SynchronizationContext.SetSynchronizationContext(context); }
            Assert.Equal("added.txt,keep.txt", EntryNames(tab));
        }

        tab.IsEditingPath = true;
        tab.PropertyChanged += Arrive;
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false);

            await WaitUntilAsync(() => EntryNames(tab) == "added.txt,keep.txt", "差し替え後の差分の反映");
        }
        finally
        {
            tab.PropertyChanged -= Arrive;
            tab.Detach();
        }
    });

    [Fact]
    public Task 背景の読み直しは読み込み中の移動を打ち消さない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-during-move");
        var destination = temp.CreateSubDirectory("destination");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var move = tab.NavigateToAsync(destination);
            tab.ReloadForExternalChange();
            await move;

            Assert.Equal((destination, false), (tab.CurrentPath, tab.HasSkippedChanges));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 読み直しを打ち切った移動が失敗したら読み直しをやり直す() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-aborted-reload");
        temp.CreateFile("keep.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            temp.CreateFile("added.txt");
            tab.ReloadForExternalChange();
            await tab.NavigateToAsync(temp.Combine("bad|name"));

            await WaitUntilAsync(() => EntryNames(tab) == "added.txt,keep.txt", "打ち切った読み直しのやり直し");
        }
        finally { tab.Detach(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task 検索結果からの移動が失敗したら途中で終わった操作の結果を探し直す(bool pinDuringMove) => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-failed-search");
        temp.CreateFile("nukeep.txt");
        temp.CreateFile("other.txt");
        var gone = temp.CreateFile("nugone.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SearchText = "nu";
            await WaitUntilAsync(() => tab.IsSearchResults && EntryNames(tab) == "nugone.txt,nukeep.txt", "移動前の検索");
            var move = tab.NavigateToAsync(temp.Combine("bad|name"));
            File.Delete(gone);
            await tab.ReloadAfterOperationAsync();
            if (pinDuringMove) tab.IsPinned = true;
            await move;

            await WaitUntilAsync(() => EntryNames(tab) == "nukeep.txt", "消えた項目を除いた検索結果");
            await Task.Delay(100);
            var statusKey = typeof(TabViewModel).GetField("_statusKey", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tab);
            Assert.Equal((true, "nu", "Text.Nav.OpenFailed"), (tab.IsSearchResults, tab.SearchText, statusKey));

            tab.SearchText = "";
            await WaitUntilAsync(() => EntryNames(tab) == "nukeep.txt,other.txt", "検索解除後の読み直し");
        }
        finally { tab.Detach(); }
    });

    // 移動が操作後の読み直しを打ち切る順序でも、固定が履歴の移動を打ち切る場合でも、消えた項目を残さない。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task 検索中の操作の読み直しが打ち切られても結果を探し直し選択を保つ(bool pinDuringHistoryMove) => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("aborted-reload-search");
        var origin = Directory.CreateDirectory(temp.Combine("origin")).FullName;
        var before = Directory.CreateDirectory(temp.Combine("before")).FullName;
        for (var i = 0; i < 300; i++) File.WriteAllText(Path.Combine(origin, $"nu{i:D3}.txt"), "");
        var gone = Path.Combine(origin, "nugone.txt");
        File.WriteAllText(gone, "");
        var tab = await OpenAsync(before);
        try
        {
            await tab.NavigateToAsync(origin);
            tab.SearchText = "nu";
            await WaitUntilAsync(() => tab.IsSearchResults && tab.Entries.Count == 301, "打ち切り前の検索");
            var selected = tab.Entries.Single(e => e.Name == "nu299.txt");
            SelectOnly(tab, selected);

            File.Delete(gone);
            Task reload;
            Task move;
            if (pinDuringHistoryMove)
            {
                tab.GoBackCommand.Execute(null);
                move = Task.CompletedTask;
                reload = tab.ReloadAfterOperationAsync();
                tab.IsPinned = true;
            }
            else
            {
                reload = tab.ReloadAfterOperationAsync();
                move = tab.NavigateToAsync(temp.Combine("bad|name"));
            }

            await Task.WhenAll(reload, move);
            await WaitUntilAsync(() => tab.Entries.Count == 300, "消えた項目を除いた検索結果");

            Assert.Equal((origin, true, "nu299.txt"), (tab.CurrentPath, tab.IsSearchResults, tab.SelectedEntry?.Name));
        }
        finally { tab.Detach(); }
    });

    // 読み込み中のタブを固定しても、開けなかったのは別のフォルダーなので、いまの一覧は正しい。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task 別のフォルダーを開けなくても元の一覧は残り操作できる(bool pinDuringMove) => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-failed-list");
        temp.CreateFile("keep.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var move = tab.NavigateToAsync(temp.Combine("bad|name"));
            temp.CreateFile("added.txt");
            if (pinDuringMove)
            {
                tab.IsPinned = true;
                tab.ReloadForExternalChange();
            }

            await move;

            Assert.Equal((pinDuringMove ? "added.txt,keep.txt" : "keep.txt", true), (EntryNames(tab), tab.CanCreateNew));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 絞り込みの解除は直後に失敗した移動の表示を消さない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-failed-filter");
        temp.CreateFile("a.txt");
        temp.CreateFile("b.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SearchText = "a";
            await WaitUntilAsync(() => EntryNames(tab) == "a.txt", "絞り込み");
            var move = tab.NavigateToAsync(temp.Combine("bad|name"));
            tab.SearchText = "";
            await move;
            var failed = tab.StatusText;
            await WaitUntilAsync(() => EntryNames(tab) == "a.txt,b.txt", "絞り込みの解除");

            Assert.Equal(failed, tab.StatusText);
            Assert.StartsWith(LocalizationService.Text("Text.Nav.OpenFailed").Split('{')[0], failed, StringComparison.Ordinal);
        }
        finally { tab.Detach(); }
    });

    // 操作の後の読み直しは移動先を変えないので、利用者が始めた移動を打ち消さない。
    [Fact]
    public Task 操作後の読み直しは読み込み中の移動を打ち消さない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("operation-reload-move");
        var destination = temp.CreateSubDirectory("destination");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var move = tab.NavigateToAsync(destination);
            await tab.ReloadAfterOperationAsync();
            await move;

            Assert.Equal(destination, tab.CurrentPath);
        }
        finally { tab.Detach(); }
    });

    // 監視を作り直すと、配信待ちの変更と作り直す間の変更が捨てられる。
    [Fact]
    public Task 更新で監視を作り直す間の変更も一覧へ出て直後の選択は残る() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-restart-gap");
        temp.CreateFile("a.txt");
        temp.CreateFile("b.txt");
        var tab = await OpenAsync(temp.Root);
        await WatcherReadyAsync(tab);
        void Add(TabViewModel target)
        {
            if (ReferenceEquals(target, tab)) temp.CreateFile("added.txt");
        }

        TabViewModel.DisplayRefreshStarting += Add;
        try
        {
            SelectOnly(tab, tab.Entries.Single(e => e.Name == "a.txt"));
            await tab.NavigateToAsync(temp.Root, record: false, forceRefresh: true);
            SelectOnly(tab, tab.Entries.Single(e => e.Name == "b.txt"));

            // 監視の通知は Dispatcher.UIThread へ投稿されるので、回しながら待つ。
            await WaitUntilAsync(() =>
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                return EntryNames(tab) == "a.txt,added.txt,b.txt";
            }, "作り直す間の変更の反映");
            Assert.Equal("b.txt", tab.SelectedEntry?.Name);
        }
        finally
        {
            TabViewModel.DisplayRefreshStarting -= Add;
            tab.Detach();
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task 履歴移動を固定で打ち切ったら見送った変更が一覧へ出る(bool skippedBeforeMove) => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-pin");
        var first = temp.CreateSubDirectory("first");
        var second = temp.CreateSubDirectory("second");
        var tab = await OpenAsync(first);
        try
        {
            await tab.NavigateToAsync(second);
            File.WriteAllText(Path.Combine(second, "added.txt"), "x");
            tab.HasSkippedChanges = skippedBeforeMove;

            tab.GoBackCommand.Execute(null);
            if (!skippedBeforeMove) tab.ReloadForExternalChange();
            tab.IsPinned = true;

            await WaitUntilAsync(() => EntryNames(tab) == "added.txt", "固定で移動を打ち切った後の読み直し");
            Assert.Equal(second, tab.CurrentPath);
        }
        finally { tab.Detach(); }
    });

    // 読み直しの完了時に開始時の選択へ戻すと、続く削除などが利用者の選んでいない項目へ向く。
    [Theory]
    [InlineData(false, "b.txt")]
    [InlineData(false, null)]
    [InlineData(true, "b.txt")]
    [InlineData(true, null)]
    public Task 読み直しの間に変えた選択は完了しても元へ戻らない(bool forceRefresh, string? choice) => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("reload-selection");
        temp.CreateFile("a.txt");
        temp.CreateFile("b.txt");
        var tab = await OpenAsync(temp.Root);
        void Select(string? name)
        {
            var entry = tab.Entries.FirstOrDefault(e => e.Name == name);
            tab.SetSelection(entry is null ? [] : [entry]);
            tab.SelectedEntry = entry;
        }

        try
        {
            Select("a.txt");
            var reload = tab.NavigateToAsync(temp.Root, record: false, forceRefresh: forceRefresh);
            Select(choice);
            await reload;

            Assert.Equal((choice, choice), (tab.SelectedEntry?.Name, tab.Selection.SingleOrDefault()?.Name));
        }
        finally { tab.Detach(); }
    });

    // ListBox はアンカーの行が消えると 1 件だけを選び直すので、残りは View へ渡し直す必要がある。
    [Fact]
    public Task 複数選択のアンカーが消えた読み直しは残りの選択の復元を依頼する() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("reload-anchor");
        var anchorPath = temp.CreateFile("a.txt");
        temp.CreateFile("b.txt");
        temp.CreateFile("c.txt");
        temp.CreateFile("d.txt");
        var tab = await OpenAsync(temp.Root);
        var requests = new List<string>();
        void Record(TabViewModel source, IReadOnlyList<FileSystemEntry> entries)
        {
            if (ReferenceEquals(source, tab)) requests.Add(string.Join(",", entries.Select(e => e.Name)));
        }

        TabViewModel.SelectionRestoreRequested += Record;
        try
        {
            tab.SetSelection([.. tab.Entries.Where(e => e.Name != "d.txt")]);
            tab.SelectedEntry = tab.Entries.Single(e => e.Name == "a.txt");
            File.Delete(anchorPath);

            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Contains("b.txt,c.txt", requests);
            Assert.Equal("b.txt,c.txt", string.Join(",", tab.Selection.Select(e => e.Name)));
        }
        finally
        {
            TabViewModel.SelectionRestoreRequested -= Record;
            tab.Detach();
        }
    });

    private static Task WatcherReadyAsync(TabViewModel tab)
        => WaitUntilAsync(() => !tab.NeedsShellRefreshBackup, "監視の開始");

    // 監視を作り直すと、その監視の配信待ちの変更は捨てられる。同じ監視のままなら失われない。
    [Fact]
    public Task 読み直しは同じフォルダーの監視を張り替えない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-keep");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await WatcherReadyAsync(tab);
            var before = ObservationProbe.Find(temp.Root);

            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.NotNull(before);
            Assert.Same(before, ObservationProbe.Find(temp.Root));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task フォルダーが消えている間の更新は復帰を待つ監視を捨てない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-missing");
        var folder = temp.CreateSubDirectory("pinned");
        var tab = await OpenAsync(folder);
        try
        {
            await WatcherReadyAsync(tab);
            tab.IsPinned = true;
            var before = ObservationProbe.Find(folder);
            Directory.Delete(folder);

            await tab.NavigateToAsync(folder, record: false, forceRefresh: true);

            Assert.NotNull(before);
            Assert.Same(before, ObservationProbe.Find(folder));
            Assert.False(tab.NeedsShellRefreshBackup);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task ジャンクションの参照先が変わったら更新で新しい参照先を監視する() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-junction");
        var oldTarget = temp.CreateSubDirectory("old");
        var newTarget = temp.CreateSubDirectory("new");
        var link = temp.Combine("link");
        TestJunction.Create(link, oldTarget);
        var tab = await OpenAsync(link);
        // 同じ監視元を共有する別のタブがあっても、更新したタブに合わせて作り直す
        var other = await OpenAsync(link);
        var delivered = new System.Collections.Concurrent.ConcurrentQueue<string>();
        try
        {
            await WatcherReadyAsync(tab);
            await WatcherReadyAsync(other);
            Directory.Delete(link);
            TestJunction.Create(link, newTarget);

            await tab.NavigateToAsync(link, record: false, forceRefresh: true);
            await WatcherReadyAsync(tab);

            // 同じパスの購読はタブの監視に相乗りするので、タブが何を見ているかが分かる
            using var probe = DirectoryObservationService.Subscribe(link, batch =>
            {
                foreach (var change in batch.Changes) delivered.Enqueue(Path.GetFileName(change.FullPath));
            });
            // 監視元の作り直しは背景で進むので、届くまで書き直す
            var written = 0;
            await WaitUntilAsync(() =>
            {
                if (written++ % 50 == 0) File.WriteAllText(Path.Combine(newTarget, "added.txt"), $"{written}");
                return delivered.Contains("added.txt");
            }, "新しい参照先の変更の配信");
        }
        finally
        {
            other.Detach();
            tab.Detach();
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    });

    [Fact]
    public Task 監視の開始を待つ間の移動が失敗しても元のフォルダーの監視は始まる() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-late");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.NavigateToAsync(temp.Combine("bad|name"));

            await WatcherReadyAsync(tab);
            Assert.Equal(temp.Root, tab.CurrentPath);
        }
        finally { tab.Detach(); }
    });

    /// <summary>アドレスバーの実在確認を、<paramref name="whileWaiting"/> が終わるまで返さない（応答の遅い場所の代わり）。</summary>
    private static async Task ConfirmSlowlyAsync(TabViewModel tab, string input, Func<Task> whileWaiting)
    {
        using var release = new ManualResetEventSlim();
        tab.AddressFileExists = path =>
        {
            release.Wait(TimeSpan.FromSeconds(30));
            return File.Exists(path);
        };
        tab.IsEditingPath = true;
        tab.PathText = input;
        var confirm = tab.NavigateToPathTextAsync();
        // 入力欄は Enter で編集を終える
        tab.IsEditingPath = false;
        try { await whileWaiting(); }
        finally { release.Set(); }
        await confirm;
    }

    [Fact]
    public Task アドレスバーの確定は待つ間に背景の読み直しが終わっても捨てられない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("address-reload");
        var destination = temp.CreateSubDirectory("destination");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await ConfirmSlowlyAsync(tab, destination, async () =>
            {
                temp.CreateFile("added.txt");
                tab.ReloadForExternalChange();
                await WaitUntilAsync(() => EntryNames(tab) == "added.txt,destination", "待つ間の読み直し");
                Assert.Equal(destination, tab.PathText);
            });

            await WaitUntilAsync(() => tab.CurrentPath == destination, "確定した場所への移動");
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 検索語の確定は待つ間にフォルダーが消えて別の場所へ移ったら検索しない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("address-gone");
        var folder = temp.CreateSubDirectory("gone");
        var tab = await OpenAsync(folder);
        try
        {
            await ConfirmSlowlyAsync(tab, "needle", async () =>
            {
                Directory.Delete(folder);
                tab.ReloadForExternalChange();
                await WaitUntilAsync(() => tab.CurrentPath != folder, "消えたフォルダーからの切り替え");
            });

            Assert.Equal((false, ""), (tab.IsSearchResults, tab.SearchText));
            Assert.NotEqual("needle", tab.PathText);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 別の移動で無効になった確定は後の背景の読み直しでパスの表記を古いままにしない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("address-superseded");
        var folder = temp.CreateSubDirectory("gone");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await ConfirmSlowlyAsync(tab, temp.Combine("slow"), async () =>
            {
                await tab.NavigateToAsync(folder);
                Directory.Delete(folder);
                tab.ReloadForExternalChange();
                await WaitUntilAsync(() => tab.CurrentPath != folder, "消えたフォルダーからの切り替え");
                Assert.NotEqual(folder, tab.PathText);
            });
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 操作後の読み直しは確認中のアドレスの移動を捨てない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("address-operation-reload");
        var destination = temp.CreateSubDirectory("destination");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await ConfirmSlowlyAsync(tab, destination, () => tab.ReloadAfterOperationAsync());
            await WaitUntilAsync(() => tab.CurrentPath == destination, "確定したアドレスへの移動");
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 削除の途中でアドレスバーへ打った語の検索は完了後も続き消えた項目を残さない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("delete-typed-search");
        temp.CreateFile("nukeep.txt");
        temp.CreateFile("other.txt");
        var nul = @"\\?\" + Path.Combine(temp.Root, "NUL");
        File.WriteAllText(nul, "x");
        var tab = await OpenAsync(temp.Root);
        async Task<bool> Confirm(string message)
        {
            tab.IsEditingPath = true;
            tab.PathText = "nu";
            await WaitUntilAsync(() => tab.IsSearchResults && EntryNames(tab) == "NUL,nukeep.txt", "削除中の検索");
            return true;
        }

        DeleteWorkflow.PermanentDeleteRequested += Confirm;
        try
        {
            SelectOnly(tab, tab.Entries.Single(e => e.Name == "NUL"));
            await tab.DeleteCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => EntryNames(tab) == "nukeep.txt", "消えた項目を除いた検索結果");
            await Task.Delay(200);

            var statusKey = typeof(TabViewModel).GetField("_statusKey", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tab);
            Assert.Equal(
                (true, true, "nu", "nu", null, "Text.Op.PermanentDeleted"),
                (tab.IsSearchResults, tab.IsEditingPath, tab.SearchText, tab.PathText, tab.SelectedEntry?.Name, statusKey));

            tab.PathText = "";
            await WaitUntilAsync(() => EntryNames(tab) == "nukeep.txt,other.txt", "検索解除後の読み直し");
        }
        finally
        {
            DeleteWorkflow.PermanentDeleteRequested -= Confirm;
            if (File.Exists(nul)) File.Delete(nul);
            tab.Detach();
        }
    });

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    public Task 続けて新規作成しても途中で始めたアドレスの入力を名前入力で遮らない(bool typingFromStart, int expected)
        => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("create-twice-typing");
        var tab = await OpenAsync(temp.Root);
        var requested = 0;
        tab.RenameRequested += (_, _) => requested++;
        try
        {
            tab.IsEditingPath = typingFromStart;
            tab.CreateNewFolder();
            tab.CreateNewFolder();
            tab.IsEditingPath = true;
            await WaitUntilAsync(() => tab.Entries.Count == 2, "2 件の作成");
            await WaitUntilAsync(() => requested >= expected, "名前入力の依頼");
            // 期待より多くの依頼が出ないことの確認
            await Task.Delay(200);

            Assert.Equal(expected, requested);
        }
        finally { tab.Detach(); }
    });

    // ---- 表示言語の切り替え ----

    /// <summary>Application の無いテストでは言語を切り替えても通知が出ないので、ハンドラーを直接呼ぶ。</summary>
    private static void RaiseLocalizationChanged(TabViewModel tab)
        => typeof(TabViewModel)
            .GetMethod("OnLocalizationChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(tab, [null, EventArgs.Empty]);

    [Fact]
    public async Task 表示言語の切り替えは行の種類の変更を通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("locale-row");
        temp.CreateFile("a.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var notified = new List<string?>();
            tab.Entries.Single().PropertyChanged += (_, e) => notified.Add(e.PropertyName);

            RaiseLocalizationChanged(tab);

            Assert.Contains(nameof(FileSystemEntry.TypeText), notified);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 直下でない場所の変更は無視する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-nested");
        var nested = Path.Combine(temp.CreateSubDirectory("sub"), "deep.txt");
        File.WriteAllText(nested, "x");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.ApplyDirectoryChangeBatchAsync(Batch(new DirectoryChange(DirectoryChangeKind.Created, nested)));

            Assert.Equal(["sub"], tab.Entries.Select(e => e.Name));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 内容が変わらない通知は一覧へ何も通知しない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("watch-noop");
        var path = temp.CreateFile("same.txt", 10);
        var tab = await OpenAsync(temp.Root);
        var actions = new List<NotifyCollectionChangedAction>();
        ((INotifyCollectionChanged)tab.Entries).CollectionChanged += (_, e) => actions.Add(e.Action);
        try
        {
            await tab.ApplyDirectoryChangeBatchAsync(Batch(new DirectoryChange(DirectoryChangeKind.Updated, path)));

            Assert.Empty(actions);
        }
        finally { tab.Detach(); }
    }

    // ---- 絞り込みと再帰検索 ----

    [Fact]
    public async Task 検索語は名前の部分一致で一覧を絞り込み空へ戻すと元に戻る()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("filter");
        foreach (var name in new[] { "report.txt", "Report2.txt", "photo.png" }) temp.CreateFile(name);
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SearchText = "REPORT";
            tab.ApplyFilter();
            var filtered = EntryNames(tab);

            tab.SearchText = "";
            tab.ApplyFilter();

            Assert.Equal(
                ("Report2.txt,report.txt", "Report2.txt,photo.png,report.txt"),
                (filtered, EntryNames(tab)));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task ワイルドカードを含む検索語は名前全体と照合して一覧を絞り込む()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("filter-wildcard");
        foreach (var name in new[] { "report.txt", "old report.txt", "photo.png", "report.txt.bak" }) temp.CreateFile(name);
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SearchText = "*.TXT";
            tab.ApplyFilter();
            var byExtension = EntryNames(tab);

            tab.SearchText = "rep*";
            tab.ApplyFilter();
            var byPrefix = EntryNames(tab);

            tab.SearchText = "rep?rt.txt";
            tab.ApplyFilter();

            Assert.Equal(
                ("old report.txt,report.txt", "report.txt,report.txt.bak", "report.txt"),
                (byExtension, byPrefix, EntryNames(tab)));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 再帰検索はサブフォルダーの一致を場所つきで一覧にする()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("search");
        var sub = temp.CreateSubDirectory("sub");
        File.WriteAllText(Path.Combine(sub, "needle.txt"), "x");
        temp.CreateFile("other.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.SearchText = "needle";
            await tab.SearchRecursiveAsync();

            Assert.Equal(
                (true, Path.Combine(sub, "needle.txt") + "|" + sub),
                (tab.IsSearchResults, string.Join(",", tab.Entries.Select(e => e.FullPath + "|" + e.Location))));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task PCでは再帰検索をしない()
    {
        using var storage = new AppStorageScope();
        var tab = await OpenAsync(FileSystemService.ComputerPath);
        try
        {
            tab.SearchText = "a";
            await tab.SearchRecursiveAsync();

            Assert.False(tab.IsSearchResults);
        }
        finally { tab.Detach(); }
    }

    // ---- アドレスバーからの検索 ----

    [Fact]
    public async Task アドレスバーへ入力した語は再帰検索になり解除で元の表記へ戻る()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("addresssearch");
        var sub = temp.CreateSubDirectory("sub");
        File.WriteAllText(Path.Combine(sub, "needle.txt"), "x");
        temp.CreateFile("other.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var original = tab.PathText;
            tab.PathText = "needle";
            await tab.NavigateToPathTextAsync();
            var searching = (tab.IsSearchResults, tab.SearchText, tab.PathText, EntryNames(tab));

            tab.CancelPathEditing();
            var afterCancel = tab.PathText;

            tab.ClearSearch();

            Assert.Equal(
                ((true, "needle", "needle", "needle.txt"), "needle", original, original),
                (searching, afterCancel, tab.PathText, tab.PathText));
            Assert.Equal("", tab.SearchText);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task アドレスバーの編集中は入力が止まると自動で検索し入力欄の文字は変えない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("addressincremental");
        var sub = temp.CreateSubDirectory("sub");
        File.WriteAllText(Path.Combine(sub, "needle.txt"), "x");
        temp.CreateFile("other.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.IsEditingPath = true;
            tab.PathText = "need";
            tab.PathText = "needle";
            await WaitUntilAsync(() => tab.IsSearchResults && EntryNames(tab) == "needle.txt", "入力停止後の自動検索");

            Assert.Equal(("needle", "needle"), (tab.SearchText, tab.PathText));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 編集中でない入力と同名の項目がある語とパスの形の入力は自動検索しない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("addressnoincremental");
        temp.CreateSubDirectory("sub");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.PathText = "needle";
            tab.IsEditingPath = true;
            tab.PathText = "sub";
            tab.PathText = @"missing\child";
            await Task.Delay(TabViewModel.AddressSearchDebounceMs * 3);
            Assert.Equal((false, ""), (tab.IsSearchResults, tab.SearchText));

            tab.PathText = "sub";
            await Task.Delay(TabViewModel.AddressSearchDebounceMs * 3);
            Assert.Equal((false, ""), (tab.IsSearchResults, tab.SearchText));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 入力を空にすると自動検索の結果が解除される()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("addressincrementalclear");
        temp.CreateFile("needle.txt");
        temp.CreateFile("other.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.IsEditingPath = true;
            tab.PathText = "needle";
            await WaitUntilAsync(() => tab.IsSearchResults, "入力停止後の自動検索");

            tab.PathText = "";
            await WaitUntilAsync(() => !tab.IsSearchResults && EntryNames(tab) == "needle.txt,other.txt", "検索結果の解除");

            Assert.Equal("", tab.SearchText);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 同名のフォルダーが実在する語は検索せず移動する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("addressfolder");
        var sub = temp.CreateSubDirectory("sub");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.PathText = "sub";
            await tab.NavigateToPathTextAsync();
            await WaitUntilAsync(() => tab.CurrentPath == sub, "同名のフォルダーへの移動");

            Assert.Equal((false, ""), (tab.IsSearchResults, tab.SearchText));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task パスの形をした存在しない入力は検索にならない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("addressmissing");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.PathText = @"missing\child";
            await tab.NavigateToPathTextAsync();

            Assert.Equal((false, ""), (tab.IsSearchResults, tab.SearchText));
        }
        finally { tab.Detach(); }
    }

    // ---- 名前の変更（CommitRenameAsync） ----

    [Fact]
    public async Task 名前を変更すると新しいパスを返す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rename");
        temp.CreateFile("old.txt", 3);
        var tab = await OpenAsync(temp.Root);
        try
        {
            var renamed = await tab.CommitRenameAsync(tab.Entries.Single(), " new.txt ");

            Assert.Equal(
                (temp.Combine("new.txt"), "new.txt", false),
                (renamed, Listing(temp.Root), File.Exists(temp.Combine("old.txt"))));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 先頭に空白を持つ名前を未編集で確定しても改名しない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rename-space");
        temp.CreateFile(" old.txt", 3);
        var tab = await OpenAsync(temp.Root);
        try
        {
            var renamed = await tab.CommitRenameAsync(tab.Entries.Single(), " old.txt");

            Assert.Equal((null, " old.txt"), (renamed, Listing(temp.Root)));
        }
        finally { tab.Detach(); }
    }

    // 完了時に選択を動かすと、続く削除などが利用者の選び直した項目以外へ向く。
    [Theory]
    [InlineData(null, "new.txt")]
    [InlineData("b.txt", "b.txt")]
    public Task 名前の変更中に選び直した項目は完了しても選ばれたままになる(string? choice, string expected) => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rename-selection");
        temp.CreateFile("a.txt");
        temp.CreateFile("b.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var entry = tab.Entries.Single(e => e.Name == "a.txt");
            SelectOnly(tab, entry);
            var rename = tab.CommitRenameAsync(entry, "new.txt");
            if (choice is not null) SelectOnly(tab, tab.Entries.Single(e => e.Name == choice));
            await rename;

            Assert.Equal(expected, tab.SelectedEntry?.Name);
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public Task 名前の確認中に背景の読み直しが重なっても変更する() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rename-reload");
        temp.CreateFile("old.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var rename = tab.CommitRenameAsync(tab.Entries.Single(), "new.txt");
            tab.ReloadForExternalChange();

            Assert.Equal((temp.Combine("new.txt"), "new.txt"), (await rename, Listing(temp.Root)));
        }
        finally { tab.Detach(); }
    });

    // NUL の完全削除は Shell の UI を出さず、確認を待つ間に選び直せる。空文字は選択を外す操作。
    [Theory]
    [InlineData(null, "b.txt")]
    [InlineData("a.txt", "a.txt")]
    [InlineData("", null)]
    public Task 削除中に選び直した項目は完了しても選ばれたままになる(string? choice, string? expected) => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("delete-selection");
        temp.CreateFile("a.txt");
        temp.CreateFile("b.txt");
        var nul = Path.Combine(temp.Root, "NUL");
        File.WriteAllText(@"\\?\" + nul, "x");
        var tab = await OpenAsync(temp.Root);
        Task<bool> Confirm(string message)
        {
            if (choice is { Length: 0 })
            {
                tab.SetSelection([]);
                tab.SelectedEntry = null;
                tab.NoteUserClearedSelection();
            }
            else if (choice is not null)
            {
                SelectOnly(tab, tab.Entries.Single(e => e.Name == choice));
            }

            return Task.FromResult(true);
        }

        DeleteWorkflow.PermanentDeleteRequested += Confirm;
        try
        {
            SelectOnly(tab, tab.Entries.Single(e => e.Name == "NUL"));
            await tab.DeleteCommand.ExecuteAsync(null);

            Assert.Equal((false, expected), (File.Exists(@"\\?\" + nul), tab.SelectedEntry?.Name));
        }
        finally
        {
            DeleteWorkflow.PermanentDeleteRequested -= Confirm;
            tab.Detach();
        }
    });

    public enum GalleryInterruption { None, PickFirstDuringReload, ExternalReload, ExternalReloadTwice, ExternalReloadAndSort, BackgroundSort, PressAutoSelected, EnterGalleryMidway, MoveFolder }

    // ギャラリーの読み直しは先頭を自動で選ぶので、利用者が選んだ先頭と取り違えない。
    [Theory]
    [InlineData(GalleryInterruption.None, "z.png")]
    [InlineData(GalleryInterruption.PickFirstDuringReload, "a.png")]
    [InlineData(GalleryInterruption.ExternalReload, "z.png")]
    [InlineData(GalleryInterruption.ExternalReloadTwice, "z.png")]
    [InlineData(GalleryInterruption.ExternalReloadAndSort, "z.png")]
    [InlineData(GalleryInterruption.BackgroundSort, "z.png")]
    [InlineData(GalleryInterruption.PressAutoSelected, "a.png")]
    [InlineData(GalleryInterruption.EnterGalleryMidway, "z.png")]
    [InlineData(GalleryInterruption.MoveFolder, "other.png")]
    public Task ギャラリーの削除は利用者の選択だけを残し自動で選ばれた先頭には留まらない(GalleryInterruption interruption, string expected)
        => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("gallery-delete-selection");
        var folder = temp.CreateSubDirectory("main");
        var other = temp.CreateSubDirectory("other");
        foreach (var name in new[] { "a.png", "b.png", "z.png" }) File.WriteAllText(Path.Combine(folder, name), "x");
        File.WriteAllText(Path.Combine(other, "other.png"), "x");
        var nul = @"\\?\" + Path.Combine(folder, "NUL");
        File.WriteAllText(nul, "x");
        var tab = await OpenAsync(folder);
        var picked = false;
        async Task<bool> Confirm(string message)
        {
            if (interruption == GalleryInterruption.MoveFolder)
            {
                await tab.NavigateToAsync(other, record: false);
                tab.EnterGallery();
                SelectOnly(tab, tab.Entries.Single());
            }
            else if (interruption is not (GalleryInterruption.None or GalleryInterruption.PickFirstDuringReload))
            {
                File.Delete(nul);
                await tab.NavigateToAsync(folder, record: false);
                if (interruption == GalleryInterruption.EnterGalleryMidway) tab.EnterGallery();
                Assert.Equal("a.png", tab.SelectedEntry?.Name);
                if (interruption == GalleryInterruption.ExternalReloadTwice)
                {
                    await tab.NavigateToAsync(folder, record: false, forceRefresh: true);
                }
                else if (interruption == GalleryInterruption.ExternalReloadAndSort)
                {
                    // 実際の画面では ListBox が選択を反映する。
                    tab.SetSelection([tab.SelectedEntry!]);
                    tab.SetSort(SortKeys.Name, ascending: false);
                    tab.SetSort(SortKeys.Name, ascending: true);
                }
                else if (interruption == GalleryInterruption.BackgroundSort)
                {
                    // 選択中でないタブには ListBox が無く、選択は SelectedEntry だけに残る。
                    tab.SetSort(SortKeys.Name, ascending: false);
                    tab.SetSort(SortKeys.Name, ascending: true);
                }
                else if (interruption == GalleryInterruption.PressAutoSelected)
                {
                    tab.NoteUserPicked(tab.SelectedEntry!);
                }
            }

            return true;
        }

        void PickDuringReload(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // CanCreateNew は読み込みの開始時に通知される。
            if (interruption != GalleryInterruption.PickFirstDuringReload || picked
                || e.PropertyName != nameof(TabViewModel.CanCreateNew) || File.Exists(nul)) return;
            picked = true;
            SelectOnly(tab, tab.Entries.Single(entry => entry.Name == "a.png"));
        }

        DeleteWorkflow.PermanentDeleteRequested += Confirm;
        tab.PropertyChanged += PickDuringReload;
        try
        {
            if (interruption != GalleryInterruption.EnterGalleryMidway) tab.EnterGallery();
            SelectOnly(tab, tab.Entries.Single(e => e.Name == "NUL"));
            await tab.DeleteCommand.ExecuteAsync(null);

            Assert.Equal(expected, tab.SelectedEntry?.Name);
        }
        finally
        {
            DeleteWorkflow.PermanentDeleteRequested -= Confirm;
            if (File.Exists(nul)) File.Delete(nul);
            tab.Detach();
        }
    });

    private static void SelectOnly(TabViewModel tab, FileSystemEntry entry)
    {
        tab.SetSelection([entry]);
        tab.SelectedEntry = entry;
    }

    [Fact]
    public async Task 大文字小文字だけの変更は新しい表記の名前になる()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rename-case");
        temp.CreateFile("memo.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var renamed = await tab.CommitRenameAsync(tab.Entries.Single(), "MEMO.txt");

            Assert.Equal(
                (temp.Combine("MEMO.txt"), "MEMO.txt"),
                (renamed, Listing(temp.Root)));
        }
        finally { tab.Detach(); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("old.txt")]
    [InlineData("bad:name.txt")]
    [InlineData("a|b.txt")]
    public async Task 空と同名と使えない文字の名前は変更しない(string newName)
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rename-invalid");
        temp.CreateFile("old.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var renamed = await tab.CommitRenameAsync(tab.Entries.Single(), newName);

            Assert.Equal((null, "old.txt"),
                (renamed, Listing(temp.Root)));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 既存の名前への変更は拒否し両方を残す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rename-exists");
        temp.CreateFile("a.txt");
        temp.CreateFile("b.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var renamed = await tab.CommitRenameAsync(tab.Entries.Single(e => e.Name == "a.txt"), "b.txt");

            Assert.Equal((null, "a.txt,b.txt"),
                (renamed, Listing(temp.Root)));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 元の項目が消えていれば変更に失敗してnullを返す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rename-source-gone");
        var path = temp.CreateFile("old.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var entry = tab.Entries.Single();
            File.Delete(path);

            var renamed = await tab.CommitRenameAsync(entry, "new.txt");

            Assert.Equal((null, false), (renamed, File.Exists(temp.Combine("new.txt"))));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 同じ項目を続けて変更すると2回目は失敗し1回目の結果を壊さない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rename-twice");
        temp.CreateFile("old.txt");
        var tab = await OpenAsync(temp.Root);
        try
        {
            var entry = tab.Entries.Single();
            await tab.CommitRenameAsync(entry, "first.txt");

            var second = await tab.CommitRenameAsync(entry, "second.txt");

            Assert.Equal((null, "first.txt"),
                (second, Listing(temp.Root)));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 破棄後の名前の変更は何もしない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rename-detached");
        temp.CreateFile("old.txt");
        var tab = await OpenAsync(temp.Root);
        var entry = tab.Entries.Single();
        tab.Detach();

        var renamed = await tab.CommitRenameAsync(entry, "new.txt");

        Assert.Equal((null, "old.txt"),
            (renamed, Listing(temp.Root)));
    }

    // ---- 新規フォルダー（CreateNewFolder） ----

    [Fact]
    public async Task 新規フォルダーを作ると選択して名前入力を依頼する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("new-folder");
        var tab = await OpenAsync(temp.Root);
        var requested = new TaskCompletionSource<FileSystemEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.RenameRequested += (_, entry) => requested.TrySetResult(entry);
        try
        {
            tab.CreateNewFolder();
            var entry = await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));

            var expected = Path.Combine(temp.Root, LocalizationService.Text("Text.New.FolderName"));
            Assert.Equal((expected, true, expected), (entry.FullPath, Directory.Exists(expected), tab.SelectedEntry?.FullPath));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 新規フォルダーを続けて作ると別名で重ならずに作る()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("new-folder-twice");
        var tab = await OpenAsync(temp.Root);
        var count = 0;
        tab.RenameRequested += (_, _) => Interlocked.Increment(ref count);
        try
        {
            tab.CreateNewFolder();
            tab.CreateNewFolder();
            await WaitUntilAsync(() => Volatile.Read(ref count) == 2, "2 件の新規フォルダー");

            Assert.Equal(2, Directory.GetDirectories(temp.Root).Length);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task PCでは新規フォルダーを作れない()
    {
        using var storage = new AppStorageScope();
        var tab = await OpenAsync(FileSystemService.ComputerPath);
        try
        {
            tab.CreateNewFolder();

            Assert.False(tab.CanCreateNew);
        }
        finally { tab.Detach(); }
    }

    // ---- 新規ファイル（CreateNewFile） ----

    private static NewFileChoice TextChoice { get; } =
        new("テキスト ドキュメント", ".txt", "Text.New.TextDocumentName", NewFileContent.Empty, false, null);

    [Fact]
    public async Task 利用者項目の新規ファイルは新しい表示名の名前で空のファイルを作り重複には番号を付ける()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("new-file-user");
        temp.CreateFile("新規 設定ファイル.cfg", 5);
        var tab = await OpenAsync(temp.Root);
        var requested = new TaskCompletionSource<FileSystemEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.RenameRequested += (_, entry) => requested.TrySetResult(entry);
        try
        {
            tab.CreateNewFile(new NewFileChoice("設定ファイル", ".cfg", null, NewFileContent.Empty, false, null));
            var entry = await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));

            var expected = temp.Combine("新規 設定ファイル (2).cfg");
            Assert.Equal((expected, 0L, 5L), (entry.FullPath, new FileInfo(expected).Length, new FileInfo(temp.Combine("新規 設定ファイル.cfg")).Length));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task Windowsの項目のバイト列とテンプレートは中身ごと作る()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("new-file-content");
        var template = temp.CreateFile("template.dat", 0);
        await File.WriteAllBytesAsync(template, [9, 8, 7, 6]);
        var tab = await OpenAsync(temp.Root);
        var requested = new List<FileSystemEntry>();
        tab.RenameRequested += (_, entry) => requested.Add(entry);
        try
        {
            tab.CreateNewFile(new NewFileChoice("Data 型", ".dta", null, NewFileContent.FromBytes([1, 2, 3]), true, null));
            await WaitUntilAsync(() => requested.Count == 1, "1 件目の名前入力依頼");
            tab.CreateNewFile(new NewFileChoice("テンプレート型", ".tpl", null, NewFileContent.FromTemplate(template), true, null));
            await WaitUntilAsync(() => requested.Count == 2, "2 件目の名前入力依頼");

            Assert.Equal(
                ("010203", "09080706"),
                (Convert.ToHexString(await File.ReadAllBytesAsync(temp.Combine("新規 Data 型.dta"))),
                    Convert.ToHexString(await File.ReadAllBytesAsync(temp.Combine("新規 テンプレート型.tpl")))));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task テンプレートが無ければ何も作らず作成失敗を表示する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("new-file-missing-template");
        var tab = await OpenAsync(temp.Root);
        try
        {
            tab.CreateNewFile(new NewFileChoice("テンプレート型", ".tpl", null, NewFileContent.FromTemplate(temp.Combine("gone.tpl")), true, null));
            await WaitUntilAsync(() => tab.StatusText.StartsWith("作成できませんでした", StringComparison.Ordinal), "作成失敗の表示");

            Assert.Empty(Directory.GetFileSystemEntries(temp.Root));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 空でないテンプレートのファイルは名前入力をキャンセルしても残す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("new-file-template-cancel");
        var template = temp.CreateFile("template.dat", 0);
        await File.WriteAllBytesAsync(template, [1, 2, 3]);
        var tab = await OpenAsync(temp.Root);
        var requested = new TaskCompletionSource<FileSystemEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.RenameRequested += (_, entry) => requested.TrySetResult(entry);
        try
        {
            tab.CreateNewFile(new NewFileChoice("テンプレート型", ".tpl", null, NewFileContent.FromTemplate(template), true, null));
            var entry = await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await tab.CancelPendingNewItemAsync(entry);

            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(entry.FullPath));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 新規ファイルを作ると空のテキストを選択して名前入力を依頼する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("new-file");
        var tab = await OpenAsync(temp.Root);
        var requested = new TaskCompletionSource<FileSystemEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.RenameRequested += (_, entry) => requested.TrySetResult(entry);
        try
        {
            tab.CreateNewFile(TextChoice);
            var entry = await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));

            var expected = Path.Combine(temp.Root, LocalizationService.Text("Text.New.TextDocumentName") + ".txt");
            Assert.Equal((expected, true, 0L, expected),
                (entry.FullPath, File.Exists(expected), new FileInfo(expected).Length, tab.SelectedEntry?.FullPath));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 新規ファイルの名前入力をキャンセルすると空のファイルを消す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("new-file-cancel");
        var tab = await OpenAsync(temp.Root);
        var requested = new TaskCompletionSource<FileSystemEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.RenameRequested += (_, entry) => requested.TrySetResult(entry);
        try
        {
            tab.CreateNewFile(TextChoice);
            var entry = await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await tab.CancelPendingNewItemAsync(entry);

            Assert.False(File.Exists(entry.FullPath));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 名前入力中に書き込まれた新規ファイルはキャンセルしても残す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("new-file-written");
        var tab = await OpenAsync(temp.Root);
        var requested = new TaskCompletionSource<FileSystemEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.RenameRequested += (_, entry) => requested.TrySetResult(entry);
        try
        {
            tab.CreateNewFile(TextChoice);
            var entry = await requested.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await File.WriteAllTextAsync(entry.FullPath, "keep");
            await tab.CancelPendingNewItemAsync(entry);

            Assert.Equal("keep", await File.ReadAllTextAsync(entry.FullPath));
        }
        finally { tab.Detach(); }
    }

    // ---- ドロップ（DropFilesAsync / DropShortcutsAsync） ----

    [Fact]
    public async Task コピーのドロップは元を残して移動先へ複製する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("drop-copy");
        var source = temp.CreateFile("a.txt", 4);
        var dest = temp.CreateSubDirectory("dest");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.DropFilesAsync([source], dest, move: false);

            Assert.Equal((true, true), (File.Exists(source), File.Exists(Path.Combine(dest, "a.txt"))));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task ドロップの結果は読み直しの件数で上書きされない() => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("drop-status");
        var folder = temp.CreateSubDirectory("folder");
        var tab = await OpenAsync(folder);
        try
        {
            await tab.DropFilesAsync([temp.CreateFile("a.txt", 4)], folder, move: false);
            var status = tab.StatusText;
            await WaitUntilAsync(() => EntryNames(tab) == "a.txt", "コピーした項目の反映");

            Assert.Equal((status, 1), (tab.StatusText, tab.Entries.Count));
        }
        finally { tab.Detach(); }
    });

    [Fact]
    public async Task 移動のドロップは元を消して移動先へ移す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("drop-move");
        var source = temp.CreateFile("a.txt", 4);
        var dest = temp.CreateSubDirectory("dest");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.DropFilesAsync([source], dest, move: true);

            Assert.Equal((false, true), (File.Exists(source), File.Exists(Path.Combine(dest, "a.txt"))));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 同じフォルダーへの移動のドロップは何もしない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("drop-same");
        var source = temp.CreateFile("a.txt", 4);
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.DropFilesAsync([source], temp.Root, move: true);

            Assert.Equal("a.txt", Listing(temp.Root));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 元が無いドロップは失敗して移動先を変えない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("drop-missing");
        var dest = temp.CreateSubDirectory("dest");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.DropFilesAsync([temp.Combine("missing.txt")], dest, move: false);

            Assert.Empty(Directory.GetFileSystemEntries(dest));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 同じ移動のドロップを続けても2回目は何も壊さない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("drop-twice");
        var source = temp.CreateFile("a.txt", 4);
        var dest = temp.CreateSubDirectory("dest");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.DropFilesAsync([source], dest, move: true);
            await tab.DropFilesAsync([source], dest, move: true);

            Assert.Equal("a.txt", Listing(dest));
        }
        finally { tab.Detach(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 元か移動先が空のドロップは何もしない(bool emptyFiles)
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("drop-empty");
        var source = temp.CreateFile("a.txt", 4);
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.DropFilesAsync(emptyFiles ? [] : [source], emptyFiles ? temp.Root : "", move: true);

            Assert.Equal("a.txt", Listing(temp.Root));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task ショートカットのドロップは移動先へlnkを作る()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("drop-shortcut");
        var source = temp.CreateFile("a.txt", 4);
        var dest = temp.CreateSubDirectory("dest");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.DropShortcutsAsync([source], dest);

            Assert.Single(Directory.GetFiles(dest, "*.lnk"));
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 元が空のショートカットのドロップは何も作らない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("drop-shortcut-empty");
        var dest = temp.CreateSubDirectory("dest");
        var tab = await OpenAsync(temp.Root);
        try
        {
            await tab.DropShortcutsAsync([], dest);

            Assert.Empty(Directory.GetFileSystemEntries(dest));
        }
        finally { tab.Detach(); }
    }
}
