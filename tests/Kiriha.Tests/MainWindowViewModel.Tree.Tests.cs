using System.Reflection;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>サイドバーのフォルダーツリーの現在地同期・新規作成入力行・再列挙。
/// 子の列挙は UI ディスパッチャーを介するため、テストでは列挙済みの木を直接組み立てて使う。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class MainWindowViewModelTreeTests
{
    private static readonly FieldInfo LoadTaskField =
        typeof(FolderTreeNode).GetField("_loadTask", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static FolderTreeNode LoadedNode(string name, string path, params FolderTreeNode[] children)
    {
        var node = new FolderTreeNode { Name = name, Path = path, Icon = "📁" };
        node.Children.AddRange(children);
        LoadTaskField.SetValue(node, Task.CompletedTask);
        return node;
    }

    /// <summary>root(一時フォルダー) > a > b の列挙済みの木をサイドバーへ載せる（モードは切り替えない）。</summary>
    private static (FolderTreeNode Root, FolderTreeNode A, FolderTreeNode B) AttachTree(MainWindowViewModelHost host)
    {
        host.Temp.CreateSubDirectory("a");
        host.Temp.CreateSubDirectory(Path.Combine("a", "b"));
        var b = LoadedNode("b", host.Temp.Combine(Path.Combine("a", "b")));
        var a = LoadedNode("a", host.Temp.Combine("a"), b);
        var root = LoadedNode("root", host.Temp.Root, a);
        host.ViewModel.SidebarTreeRoots.Add(root);
        return (root, a, b);
    }

    private static void EnterTreeMode(MainWindowViewModel vm)
    {
        vm.SidebarTreeSyncActive = false;
        vm.SidebarMode = SidebarMode.Tree;
    }

    [Fact]
    public async Task 現在地までツリーを降りてそのノードを選択する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, a, b) = AttachTree(host);
        await vm.SelectedTab!.NavigateToAsync(b.Path);
        EnterTreeMode(vm);

        await vm.SyncSidebarTreeToCurrentPathAsync();

        Assert.Same(b, vm.SidebarTreeSelectedItem);
        Assert.True(a.IsExpanded);
        Assert.False(vm.IsSyncingSidebarTree);
    }

    [Fact]
    public async Task ツリー表示でなければ同期しない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, _, b) = AttachTree(host);
        await vm.SelectedTab!.NavigateToAsync(b.Path);

        await vm.SyncSidebarTreeToCurrentPathAsync();

        Assert.Null(vm.SidebarTreeSelectedItem);
    }

    [Fact]
    public async Task ツリーの外の現在地では何も選択しない()
    {
        using var host = new MainWindowViewModelHost();
        using var other = new TempDirectory("tree-other");
        var vm = host.ViewModel;
        AttachTree(host);
        await vm.SelectedTab!.NavigateToAsync(other.Root);
        EnterTreeMode(vm);

        await vm.SyncSidebarTreeToCurrentPathAsync();

        Assert.Null(vm.SidebarTreeSelectedItem);
        Assert.False(vm.IsSyncingSidebarTree);
    }

    [Fact]
    public async Task 新規作成の入力行は選択中フォルダーの先頭へ入る()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, a, b) = AttachTree(host);
        EnterTreeMode(vm);
        vm.SidebarTreeSelectedItem = a;

        await vm.BeginNewTreeItemAsync(isFile: true);

        var input = Assert.IsType<NewTreeItemNode>(a.Children[0]);
        Assert.True(input.IsFile);
        Assert.Same(b, a.Children[1]);
        Assert.True(a.IsExpanded);
        Assert.False(vm.IsSyncingSidebarTree);
    }

    [Fact]
    public async Task 作成先を明示すると選択とは別のフォルダーへ入り前の入力行は消える()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, a, b) = AttachTree(host);
        EnterTreeMode(vm);
        vm.SidebarTreeSelectedItem = a;

        await vm.BeginNewTreeItemAsync(isFile: true);
        await vm.BeginNewTreeItemAsync(isFile: false, b);

        Assert.DoesNotContain(a.Children, c => c is NewTreeItemNode);
        var input = Assert.IsType<NewTreeItemNode>(b.Children[0]);
        Assert.False(input.IsFile);
    }

    [Fact]
    public async Task 入力行は条件を満たさないとき挿入しない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (root, a, _) = AttachTree(host);

        // ツリー表示でない
        vm.SidebarTreeSelectedItem = a;
        await vm.BeginNewTreeItemAsync(isFile: false);
        Assert.DoesNotContain(a.Children, c => c is NewTreeItemNode);

        EnterTreeMode(vm);

        // 作成先なし（PC のような Path が空のノードと、選択なし）
        var placeholder = new FolderTreeNode { Name = "PC", Path = "", Icon = "" };
        await vm.BeginNewTreeItemAsync(isFile: false, placeholder);
        Assert.Empty(placeholder.Children);

        // 破棄済みのノード
        a.Discard();
        await vm.BeginNewTreeItemAsync(isFile: false, a);
        Assert.DoesNotContain(a.Children, c => c is NewTreeItemNode);
        Assert.DoesNotContain(root.Children, c => c is NewTreeItemNode);
    }

    private static async Task<(NewTreeItemNode Input, FolderTreeNode Parent)> BeginInputAsync(
        MainWindowViewModelHost host, bool isFile = true)
    {
        var vm = host.ViewModel;
        var (_, a, _) = AttachTree(host);
        EnterTreeMode(vm);
        vm.SidebarTreeSelectedItem = a;
        await vm.BeginNewTreeItemAsync(isFile);
        return (Assert.IsType<NewTreeItemNode>(a.Children[0]), a);
    }

    [Fact]
    public async Task 入力行が無いときの確定は何もせず成功を返す()
    {
        using var host = new MainWindowViewModelHost();

        Assert.True(await host.ViewModel.CommitNewTreeItemAsync());
    }

    [Theory]
    [InlineData("   ", "Text.Tree.NewItemEmpty", null)]
    [InlineData("a:b", "Text.Tree.NewItemInvalid", "a:b")]
    [InlineData("ok/..", "Text.Tree.NewItemInvalid", "..")]
    public async Task 空や無効な名前の確定は入力を継続して検証エラーを出す(string text, string key, string? argument)
    {
        using var host = new MainWindowViewModelHost();
        var (input, parent) = await BeginInputAsync(host);
        input.EditText = text;

        var committed = await host.ViewModel.CommitNewTreeItemAsync();

        Assert.False(committed);
        Assert.Equal(argument is null ? LocalizationService.Text(key) : LocalizationService.Text(key, argument), input.ValidationError);
        Assert.Same(input, parent.Children[0]);
        // 作成先 a には最初から b だけがある
        Assert.Equal([Path.Combine(parent.Path, "b")], Directory.EnumerateFileSystemEntries(parent.Path));
    }

    [Fact]
    public async Task 既に存在する名前の確定は検証エラーで作成しない()
    {
        using var host = new MainWindowViewModelHost();
        var (input, parent) = await BeginInputAsync(host);
        File.WriteAllText(Path.Combine(parent.Path, "x.txt"), "keep");
        input.EditText = "x.txt";

        var committed = await host.ViewModel.CommitNewTreeItemAsync();

        Assert.False(committed);
        Assert.Equal(LocalizationService.Text("Text.Tree.NewItemExists", "x.txt"), input.ValidationError);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(parent.Path, "x.txt")));
    }

    [Fact]
    public async Task 作成に失敗すると失敗を表示し入力行を残して何も作らない()
    {
        using var host = new MainWindowViewModelHost();
        var (input, parent) = await BeginInputAsync(host);
        // 1 要素が 255 文字を超える名前は検証を通るが、実際の作成で失敗する
        input.EditText = new string('n', 300) + ".txt";

        var committed = await host.ViewModel.CommitNewTreeItemAsync();

        Assert.False(committed);
        Assert.StartsWith(LocalizationService.Text("Text.Tree.CreateFailed", "").TrimEnd(), input.ValidationError);
        Assert.Same(input, parent.Children[0]);
        Assert.DoesNotContain(
            Directory.EnumerateFileSystemEntries(parent.Path),
            p => Path.GetFileName(p).StartsWith('n'));
    }

    [Fact]
    public async Task 再列挙は前の木が未列挙なら新しい木に触れない()
    {
        var fresh = new FolderTreeNode { Name = "f", Path = @"C:\Fresh", Icon = "" };
        var keep = new FolderTreeNode { Name = "k", Path = @"C:\Fresh\k", Icon = "" };
        fresh.Children.Add(keep);
        var previous = new FolderTreeNode { Name = "p", Path = @"C:\Fresh", Icon = "" };

        await MainWindowViewModel.ReloadNodeRecursivelyAsync(fresh, previous).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(keep, Assert.Single(fresh.Children));
        Assert.False(fresh.HasLoadedChildren);
    }
}
