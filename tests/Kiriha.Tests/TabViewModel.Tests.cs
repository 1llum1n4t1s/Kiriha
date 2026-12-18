using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>タブの ViewModel（<see cref="TabViewModel"/>）。移動・先頭一致ジャンプ・表示設定の適用・フォルダー作成。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class TabViewModelTests
{
    // C:\Windows の並びを模した一覧（表示名の先頭一致で移動する）
    private static readonly IReadOnlyList<FileSystemEntry> TypeAheadEntries =
    [
        Folder("Fonts"), Folder("security"), Folder("ServiceProfiles"), Folder("servicing"),
        Folder("Setup"), Folder("SoftwareDistribution"), Folder("System32"), Folder("Web"),
    ];

    private static FileSystemEntry Folder(string name) => new()
    {
        Name = name,
        DisplayName = name,
        FullPath = @"C:\Windows\" + name,
        IsDirectory = true,
    };

    private static int Find(string prefix, int currentIndex)
        => TabViewModel.FindTypeAheadIndex(TypeAheadEntries, prefix, currentIndex);

    // ---- 一覧で文字を打ったときの先頭一致ジャンプ（エクスプローラー互換）----

    [Fact]
    public void SからOと打つと先頭一致でSoftwareDistributionへ移ること()
    {
        // S → 最初の s 始まり（security）へ移り、続けて O を打つと "so" の一致先へ進む
        var afterS = Find("s", -1);
        Assert.Equal("security", TypeAheadEntries[afterS].DisplayName);

        var afterSo = Find("so", afterS);
        Assert.Equal("SoftwareDistribution", TypeAheadEntries[afterSo].DisplayName);
    }

    [Fact]
    public void 打ち足した文字列が今の行にも一致するならその場に留まること()
    {
        // SoftwareDistribution を選んだ状態で "sof" まで打っても動かない（絞り込みの継続）
        var index = Array.FindIndex(TypeAheadEntries.ToArray(), e => e.DisplayName == "SoftwareDistribution");
        Assert.Equal(index, Find("sof", index));
    }

    [Fact]
    public void 同じ文字を続けて打つと次の候補へ送られること()
    {
        Assert.Equal("security", TypeAheadEntries[Find("s", -1)].DisplayName);
        Assert.Equal("ServiceProfiles", TypeAheadEntries[Find("ss", 1)].DisplayName);
        Assert.Equal("servicing", TypeAheadEntries[Find("sss", 2)].DisplayName);
    }

    [Fact]
    public void 一文字は常に次の候補へ進み末尾まで行くと先頭へ回り込むこと()
    {
        // System32（最後の s 始まり）から "s" を打つと security へ戻る
        var last = Array.FindIndex(TypeAheadEntries.ToArray(), e => e.DisplayName == "System32");
        Assert.Equal("security", TypeAheadEntries[Find("s", last)].DisplayName);
    }

    [Fact]
    public void 大文字小文字を区別せずに一致すること()
        => Assert.Equal("SoftwareDistribution", TypeAheadEntries[Find("SOFT", -1)].DisplayName);

    [Fact]
    public void 該当がないときは移動しないこと()
    {
        Assert.Equal(-1, Find("zz", -1));
        Assert.Equal(-1, Find("", 0));
        Assert.Equal(-1, TabViewModel.FindTypeAheadIndex([], "s", -1));
    }

    // ---- 表示設定・フォルダー作成・移動 ----

    /// @severity=high
    /// @description Enum.TryParse が受け入れる未定義の数値文字列で、一覧の全表示モードを
    /// false にしないこと。
    [Fact]
    public void 未定義の表示モードは現在の有効な表示を維持すること()
    {
        var tab = new TabViewModel("", new ShellOptions(), isSettingsTab: true)
        {
            ViewMode = ViewMode.List,
        };

        tab.ApplyFolderViewSettings(new FolderViewSettings { ViewMode = "999" });

        Assert.Equal(ViewMode.List, tab.ViewMode);
        Assert.True(tab.IsListView);
    }

    [Fact]
    public void 競合した新規フォルダーは別名で作成すること()
    {
        using var temp = new TempDirectory("unique-directory");
        var existing = temp.CreateSubDirectory("新しいフォルダー");
        var marker = Path.Combine(existing, "other-process.txt");
        File.WriteAllText(marker, "keep");

        var created = TabViewModel.CreateUniqueDirectory(temp.Root, "新しいフォルダー");

        Assert.Equal(temp.Combine("新しいフォルダー (2)"), created);
        Assert.True(Directory.Exists(created));
        Assert.Equal("keep", File.ReadAllText(marker));
    }

    [Fact]
    public void 競合した新規ファイルは拡張子の前に番号を付けて作成すること()
    {
        using var temp = new TempDirectory("unique-file");
        var existing = temp.Combine("新しいテキスト ドキュメント.txt");
        File.WriteAllText(existing, "keep");

        var created = TabViewModel.CreateUniqueFile(temp.Root, "新しいテキスト ドキュメント", ".txt");

        Assert.Equal(
            (temp.Combine("新しいテキスト ドキュメント (2).txt"), 0L, "keep"),
            (created, new FileInfo(created).Length, File.ReadAllText(existing)));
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
}
