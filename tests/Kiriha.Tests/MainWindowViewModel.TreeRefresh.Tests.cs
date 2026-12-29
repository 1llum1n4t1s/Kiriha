using System.Collections.Concurrent;
using System.Reflection;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>ツリーの更新の重なり・更新中の操作・仮の行の言語と、列幅の既定への反映。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class MainWindowViewModelTreeRefreshTests : IDisposable
{
    private static readonly FieldInfo LoadTaskField =
        typeof(FolderTreeNode).GetField("_loadTask", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly Func<Action, Task> _runOnUi = FolderTreeNode.RunOnUi;
    private readonly ConcurrentQueue<Action> _pending = new();
    private int _applied;

    /// <summary>列挙結果の反映を止め、<see cref="ApplyNextAsync"/> で 1 件ずつ進める。</summary>
    public MainWindowViewModelTreeRefreshTests()
        => FolderTreeNode.RunOnUi = action =>
        {
            var done = new TaskCompletionSource();
            _pending.Enqueue(() =>
            {
                action();
                _applied++;
                done.SetResult();
            });
            return done.Task;
        };

    public void Dispose() => FolderTreeNode.RunOnUi = _runOnUi;

    private async Task ApplyNextAsync()
    {
        await TestWait.WaitUntilAsync(() => !_pending.IsEmpty, "列挙結果の反映待ち");
        Assert.True(_pending.TryDequeue(out var apply));
        apply();
    }

    private async Task ApplyUntilAsync(Task completion)
    {
        await TestWait.WaitUntilAsync(
            () =>
            {
                while (_pending.TryDequeue(out var apply)) apply();
                return completion.IsCompleted;
            },
            "ツリーの更新の完了");
        await completion;
    }

    private static FolderTreeNode LoadedNode(string path, params FolderTreeNode[] children)
    {
        var node = new FolderTreeNode { Name = Path.GetFileName(path), Path = path, Icon = "📁" };
        node.Children.AddRange(children);
        LoadTaskField.SetValue(node, Task.CompletedTask);
        return node;
    }

    private static FolderTreeNode Child(FolderTreeNode parent, string name)
        => parent.Children.Single(child => child.Name == name);

    [Fact]
    public async Task 重なった更新は1本にまとめて1回だけやり直し全員がその完了を待つ()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var aPath = host.Temp.CreateSubDirectory("a");
        var b = LoadedNode(host.Temp.CreateSubDirectory(Path.Combine("a", "b")));
        var a = LoadedNode(aPath, b);
        var root = LoadedNode(host.Temp.Root, a);
        a.IsExpanded = true;
        root.IsExpanded = true;
        vm.SidebarTreeRoots.Add(root);

        var first = vm.RefreshSidebarTreeAsync();
        var second = vm.RefreshSidebarTreeAsync();
        var third = vm.RefreshSidebarTreeAsync();
        // 1 回目の反映（root・a・b）
        for (var i = 0; i < 3; i++) await ApplyNextAsync();

        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);
        await ApplyUntilAsync(Task.WhenAll(first, second, third));

        Assert.Equal(6, _applied);
        var freshA = Child(root, "a");
        Assert.True(freshA.IsExpanded);
        Assert.Equal("b", Assert.Single(freshA.Children).Name);
    }

    [Fact]
    public async Task 更新中に開いたノードは開いたままにし畳んだノードは開き直さない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var a = LoadedNode(host.Temp.CreateSubDirectory("a"));
        var c = new FolderTreeNode { Name = "c", Path = host.Temp.CreateSubDirectory("c"), Icon = "" };
        var d = LoadedNode(host.Temp.CreateSubDirectory("d"));
        a.IsExpanded = true;
        d.IsExpanded = true;
        var root = LoadedNode(host.Temp.Root, a, c, d);
        vm.SidebarTreeRoots.Add(root);

        var refresh = vm.RefreshSidebarTreeAsync();
        // root だけを反映し、a の列挙を待っている間に利用者が操作する
        await ApplyNextAsync();
        await TestWait.WaitUntilAsync(() => Child(root, "a").IsExpanded, "a の展開");
        Child(root, "c").IsExpanded = true;
        Child(root, "d").IsExpanded = true;
        Child(root, "d").IsExpanded = false;
        await ApplyUntilAsync(refresh);

        Assert.True(Child(root, "a").IsExpanded);
        Assert.True(Child(root, "c").IsExpanded);
        Assert.False(Child(root, "d").IsExpanded);
    }

    [Fact]
    public void 展開を始めるときの仮の行は現在の言語になる()
    {
        using var temp = new TempDirectory("tree-loading");
        var resolver = LocalizationService.ResolverOverride;
        try
        {
            LocalizationService.ResolverOverride = key => "old " + key;
            var node = new FolderTreeNode { Name = "n", Path = temp.Root, Icon = "" };
            node.AddPlaceholder();
            LocalizationService.ResolverOverride = key => "new " + key;

            node.IsExpanded = true;

            Assert.Equal("new Text.Tree.Loading", Assert.Single(node.Children).Name);
        }
        finally { LocalizationService.ResolverOverride = resolver; }
    }

    [Fact]
    public async Task 新規項目の確定は前後の空白を除いた名前で既存を判定する()
    {
        using var host = new MainWindowViewModelHost();
        var input = await BeginInputAsync(host);
        host.Temp.CreateSubDirectory("exists");
        input.EditText = "  exists  ";

        Assert.False(await CommitAsync(host));
        Assert.Equal(LocalizationService.Text("Text.Tree.NewItemExists", "exists"), input.ValidationError);
    }

    [Fact]
    public async Task 新規項目の存在確認が認証を拒否されたら1回で止めて作成しない()
    {
        using var host = new MainWindowViewModelHost();
        var input = await BeginInputAsync(host);
        input.EditText = "new.txt";
        var target = host.Temp.Combine("new.txt");
        var read = NetworkAuthenticationError.ReadAttributes;
        var probes = 0;
        try
        {
            NetworkAuthenticationError.ReadAttributes = path =>
            {
                if (path != target) return read(path);
                probes++;
                // ERROR_LOGON_FAILURE
                throw new IOException("denied", unchecked((int)0x8007052E));
            };

            Assert.False(await CommitAsync(host));
        }
        finally { NetworkAuthenticationError.ReadAttributes = read; }

        Assert.Equal(1, probes);
        Assert.Equal(LocalizationService.Text("Text.Tree.CreateFailed", "denied"), input.ValidationError);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task 新規項目を作成しても開いていた兄弟は畳まれない()
    {
        using var host = new MainWindowViewModelHost();
        var input = await BeginInputAsync(host);
        var root = host.ViewModel.SidebarTreeRoots[0];
        var sibling = LoadedNode(host.Temp.CreateSubDirectory("sibling"));
        root.Children.Add(sibling);
        sibling.IsExpanded = true;
        input.EditText = "new.txt";

        Assert.True(await CommitAsync(host));

        Assert.True(File.Exists(host.Temp.Combine("new.txt")));
        Assert.NotSame(sibling, Child(root, "sibling"));
        Assert.True(Child(root, "sibling").IsExpanded);
    }

    /// <summary>作成まで進むと列挙の反映を待つので、反映を進めながら期限つきで待つ。</summary>
    private async Task<bool> CommitAsync(MainWindowViewModelHost host)
    {
        var commit = host.ViewModel.CommitNewTreeItemAsync();
        await ApplyUntilAsync(commit);
        return await commit;
    }

    private static async Task<NewTreeItemNode> BeginInputAsync(MainWindowViewModelHost host)
    {
        var vm = host.ViewModel;
        var root = LoadedNode(host.Temp.Root);
        vm.SidebarTreeRoots.Add(root);
        vm.SidebarTreeSyncActive = false;
        vm.SidebarMode = SidebarMode.Tree;
        await vm.BeginNewTreeItemAsync(isFile: true, root).WaitAsync(TimeSpan.FromSeconds(10));
        return Assert.IsType<NewTreeItemNode>(root.Children[0]);
    }

    [Fact]
    public void フォルダーに覚えた列幅の適用は全体の既定を変えない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var name = vm.Settings.ColNameWidth;
        var size = vm.Settings.ColSizeWidth;
        var tab = vm.Tabs[0];

        tab.ApplyFolderViewSettings(new FolderViewSettings
        {
            Path = tab.CurrentPath,
            ColumnWidths = new Dictionary<string, double> { [SortKeys.Name] = name + 40, [SortKeys.Size] = size + 40 },
        });

        Assert.Equal(name, vm.Settings.ColNameWidth);
        Assert.Equal(size, vm.Settings.ColSizeWidth);

        // 利用者が変えた列だけを既定へ写す
        tab.ColSizeWidth = size + 60;

        Assert.Equal(size + 60, vm.Settings.ColSizeWidth);
        Assert.Equal(name, vm.Settings.ColNameWidth);
    }
}

