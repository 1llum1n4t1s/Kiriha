using Avalonia.Media;
using Kiriha.Models;
using Kiriha.Services;
using Xunit;
using static Kiriha.Tests.TestWait;

namespace Kiriha.Tests;

/// <summary>新規ファイルの一覧（利用者の項目と ShellNew 走査結果の統合・並び・再走査の判定）。</summary>
public sealed class NewFileCatalogTests
{
    private static ShellNewEntry Windows(string extension, string name)
        => new(extension, name, NewFileContent.Empty);

    private sealed class FakeImage : IImage
    {
        public Avalonia.Size Size => default;

        public void Draw(DrawingContext context, Avalonia.Rect sourceRect, Avalonia.Rect destRect)
        {
        }
    }

    private sealed class Probe
    {
        public List<NewFileItemSetting> UserItems { get; set; } = NewFileItemRules.CreateDefaults();

        public List<ShellNewEntry> Entries { get; set; } = [];

        public int ScanCount;

        public bool ScanFails;

        public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public NewFileCatalog Create(Func<string, IImage?>? loadIcon = null)
            => new(
                () => UserItems,
                _ =>
                {
                    Interlocked.Increment(ref ScanCount);
                    return ScanFails ? throw new InvalidOperationException("失敗") : Entries.ToList();
                },
                loadIcon ?? (_ => null),
                () => Now);
    }

    [Fact]
    public async Task 利用者の項目が保存順で先に並びWindowsの項目は名前順で後ろに並ぶ()
    {
        var probe = new Probe
        {
            UserItems =
            [
                new NewFileItemSetting { Name = "ログ", Extension = ".log" },
                new NewFileItemSetting { Preset = "Markdown" },
                new NewFileItemSetting { Preset = "Text" },
            ],
            Entries = [Windows(".zzz", "Zeta"), Windows(".aaa", "alpha"), Windows(".mmm", "Mid")],
        };
        using var catalog = probe.Create();
        await catalog.RefreshAsync();

        var choices = catalog.GetChoices();

        Assert.Equal(
            ["ログ", "Markdown ドキュメント", "テキスト ドキュメント", "alpha", "Mid", "Zeta"],
            choices.Select(choice => choice.DisplayName));
        Assert.Equal([false, false, false, true, true, true], choices.Select(choice => choice.IsFromWindows));
    }

    [Fact]
    public async Task 同じ拡張子は利用者の項目を優先しWindowsの項目を落とす()
    {
        var probe = new Probe
        {
            UserItems = [new NewFileItemSetting { Name = "独自メモ", Extension = ".TXT" }],
            Entries = [Windows(".txt", "Windows のテキスト"), Windows(".rtf", "リッチ テキスト")],
        };
        using var catalog = probe.Create();
        await catalog.RefreshAsync();

        var choices = catalog.GetChoices();

        Assert.Equal(["独自メモ", "リッチ テキスト"], choices.Select(choice => choice.DisplayName));
        Assert.Equal(NewFileContentKind.Empty, choices[0].Content.Kind);
    }

    [Fact]
    public void 組み込み項目は言語に従った表示名と作成名のキーを持つ()
    {
        var probe = new Probe();
        using var catalog = probe.Create();

        var choices = catalog.GetChoices();

        Assert.Equal(
            [
                ("テキスト ドキュメント", ".txt", "Text.New.TextDocumentName"),
                ("Markdown ドキュメント", ".md", "Text.New.MarkdownDocumentName"),
                ("CSV ファイル", ".csv", null),
                ("SQL ファイル", ".sql", null),
                ("JSON ファイル", ".json", null),
                ("YAML ファイル", ".yaml", null),
                ("TOML ファイル", ".toml", null),
            ],
            choices.Select(choice => (choice.DisplayName, choice.Extension, choice.StemKey)));
    }

    [Fact]
    public void 未知の組み込み識別子は一覧に出さない()
    {
        var probe = new Probe
        {
            UserItems =
            [
                new NewFileItemSetting { Preset = "Future" },
                new NewFileItemSetting { Preset = "Text" },
            ],
        };
        using var catalog = probe.Create();

        Assert.Equal(["テキスト ドキュメント"], catalog.GetChoices().Select(choice => choice.DisplayName));
    }

