using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>認証を拒否する共有、待ち時間中の操作、読めなかった設定で、利用者のデータと操作が保たれること。</summary>
[Collection(NetworkAuthenticationCollection.Name)]
public sealed class MainWindowViewModelRecoveryTests : IDisposable
{
    private readonly Func<Action, Task> _runOnUi = FolderTreeNode.RunOnUi;

    public MainWindowViewModelRecoveryTests()
        => FolderTreeNode.RunOnUi = action =>
        {
            action();
            return Task.CompletedTask;
        };

    public void Dispose() => FolderTreeNode.RunOnUi = _runOnUi;

    private static readonly FieldInfo LoadTaskField =
        typeof(FolderTreeNode).GetField("_loadTask", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static FolderTreeNode Node(string path, Task? loading = null, params FolderTreeNode[] children)
    {
        var node = new FolderTreeNode { Name = Path.GetFileName(path), Path = path, Icon = "📁" };
        node.Children.AddRange(children);
        LoadTaskField.SetValue(node, loading ?? Task.CompletedTask);
        return node;
    }

    private static void EnterTreeMode(MainWindowViewModel vm)
    {
        vm.SidebarTreeSyncActive = false;
        vm.SidebarMode = SidebarMode.Tree;
    }

    [Fact]
    public async Task 拒否する共有のお気に入りは一度だけ試し分かっていた種別を保つ()
    {
        using var share = new DeniedShare();
        using var host = new MainWindowViewModelHost((settings, _) => settings.IconSet = nameof(FileIconSet.Original));
        var vm = host.ViewModel;
        List<BookmarkNode> nodes =
        [
            new() { Name = "a", Path = share.Root + @"\a.txt", IsDirectoryTarget = false },
            new() { Name = "b", Path = share.Root + @"\b" },
            new() { Name = "c", Path = share.Root + @"\c" },
        ];
        vm.Settings.Bookmarks = nodes;

        await vm.RefreshBookmarkIconsAsync();

        Assert.Equal(1, share.Attempts);
        Assert.Equal([false, true, true], nodes.Select(n => n.IsDirectoryTarget));
    }

    [Fact]
    public void 拒否する共有へ落としたパスは一度だけ試す()
    {
        using var share = new DeniedShare();

        var folders = MainWindowViewModel.FilterExistingFolderPaths([share.Root + @"\a", share.Root + @"\b"]);

        Assert.Empty(folders);
        Assert.Equal(1, share.Attempts);
    }

    [Fact]
    public async Task 拒否する共有のツリーは展開済みノードが複数でも一度だけ試す()
    {
        using var share = new DeniedShare();
        using var host = new MainWindowViewModelHost();
        var nodes = new[] { Node(share.Root + @"\a"), Node(share.Root + @"\b"), Node(share.Root + @"\c") };

        foreach (var node in nodes)
        {
            await node.ReloadChildrenAsync();
        }

        Assert.Equal(1, share.Attempts);
    }

    [Fact]
    public void 拒否する共有のツリーのShellアイコンは引く前に試して引かない()
    {
        using var share = new DeniedShare();

        var images = new[] { "a", "b" }.Select(name => MainWindowViewModel.ResolveTreeIconImage(
            Node(share.Root + @"\" + name), FileIconSet.Windows, preferLight: false, [])).ToArray();

        Assert.All(images, Assert.Null);
        Assert.Equal(1, share.Attempts);
    }

    [Fact]
    public async Task 拒否する共有の入力中の存在確認は打鍵を重ねても一度だけ試す()
    {
        using var share = new DeniedShare();
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var folder = Node(share.Root + @"\a");
        vm.SidebarTreeRoots.Add(Node(host.Temp.Root, null, folder));
        EnterTreeMode(vm);
        await vm.BeginNewTreeItemAsync(isFile: false, folder);
        var input = Assert.IsType<NewTreeItemNode>(folder.Children[0]);

        input.EditText = "x";
        for (var i = 0; i < 100 && share.Attempts == 0; i++) await Task.Delay(50);
        input.EditText = "xy";
        await Task.Delay(500);
        input.EditText = "xyz";
        await Task.Delay(500);

        Assert.Equal(1, share.Attempts);
    }

    [Fact]
    public async Task 確定の存在確認を待つ間に取り消すと作成しない()
    {
        using var share = new DeniedShare();
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var folder = Node(share.Root + @"\a");
        vm.SidebarTreeRoots.Add(Node(host.Temp.Root, null, folder));
        EnterTreeMode(vm);
        await vm.BeginNewTreeItemAsync(isFile: false, folder);
        var input = Assert.IsType<NewTreeItemNode>(folder.Children[0]);
        using var release = new ManualResetEventSlim();
        var deny = NetworkAuthenticationError.ReadAttributes;
        NetworkAuthenticationError.ReadAttributes = path =>
        {
            if (!path.StartsWith(share.Root, StringComparison.OrdinalIgnoreCase)) return deny(path);
            release.Wait(TimeSpan.FromSeconds(10));
            return FileAttributes.Directory;
        };
        input.EditText = "new";

        var commit = vm.CommitNewTreeItemAsync();
        var again = await vm.CommitNewTreeItemAsync();
        vm.CancelNewTreeItem();
        release.Set();

        Assert.True(again);
        Assert.True(await commit);
        Assert.Empty(folder.Children);
    }

    [Fact]
    public async Task 確定を待つ入力を取り消した後の別の入力の確定は無視しない()
    {
        using var share = new DeniedShare();
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var folder = Node(share.Root + @"\a");
        var local = Node(host.Temp.Root, null, folder);
        vm.SidebarTreeRoots.Add(local);
        EnterTreeMode(vm);
        await vm.BeginNewTreeItemAsync(isFile: false, folder);
        var input = Assert.IsType<NewTreeItemNode>(folder.Children[0]);
        using var release = new ManualResetEventSlim();
        var deny = NetworkAuthenticationError.ReadAttributes;
        NetworkAuthenticationError.ReadAttributes = path =>
        {
            if (!path.StartsWith(share.Root, StringComparison.OrdinalIgnoreCase)) return deny(path);
            release.Wait(TimeSpan.FromSeconds(10));
            return FileAttributes.Directory;
        };
        input.EditText = "new";
        var commit = vm.CommitNewTreeItemAsync();
        vm.CancelNewTreeItem();

        await vm.BeginNewTreeItemAsync(isFile: false, local);
        var second = Assert.Single(local.Children.OfType<NewTreeItemNode>());
        second.EditText = "second";
        await vm.CommitNewTreeItemAsync();

        Assert.True(Directory.Exists(host.Temp.Combine("second")));
        release.Set();
        await commit;
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void 自動確認中の手動の要求は何も見せずに終わったときだけ実行する(bool shown, bool runs)
    {
        var gate = new UpdateCheckGate();
        var ran = 0;
        Assert.True(gate.TryBegin(manually: false, () => { }));
        Assert.False(gate.TryBegin(manually: true, () => ran++));

        gate.Complete(shown)?.Invoke();

        Assert.Equal(runs ? 1 : 0, ran);
        Assert.True(gate.TryBegin(manually: true, () => { }));
        Assert.False(gate.TryBegin(manually: true, () => ran++));
        Assert.Null(gate.Complete(shownToUser: false));
    }

    [Fact]
    public void お気に入りの開閉は作り直しても残り設定には書かない()
    {
        using var host = new MainWindowViewModelHost((settings, _) =>
            settings.Bookmarks = [new BookmarkNode { Name = "g", Children = [] }]);
        var vm = host.ViewModel;
        vm.BookmarkItems[0].IsExpanded = true;

        vm.SaveBookmarks();

        Assert.True(vm.BookmarkItems[0].IsExpanded);
        var json = File.ReadAllText(Path.Combine(AppStoragePaths.Directory, "settings.json"));
        Assert.DoesNotContain("IsExpanded", json);
    }

    [Fact]
    public async Task 列挙を待つ間のクリックは同期扱いにせず完了しても選択を戻さない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var slow = new TaskCompletionSource();
        var target = Node(host.Temp.CreateSubDirectory("target"));
        var other = Node(host.Temp.CreateSubDirectory("other"));
        var root = Node(host.Temp.Root, slow.Task, target, other);
        vm.SidebarTreeRoots.Add(root);
        await vm.SelectedTab!.NavigateToAsync(target.Path);
        EnterTreeMode(vm);

        var sync = vm.SyncSidebarTreeToCurrentPathAsync();
        var syncingWhileWaiting = vm.IsSyncingSidebarTree;
        vm.SidebarTreeSelectedItem = other;
        slow.SetResult();
        await sync;

        Assert.False(syncingWhileWaiting);
        Assert.Same(other, vm.SidebarTreeSelectedItem);
    }

    [Fact]
    public async Task 列挙を待つ間に始め直した新規作成は入力行が一つになる()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var slow = new TaskCompletionSource();
        var folder = Node(host.Temp.CreateSubDirectory("a"), slow.Task);
        vm.SidebarTreeRoots.Add(Node(host.Temp.Root, null, folder));
        EnterTreeMode(vm);

        var first = vm.BeginNewTreeItemAsync(isFile: true, folder);
        var second = vm.BeginNewTreeItemAsync(isFile: false, folder);
        slow.SetResult();
        await Task.WhenAll(first, second);

        Assert.False(Assert.IsType<NewTreeItemNode>(Assert.Single(folder.Children)).IsFile);
    }

    [Fact]
    public async Task 途中で作成に失敗しても作れたフォルダーは出て入力行は残る()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var folder = Node(host.Temp.CreateSubDirectory("a"));
        vm.SidebarTreeRoots.Add(Node(host.Temp.Root, null, folder));
        EnterTreeMode(vm);
        await vm.BeginNewTreeItemAsync(isFile: false, folder);
        var input = Assert.IsType<NewTreeItemNode>(folder.Children[0]);
        input.EditText = "made/" + new string('n', 300);

        Assert.False(await vm.CommitNewTreeItemAsync());

        Assert.Same(input, folder.Children[0]);
        Assert.Contains(folder.Children, c => c.Path == Path.Combine(folder.Path, "made"));
        Assert.NotNull(input.ValidationError);
    }

    [Fact]
    public async Task 入力中の存在確認は打鍵の後で反映する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var folder = Node(host.Temp.CreateSubDirectory("a"));
        host.Temp.CreateSubDirectory(Path.Combine("a", "exists"));
        vm.SidebarTreeRoots.Add(Node(host.Temp.Root, null, folder));
        EnterTreeMode(vm);
        await vm.BeginNewTreeItemAsync(isFile: false, folder);
        var input = Assert.IsType<NewTreeItemNode>(folder.Children[0]);

        input.EditText = "exists";
        var immediately = input.ValidationError;
        for (var i = 0; i < 100 && input.ValidationError is null; i++) await Task.Delay(50);

        Assert.Null(immediately);
        Assert.Equal(LocalizationService.Text("Text.Tree.NewItemExists", "exists"), input.ValidationError);
    }

    [Fact]
    public void 固定タブの複製は固定の並びの後ろへ入る()
    {
        using var host = new MainWindowViewModelHost((settings, temp) =>
            settings.PinnedPaths = [temp.CreateSubDirectory("p1"), temp.CreateSubDirectory("p2")]);
        var vm = host.ViewModel;

        vm.DuplicateTab(vm.Tabs[0]);

        Assert.Equal([true, true, false], vm.Tabs.Take(3).Select(t => t.IsPinned));
        Assert.Same(vm.Tabs[2], vm.SelectedTab);
    }

    [Fact]
    public async Task 下に開く新しいタブは設定のフォルダーを開く()
    {
        using var host = new MainWindowViewModelHost((settings, temp) =>
            settings.StartupPath = temp.CreateSubDirectory("startup"));
        var vm = host.ViewModel;

        vm.NewTabToRight(vm.Tabs[0]);
        var tab = vm.SelectedTab!;
        for (var i = 0; i < 100 && tab.CurrentPath != host.Temp.Combine("startup"); i++) await Task.Delay(50);

        Assert.Equal(host.Temp.Combine("startup"), tab.CurrentPath);
    }

    [Fact]
    public async Task すべて固定を解除しても並びは変わらない()
    {
        using var host = new MainWindowViewModelHost((settings, temp) => settings.PinnedPaths =
            [temp.CreateSubDirectory("p1"), temp.CreateSubDirectory("p2"), temp.CreateSubDirectory("p3")]);
        var vm = host.ViewModel;
        foreach (var tab in vm.Tabs.Where(t => t.IsPinned)) await tab.NavigateToAsync(tab.CurrentPath);
        var order = vm.Tabs.ToList();

        vm.ExecuteTabManagement("tab.unpin-all", vm.Tabs[0]);

        Assert.Equal(order, vm.Tabs);
        Assert.All(vm.Tabs, t => Assert.False(t.IsPinned));
        Assert.Empty(host.LoadSaved().PinnedPaths);
    }

    [Fact]
    public async Task 再構築を待つ間の並べ替えを失わない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var first = host.Temp.CreateSubDirectory("first");
        var second = host.Temp.CreateSubDirectory("second");
        await vm.RefreshSidebarAfterQuickAccessChangeAsync([first, second], expectedPresent: true);

        var refresh = vm.RefreshSidebarAsync();
        vm.PlaceQuickAccessPath(second, 0);
        await refresh;

        Assert.Equal(second, vm.SidebarItems.OfType<SidebarLink>().First(l => l.IsQuickAccess).Path);
    }

