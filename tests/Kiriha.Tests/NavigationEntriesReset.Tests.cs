using System.Collections.Specialized;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class NavigationEntriesResetTests : IDisposable
{
    private readonly Func<string, Action<DirectoryChangeKind, string>, Action<Exception>, Action, IDisposable> _createSource =
        DirectoryObservationService.CreateSource;

    private string? _unwatchedFolder;

    public NavigationEntriesResetTests()
        => DirectoryObservationService.CreateSource = (path, changed, error, invalidated) =>
            path == _unwatchedFolder ? new NoWatcher() : _createSource(path, changed, error, invalidated);

    public void Dispose() => DirectoryObservationService.CreateSource = _createSource;

    private sealed class NoWatcher : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private async Task<(TabViewModel Tab, List<NotifyCollectionChangedAction> Actions)> OpenAsync(string folder)
    {
        _unwatchedFolder = folder;
        var tab = new TabViewModel(folder, new ShellOptions());
        await tab.NavigateToAsync(folder, record: false);
        var actions = new List<NotifyCollectionChangedAction>();
        ((INotifyCollectionChanged)tab.Entries).CollectionChanged += (_, e) => actions.Add(e.Action);
        return (tab, actions);
    }

    private static void CreateFiles(TempDirectory temp, int count, string prefix = "f")
    {
        for (var i = 0; i < count; i++) temp.CreateFile($"{prefix}{i:D3}.txt");
    }

    [Fact]
    public async Task 別フォルダーへの移動は行の差分ではなくResetを1回だけ通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-reset");
        var many = temp.CreateSubDirectory("many");
        for (var i = 0; i < 30; i++) File.WriteAllBytes(Path.Combine(many, $"m{i}.txt"), []);
        var one = temp.CreateSubDirectory("one");
        File.WriteAllBytes(Path.Combine(one, "only.md"), []);

        var (tab, actions) = await OpenAsync(many);
        try
        {
            Assert.Equal(30, tab.Entries.Count);

            await tab.NavigateToAsync(one, record: false);

            Assert.Single(tab.Entries);
            Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 同じフォルダーの再読込は追加された行だけを差分で通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-patch");
        CreateFiles(temp, 3);

        var (tab, actions) = await OpenAsync(temp.Root);
        try
        {
            temp.CreateFile("f999.txt");
            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Equal(4, tab.Entries.Count);
            Assert.Equal([NotifyCollectionChangedAction.Add], actions);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 同じフォルダーの再読込で削除された行だけを差分で通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-remove");
        CreateFiles(temp, 3);

        var (tab, actions) = await OpenAsync(temp.Root);
        try
        {
            File.Delete(temp.Combine("f001.txt"));
            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Equal(["f000.txt", "f002.txt"], tab.Entries.Select(e => e.Name));
            Assert.Equal([NotifyCollectionChangedAction.Remove], actions);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 同じフォルダーの再読込で追加と削除が混在しても共通の行が残るなら差分で通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-mixed");
        CreateFiles(temp, 3);

        var (tab, actions) = await OpenAsync(temp.Root);
        try
        {
            File.Delete(temp.Combine("f000.txt"));
            temp.CreateFile("f999.txt");
            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Equal(["f001.txt", "f002.txt", "f999.txt"], tab.Entries.Select(e => e.Name));
            Assert.Equal([NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add], actions);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 同じフォルダーの再読込で全行が入れ替わったら差分ではなくResetを通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-all-replaced");
        CreateFiles(temp, 3);

        var (tab, actions) = await OpenAsync(temp.Root);
        try
        {
            for (var i = 0; i < 3; i++) File.Delete(temp.Combine($"f{i:D3}.txt"));
            CreateFiles(temp, 2, prefix: "g");
            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Equal(["g000.txt", "g001.txt"], tab.Entries.Select(e => e.Name));
            Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 同じフォルダーの再読込で行が1件も無くなったらResetを通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-to-empty");
        CreateFiles(temp, 3);

        var (tab, actions) = await OpenAsync(temp.Root);
        try
        {
            for (var i = 0; i < 3; i++) File.Delete(temp.Combine($"f{i:D3}.txt"));
            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Empty(tab.Entries);
            Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 空のフォルダーへ行が現れた再読込は差分ではなくResetを通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-from-empty");

        var (tab, actions) = await OpenAsync(temp.Root);
        try
        {
            CreateFiles(temp, 3);
            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Equal(3, tab.Entries.Count);
            Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 変更が128件ちょうどなら差分で通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-limit");
        CreateFiles(temp, 3);

        var (tab, actions) = await OpenAsync(temp.Root);
        try
        {
            CreateFiles(temp, 128, prefix: "n");
            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Equal(131, tab.Entries.Count);
            Assert.Equal(Enumerable.Repeat(NotifyCollectionChangedAction.Add, 128), actions);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 変更が128件を超えたら差分ではなくResetを通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-over-limit");
        CreateFiles(temp, 3);

        var (tab, actions) = await OpenAsync(temp.Root);
        try
        {
            CreateFiles(temp, 129, prefix: "n");
            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Equal(132, tab.Entries.Count);
            Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 並べ替えで共通の行の前後関係が変わったら差分ではなくResetを通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-sort");
        CreateFiles(temp, 3);

        var (tab, actions) = await OpenAsync(temp.Root);
        try
        {
            tab.SortByColumnCommand.Execute(SortKeys.Name);

            Assert.Equal(["f002.txt", "f001.txt", "f000.txt"], tab.Entries.Select(e => e.Name));
            Assert.Equal([NotifyCollectionChangedAction.Reset], actions);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public async Task 内容が変わらない再読込は何も通知しない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-unchanged");
        CreateFiles(temp, 3);

        var (tab, actions) = await OpenAsync(temp.Root);
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Empty(actions);
        }
        finally { tab.Detach(); }
    }
}
