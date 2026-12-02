using System.Collections.Specialized;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class NavigationEntriesResetTests
{
    [Fact]
    public async Task 別フォルダーへの移動は行の差分ではなくResetを1回だけ通知する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nav-reset");
        var many = temp.CreateSubDirectory("many");
        for (var i = 0; i < 30; i++) File.WriteAllBytes(Path.Combine(many, $"m{i}.txt"), []);
        var one = temp.CreateSubDirectory("one");
        File.WriteAllBytes(Path.Combine(one, "only.md"), []);

        var tab = new TabViewModel(many, new ShellOptions());
        try
        {
            await tab.NavigateToAsync(many, record: false);
            Assert.Equal(30, tab.Entries.Count);

            var actions = new List<NotifyCollectionChangedAction>();
            ((INotifyCollectionChanged)tab.Entries).CollectionChanged += (_, e) => actions.Add(e.Action);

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
        for (var i = 0; i < 3; i++) temp.CreateFile($"f{i}.txt");

        var tab = new TabViewModel(temp.Root, new ShellOptions());
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false);
            var actions = new List<NotifyCollectionChangedAction>();
            ((INotifyCollectionChanged)tab.Entries).CollectionChanged += (_, e) => actions.Add(e.Action);

            temp.CreateFile("f3.txt");
            await tab.NavigateToAsync(temp.Root, record: false);

            Assert.Equal(4, tab.Entries.Count);
            Assert.Equal([NotifyCollectionChangedAction.Add], actions);
        }
        finally { tab.Detach(); }
    }
}