/// <summary>元に戻す・やり直しでの改名への追従。履歴は全体で 1 つなので直列にする。</summary>
[Collection(FileHistoryCollection.Name)]
public sealed class MainWindowViewModelRenameHistoryTests
{
    [Fact]
    public Task お気に入りは改名を元に戻してもやり直しても追従する() => UiThread.Instance.Run(async () =>
    {
        FileUndoService.ClearForTests();
        using var host = new MainWindowViewModelHost((settings, temp) =>
            settings.Bookmarks = [new BookmarkNode { Path = temp.CreateSubDirectory("old") }]);
        var vm = host.ViewModel;
        var tab = vm.Tabs[0];
        var oldPath = host.Temp.Combine("old");
        var newPath = host.Temp.Combine("new");
        try
        {
            await tab.NavigateToAsync(host.Temp.Root).WaitAsync(TimeSpan.FromSeconds(10));
            var entry = tab.Entries.Single(e => e.Name == "old");
            Assert.Equal(newPath, await tab.CommitRenameAsync(entry, "new").WaitAsync(TimeSpan.FromSeconds(10)));
            vm.FollowRename(oldPath, newPath);

            await tab.UndoLastOperationAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(oldPath, Assert.Single(host.LoadSaved().Bookmarks).Path);

            await tab.RedoLastOperationAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(newPath, Assert.Single(host.LoadSaved().Bookmarks).Path);
        }
        finally { FileUndoService.ClearForTests(); }
    });

