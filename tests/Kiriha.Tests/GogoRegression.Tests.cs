using System.Globalization;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Kiriha.Views;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public sealed class PersistenceRegressionTests
{
    [Fact]
    public void 明示nullの設定コレクションを空へ正規化すること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(
            scope.SettingsPath,
            """{"PinnedPaths":null,"OpenTabPaths":null,"Bookmarks":null,"QuickAccessOrder":null}""");

        var settings = SettingsService.Load();

        Assert.Empty(settings.PinnedPaths);
        Assert.Empty(settings.OpenTabPaths);
        Assert.Empty(settings.Bookmarks);
        Assert.Empty(settings.QuickAccessOrder);
        Assert.True(settings.AvoidDuplicateTabs);
    }

    [Fact]
    public void タブ重複防止をOFFにした設定が保存されること()
    {
        using var scope = new AppStorageScope();
        SettingsService.Save(new AppSettings { AvoidDuplicateTabs = false });

        Assert.False(SettingsService.Load().AvoidDuplicateTabs);
    }

    [Theory]
    [InlineData("{ 壊れた license JSON")]
    [InlineData("null")]
    public void 壊れたライセンス本体を退避してバックアップから復旧すること(string broken)
    {
        using var scope = new AppStorageScope();
        var statePath = Path.Combine(scope.Directory, "license.json");
        File.WriteAllText(statePath, broken);
        File.WriteAllText(
            statePath + ".bak",
            """{"Key":"recoverable-key","MaxSeenUtc":"2026-01-01T00:00:00.0000000Z"}""");

        LicenseService.Initialize();

        var preserved = Assert.Single(Directory.GetFiles(scope.Directory, "license-*.corrupt.json"));
        Assert.Equal(broken, File.ReadAllText(preserved));
        var restored = JsonSerializer.Deserialize(
            File.ReadAllText(statePath), LicenseJsonContext.Default.PersistedLicense);
        Assert.NotNull(restored);
        Assert.Equal("recoverable-key", restored!.Key);
    }

    [Fact]
    public void ライセンス保存失敗時は候補キーを現在状態へ確定しないこと()
    {
        using var scope = new AppStorageScope();
        LicenseService.Initialize();
        var statePath = Path.Combine(scope.Directory, "license.json");
        File.Delete(statePath);
        Directory.CreateDirectory(statePath);
        var before = LicenseService.PersistedKeyForTests;

        var saved = LicenseService.PersistVerifiedActivation("verified-test-key", DateTime.UtcNow);

        Assert.False(saved);
        Assert.Equal(before, LicenseService.PersistedKeyForTests);
    }

}

public sealed class ActivationPipeRegressionTests
{
    [Fact]
    public async Task 起動通知のCRLF行を上限内で読めること()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("C:\\work\r\n"));
        using var reader = new StreamReader(stream);

        var line = await Program.ReadActivationLineAsync(reader, 32, CancellationToken.None);

        Assert.Equal(@"C:\work", line);
    }

    [Fact]
    public async Task 起動通知の一行が上限を超えたら拒否すること()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("1234\n"));
        using var reader = new StreamReader(stream);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Program.ReadActivationLineAsync(reader, 3, CancellationToken.None));
    }

    /// <summary>
    /// 待受パイプの所有者はトークンの Owner ではなく User SID であること。
    /// 昇格プロセスの Owner は BUILTIN\Administrators になるため、
    /// <c>PipeOptions.CurrentUserOnly</c> へ戻すとタスクマネージャーや管理者権限の Visual Studio から
    /// 「このフォルダを開く」で起動された Kiriha が常駐中の Kiriha へパスを渡せなくなる。
    /// </summary>
    [Fact]
    public void 待受パイプを昇格で値が変わらないUserSIDで保護すること()
    {
        using var server = Program.CreateActivationServer($"Kiriha.Activate.Test.{Guid.NewGuid():N}");
        using var identity = WindowsIdentity.GetCurrent();

        var owner = server.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;

        Assert.Equal(identity.User?.Value, owner?.Value);
    }

    /// <summary>
    /// 送信側は <c>PipeOptions.CurrentUserOnly</c> を使わず、接続後に自前で所有者を照合する。
    /// その照合が同一ユーザーの待受を正しく受け入れること（＝横取り防止を保ったまま昇格をまたげること）。
    /// </summary>
    [Fact]
    public async Task 同一ユーザーの待受へは所有者照合を通って接続できること()
    {
        var pipeName = $"Kiriha.Activate.Test.{Guid.NewGuid():N}";
        using var server = Program.CreateActivationServer(pipeName);
        var accepted = server.WaitForConnectionAsync();

        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.None);
        await client.ConnectAsync(5000);
        Program.EnsureActivationServerOwnedByCurrentUser(client);
        await accepted.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(server.IsConnected);
    }

    [Fact]
    public void 起動通知パイプ名はWindowsセッションごとに分離すること()
    {
        var first = Program.BuildActivationPipeName(1);
        var second = Program.BuildActivationPipeName(2);

        Assert.Equal("Kiriha.Activate.Session.1", first);
        Assert.Equal("Kiriha.Activate.Session.2", second);
        Assert.NotEqual(first, second);
    }
}

