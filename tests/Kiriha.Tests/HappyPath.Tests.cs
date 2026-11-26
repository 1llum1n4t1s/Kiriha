using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

// 🌱 正常系（Happy Path）: 典型的な使い方で期待どおり動くことを保証する基礎テスト。
// @happypath

/// <summary>
/// パス同一性の正本。タブ重複判定・選択復元・フォルダー監視キーがすべてここに依存するため、
/// 別のパスの判定を確認する。
/// </summary>
public class WindowsPathIdentityHappyTests
{
    [Fact]
    public void 異なるフォルダーのとき別のパスと判定すること()
    {
        Assert.False(WindowsPathIdentity.Instance.Equals(@"C:\Temp\Work", @"C:\Temp\Work2"));
        Assert.False(WindowsPathIdentity.Instance.Equals(@"C:\Temp", @"D:\Temp"));
    }
}

/// <summary>一覧で文字を打ったときの先頭一致ジャンプ（エクスプローラー互換）の移動先。</summary>
public class TypeAheadHappyTests
{
    // C:\Windows の並びを模した一覧（表示名の先頭一致で移動する）
    private static readonly IReadOnlyList<FileSystemEntry> Entries =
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
        => Kiriha.ViewModels.TabViewModel.FindTypeAheadIndex(Entries, prefix, currentIndex);

    [Fact]
    public void SからOと打つと先頭一致でSoftwareDistributionへ移ること()
    {
        // S → 最初の s 始まり（security）へ移り、続けて O を打つと "so" の一致先へ進む
        var afterS = Find("s", -1);
        Assert.Equal("security", Entries[afterS].DisplayName);

        var afterSo = Find("so", afterS);
        Assert.Equal("SoftwareDistribution", Entries[afterSo].DisplayName);
    }

    [Fact]
    public void 打ち足した文字列が今の行にも一致するならその場に留まること()
    {
        // SoftwareDistribution を選んだ状態で "sof" まで打っても動かない（絞り込みの継続）
        var index = Array.FindIndex(Entries.ToArray(), e => e.DisplayName == "SoftwareDistribution");
        Assert.Equal(index, Find("sof", index));
    }

    [Fact]
    public void 同じ文字を続けて打つと次の候補へ送られること()
    {
        Assert.Equal("security", Entries[Find("s", -1)].DisplayName);
        Assert.Equal("ServiceProfiles", Entries[Find("ss", 1)].DisplayName);
        Assert.Equal("servicing", Entries[Find("sss", 2)].DisplayName);
    }

    [Fact]
    public void 一文字は常に次の候補へ進み末尾まで行くと先頭へ回り込むこと()
    {
        // System32（最後の s 始まり）から "s" を打つと security へ戻る
        var last = Array.FindIndex(Entries.ToArray(), e => e.DisplayName == "System32");
        Assert.Equal("security", Entries[Find("s", last)].DisplayName);
    }

    [Fact]
    public void 大文字小文字を区別せずに一致すること()
        => Assert.Equal("SoftwareDistribution", Entries[Find("SOFT", -1)].DisplayName);

    [Fact]
    public void 該当がないときは移動しないこと()
    {
        Assert.Equal(-1, Find("zz", -1));
        Assert.Equal(-1, Find("", 0));
        Assert.Equal(-1, Kiriha.ViewModels.TabViewModel.FindTypeAheadIndex([], "s", -1));
    }
}

/// <summary>フォルダー列挙。実際に一時ディレクトリを作って検証する（実ユーザーのデータには触れない）。</summary>
public class FileSystemServiceHappyTests
{
    [Fact]
    public void 通常のフォルダーを列挙するとフォルダーがファイルより先に並ぶこと()
    {
        using var temp = new TempDirectory("enumerate");
        temp.CreateSubDirectory("sub1");
        temp.CreateSubDirectory("sub2");
        temp.CreateFile("memo.txt", size: 10);

        var entries = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowExtensions = true });

        Assert.Equal(3, entries.Count);
        Assert.Equal(new[] { true, true, false }, entries.Select(x => x.IsDirectory));
        Assert.Equal("memo.txt", entries[2].Name);
        Assert.Equal(10L, entries[2].Size);
        Assert.Equal(temp.Combine("memo.txt"), entries[2].FullPath);
        Assert.Null(entries[0].Size);
    }

    [Fact]
    public void ShowHiddenがONのときだけ隠し項目を含めること()
    {
        using var temp = new TempDirectory("hidden");
        temp.CreateFile("visible.txt");
        temp.CreateFile("secret.txt", hidden: true);
        temp.CreateSubDirectory("hiddenDir", hidden: true);

        var without = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowHidden = false, ShowExtensions = true });
        var with = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowHidden = true, ShowExtensions = true });

        Assert.Equal(new[] { "visible.txt" }, without.Select(x => x.Name));
        Assert.Equal(
            new[] { "hiddenDir", "secret.txt", "visible.txt" },
            with.Select(x => x.Name).Order(StringComparer.OrdinalIgnoreCase));
        Assert.True(with.Single(x => x.Name == "secret.txt").IsHidden);
    }

    [Fact]
    public void ShowExtensionsがOFFのとき表示名だけ拡張子なしになること()
    {
        using var temp = new TempDirectory("extension");
        temp.CreateFile("report.final.txt");

        var hiddenExt = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowExtensions = false }).Single();
        var shownExt = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowExtensions = true }).Single();

        Assert.Equal("report.final.txt", hiddenExt.Name);
        Assert.Equal("report.final", hiddenExt.DisplayName);
        Assert.Equal("report.final.txt", shownExt.DisplayName);
    }

    [Fact]
    public void ComputerPathを渡すとドライブ一覧を返すこと()
        => CultureScope.With("", () =>
        {
            var entries = FileSystemService.GetEntries(FileSystemService.ComputerPath, new ShellOptions());

            Assert.NotEmpty(entries);
            Assert.All(entries, x =>
            {
                Assert.True(x.IsDrive);
                Assert.True(x.IsDirectory);
                // 「空き領域 180 GB/475 GB」形式。単位付きの数値は Windows の
                // StrFormatByteSize が作るのでここでは書式だけ確かめる。
                Assert.StartsWith("空き領域 ", x.SizeText);
                Assert.Contains("/", x.SizeText);
                Assert.InRange(x.DriveUsedPercent, 0.0, 100.0);
            });
            Assert.Contains(
                entries,
                x => string.Equals(x.FullPath, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase));
        });
}

