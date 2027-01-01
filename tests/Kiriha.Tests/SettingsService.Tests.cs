using System.Collections.Concurrent;
using System.Text.Json;
using Kiriha.Models;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

[Collection(AppStorageCollection.Name)]
public class SettingsServiceTests
{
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
        Assert.True(File.Exists(scope.SettingsPath));
    }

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

    [Fact]
    public void 本体とバックアップの両方が壊れていても既定値を返すこと()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath, "{ 壊れた JSON");
        File.WriteAllText(scope.SettingsPath + ".bak", "これも JSON ではない");

        var settings = SettingsService.Load();

        Assert.Equal("Details", settings.DefaultViewMode);
    }

    [Fact]
    public void 設定ファイルが無いときは退避せず既定値を返すこと()
    {
        using var scope = new AppStorageScope();

        var settings = SettingsService.Load();

        Assert.True(settings.RememberWindowBounds);
        Assert.Empty(Directory.GetFiles(scope.Directory, "settings-*.corrupt.json"));
    }

    [Fact]
    public void 中身がnullの設定ファイルは退避せず既定値を返すこと()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath, "null");

        var settings = SettingsService.Load();

        Assert.Equal("Details", settings.DefaultViewMode);
        Assert.Empty(Directory.GetFiles(scope.Directory, "settings-*.corrupt.json"));
    }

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

    [Theory]
    [InlineData("""{"SidebarWidth":321}""")]
    [InlineData("""{"NewFileItems":null}""")]
    public void 新規ファイルの項目が無いかnullの設定は既定の7件になる(string json)
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.SettingsPath, json);

        var settings = SettingsService.Load();

        Assert.Equal(["Text", "Markdown", "Csv", "Sql", "Json", "Yaml", "Toml"], settings.NewFileItems.Select(item => item.Preset));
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
        Assert.InRange(loaded.SidebarWidth, 301, 300 + writers);
        Assert.True(File.Exists(scope.SettingsPath));
        Assert.Empty(Directory.GetFiles(scope.Directory, "*.tmp"));
        Assert.Empty(Directory.GetFiles(scope.Directory, "*.corrupt.json"));
    }
}

internal static class TestSettings
{
    public static AppSettings Snapshot(double sidebarWidth) => new()
    {
        SidebarWidth = sidebarWidth,
        VerticalTabWidth = sidebarWidth + 1000,
        PreviewWidth = sidebarWidth + 2000,
    };

    public static bool IsConsistent(AppSettings settings)
        => settings.SidebarWidth >= 300
           && settings.VerticalTabWidth.Equals(settings.SidebarWidth + 1000)
           && settings.PreviewWidth.Equals(settings.SidebarWidth + 2000);
}