    [Fact]
    public async Task 反映前のピン留めを外すと次の再構築で戻らない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var folder = host.Temp.CreateSubDirectory("temporary");
        await vm.RefreshSidebarAfterQuickAccessChangeAsync(folder, expectedPresent: true);

        vm.RemoveQuickAccessPath(folder);
        await vm.RefreshSidebarAsync();

        Assert.DoesNotContain(vm.SidebarItems.OfType<SidebarLink>(), l => l.Path == folder);
    }

    [Fact]
    public void 言語を変えるとフォルダー表示リセットの結果表示を消す()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.ResetFolderViewSettingsCommand.Execute(null);
        Assert.NotEqual("", vm.FolderViewResetMessage);

        typeof(MainWindowViewModel)
            .GetMethod("OnLocalizationChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, [null, EventArgs.Empty]);

        Assert.Equal("", vm.FolderViewResetMessage);
    }

    [Fact]
    public void 言語を変えると新規作成の項目の入力エラーを消す()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.NewFileItemError = "error";

        typeof(MainWindowViewModel)
            .GetMethod("OnLocalizationChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, [null, EventArgs.Empty]);

        Assert.Equal("", vm.NewFileItemError);
    }

    [Fact]
    public async Task 固定タブの移動先を変えるとその場で保存する()
    {
        using var host = new MainWindowViewModelHost((settings, temp) => settings.PinnedPaths = [temp.CreateSubDirectory("p")]);
        var tab = host.ViewModel.Tabs.First(t => t.IsPinned);
        await tab.InitialNavigationTask;
        var renamed = host.Temp.CreateSubDirectory("renamed");

        await tab.NavigateToAsync(renamed, record: false, allowPinnedPathUpdate: true);

        Assert.Equal([renamed], host.LoadSaved().PinnedPaths);
    }

    private static bool AnyFileContains(string directory, string marker)
        => Directory.GetFiles(directory).Any(file => File.ReadAllText(file).Contains(marker, StringComparison.Ordinal));

    [Fact]
    public void 読めなかった設定は保存を重ねても内容が残る()
    {
        using var scope = new AppStorageScope();
        SettingsService.Save(new AppSettings { PinnedPaths = [@"C:\kiriha-marker"] });
        AppSettings loaded;
        using (new FileStream(scope.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            loaded = SettingsService.Load();
        }

        SettingsService.Save(loaded);
        SettingsService.Save(loaded);

        Assert.True(AnyFileContains(scope.Directory, "kiriha-marker"));
    }

    [Fact]
    public void 読めなかったフォルダー別表示設定は保存を重ねても内容が残る()
    {
        using var scope = new AppStorageScope();
        using (var first = new FolderViewSettingsService())
        {
            first.Set(@"C:\kiriha-marker", new FolderViewSettings());
        }

        FolderViewSettingsService second;
        using (new FileStream(scope.FolderViewsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            second = new FolderViewSettingsService();
        }

        using (second)
        {
            second.Set(@"C:\other1", new FolderViewSettings());
            second.Flush();
            second.Set(@"C:\other2", new FolderViewSettings());
            second.Flush();
        }

        Assert.True(AnyFileContains(scope.Directory, "kiriha-marker"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 読み取りを拒否された設定は改名して残し保存を続ける(bool folderViews)
    {
        using var scope = new AppStorageScope();
        var path = folderViews ? scope.FolderViewsPath : scope.SettingsPath;
        File.WriteAllText(path, "kiriha-marker");
        var user = WindowsIdentity.GetCurrent().User!;
        var deny = new FileSystemAccessRule(user, FileSystemRights.ReadData, AccessControlType.Deny);
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        try
        {
            if (folderViews)
            {
                using var service = new FolderViewSettingsService();
                service.Set(@"C:\other", new FolderViewSettings());
                service.Flush();
            }
            else
            {
                SettingsService.Save(SettingsService.Load());
            }

            Assert.True(File.Exists(path));
        }
        finally
        {
            foreach (var file in new DirectoryInfo(scope.Directory).GetFiles())
            {
                var rules = file.GetAccessControl();
                rules.RemoveAccessRule(deny);
                file.SetAccessControl(rules);
            }
        }

        Assert.Contains("kiriha-marker", Directory.GetFiles(scope.Directory, "*.corrupt.json").Select(File.ReadAllText));
    }

    [Fact]
    public async Task 列挙の後にできたフォルダーへの同期は親を読み直して選択する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var a = Node(host.Temp.CreateSubDirectory("a"));
        vm.SidebarTreeRoots.Add(Node(host.Temp.Root, null, a));
        var b = host.Temp.CreateSubDirectory(Path.Combine("a", "b"));
        await vm.SelectedTab!.NavigateToAsync(b);
        EnterTreeMode(vm);

        await vm.SyncSidebarTreeToCurrentPathAsync();

        Assert.Equal(b, vm.SidebarTreeSelectedItem?.Path);
    }

    [Fact]
    public async Task ツリーの隠しフォルダーは一覧と同じ条件で出て設定の変更で読み直す()
    {
        using var temp = new TempDirectory("tree-hidden");
        File.SetAttributes(temp.CreateSubDirectory("hidden"), FileAttributes.Directory | FileAttributes.Hidden);
        File.SetAttributes(temp.CreateSubDirectory("protected"),
            FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);
        File.SetAttributes(temp.CreateSubDirectory("system"), FileAttributes.Directory | FileAttributes.System);
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.OptShowHidden = false;
        var node = new FolderTreeNode { Name = "t", Path = temp.Root, Icon = "", ShowHidden = () => vm.OptShowHidden };
        vm.SidebarTreeRoots.Add(node);

        await node.ReloadChildrenAsync();
        Assert.Equal(["system"], node.Children.Select(child => child.Name));

        vm.OptShowHidden = true;

        await TestWait.WaitUntilAsync(
            () => node.Children.Select(child => child.Name).SequenceEqual(["hidden", "system"]), "隠しフォルダーの表示");
    }

    [Fact]
    public async Task ツリーの初回の列挙が失敗したら閉じて次の展開でやり直す()
    {
        using var temp = new TempDirectory("tree-retry");
        var path = temp.CreateFile("folder");
        var node = new FolderTreeNode { Name = "folder", Path = path, Icon = "" };
        node.AddPlaceholder();

        node.IsExpanded = true;
        await node.EnsureChildrenAsync();

        Assert.Equal((false, false, 1), (node.IsExpanded, node.HasLoadedChildren, node.Children.Count));

        File.Delete(path);
        temp.CreateSubDirectory(Path.Combine("folder", "child"));
        node.IsExpanded = true;
        await node.EnsureChildrenAsync();

        Assert.Equal("child", Assert.Single(node.Children).Name);
    }

    [Fact]
    public async Task ツリーの更新で列挙に失敗したら読めていた子と展開を残す()
    {
        using var temp = new TempDirectory("tree-keep");
        var path = temp.CreateFile("folder");
        var child = Node(path + @"\child");
        var previous = Node(path, null, child);
        previous.IsExpanded = true;
        previous.Discard();
        var fresh = new FolderTreeNode { Name = "folder", Path = path, Icon = "" };
        fresh.AddPlaceholder();

        await MainWindowViewModel.ReloadNodeRecursivelyAsync(fresh, previous);

        Assert.Same(child, Assert.Single(fresh.Children));
        Assert.Equal((true, false), (fresh.IsExpanded, child.IsDiscarded));

        await fresh.ReloadChildrenAsync();
        Assert.Same(child, Assert.Single(fresh.Children));
        Assert.True(fresh.LoadFailed);

        fresh.FailedAt -= 30_000;
        Assert.False(fresh.LoadFailed);
    }

    [Theory]
    [InlineData(@"\\server\share\folder", null)]
    [InlineData(@"D:\folder", @"D:\")]
    public void ツリーの同期は移動先のドライブだけを調べる(string path, string? expected)
    {
        var checkedRoots = new List<string>();

        Assert.Equal(expected is not null, MainWindowViewModel.HasUnlistedDrive(path, root =>
        {
            checkedRoots.Add(root);
            return true;
        }));

        Assert.Equal(expected is null ? [] : [expected], checkedRoots);
    }
}