/// <summary>「PC」（ドライブ一覧）もお気に入りとして扱える。</summary>
/// <remarks>
/// 「PC」は実体を持たずパスが空文字なので、「パスの長さ＝実体の有無」で判断している場所に紛れ込むと
/// 登録済みでも見つけられなくなる。そうなるとドロップのたびに同じ「PC」が増えていく
/// （重複判定は <see cref="MainWindowViewModel.FindBookmarkByPath"/> に乗っている）。
/// </remarks>
public class ComputerBookmarkHappyTests
{
    [Fact]
    public void 登録済みのPCはパスから見つけられる()
    {
        List<BookmarkNode> list =
            [new BookmarkNode { Path = @"C:\dev" }, new BookmarkNode { Name = "PC", Path = "" }];

        var found = MainWindowViewModel.FindBookmarkByPath(list, "");

        Assert.NotNull(found);
        Assert.Equal("PC", found!.DisplayName);
    }

    [Fact]
    public void グループ分けフォルダーはPCの検索に引っかからない()
    {
        // Path が null のグループ分けフォルダーは実体を指さないので、空文字の検索の対象外
        List<BookmarkNode> list = [new BookmarkNode { Name = "仕事", Children = [] }];

        Assert.Null(MainWindowViewModel.FindBookmarkByPath(list, ""));
    }
}

/// <summary>
/// お気に入りが settings.json を往復しても壊れない。
/// </summary>
/// <remarks>
/// <see cref="BookmarkNode.Path"/> を <c>[ObservableProperty]</c> にした瞬間、MVVM Toolkit が生成した
/// プロパティを System.Text.Json のジェネレーターが見られず、保存時に Path が丸ごと消えた（2026-08-08、
/// 開発機の登録済みお気に入りを実際に失った）。ソースジェネレーター同士は互いの出力を見られないので、
/// 保存対象のプロパティを生成に頼ると同じことが起きる。ここはその番人。
/// </remarks>
[Collection(AppStorageCollection.Name)]
public class BookmarkNodeSerializationTests
{
    [Fact]
    public void 保存して読み直してもリンク先パスが残る()
    {
        using var scope = new AppStorageScope();
        var settings = new AppSettings
        {
            Bookmarks =
            [
                new BookmarkNode { Path = @"C:\dev\Kiriha", ResolvedDisplayName = "表示専用" },
                new BookmarkNode { Name = "PC", Path = "" },
                new BookmarkNode { Name = "仕事", Children = [new BookmarkNode { Path = @"C:\dev\Komorebi" }] },
            ],
        };

        SettingsService.Save(settings);
        var loaded = SettingsService.Load();

        Assert.Equal(@"C:\dev\Kiriha", loaded.Bookmarks[0].Path);
        Assert.Null(loaded.Bookmarks[0].ResolvedDisplayName);
        Assert.Equal("Kiriha", loaded.Bookmarks[0].DisplayName);
        Assert.Equal("", loaded.Bookmarks[1].Path);
        Assert.Equal("PC", loaded.Bookmarks[1].DisplayName);
        Assert.Equal(@"C:\dev\Komorebi", loaded.Bookmarks[2].Children![0].Path);
    }
}

/// <summary>リネームでお気に入りの登録パスが追従する。</summary>
public class BookmarkPathFollowHappyTests
{
    [Fact]
    public void 同じパスの登録が新しいパスへ付け替わる()
    {
        var node = new BookmarkNode { Path = @"C:\dev\old" };
        List<BookmarkNode> list = [node];

        Assert.True(MainWindowViewModel.UpdateBookmarkPaths(list, @"C:\dev\old", @"C:\dev\new"));
        Assert.Equal(@"C:\dev\new", node.Path);
    }

    [Fact]
    public void 親フォルダーのリネームで配下の登録も付け替わる()
    {
        var child = new BookmarkNode { Path = @"C:\dev\old\sub\deep" };
        List<BookmarkNode> list = [new BookmarkNode { Name = "g", Children = [child] }];

        Assert.True(MainWindowViewModel.UpdateBookmarkPaths(list, @"C:\dev\old", @"C:\dev\new"));
        Assert.Equal(@"C:\dev\new\sub\deep", child.Path);
    }

    [Fact]
    public void 名前が前方一致しただけの別フォルダーは巻き込まない()
    {
        // C:\dev\old2 は C:\dev\old の配下ではない
        var sibling = new BookmarkNode { Path = @"C:\dev\old2" };
        List<BookmarkNode> list = [sibling];

        Assert.False(MainWindowViewModel.UpdateBookmarkPaths(list, @"C:\dev\old", @"C:\dev\new"));
        Assert.Equal(@"C:\dev\old2", sibling.Path);
    }
}
