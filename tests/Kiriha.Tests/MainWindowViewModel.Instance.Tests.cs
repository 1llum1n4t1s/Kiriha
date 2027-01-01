using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class MainWindowViewModelInstanceTests
{
    [Fact]
    public void 固定タブを復元し前回選択していたものを選ぶ()
    {
        using var host = new MainWindowViewModelHost((settings, temp) =>
        {
            var a = temp.CreateSubDirectory("a");
            var b = temp.CreateSubDirectory("b");
            settings.PinnedPaths = [a, b];
            settings.LastSelectedTabPath = b;
        });
        var vm = host.ViewModel;

        Assert.Equal([true, true, false], vm.Tabs.Select(t => t.IsPinned));
        Assert.Same(vm.Tabs[1], vm.SelectedTab);
    }

    [Fact]
    public void 前回のタブを復元する設定では開いていたタブを開いて前回選択を選ぶ()
    {
        using var host = new MainWindowViewModelHost((settings, temp) =>
        {
            var a = temp.CreateSubDirectory("a");
            var b = temp.CreateSubDirectory("b");
            settings.RestoreAllTabs = true;
            settings.OpenTabPaths = [a, b];
            settings.LastSelectedTabPath = a;
        });
        var vm = host.ViewModel;

        Assert.Equal(2, vm.Tabs.Count);
        Assert.Same(vm.Tabs[0], vm.SelectedTab);
    }

    [Fact]
    public void 復元するタブが無ければ新しいタブを1つ開く()
    {
        using var host = new MainWindowViewModelHost();

        Assert.Single(host.ViewModel.Tabs);
    }

    [Fact]
    public void 固定した設定タブを復元して前回選択なら選ぶ()
    {
        using var host = new MainWindowViewModelHost((settings, _) =>
        {
            settings.PinnedSettingsTab = true;
            settings.LastSelectedTabIsSettings = true;
        });
        var vm = host.ViewModel;

        Assert.Equal([true, false], vm.Tabs.Select(t => t.IsSettingsTab));
        Assert.Same(vm.Tabs[0], vm.SelectedTab);
    }

    [Fact]
    public void 固定しない設定タブも復元設定のときだけ開く()
    {
        using var host = new MainWindowViewModelHost((settings, _) =>
        {
            settings.RestoreAllTabs = true;
            settings.OpenSettingsTab = true;
        });
        var vm = host.ViewModel;

        Assert.Single(vm.Tabs);
        Assert.True(vm.Tabs[0].IsSettingsTab);
    }

    [Theory]
    [InlineData(nameof(AppSettings.SidebarWidth), 50, 230)]
    [InlineData(nameof(AppSettings.SidebarWidth), 700, 230)]
    [InlineData(nameof(AppSettings.SidebarWidth), 300.4, 300)]
    [InlineData(nameof(AppSettings.VerticalTabWidth), 10, 240)]
    [InlineData(nameof(AppSettings.VerticalTabWidth), 260.6, 261)]
    [InlineData(nameof(AppSettings.VerticalTabHeight), 5, 34)]
    [InlineData(nameof(AppSettings.VerticalTabHeight), 40.6, 41)]
    [InlineData(nameof(AppSettings.PreviewWidth), 100, 280)]
    [InlineData(nameof(AppSettings.PreviewWidth), 300, 300)]
    [InlineData(nameof(AppSettings.GalleryStripHeight), 10, 116)]
    [InlineData(nameof(AppSettings.GalleryStripHeight), 200, 200)]
    public void 範囲外の寸法は既定値へ戻し小数は整数へ丸める(string field, double saved, double expected)
    {
        using var host = new MainWindowViewModelHost((settings, _) => SetDimension(settings, field, saved));

        Assert.Equal(expected, GetDimension(host.ViewModel, field));
    }

    private static void SetDimension(AppSettings settings, string field, double value)
    {
        switch (field)
        {
            case nameof(AppSettings.SidebarWidth): settings.SidebarWidth = value; break;
            case nameof(AppSettings.VerticalTabWidth): settings.VerticalTabWidth = value; break;
            case nameof(AppSettings.VerticalTabHeight): settings.VerticalTabHeight = value; break;
            case nameof(AppSettings.PreviewWidth): settings.PreviewWidth = value; break;
            default: settings.GalleryStripHeight = value; break;
        }
    }

    private static double GetDimension(MainWindowViewModel vm, string field) => field switch
    {
        nameof(AppSettings.SidebarWidth) => vm.Settings.SidebarWidth,
        nameof(AppSettings.VerticalTabWidth) => vm.Settings.VerticalTabWidth,
        nameof(AppSettings.VerticalTabHeight) => vm.Settings.VerticalTabHeight,
        nameof(AppSettings.PreviewWidth) => vm.PreviewWidth,
        _ => vm.GalleryStripHeight,
    };

    [Theory]
    [InlineData("Windows", false, FileIconSet.Windows)]
    [InlineData("5", false, FileIconSet.Original)]
    [InlineData("5", true, FileIconSet.Material)]
    [InlineData(null, true, FileIconSet.Material)]
    [InlineData(null, false, FileIconSet.Original)]
    public void アイコンセットは未定義値なら旧設定から決め旧フラグを寝かせる(string? saved, bool legacyMaterial, FileIconSet expected)
    {
        using var host = new MainWindowViewModelHost((settings, _) =>
        {
            settings.IconSet = saved;
            settings.UseMaterialIcons = legacyMaterial;
        });
        var vm = host.ViewModel;

        Assert.Equal((expected, expected.ToString(), false), (vm.Options.IconSet, vm.Settings.IconSet, vm.Settings.UseMaterialIcons));
    }

    [Theory]
    [InlineData("System", ContextMenuStyle.System)]
    [InlineData("7", ContextMenuStyle.Modern)]
    [InlineData(null, ContextMenuStyle.Modern)]
    public void 右クリックメニューの方式は未定義値ならモダンにする(string? saved, ContextMenuStyle expected)
    {
        using var host = new MainWindowViewModelHost((settings, _) => settings.ContextMenuStyle = saved);

        Assert.Equal(expected, host.ViewModel.ContextMenuStyle);
    }

    [Fact]
    public void 旧設定のツリー表示フラグから左ペインをツリーへ移行する()
    {
        using var host = new MainWindowViewModelHost((settings, _) =>
        {
            settings.SidebarMode = "";
            settings.SidebarShowTree = true;
        });
        var vm = host.ViewModel;

        Assert.Equal((SidebarMode.Tree.ToString(), false, 1), (vm.Settings.SidebarMode, vm.Settings.SidebarShowTree, vm.SidebarTreeRoots.Count));
    }

    [Fact]
    public void 表示オプションの変更は設定ファイルへ保存される()
    {
        using var host = new MainWindowViewModelHost();

        host.ViewModel.Options.ShowHidden = true;

        Assert.True(host.LoadSaved().ShowHidden);
    }

    [Fact]
    public void 動画のミュート変更は音量の遅延保存を待たずに保存される()
    {
        using var host = new MainWindowViewModelHost();

        VideoPlayerViewModel.VideoPreferencesChanged!(0.5, true, 1.5);

        var saved = host.LoadSaved();
        Assert.Equal((0.5, true, 1.5), (saved.VideoVolume, saved.VideoMuted, saved.VideoRate));
    }

    [Fact]
    public void アイコンの大きさは既定として設定へ引き継ぐ()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;

        vm.Tabs[0].IconSize = 64;

        Assert.Equal(64, vm.Settings.DefaultIconSize);
    }

    [Fact]
    public void 列の幅は設定へ反映する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;

        vm.Tabs[0].ColNameWidth = 321;

        Assert.Equal(321, vm.Settings.ColNameWidth);
    }

    [Fact]
    public void 列の表示切り替えは設定へ保存する()
    {
        using var host = new MainWindowViewModelHost();

        host.ViewModel.Tabs[0].ShowColSize = false;

        Assert.False(host.LoadSaved().ShowColSize);
    }

    [Fact]
    public void コンパクトビューは全タブへ伝播して保存する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.OpenInNewTabBackground(host.Temp.CreateSubDirectory("second"));

        vm.Tabs[0].IsCompactView = true;

        Assert.Equal((true, true, true), (vm.Tabs[1].IsCompactView, vm.Settings.CompactView, host.LoadSaved().CompactView));
    }

    [Fact]
    public void 固定したタブは固定ブロックの末尾へ移り固定タブ一覧を保存する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, third) = AddTabs(host, "second", "third");
        vm.Tabs[0].IsPinned = true;

        third.IsPinned = true;

        Assert.Equal((1, 2), (vm.Tabs.IndexOf(third), host.LoadSaved().PinnedPaths.Count));
    }

    [Fact]
    public void ギャラリーを抜けると全画面を解除する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var tab = vm.Tabs[0];
        tab.ViewMode = ViewMode.Gallery;
        vm.IsGalleryFullScreen = true;

        tab.ViewMode = ViewMode.Details;

        Assert.False(vm.IsGalleryFullScreen);
    }

    [Fact]
    public async Task 選択中タブの題名が変わるとウィンドウ題名の変更を通知する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        await vm.Tabs[0].NavigateToAsync(host.Temp.CreateSubDirectory("titled"));

        Assert.Contains(nameof(MainWindowViewModel.WindowTitle), notified);
    }

    [Fact]
    public async Task 閉じたタブのパスを記憶する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, closing) = await AddNavigatedTabAsync(host, "closing");
        var expected = closing.CurrentPath;

        vm.CloseTabCommand.Execute(closing);

        Assert.Equal([expected], vm.ClosedTabPaths);
    }

    [Fact]
    public void 閉じた設定タブのパスは記憶しない()
    {
        using var host = new MainWindowViewModelHost((settings, _) =>
        {
            settings.RestoreAllTabs = true;
            settings.OpenSettingsTab = true;
        });
        var vm = host.ViewModel;

        vm.CloseTabCommand.Execute(vm.Tabs[0]);

        Assert.Empty(vm.ClosedTabPaths);
    }

    [Fact]
    public void 最後の1枚を閉じると新しいタブで維持する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var only = vm.Tabs[0];

        vm.CloseTabCommand.Execute(only);

        Assert.Equal((1, false), (vm.Tabs.Count, ReferenceEquals(vm.Tabs[0], only)));
    }

    [Fact]
    public void 選択中のタブを閉じると同じ位置の次のタブを選ぶ()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.OpenInNewTab(host.Temp.CreateSubDirectory("b"));
        vm.OpenInNewTab(host.Temp.CreateSubDirectory("c"));
        vm.SelectedTab = vm.Tabs[1];
        var next = vm.Tabs[2];

        vm.CloseTabCommand.Execute(vm.Tabs[1]);

        Assert.Same(next, vm.SelectedTab);
    }

    [Fact]
    public void 末尾の選択中タブを閉じると新しい末尾を選ぶ()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.OpenInNewTab(host.Temp.CreateSubDirectory("b"));
        var last = vm.Tabs[1];
        var remaining = vm.Tabs[0];

        vm.CloseTabCommand.Execute(last);

        Assert.Same(remaining, vm.SelectedTab);
    }

    [Fact]
    public void 選択していないタブを閉じても選択は変わらない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.OpenInNewTabBackground(host.Temp.CreateSubDirectory("b"));
        var selected = vm.SelectedTab;

        vm.CloseTabCommand.Execute(vm.Tabs[1]);

        Assert.Same(selected, vm.SelectedTab);
    }

    [Fact]
    public void 固定タブを閉じると固定タブ一覧を保存し直す()
    {
        using var host = new MainWindowViewModelHost((settings, temp) => settings.PinnedPaths = [temp.CreateSubDirectory("p")]);
        var vm = host.ViewModel;

        vm.CloseTabCommand.Execute(vm.Tabs[0]);

        Assert.Empty(host.LoadSaved().PinnedPaths);
    }

    [Fact]
    public void 一覧に無いタブを閉じようとしても何もしない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var stray = new TabViewModel("", new ShellOptions(), isSettingsTab: true);

        vm.CloseTabCommand.Execute(stray);

        Assert.Equal((1, 0), (vm.Tabs.Count, vm.ClosedTabPaths.Count));
    }

    [Fact]
    public void 左を閉じるは固定タブを残して左側の通常タブを閉じる()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, anchor) = AddTabs(host, "x", "y");
        var pinned = vm.Tabs[0];
        pinned.IsPinned = true;

        vm.ExecuteTabManagement("tab.close-left", anchor);

        Assert.Equal([pinned, anchor], vm.Tabs);
    }

    [Fact]
    public async Task 重複を閉じるは同じパスの2枚目以降だけを閉じる()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, first) = await AddNavigatedTabAsync(host, "dup");
        var duplicate = vm.Tabs[0];
        await duplicate.NavigateToAsync(first.CurrentPath);
        var before = vm.Tabs.ToList();

        vm.ExecuteTabManagement("tab.close-duplicates", first);

        Assert.Equal(before.Where(t => !ReferenceEquals(t, first)), vm.Tabs);
    }

    [Fact]
    public void 固定していないタブを閉じるは固定タブだけを残す()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, anchor) = AddTabs(host, "x");
        var pinned = vm.Tabs[0];
        pinned.IsPinned = true;

        vm.ExecuteTabManagement("tab.close-unpinned", anchor);

        Assert.Equal([pinned], vm.Tabs);
    }

    [Fact]
    public void すべて固定は設定タブを除く全タブを固定する()
    {
        using var host = new MainWindowViewModelHost((settings, _) =>
        {
            settings.RestoreAllTabs = true;
            settings.OpenSettingsTab = true;
        });
        var vm = host.ViewModel;
        var (_, anchor) = AddTabs(host, "x");

        vm.ExecuteTabManagement("tab.pin-all", anchor);

        Assert.Contains(vm.Tabs, t => t.IsSettingsTab);
        Assert.All(vm.Tabs, t => Assert.Equal(!t.IsSettingsTab, t.IsPinned));
    }

    [Fact]
    public void 左を固定は基準より左のタブだけを固定する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (tabs, anchor) = AddTabs(host, "x", "y");
        var left = vm.Tabs[0];

        vm.ExecuteTabManagement("tab.pin-left", tabs[0]);

        Assert.Equal((true, false, false), (left.IsPinned, tabs[0].IsPinned, anchor.IsPinned));
    }

    [Fact]
    public void 右を固定は基準より右のタブだけを固定する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (tabs, anchor) = AddTabs(host, "x", "y");

        vm.ExecuteTabManagement("tab.pin-right", tabs[0]);

        Assert.Equal((false, true), (tabs[0].IsPinned, anchor.IsPinned));
    }

    [Fact]
    public void 先頭へ移動は固定していないタブを固定ブロックの直後へ置く()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, anchor) = AddTabs(host, "x", "y");
        vm.Tabs[0].IsPinned = true;

        vm.ExecuteTabManagement("tab.move-first", anchor);

        Assert.Equal(1, vm.Tabs.IndexOf(anchor));
    }

    [Fact]
    public void 末尾へ移動は固定していないタブを一番後ろへ置く()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        AddTabs(host, "x", "y");
        var first = vm.Tabs[0];

        vm.ExecuteTabManagement("tab.move-last", first);

        Assert.Equal(vm.Tabs.Count - 1, vm.Tabs.IndexOf(first));
    }

    [Fact]
    public async Task パス順の並べ替えはパスの昇順にする()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, tabB) = await AddNavigatedTabAsync(host, "b");
        var (_, tabA) = await AddNavigatedTabAsync(host, "a");

        vm.ExecuteTabManagement("tab.sort-path", tabA);

        Assert.Equal(
            vm.Tabs.OrderBy(t => t.CurrentPath, StringComparer.OrdinalIgnoreCase).ToList(),
            vm.Tabs.ToList());
        Assert.True(vm.Tabs.IndexOf(tabA) < vm.Tabs.IndexOf(tabB));
    }

    [Fact]
    public void 並び順の反転は通常タブの順を逆にする()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, anchor) = AddTabs(host, "x", "y");
        var before = vm.Tabs.ToList();

        vm.ExecuteTabManagement("tab.reverse", anchor);

        Assert.Equal(before.AsEnumerable().Reverse(), vm.Tabs);
    }

    [Fact]
    public async Task 親フォルダーを開くは親を新しいタブで開く()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (childPath, child) = await AddNavigatedTabAsync(host, "child");
        var parentPath = Directory.GetParent(childPath)!.FullName;
        var before = vm.Tabs.Count;

        vm.ExecuteTabManagement("tab.open-parent", child);
        var opened = vm.SelectedTab!;
        await TestWait.WaitUntilAsync(() => opened.CurrentPath == parentPath, "親フォルダーのタブ");

        Assert.Equal((before + 1, parentPath), (vm.Tabs.Count, opened.CurrentPath));
    }

    [Fact]
    public async Task PCのタブには親フォルダーを開かない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var anchor = vm.Tabs[0];
        await anchor.NavigateToAsync(FileSystemService.ComputerPath);

        vm.ExecuteTabManagement("tab.open-parent", anchor);

        Assert.Single(vm.Tabs);
    }

    [Fact]
    public void 未対応の操作IDは何もしない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var before = vm.Tabs.ToList();

        vm.ExecuteTabManagement("tab.unknown", vm.Tabs[0]);

        Assert.Equal(before, vm.Tabs);
    }

    [Fact]
    public void 一覧に無い基準タブでは何もしない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var stray = new TabViewModel("", new ShellOptions(), isSettingsTab: true);

        vm.ExecuteTabManagement("tab.close-unpinned", stray);

        Assert.Single(vm.Tabs);
    }

    [Fact]
    public void 設定のリセットは変更した設定を既定へ戻し表示言語を保ち既定の表示と並びを通知する()
    {
        var locale = LocalizationService.CurrentLocale;
        try
        {
            using var host = new MainWindowViewModelHost((settings, _) =>
            {
                settings.Locale = "en_US";
                settings.VideoSeekSeconds = 5;
                settings.OpenImagesInGallery = false;
                settings.OpenVideosInGallery = false;
                settings.SidebarTreeSyncActive = false;
                settings.RunTerminalAsAdmin = true;
                settings.ContextMenuStyle = nameof(ContextMenuStyle.System);
                settings.GalleryMlStrengthPercent = 40;
                settings.GalleryMlDenoise = "Strong";
                settings.NewFileItems = [new NewFileItemSetting { Name = "ログ", Extension = ".log" }];
            });
            var vm = host.ViewModel;
            var notified = new System.Collections.Concurrent.ConcurrentQueue<string?>();
            vm.PropertyChanged += (_, e) => notified.Enqueue(e.PropertyName);
            Assert.Equal(MlDenoise.Strong, GalleryMlService.Denoise);

            vm.ResetSettingsCommand.Execute(null);

            Assert.Equal(MlDenoise.None, GalleryMlService.Denoise);
            var saved = host.LoadSaved();
            Assert.Equal(
                ("en_US", 1.0, true, true, true, false, nameof(ContextMenuStyle.Modern), 100, "None"),
                (saved.Locale, saved.VideoSeekSeconds, saved.OpenImagesInGallery, saved.OpenVideosInGallery,
                    saved.SidebarTreeSyncActive, saved.RunTerminalAsAdmin, saved.ContextMenuStyle,
                    saved.GalleryMlStrengthPercent, saved.GalleryMlDenoise));
            Assert.Contains(nameof(vm.OptDefaultViewMode), notified);
            Assert.Contains(nameof(vm.OptDefaultSortKey), notified);
            Assert.Contains(nameof(vm.OptDefaultSortOrder), notified);
            string[] presets = ["Text", "Markdown", "Csv", "Sql", "Json", "Yaml", "Toml"];
            Assert.Equal(presets, vm.NewFileItems.Select(item => item.Setting.Preset));
            Assert.Equal(presets, saved.NewFileItems.Select(item => item.Preset));
        }
        finally
        {
            LocalizationService.SetLocale(locale);
        }
    }

    [Fact]
    public async Task フォルダー表示設定のリセットは開いているタブを既定の順へ並べ直しPCは並べて表示のままにする()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var folder = host.Temp.CreateSubDirectory("sorted");
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[20]);
        File.WriteAllBytes(Path.Combine(folder, "b.bin"), new byte[10]);
        var (_, tab) = await AddNavigatedTabAsync(host, "sorted");
        vm.OpenInNewTabBackground(FileSystemService.ComputerPath);
        var computer = vm.Tabs[^1];
        await computer.NavigateToAsync(FileSystemService.ComputerPath);
        tab.SetSort(SortKeys.Size, ascending: true);

        vm.ResetFolderViewSettingsCommand.Execute(null);

        Assert.Equal(
            (ViewMode.Tiles, "a.bin,b.bin"),
            (computer.ViewMode, string.Join(",", tab.Entries.Select(e => e.Name))));
    }

    [Fact]
    public async Task 設定のリセットは開いているタブの表示と列も既定に戻す()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var (_, tab) = await AddNavigatedTabAsync(host, "reset");
        tab.ViewMode = ViewMode.List;
        tab.SetSort(SortKeys.Size, ascending: false);
        (tab.ShowColCreated, tab.ShowColType) = (true, false);

        vm.ResetSettingsCommand.Execute(null);

        Assert.Equal((ViewMode.Details, SortKeys.Name, true), (tab.ViewMode, tab.SortKey, tab.SortAscendingFlag));
        Assert.Equal((true, false, true, true), (tab.ShowColModified, tab.ShowColCreated, tab.ShowColType, tab.ShowColSize));
        var saved = host.LoadSaved();
        Assert.Equal((true, false, true, true), (saved.ShowColModified, saved.ShowColCreated, saved.ShowColType, saved.ShowColSize));
    }

    [Fact]
    public async Task 表示方法を覚えていないフォルダーへ移動すると設定した既定の表示方法になる()
    {
        using var host = new MainWindowViewModelHost((settings, _) => settings.DefaultViewMode = nameof(ViewMode.List));
        var (_, tab) = await AddNavigatedTabAsync(host, "first");
        var second = host.Temp.CreateSubDirectory("second");

        await tab.NavigateToAsync(second);

        Assert.Equal((second, ViewMode.List), (tab.CurrentPath, tab.ViewMode));
    }

    [Fact]
    public async Task 大文字小文字だけの改名は配下を開いたタブとお気に入りの表記も変える()
    {
        using var host = new MainWindowViewModelHost((settings, temp) =>
            settings.Bookmarks = [new BookmarkNode { Path = temp.CreateSubDirectory("docs") }]);
        var vm = host.ViewModel;
        var (_, tab) = await AddNavigatedTabAsync(host, @"docs\inner");
        var oldPath = host.Temp.Combine("docs");
        var newPath = host.Temp.Combine("DOCS");
        await TempDirectory.MoveDirectoryWhenReleasedAsync(oldPath, host.Temp.Combine("moving"));
        await TempDirectory.MoveDirectoryWhenReleasedAsync(host.Temp.Combine("moving"), newPath);

        vm.FollowRename(oldPath, newPath);

        var expected = Path.Combine(newPath, "inner");
        await TestWait.WaitUntilAsync(() => tab.CurrentPath == expected, "タブが新しい表記へ移る");
        Assert.Equal((newPath, expected), (vm.BookmarkItems.Single().Path, tab.CurrentPath));
    }

    [Fact]
    public void 改名したフォルダーと配下はクイックアクセスの保存した位置に残る()
    {
        using var host = new MainWindowViewModelHost((settings, temp) => settings.QuickAccessOrder =
            [temp.Combine("docs"), temp.Combine(@"docs\inner"), temp.Combine("docs2")]);

        host.ViewModel.FollowRename(host.Temp.Combine("docs"), host.Temp.Combine("files"));

        Assert.Equal(
            [host.Temp.Combine("files"), host.Temp.Combine(@"files\inner"), host.Temp.Combine("docs2")],
            host.ViewModel.Settings.QuickAccessOrder);
    }

    private static (List<TabViewModel> Added, TabViewModel Last) AddTabs(MainWindowViewModelHost host, params string[] names)
    {
        var added = new List<TabViewModel>();
        foreach (var name in names)
        {
            host.ViewModel.OpenInNewTabBackground(host.Temp.CreateSubDirectory(name));
            added.Add(host.ViewModel.Tabs[^1]);
        }

        return (added, added[^1]);
    }

    private static async Task<(string Path, TabViewModel Tab)> AddNavigatedTabAsync(MainWindowViewModelHost host, string name)
    {
        var path = host.Temp.CreateSubDirectory(name);
        host.ViewModel.OpenInNewTabBackground(path);
        var tab = host.ViewModel.Tabs[^1];
        await tab.NavigateToAsync(path);
        return (path, tab);
    }

    [Fact]
    public async Task ドライブ直下の親フォルダーを開くはPCのタブを開く()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var anchor = vm.Tabs[0];
        await anchor.NavigateToAsync(Path.GetPathRoot(host.Temp.Root)!);

        vm.ExecuteTabManagement("tab.open-parent", anchor);

        Assert.Equal(2, vm.Tabs.Count);
        Assert.Equal(FileSystemService.ComputerPath, vm.SelectedTab!.CurrentPath);
    }

    [Fact]
    public void アプリ情報は設定タブが別のカテゴリで開いていても選ぶ()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;

        vm.OpenAboutCommand.Execute(null);

        Assert.True(vm.SelectedTab!.IsSettingsTab);
        Assert.Equal(7, vm.SettingsCategoryIndex);

        vm.SettingsCategoryIndex = 2;
        vm.SelectedTab = vm.Tabs[0];
        vm.OpenAboutCommand.Execute(null);

        Assert.True(vm.SelectedTab!.IsSettingsTab);
        Assert.Equal(7, vm.SettingsCategoryIndex);
    }
}
