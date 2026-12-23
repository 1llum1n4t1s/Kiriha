using System.Collections.Concurrent;
using System.Text.Json;
using Kiriha.Models;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// 設定の読み書き（<see cref="SettingsService"/>）。壊れ耐性・正規化・並行保存のアトミック性・お気に入りの往復を確かめる。
/// 実ユーザーのデータは <see cref="AppStorageScope"/> で隔離する。
/// </summary>
[Collection(AppStorageCollection.Name)]
public class SettingsServiceTests
{
    // ---- 壊れ耐性（chaos）----

    /// @severity=high
    [Fact]
    public void 壊れた設定ファイルはcorruptJsonへ退避されること()
    {
        using var scope = new AppStorageScope();
        const string broken = "{ \"StartupPath\": ";
        File.WriteAllText(scope.SettingsPath, broken);

        _ = SettingsService.Load();

        var preserved = Directory.GetFiles(scope.Directory, "settings-*.corrupt.json");
        var path = Assert.Single(preserved);
        Assert.Equal(broken, File.ReadAllText(path));
        // 退避しても原本は消さない（次回起動でも同じ判断ができる）
        Assert.True(File.Exists(scope.SettingsPath));
    }

    /// @severity=high
    [Fact]
    public void 壊れた設定ファイルはバックアップから復旧されること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath, "{ 壊れた JSON");
        File.WriteAllText(
            scope.SettingsPath + ".bak",
            """{"StartupPath":"D:\\backup","SidebarWidth":321,"CheckUpdatesOnStartup":false}""");

        var settings = SettingsService.Load();

        Assert.Equal(@"D:\backup", settings.StartupPath);
        Assert.Equal(321, settings.SidebarWidth);
        Assert.False(settings.CheckUpdatesOnStartup);
    }

    /// @severity=med
    [Fact]
    public void 本体とバックアップの両方が壊れていても既定値を返すこと()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath, "{ 壊れた JSON");
        File.WriteAllText(scope.SettingsPath + ".bak", "これも JSON ではない");

        var settings = SettingsService.Load();

        Assert.Equal("Details", settings.DefaultViewMode);
    }

    /// @severity=med
    [Fact]
    public void 設定ファイルが無いときは退避せず既定値を返すこと()
    {
        using var scope = new AppStorageScope();

        var settings = SettingsService.Load();

        Assert.True(settings.RememberWindowBounds);
        Assert.Empty(Directory.GetFiles(scope.Directory, "settings-*.corrupt.json"));
    }

    /// @severity=low
    [Fact]
    public void 中身がnullの設定ファイルは退避せず既定値を返すこと()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath, "null");

        var settings = SettingsService.Load();

        Assert.Equal("Details", settings.DefaultViewMode);
        Assert.Empty(Directory.GetFiles(scope.Directory, "settings-*.corrupt.json"));
    }

    /// <summary>Save の File.Replace が本体を .bak へ移した直後に落ちると「本体なし + 正常な .bak」だけが残る。</summary>
    [Fact]
    public void 本体が無くバックアップだけ残っていればバックアップを採用すること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath + ".bak", """{"SidebarWidth":321}""");

        var settings = SettingsService.Load();

        Assert.Equal(321, settings.SidebarWidth);
        Assert.Empty(Directory.GetFiles(scope.Directory, "settings-*.corrupt.json"));
    }

    [Fact]
    public void 壊れたバックアップは採用せず退避もしないこと()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath + ".bak", "{ 壊れたバックアップ");

        var settings = SettingsService.Load();

        Assert.Equal("Details", settings.DefaultViewMode);
        Assert.Empty(Directory.GetFiles(scope.Directory, "*.corrupt.json"));
    }

    // ---- 新規ファイルの項目 ----

    [Fact]
    public void 新規ファイルの項目が無い旧い設定は既定の7件になる()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath, """{"SidebarWidth":321}""");

        var settings = SettingsService.Load();

        Assert.Equal(["Text", "Markdown", "Csv", "Sql", "Json", "Yaml", "Toml"], settings.NewFileItems.Select(item => item.Preset));
    }

    [Fact]
    public void 空の配列の新規ファイルの項目は空のまま読む()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath, """{"NewFileItems":[]}""");

        Assert.Empty(SettingsService.Load().NewFileItems);
    }

    [Fact]
    public void nullの新規ファイルの項目は既定の7件になる()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath, """{"NewFileItems":null}""");

        Assert.Equal(["Text", "Markdown", "Csv", "Sql", "Json", "Yaml", "Toml"], SettingsService.Load().NewFileItems.Select(item => item.Preset));
    }

    [Fact]
    public void 新規ファイルの利用者項目は保存して読み直せ組み込み項目は識別子だけが残る()
    {
        using var scope = new AppStorageScope();
        var settings = new AppSettings
        {
            NewFileItems =
            [
                new NewFileItemSetting { Preset = "Markdown" },
                new NewFileItemSetting { Name = "設定ファイル", Extension = "cfg" },
            ],
        };

        SettingsService.Save(settings);
        var json = File.ReadAllText(scope.SettingsPath);
        var loaded = SettingsService.Load();

        Assert.Contains("\"Markdown\"", json);
        Assert.Equal(
            [("Markdown", null, null), (null, "設定ファイル", ".cfg")],
            loaded.NewFileItems.Select(item => (item.Preset, item.Name, item.Extension)));
    }

    [Fact]
    public void 不正な新規ファイルの項目は読み込み時に除かれる()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(
            scope.SettingsPath,
            """{"NewFileItems":[null,{"Name":"x","Extension":"a.b"},{"Name":"ok","Extension":"*.ok"}]}""");

        var item = Assert.Single(SettingsService.Load().NewFileItems);

        Assert.Equal(("ok", ".ok"), (item.Name, item.Extension));
    }

    /// <summary>読めなかった理由が内容の破損ではなく I/O の失敗なら、壊れたものとして退避しない。</summary>
    [Fact]
    public void 本体を開けないだけなら退避せず既定値を返すこと()
    {
        using var scope = new AppStorageScope();
        const string original = """{"SidebarWidth":321}""";
        File.WriteAllText(scope.SettingsPath, original);

        AppSettings settings;
        using (new FileStream(scope.SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            settings = SettingsService.Load();
        }

        Assert.Equal("Details", settings.DefaultViewMode);
        Assert.Empty(Directory.GetFiles(scope.Directory, "*.corrupt.json"));
        Assert.Equal(original, File.ReadAllText(scope.SettingsPath));
    }

    // ---- 正規化・保存の往復 ----

    [Fact]
    public void 保存先に書けなくても例外を投げず一時ファイルを残さないこと()
    {
        using var scope = new AppStorageScope();
        Directory.CreateDirectory(scope.SettingsPath);

        var save = Record.Exception(() => SettingsService.Save(TestSettings.Snapshot(400)));

        Assert.Null(save);
        Assert.True(Directory.Exists(scope.SettingsPath));
        Assert.Empty(Directory.GetFiles(scope.Directory, "*.tmp"));
    }

    [Fact]
    public void 続けて保存すると最新が本体に残り直前の内容がバックアップになること()
    {
        using var scope = new AppStorageScope();

        SettingsService.Save(TestSettings.Snapshot(400));
        SettingsService.Save(TestSettings.Snapshot(500));

        Assert.Equal(500, SettingsService.Load().SidebarWidth);
        var backup = JsonSerializer.Deserialize(
            File.ReadAllText(scope.SettingsPath + ".bak"), SettingsJsonContext.Default.AppSettings);
        Assert.Equal(400, backup!.SidebarWidth);
    }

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

    /// <summary>
    /// お気に入りが settings.json を往復しても壊れない。
    /// <see cref="BookmarkNode.Path"/> を <c>[ObservableProperty]</c> にした瞬間、MVVM Toolkit が生成した
    /// プロパティを System.Text.Json のジェネレーターが見られず、保存時に Path が丸ごと消えた（2026-08-08、
    /// 開発機の登録済みお気に入りを実際に失った）。ソースジェネレーター同士は互いの出力を見られないので、
    /// 保存対象のプロパティを生成に頼ると同じことが起きる。ここはその番人。
    /// </summary>
    [Fact]
    public void 保存して読み直してもお気に入りのリンク先パスが残る()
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

    // ---- 並行性（concurrency）----

    /// @severity=high
    [Fact]
    public async Task 並行保存中でも設定ファイルが常に有効なJSONであること()
    {
        using var scope = new AppStorageScope();
        SettingsService.Save(TestSettings.Snapshot(300));

        const int writers = 4;
        var failures = new ConcurrentBag<string>();
        using var start = new Barrier(writers + 1);
        using var writersDone = new CountdownEvent(writers);

        var writerTasks = Enumerable.Range(0, writers).Select(index => Task.Run(() =>
        {
            start.SignalAndWait();
            try
            {
                for (var round = 0; round < 60; round++)
                {
                    SettingsService.Save(TestSettings.Snapshot(301 + index));
                }
            }
            finally
            {
                writersDone.Signal();
            }
        })).ToArray();

        var readerTask = Task.Run(() =>
        {
            start.SignalAndWait();
            while (!writersDone.IsSet)
            {
                // File.Replace は「元ファイルを .bak へ移動 → 一時ファイルを元名へ」の順で動くため、
                // 同時保存中は外部から一瞬ファイルが存在しない状態を観測できる（OS プリミティブの性質）。
                // ここで検証したい契約は「壊れた JSON や複数世代が混ざった内容を読まない」ことなので、
                // 一時的な不在は破損として扱わない。
                // ※ 「settings.json が無く .bak だけある」状態は Load がバックアップを参照して復旧する。
                if (!File.Exists(scope.SettingsPath))
                {
                    continue;
                }

                string? text = null;
                for (var attempt = 0; attempt < 200 && text is null; attempt++)
                {
                    try { text = File.ReadAllText(scope.SettingsPath); }
                    catch (IOException) { Thread.Yield(); }
                    catch (UnauthorizedAccessException) { Thread.Yield(); }
                }

                // 共有違反で開けないのは破損ではないので判定対象外
                if (text is null)
                {
                    continue;
                }

                AppSettings? loaded;
                try
                {
                    loaded = JsonSerializer.Deserialize(text, SettingsJsonContext.Default.AppSettings);
                }
                catch (JsonException ex)
                {
                    failures.Add($"壊れた JSON を読み取りました: {ex.Message}");
                    break;
                }

                if (loaded is null)
                {
                    failures.Add("設定ファイルから null を読み取りました");
                    break;
                }

                if (!TestSettings.IsConsistent(loaded))
                {
                    failures.Add($"複数世代が混ざった内容を読み取りました: {loaded.SidebarWidth}");
                    break;
                }
            }
        });

        await Task.WhenAll(writerTasks.Append(readerTask));
        Assert.Empty(failures);
    }

    /// @severity=high
    [Fact]
    public async Task 並行保存の完了後にLoadが書き込んだ値のいずれかを返すこと()
    {
        using var scope = new AppStorageScope();
        SettingsService.Save(TestSettings.Snapshot(300));

        const int writers = 4;
        using var start = new Barrier(writers);
        await Task.WhenAll(Enumerable.Range(0, writers).Select(index => Task.Run(() =>
        {
            start.SignalAndWait();
            for (var round = 0; round < 60; round++)
            {
                SettingsService.Save(TestSettings.Snapshot(301 + index));
            }
        })));

        var loaded = SettingsService.Load();
        Assert.True(TestSettings.IsConsistent(loaded), $"整合しない設定が読み込まれました: {loaded.SidebarWidth}");
        // 下限はシード値 300 の「次」から。Save は例外を握りつぶすため、300 を許容すると
        // 並行保存が全滅していてもこのテストが通ってしまう（検証したいのは書き込みの成功）。
        Assert.InRange(loaded.SidebarWidth, 301, 300 + writers);
        // 一時ファイルや破損退避ファイルを残さない。
        Assert.True(File.Exists(scope.SettingsPath));
        Assert.Empty(Directory.GetFiles(scope.Directory, "*.tmp"));
        Assert.Empty(Directory.GetFiles(scope.Directory, "*.corrupt.json"));
    }
}

/// <summary>AppSettings の書き込み世代を相関させ、途中書き・混線を検出できるようにするヘルパー。</summary>
internal static class TestSettings
{
    public static AppSettings Snapshot(double sidebarWidth) => new()
    {
        SidebarWidth = sidebarWidth,
        VerticalTabWidth = sidebarWidth + 1000,
        PreviewWidth = sidebarWidth + 2000,
    };

    /// <summary>3つの値が同一世代の書き込みに由来しているか（既定値フォールバックも弾く）。</summary>
    public static bool IsConsistent(AppSettings settings)
        => settings.SidebarWidth >= 300
           && settings.VerticalTabWidth.Equals(settings.SidebarWidth + 1000)
           && settings.PreviewWidth.Equals(settings.SidebarWidth + 2000);
}