    [Fact]
    public Task 大文字小文字だけの改名を戻すと開いているタブの表記も戻る() => UiThread.Instance.Run(async () =>
    {
        FileUndoService.ClearForTests();
        using var host = new MainWindowViewModelHost();
        var tab = host.ViewModel.Tabs[0];
        var oldPath = host.Temp.CreateSubDirectory("foo");
        var newPath = host.Temp.Combine("FOO");
        try
        {
            await tab.NavigateToAsync(host.Temp.Root).WaitAsync(TimeSpan.FromSeconds(10));
            var entry = tab.Entries.Single(e => e.Name == "foo");
            Assert.Equal(newPath, await tab.CommitRenameAsync(entry, "FOO").WaitAsync(TimeSpan.FromSeconds(10)));
            await tab.NavigateToAsync(newPath).WaitAsync(TimeSpan.FromSeconds(10));

            await tab.UndoLastOperationAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await TestWait.WaitUntilAsync(() => tab.CurrentPath == oldPath, "元の表記");

            await tab.RedoLastOperationAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await TestWait.WaitUntilAsync(() => tab.CurrentPath == newPath, "やり直した表記");
        }
        finally { FileUndoService.ClearForTests(); }
    });

    [Fact]
    public Task 大文字小文字だけの改名への追従は検索とアドレス入力を打ち消さない() => UiThread.Instance.Run(async () =>
    {
        using var host = new MainWindowViewModelHost();
        var tab = host.ViewModel.Tabs[0];
        var oldPath = host.Temp.CreateSubDirectory("foo");
        var newPath = host.Temp.Combine("FOO");
        await tab.NavigateToAsync(oldPath).WaitAsync(TimeSpan.FromSeconds(10));
        tab.SearchText = "語";

        host.ViewModel.FollowRename(oldPath, newPath);

        Assert.Equal((newPath, "語", "FOO"), (tab.CurrentPath, tab.SearchText, tab.Title));
        Assert.Equal(newPath, tab.PathText);

        tab.SearchText = "";
        tab.IsEditingPath = true;
        tab.PathText = "入力中";
        host.ViewModel.FollowRename(newPath, oldPath);

        Assert.Equal((oldPath, "入力中", true), (tab.CurrentPath, tab.PathText, tab.IsEditingPath));

        // 同じフォルダーの読み直しの途中で追従しても、古い表記へ戻らない。
        var reload = tab.ReloadAfterOperationAsync();
        host.ViewModel.FollowRename(oldPath, newPath);
        await reload.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((newPath, "FOO", "入力中"), (tab.CurrentPath, tab.Title, tab.PathText));

        // 検索中の明示更新の途中でも同じ。
        tab.IsEditingPath = false;
        tab.SearchText = "語";
        var refresh = tab.NavigateToAsync(newPath, record: false, forceRefresh: true);
        host.ViewModel.FollowRename(newPath, oldPath);
        await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((oldPath, "foo"), (tab.CurrentPath, tab.Title));
        host.ViewModel.FollowRename(oldPath, newPath);
        await TestWait.WaitUntilAsync(() => tab.CurrentPath == newPath, "明示更新での追従");

        // 別のフォルダーを開いている途中なら、その移動を続ける。
        var other = host.Temp.CreateSubDirectory("other");
        var moving = tab.NavigateToAsync(other);
        host.ViewModel.FollowRename(newPath, oldPath);
        await moving.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(other, tab.CurrentPath);
    });