    [Fact]
    public async Task 走査前は利用者の項目だけで走査後にWindowsの項目が増える()
    {
        var probe = new Probe { Entries = [Windows(".rtf", "リッチ テキスト")] };
        using var catalog = probe.Create();

        var before = catalog.GetChoices().Count;
        var hadScanned = catalog.HasScanned;
        await catalog.RefreshAsync();

        Assert.Equal((7, false, 8, true), (before, hadScanned, catalog.GetChoices().Count, catalog.HasScanned));
    }

    [Fact]
    public async Task 走査から60秒を超えると開くときに再走査し超えていなければしない()
    {
        var probe = new Probe();
        using var catalog = probe.Create();
        await catalog.RefreshAsync();

        probe.Now += TimeSpan.FromSeconds(60);
        catalog.RefreshIfStale();
        await Task.Delay(100);
        var atBoundary = probe.ScanCount;

        probe.Now += TimeSpan.FromSeconds(1);
        catalog.RefreshIfStale();
        await WaitUntilAsync(() => Volatile.Read(ref probe.ScanCount) == 2, "60 秒超の再走査");

        Assert.Equal(1, atBoundary);
    }

    [Fact]
    public async Task 実行中は再走査を重ねない()
    {
        var release = new TaskCompletionSource();
        var scans = 0;
        using var catalog = new NewFileCatalog(
            () => [],
            _ =>
            {
                Interlocked.Increment(ref scans);
                release.Task.Wait();
                return [];
            },
            _ => null,
            () => DateTimeOffset.UnixEpoch);

        catalog.StartRefresh();
        await WaitUntilAsync(() => Volatile.Read(ref scans) == 1, "走査の開始");
        catalog.RefreshIfStale();
        catalog.StartRefresh();
        var second = catalog.RefreshAsync();
        release.SetResult();
        await second;

        Assert.Equal(1, Volatile.Read(ref scans));
    }

    [Fact]
    public async Task 走査に失敗しても前回の結果を使い続けて初回の待機は解ける()
    {
        var probe = new Probe { Entries = [Windows(".rtf", "リッチ テキスト")] };
        using var catalog = probe.Create();
        probe.ScanFails = true;
        var firstWait = catalog.WaitForFirstScanAsync(TimeSpan.FromMinutes(1));
        await catalog.RefreshAsync();
        await firstWait.WaitAsync(TimeSpan.FromSeconds(10));

        probe.ScanFails = false;
        await catalog.RefreshAsync();
        probe.ScanFails = true;
        probe.Now += TimeSpan.FromMinutes(5);
        await catalog.RefreshAsync();

        Assert.Contains("リッチ テキスト", catalog.GetChoices().Select(choice => choice.DisplayName));
    }

    [Fact]
    public async Task 初回の走査が失敗して空のままでもHasScannedになる()
    {
        var probe = new Probe { ScanFails = true };
        using var catalog = probe.Create();

        await catalog.RefreshAsync();

        Assert.True(catalog.HasScanned);
        Assert.Equal(7, catalog.GetChoices().Count);
    }

    [Fact]
    public async Task 初回の走査の待機は上限で諦める()
    {
        var release = new TaskCompletionSource();
        using var catalog = new NewFileCatalog(
            () => [],
            _ =>
            {
                release.Task.Wait();
                return [];
            },
            _ => null,
            () => DateTimeOffset.UnixEpoch);
        catalog.StartRefresh();

        await catalog.WaitForFirstScanAsync(TimeSpan.FromMilliseconds(50));
        var scannedWhileWaiting = catalog.HasScanned;
        release.SetResult();
        await catalog.RefreshAsync();

        Assert.False(scannedWhileWaiting);
        Assert.True(catalog.HasScanned);
    }

    [Fact]
    public async Task アイコンは足りない拡張子だけ背景で取得して次回から使う()
    {
        var loaded = new List<string>();
        var image = new FakeImage();
        var probe = new Probe
        {
            UserItems = [new NewFileItemSetting { Name = "ログ", Extension = ".log" }],
        };
        using var catalog = probe.Create(extension =>
        {
            lock (loaded)
            {
                loaded.Add(extension);
            }

            return image;
        });

        var first = catalog.GetChoices();
        await WaitUntilAsync(() => catalog.TryGetCachedIcon(".log") is not null, "アイコンの取得");
        var second = catalog.GetChoices();
        await Task.Delay(100);

        lock (loaded)
        {
            Assert.Equal([".log"], loaded);
        }

        Assert.Null(first[0].Icon);
        Assert.Same(image, second[0].Icon);
    }
}