public sealed class PresentationRegressionTests
{
    [Fact]
    public void シェルパスは実在確認なしで正規化できること()
    {
        var result = WindowsPathIdentity.TryNormalizeShellPath(@"\\offline.invalid\share\", out var normalized);

        Assert.True(result);
        Assert.Equal(@"\\offline.invalid\share", normalized);
    }

    /// <summary>
    /// シェル verb の <c>"%1"</c> は対象が区切りで終わると <c>"C:\"</c> という形になり、
    /// <c>CommandLineToArgvW</c> が末尾の <c>\"</c> をエスケープと解釈して引数へ <c>"</c> を残す。
    /// ドライブ直下や共有ルートを「Kiriha で開く」から開いても目的の場所が出ない原因なので、
    /// 前後の引用符を落としてから正規化する。
    /// </summary>
    [Theory]
    [InlineData(@"C:""", @"C:\")]
    [InlineData(@"\\offline.invalid\share""", @"\\offline.invalid\share")]
    [InlineData(@"C:\work\sub""", @"C:\work\sub")]
    [InlineData(@"""C:\work\sub""", @"C:\work\sub")]
    public void シェル引数に紛れ込む引用符を落として正規化すること(string argument, string expected)
    {
        var result = WindowsPathIdentity.TryNormalizeShellPath(argument, out var normalized);

        Assert.True(result);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public void 日時表示は現在カルチャの短い日時書式を使うこと(string cultureName)
    {
        CultureScope.With(cultureName, () =>
        {
            var value = new DateTime(2026, 7, 25, 21, 5, 0);
            var entry = new FileSystemEntry
            {
                Name = "sample.txt",
                DisplayName = "sample.txt",
                FullPath = @"C:\sample.txt",
                IsDirectory = false,
                Modified = value,
                Created = value,
            };
            var culture = CultureInfo.GetCultureInfo(cultureName);

            Assert.Equal(value.ToString("g", culture), entry.ModifiedText);
            Assert.Equal(value.ToString("g", culture), entry.CreatedText);
        });
    }
}

public sealed class ShellContextMenuRegressionTests
{
    [Fact]
    public void 同一親フォルダーの表記揺れを許可すること()
    {
        var actual = WindowsPathIdentity.HaveSameParentDirectory(
            [@"C:\Work\one.txt", @"c:/work/two.txt"]);

        Assert.True(actual);
    }

    [Theory]
    [InlineData(@"C:\Work\one.txt", @"C:\Other\two.txt")]
    [InlineData(@"C:\", @"D:\")]
    public void 親フォルダーが異なる複数項目はシェルメニューから除外すること(string first, string second)
    {
        var actual = WindowsPathIdentity.HaveSameParentDirectory([first, second]);

        Assert.False(actual);
    }

    [Fact]
    public void 単一のシェル名前空間項目は従来どおり許可すること()
    {
        var actual = WindowsPathIdentity.HaveSameParentDirectory([@"::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"]);

        Assert.True(actual);
    }

    [Fact]
    public void Windows標準メニューは名前の変更を要求できること()
        => Assert.Equal(0x0010u, ShellContextMenuService.CreateQueryContextMenuFlags(extendedVerbs: false));

    [Fact]
    public void Shift付きWindows標準メニューは拡張verbも要求すること()
        => Assert.Equal(0x0110u, ShellContextMenuService.CreateQueryContextMenuFlags(extendedVerbs: true));
}

public sealed class ClipboardRegressionTests
{
    [Fact]
    public void クリップボードが一時的に使用中なら成功まで再試行すること()
    {
        var attempts = 0;
        var waits = new List<int>();

        var opened = ClipboardFileService.OpenClipboardWithRetry(
            () => ++attempts == 3,
            waits.Add);

        Assert.True(opened);
        Assert.Equal(3, attempts);
        Assert.Equal([10, 10], waits);
    }

    [Fact]
    public void クリップボードを開けない場合は有限回で停止すること()
    {
        var attempts = 0;
        var waits = new List<int>();

        var opened = ClipboardFileService.OpenClipboardWithRetry(
            () =>
            {
                attempts++;
                return false;
            },
            waits.Add);

        Assert.False(opened);
        Assert.Equal(6, attempts);
        Assert.Equal([10, 10, 10, 10, 10], waits);
    }
}

[Collection(AppStorageCollection.Name)]
public sealed class FileListOperationRegressionTests
{
    [Fact]
    public void 同じパスの固定タブを通常タブの統合先にすること()
    {
        var options = new ShellOptions();
        var source = TabViewModel.CreateDropPreview(@"C:\Work", options);
        var pinned = TabViewModel.CreateDropPreview(@"c:/work", options);
        pinned.IsPinned = true;

        try
        {
            Assert.Same(
                pinned,
                MainWindowViewModel.FindPinnedDuplicateTab([source, pinned], source, avoidDuplicateTabs: true));
        }
        finally
        {
            source.Detach();
            pinned.Detach();
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void 設定OFFまたは固定元または通常候補では統合しないこと(
        bool optionEnabled,
        bool sourcePinned,
        bool candidatePinned)
    {
        var options = new ShellOptions();
        var source = TabViewModel.CreateDropPreview(@"C:\Work", options);
        var candidate = TabViewModel.CreateDropPreview(@"C:\Work", options);
        source.IsPinned = sourcePinned;
        candidate.IsPinned = candidatePinned;

        try
        {
            Assert.Null(MainWindowViewModel.FindPinnedDuplicateTab(
                [source, candidate], source, optionEnabled));
        }
        finally
        {
            source.Detach();
            candidate.Detach();
        }
    }

    [Fact]
    public void 別パスの固定タブには統合しないこと()
    {
        var options = new ShellOptions();
        var source = TabViewModel.CreateDropPreview(@"C:\Work", options);
        var pinned = TabViewModel.CreateDropPreview(@"C:\Other", options);
        pinned.IsPinned = true;

        try
        {
            Assert.Null(MainWindowViewModel.FindPinnedDuplicateTab(
                [source, pinned], source, avoidDuplicateTabs: true));
        }
        finally
        {
            source.Detach();
            pinned.Detach();
        }
    }

    [Theory]
    [InlineData(@"C:\photos", @"C:\photos", true)]
    [InlineData(@"C:\photos", @"C:\photos\2026\image.jpg", true)]
    [InlineData(@"C:\photos", @"C:\photos2\image.jpg", false)]
    [InlineData(@"C:/photos/", @"C:\photos\child", true)]
    public void 自分自身または子孫へのドロップをパス境界込みで判定すること(
        string source,
        string destination,
        bool expected)
        => Assert.Equal(expected, WindowsPathIdentity.IsSelfOrDescendant(source, destination));

    [Fact]
    public void タブへ開く候補は実在フォルダーだけに限定すること()
    {
        using var temp = new TempDirectory("drop-tabs");
        var folder = temp.CreateSubDirectory("folder");
        var file = temp.CreateFile("file.txt");

        var actual = MainWindowViewModel.FilterExistingFolderPaths([file, folder, folder]);

        Assert.Equal([folder], actual);
    }

    [Fact]
    public async Task ファイルパスへの移動は親フォルダーを開いて対象を選択すること()
    {
        using var temp = new TempDirectory("file-navigation");
        var file = temp.CreateFile("target.txt");
        var tab = new TabViewModel(FileSystemService.ComputerPath, new ShellOptions());

        try
        {
            await tab.NavigateToAsync(file, record: false);

            Assert.Equal(temp.Root, tab.CurrentPath);
            Assert.Equal(file, tab.SelectedEntry?.FullPath);
            Assert.Equal([file], tab.Selection.Select(entry => entry.FullPath));
        }
        finally
        {
            tab.Detach();
        }
    }

    [Theory]
    [InlineData(false, false, @"C:\work", true)]
    [InlineData(false, true, @"C:\work\recent.txt", false)]
    [InlineData(true, false, "shell:RecycleBinFolder", false)]
    [InlineData(false, false, "", false)]
    public void サイドバーのドロップ先は実フォルダー項目だけに限定すること(
        bool isShellCommand,
        bool isFile,
        string path,
        bool expected)
    {
        var link = new SidebarLink
        {
            Name = "target",
            Path = path,
            Icon = "folder",
            IsShellCommand = isShellCommand,
            IsFile = isFile,
        };

        Assert.Equal(expected, MainWindow.IsSidebarFileDropTarget(link));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void サイドバー右クリックは最近使ったファイルをフォルダー扱いしないこと(
        bool isFile,
        bool expected)
    {
        var link = new SidebarLink
        {
            Name = "target",
            Path = isFile ? @"C:\work\recent.txt" : @"C:\work",
            Icon = isFile ? "file" : "folder",
            IsFile = isFile,
        };

        Assert.Equal(expected, MainWindow.AreSidebarContextPathsDirectories(link));
    }

    [Theory]
    [InlineData(@"C:\A", 3, @"C:\B", @"C:\C", @"C:\A")]
    [InlineData(@"C:\C", 1, @"C:\A", @"C:\C", @"C:\B")]
    [InlineData(@"C:\B", 2, @"C:\A", @"C:\B", @"C:\C")]
    public void クイックアクセスの既存ピンを境界位置へ並べ替えること(
        string dragged,
        int insertionIndex,
        params string[] expected)
    {
        var actual = MainWindowViewModel.ReorderQuickAccessPaths(
            [@"C:\A", @"C:\B", @"C:\C"], dragged, insertionIndex);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void クイックアクセスへ新しいピンを指定境界へ挿入すること()
    {
        var actual = MainWindowViewModel.ReorderQuickAccessPaths(
            [@"C:\A", @"C:\B", @"C:\C"], @"C:\X", 1);

        Assert.Equal([@"C:\A", @"C:\X", @"C:\B", @"C:\C"], actual);
    }

    [Fact]
    public void ピン操作は既存項目を移動せず未登録パスだけを返すこと()
    {
        var actual = MainWindowViewModel.SelectNewQuickAccessPaths(
            [@"C:\A", @"C:\B"],
            [@"c:\A", @"C:\X", @"C:\X", @"C:\Y"]);

        Assert.Equal([@"C:\X", @"C:\Y"], actual);
    }

    [Theory]
    [InlineData(99, 100, 20, false)]
    [InlineData(100, 100, 20, true)]
    [InlineData(120, 100, 20, true)]
    [InlineData(121, 100, 20, false)]
    public void ピン0件ではクイックアクセス見出しを先頭挿入帯にすること(
        double pointerY,
        double headerTop,
        double headerHeight,
        bool expected)
        => Assert.Equal(
            expected,
            MainWindow.IsWithinEmptyQuickAccessDropZone(pointerY, headerTop, headerHeight));

    [Fact]
    public void クイックアクセス操作は専用STAスレッドで実行すること()
    {
        var result = QuickAccessService.ExecuteOnStaThread(
            () => Thread.CurrentThread.GetApartmentState(),
            TimeSpan.FromSeconds(1),
            "Kiriha.Tests-QuickAccessSta");

        Assert.True(result.Completed);
        Assert.Null(result.Error);
        Assert.Equal(ApartmentState.STA, result.Value);
    }

    [Fact]
    public void クイックアクセス操作はShell停止時に期限内で戻ること()
    {
        var result = QuickAccessService.ExecuteOnStaThread(
            () =>
            {
                Thread.Sleep(200);
                return true;
            },
            TimeSpan.FromMilliseconds(10),
            "Kiriha.Tests-QuickAccessTimeout");

        Assert.False(result.Completed);
        Assert.Null(result.Error);
    }

    [Fact]
    public void 保存したクイックアクセス順をWindows側の項目集合へ適用すること()
    {
        var actual = MainWindowViewModel.OrderQuickAccessFolders(
            [("A", @"C:\A"), ("B", @"C:\B"), ("C", @"C:\C"), ("D", @"C:\D")],
            [@"c:\C", @"C:\A"]);

        Assert.Equal([@"C:\C", @"C:\A", @"C:\B", @"C:\D"], actual.Select(item => item.Path));
    }

    [Fact]
    public void 成功したクイックアクセス空一覧へフォールバック項目を足さないこと()
    {
        var snapshot = QuickAccessService.CreateSuccessfulSnapshotForTests([], []);

        Assert.True(snapshot.IsLive);
        Assert.Empty(snapshot.Folders);
        Assert.Empty(snapshot.RecentFiles);
    }

    [Theory]
    [InlineData(0x60000000u, 1)]
    [InlineData(0x40000000u, 2)]
    [InlineData(0x60400000u, 2)]
    [InlineData(0x20000000u, 0)]
    public void Shell属性で実フォルダーとファイルを存在確認なしに分類すること(
        uint attributes,
        int expected)
        => Assert.Equal(expected, (int)QuickAccessService.ClassifyAttributes(attributes));

    [Fact]
    public void 複数ピン留めの未反映項目をすべて補うこと()
    {
        List<(string Name, string Path)> folders = [("A", @"C:\A")];

        MainWindowViewModel.ApplyQuickAccessExpectation(
            folders, [@"C:\A", @"C:\B", @"C:\C"], expectedPresent: true);

        Assert.True(MainWindowViewModel.QuickAccessExpectationSatisfied(
            folders, [@"c:\A", @"C:\B", @"C:\C"], expectedPresent: true));
        Assert.Equal([@"C:\A", @"C:\B", @"C:\C"], folders.Select(folder => folder.Path));
    }

    [Fact]
    public void 複数ピン留め解除の残留項目をすべて除くこと()
    {
        List<(string Name, string Path)> folders =
            [("A", @"C:\A"), ("B", @"C:\B"), ("C", @"C:\C")];

        MainWindowViewModel.ApplyQuickAccessExpectation(
            folders, [@"c:\A", @"C:\C"], expectedPresent: false);

        Assert.True(MainWindowViewModel.QuickAccessExpectationSatisfied(
            folders, [@"C:\A", @"C:\C"], expectedPresent: false));
        Assert.Equal([@"C:\B"], folders.Select(folder => folder.Path));
    }

    [Fact]
    public void PC一覧のドライブ行はドロップ先として解決すること()
        => Assert.Equal(
            @"D:\",
            MainWindow.ResolveFileListDropTargetPath("", @"D:\", true, null));

    /// <summary>リンク先をフォルダーとしてたどれないショートカット（ファイルへのリンク・リンク切れ）は、
    /// 他のファイル行と同じく現在のフォルダーへ落とす。解決が終わっていないだけの状態は
    /// <c>MainWindow.CompleteFileDropAsync</c> が待つので、ここへは来ない。</summary>
    [Fact]
    public void リンク先をたどれないショートカット行は現在のフォルダーへ落とすこと()
        => Assert.Equal(
            @"C:\work",
            MainWindow.ResolveFileListDropTargetPath(
                @"C:\work", @"C:\work\target.lnk", false, null));

    [Fact]
    public void 解決済みのフォルダーショートカット行はリンク先へ落とすこと()
        => Assert.Equal(
            @"D:\target",
            MainWindow.ResolveFileListDropTargetPath(
                @"C:\work", @"C:\work\target.lnk", false, @"D:\target"));

    // Uri の LocalPath を取り出す製品コード（Explorer の LocationURL 変換）で、
    // エスケープされた予約文字（# / % / ?）が欠落・二重解除されずにパスへ戻ることを確かめる。
    [Theory]
    [InlineData("file:///C:/temp/song%20%231.mp3", @"C:\temp\song #1.mp3")]
    [InlineData("file:///C:/temp/percent%2525.txt", @"C:\temp\percent%25.txt")]
    [InlineData("file:///C:/temp/query%3F.txt", @"C:\temp\query?.txt")]
    public void LocationURLの変換は予約文字をパスから欠落させないこと(string locationUrl, string expected)
    {
        Assert.True(SteamScreenshotExplorerBridge.TryConvertLocationUrlToPath(locationUrl, out var path));
        Assert.Equal(expected, path);
    }

    [Fact]
    public void 表示モード切替は複数選択の復元を要求すること()
    {
        using var scope = new AppStorageScope();
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true);
        FileSystemEntry[] selection =
        [
            new() { Name = "a.txt", DisplayName = "a.txt", FullPath = @"C:\work\a.txt", IsDirectory = false },
            new() { Name = "b.txt", DisplayName = "b.txt", FullPath = @"C:\work\b.txt", IsDirectory = false },
        ];
        tab.SetSelection(selection);
        IReadOnlyList<FileSystemEntry>? requested = null;
        void Capture(TabViewModel owner, IReadOnlyList<FileSystemEntry> entries)
        {
            if (ReferenceEquals(owner, tab)) requested = entries;
        }

        TabViewModel.SelectionRestoreRequested += Capture;
        try
        {
            tab.ViewMode = ViewMode.List;
        }
        finally
        {
            TabViewModel.SelectionRestoreRequested -= Capture;
        }

        Assert.Equal(selection, requested);
    }

    [Fact]
    public void 同一フォルダーへのコピードロップは自動リネーム対象として残すこと()
    {
        var source = @"C:\work\sample.txt";

        var (effective, renameOnCollision) = TabViewModel.PrepareDropOperation(
            [source], @"C:\work", move: false);

        Assert.Equal([source], effective);
        Assert.True(renameOnCollision);
    }

    [Fact]
    public void 同一フォルダーへの移動ドロップだけを除外すること()
    {
        var (effective, renameOnCollision) = TabViewModel.PrepareDropOperation(
            [@"C:\work\same.txt", @"C:\other\move.txt"], @"C:\work", move: true);

        Assert.Equal([@"C:\other\move.txt"], effective);
        Assert.False(renameOnCollision);
    }

    [Theory]
    [InlineData(@"C:\photos", @"C:\photos", @"D:\archive", @"D:\archive\photos")]
    [InlineData(@"C:\photos", @"C:\photos\2026", @"D:\archive", @"D:\archive\photos\2026")]
    public void 表示中フォルダーまたは祖先の移動後パスを追跡すること(
        string source,
        string currentPath,
        string destination,
        string expected)
        => Assert.Equal(
            expected,
            TabViewModel.ResolveMovedCurrentPath([source], currentPath, destination, move: true));

    [Fact]
    public void 移動先の新パスが見つからない場合は移動先フォルダーへ戻ること()
    {
        var existing = new HashSet<string>(WindowsPathIdentity.Instance) { @"D:\archive" };

        var actual = TabViewModel.ResolveMovedFolderNavigationTarget(
            @"D:\archive\photos", @"D:\archive", @"C:\photos", existing.Contains);

        Assert.Equal(@"D:\archive", actual);
    }
}