    [Fact]
    public Task 大文字小文字だけの改名は検索結果のパスにも反映する() => UiThread.Instance.Run(async () =>
    {
        using var host = new MainWindowViewModelHost();
        var tab = host.ViewModel.Tabs[0];
        var oldPath = host.Temp.CreateSubDirectory("foo");
        File.WriteAllText(Path.Combine(host.Temp.CreateSubDirectory(@"foo\sub"), "word.txt"), "x");
        var newPath = host.Temp.Combine("FOO");
        await tab.NavigateToAsync(oldPath).WaitAsync(TimeSpan.FromSeconds(10));
        tab.SearchText = "word";
        await tab.SearchRecursiveAsync().WaitAsync(TimeSpan.FromSeconds(10));

        host.ViewModel.FollowRename(oldPath, newPath);

        var row = Assert.Single(tab.Entries);
        Assert.Equal((Path.Combine(newPath, "sub", "word.txt"), Path.Combine(newPath, "sub")), (row.FullPath, row.Location));

        // 探している途中で追従しても、あとから届く行が古い表記にならない。
        var searching = tab.SearchRecursiveAsync();
        host.ViewModel.FollowRename(newPath, oldPath);
        await searching.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Path.Combine(oldPath, "sub", "word.txt"), Assert.Single(tab.Entries).FullPath);

        // 検索中の明示更新の途中で追従しても、読み直した行が古い表記にならない。
        var refresh = tab.NavigateToAsync(oldPath, record: false, forceRefresh: true);
        host.ViewModel.FollowRename(oldPath, newPath);
        await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Path.Combine(newPath, "sub"), Assert.Single(tab.Entries).FullPath);
    });

    [Fact]
    public Task 元に戻す途中でタブを閉じてもお気に入りは追従する() => UiThread.Instance.Run(async () =>
    {
        FileUndoService.ClearForTests();
        using var host = new MainWindowViewModelHost((settings, temp) =>
            settings.Bookmarks = [new BookmarkNode { Path = temp.Combine("new") }]);
        var vm = host.ViewModel;
        var tab = vm.Tabs[0];
        var oldPath = host.Temp.Combine("old");
        var newPath = host.Temp.CreateSubDirectory("new");
        FileUndoService.RecordCompletedTransfers([new FileOperationTransfer(oldPath, newPath)], move: true);
        try
        {
            var undo = tab.UndoLastOperationAsync();
            vm.CloseTabCommand.Execute(tab);
            await undo.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.DoesNotContain(tab, vm.Tabs);
            Assert.Equal(oldPath, Assert.Single(vm.Settings.Bookmarks).Path);
        }
        finally { FileUndoService.ClearForTests(); }
    });
}
