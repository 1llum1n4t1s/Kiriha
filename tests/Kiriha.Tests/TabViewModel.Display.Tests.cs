using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using Avalonia;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// タブの ViewModel（<see cref="TabViewModel"/>）の表示系。並べ替え・表示設定（アイコンサイズ・列幅）の適用・
/// プレビュー・ギャラリーのメタ情報・ギャラリーの回転。
/// 列幅のドラッグ調整は DetailColumnLayout.Tests.cs、サムネイルの可視登録は ThumbnailViewportOwnershipTests.cs、
/// 領域サイズの反映は ViewportMetrics.Tests.cs が担当する。
/// </summary>
[Collection(AppStorageCollection.Name)]
public sealed class TabViewModelDisplayTests
{
    /// <summary>
    /// Avalonia の変換オブジェクトは、最初に Dispatcher.UIThread に触れたスレッドしか操作できない。
    /// ギャラリーの変換を触るテストは、専用の 1 スレッドへ集めて実行し、await の続きも同じスレッドへ戻す。
    /// </summary>
    private sealed class UiThread
    {
        public static readonly UiThread Instance = new();

        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Context _context;

        private UiThread()
        {
            _context = new Context(_queue);
            var ready = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(_context);
                ready.Set();
                foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                {
                    callback(state);
                }
            })
            { IsBackground = true, Name = "テスト用 UI スレッド" };
            thread.Start();
            ready.Wait();
        }

        public Task Run(Func<Task> body)
        {
            var completion = new TaskCompletionSource();
            _queue.Add((_ =>
            {
                Task running;
                try { running = body(); }
                catch (Exception ex) { completion.SetException(ex); return; }

                running.ContinueWith(
                    task =>
                    {
                        if (task.IsFaulted) completion.SetException(task.Exception!.InnerExceptions);
                        else if (task.IsCanceled) completion.SetCanceled();
                        else completion.SetResult();
                    },
                    TaskScheduler.Default);
            }, null));
            return completion.Task;
        }

        private sealed class Context(System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> queue)
            : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state) => queue.Add((d, state));
        }
    }

    private static Task OnUiThread(Func<Task> body) => UiThread.Instance.Run(body);

    private static Task OnUiThread(Action body) => UiThread.Instance.Run(() => { body(); return Task.CompletedTask; });

    private static FileSystemEntry Entry(
        string name,
        bool isDirectory = false,
        int modified = 0,
        int created = 0,
        long? size = null,
        string location = "")
        => new()
        {
            Name = name,
            DisplayName = name,
            FullPath = @"C:\View\" + name,
            IsDirectory = isDirectory,
            Location = location,
            Modified = new DateTime(2026, 1, 1).AddDays(modified),
            Created = new DateTime(2026, 1, 1).AddDays(created),
            Size = size,
        };

    private static TabViewModel NewSettingsTab() => new("", new ShellOptions(), isSettingsTab: true);

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new Xunit.Sdk.XunitException($"時間内に満たされませんでした: {what}");
            }

            await Task.Delay(10);
        }
    }

    // ---- 並べ替え ----

    // 各キーで順序が異なる 3 件。フォルダーは常に先頭へ来る。
    private static List<FileSystemEntry> SortSamples() =>
    [
        Entry("b.ccc", modified: 3, created: 1, size: 10, location: @"C:\z"),
        Entry("A.aaa", modified: 1, created: 3, size: null, location: @"C:\y"),
        Entry("c.bbb", modified: 2, created: 2, size: 5, location: @"C:\x"),
        Entry("Folder", isDirectory: true, modified: 9, created: 9),
    ];

    [Theory]
    [InlineData(SortKeys.Name, true, "Folder,A.aaa,b.ccc,c.bbb")]
    [InlineData(SortKeys.Name, false, "Folder,c.bbb,b.ccc,A.aaa")]
    [InlineData(SortKeys.Modified, true, "Folder,A.aaa,c.bbb,b.ccc")]
    [InlineData(SortKeys.Modified, false, "Folder,b.ccc,c.bbb,A.aaa")]
    [InlineData(SortKeys.Created, true, "Folder,b.ccc,c.bbb,A.aaa")]
    [InlineData(SortKeys.Created, false, "Folder,A.aaa,c.bbb,b.ccc")]
    [InlineData(SortKeys.Type, true, "Folder,A.aaa,c.bbb,b.ccc")]
    [InlineData(SortKeys.Type, false, "Folder,b.ccc,c.bbb,A.aaa")]
    [InlineData(SortKeys.Size, true, "Folder,A.aaa,c.bbb,b.ccc")]
    [InlineData(SortKeys.Size, false, "Folder,b.ccc,c.bbb,A.aaa")]
    [InlineData(SortKeys.Location, true, "Folder,c.bbb,A.aaa,b.ccc")]
    [InlineData(SortKeys.Location, false, "Folder,b.ccc,A.aaa,c.bbb")]
    [InlineData("未知のキー", true, "Folder,A.aaa,b.ccc,c.bbb")]
    public void ApplySort_キーと昇降順に従いフォルダーを常に先頭へ置くこと(string key, bool ascending, string expected)
    {
        var tab = NewSettingsTab();
        try
        {
            tab.SortKey = key;
            tab.SortAscendingFlag = ascending;

            var sorted = tab.ApplySort(SortSamples()).Select(entry => entry.Name);

            Assert.Equal(expected.Split(','), sorted);
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void ApplySort_名前順は大文字小文字を区別しないこと()
    {
        var tab = NewSettingsTab();
        try
        {
            var sorted = tab.ApplySort([Entry("B.txt"), Entry("a.txt"), Entry("C.txt")]).Select(entry => entry.Name);

            Assert.Equal(["a.txt", "B.txt", "C.txt"], sorted);
        }
        finally
        {
            tab.Detach();
        }
    }

    // ---- フォルダー別の表示設定の適用 ----

    [Theory]
    [InlineData(24, 24)]
    [InlineData(160, 160)]
    [InlineData(80, 80)]
    [InlineData(23, 28)]
    [InlineData(161, 28)]
    public void ApplyFolderViewSettings_アイコンサイズは24から160の範囲だけ反映すること(double requested, double expected)
    {
        using var storage = new AppStorageScope();
        var tab = NewSettingsTab();
        try
        {
            tab.IconSize = 28;

            tab.ApplyFolderViewSettings(new FolderViewSettings { IconSize = requested });

            Assert.Equal(expected, tab.IconSize);
        }
        finally
        {
            tab.Detach();
        }
    }

    [Theory]
    [InlineData(SortKeys.Size, false, SortKeys.Size, false)]
    [InlineData(SortKeys.Modified, true, SortKeys.Modified, true)]
    [InlineData(SortKeys.Location, false, SortKeys.Name, true)]
    [InlineData("未知のキー", false, SortKeys.Name, true)]
    public void ApplyFolderViewSettings_並べ替えは対応する列のキーだけ昇降順ごと反映すること(
        string requestedKey,
        bool requestedAscending,
        string expectedKey,
        bool expectedAscending)
    {
        using var storage = new AppStorageScope();
        var tab = NewSettingsTab();
        try
        {
            tab.ApplyFolderViewSettings(new FolderViewSettings { SortKey = requestedKey, SortAscending = requestedAscending });

            Assert.Equal(expectedKey, tab.SortKey);
            Assert.Equal(expectedAscending, tab.SortAscendingFlag);
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void ApplyFolderViewSettings_列幅は範囲内の既知の列だけ反映し他は今の幅のままにすること()
    {
        using var storage = new AppStorageScope();
        var tab = NewSettingsTab();
        try
        {
            double Width(string key) => tab.DetailColumns.Single(column => column.Key == key).Width;
            var before = tab.DetailColumns.ToDictionary(column => column.Key, column => column.Width);

            tab.ApplyFolderViewSettings(new FolderViewSettings
            {
                ColumnWidths = new Dictionary<string, double>
                {
                    [SortKeys.Name] = 333,
                    [SortKeys.Modified] = 0,
                    [SortKeys.Created] = 2001,
                    [SortKeys.Type] = -5,
                    ["存在しない列"] = 200,
                },
            });

            Assert.Equal(333, Width(SortKeys.Name));
            Assert.Equal(before[SortKeys.Modified], Width(SortKeys.Modified));
            Assert.Equal(before[SortKeys.Created], Width(SortKeys.Created));
            Assert.Equal(before[SortKeys.Type], Width(SortKeys.Type));
            Assert.Equal(before[SortKeys.Size], Width(SortKeys.Size));
        }
        finally
        {
            tab.Detach();
        }
    }

    [Fact]
    public void ApplyFolderViewSettings_列幅が空なら今の幅を変えないこと()
    {
        using var storage = new AppStorageScope();
        var tab = NewSettingsTab();
        try
        {
            var before = tab.DetailColumns.Select(column => column.Width).ToArray();

            tab.ApplyFolderViewSettings(new FolderViewSettings { ColumnWidths = [] });

            Assert.Equal(before, tab.DetailColumns.Select(column => column.Width));
        }
        finally
        {
            tab.Detach();
        }
    }

    // ---- プレビュー ----

    private static async Task<TabViewModel> OpenPreviewTabAsync(string root)
    {
        var tab = new TabViewModel(root, new ShellOptions());
        await tab.NavigateToAsync(root, record: false);
        tab.SetPreviewEnabled(true);
        return tab;
    }

    [Fact]
    public Task UpdatePreview_テキストファイルは先頭300行までを表示すること() => OnUiThread(テキスト300行);

    private static async Task テキスト300行()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("preview-text");
        var path = temp.Combine("long.txt");
        File.WriteAllLines(path, Enumerable.Range(1, 400).Select(i => $"行{i}"));
        var tab = await OpenPreviewTabAsync(temp.Root);
        try
        {
            tab.SelectedEntry = tab.Entries.Single();

            await WaitUntilAsync(() => tab.PreviewText.Length > 0, "テキストの表示");

            var lines = tab.PreviewText.Split(Environment.NewLine);
            Assert.Equal(300, lines.Length);
            Assert.Equal("行1", lines[0]);
            Assert.Equal("行300", lines[^1]);
            Assert.Null(tab.PreviewBitmap);
            Assert.StartsWith("long.txt\n", tab.PreviewInfo);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task UpdatePreview_512KB以上のテキストは本文を出さず情報だけにすること() => OnUiThread(大きいテキスト);

    private static async Task 大きいテキスト()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("preview-large-text");
        File.WriteAllBytes(temp.Combine("large.txt"), new byte[512 * 1024]);
        var tab = await OpenPreviewTabAsync(temp.Root);
        try
        {
            tab.SelectedEntry = tab.Entries.Single();

            await WaitUntilAsync(() => tab.PreviewInfo.StartsWith("large.txt\n", StringComparison.Ordinal), "情報の表示");
            await Task.Delay(300);

            Assert.Equal("", tab.PreviewText);
            Assert.Null(tab.PreviewBitmap);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task UpdatePreview_対象外の拡張子は本文も画像も出さず情報だけにすること() => OnUiThread(対象外拡張子);

    private static async Task 対象外拡張子()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("preview-other");
        File.WriteAllBytes(temp.Combine("data.bin"), [1, 2, 3]);
        var tab = await OpenPreviewTabAsync(temp.Root);
        try
        {
            tab.SelectedEntry = tab.Entries.Single();

            await WaitUntilAsync(() => tab.PreviewInfo.StartsWith("data.bin\n", StringComparison.Ordinal), "情報の表示");
            await Task.Delay(300);

            Assert.Equal("", tab.PreviewText);
            Assert.Null(tab.PreviewBitmap);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task UpdatePreview_デコードできない画像は寸法なしの情報へ戻し前の本文を消すこと() => OnUiThread(デコード不能画像);

    private static async Task デコード不能画像()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("preview-broken-image");
        File.WriteAllText(temp.Combine("a.txt"), "前の本文");
        File.WriteAllBytes(temp.Combine("b.png"), [1, 2, 3, 4]);
        var tab = await OpenPreviewTabAsync(temp.Root);
        try
        {
            tab.SelectedEntry = tab.Entries.Single(entry => entry.Name == "a.txt");
            await WaitUntilAsync(() => tab.PreviewText == "前の本文", "前の本文の表示");

            tab.SelectedEntry = tab.Entries.Single(entry => entry.Name == "b.png");

            await WaitUntilAsync(() => tab.PreviewText == "", "前の本文の消去");
            await Task.Delay(300);
            Assert.Null(tab.PreviewBitmap);
            Assert.DoesNotContain("×", tab.PreviewInfo);
            Assert.StartsWith("b.png\n", tab.PreviewInfo);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task UpdatePreview_フォルダーは項目数と合計サイズを非同期で追記すること() => OnUiThread(フォルダー集計);

    private static async Task フォルダー集計()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("preview-folder");
        var folder = temp.CreateSubDirectory("target");
        File.WriteAllBytes(Path.Combine(folder, "one.bin"), new byte[1000]);
        var nested = Directory.CreateDirectory(Path.Combine(folder, "nested")).FullName;
        File.WriteAllBytes(Path.Combine(nested, "two.bin"), new byte[24]);
        var tab = await OpenPreviewTabAsync(temp.Root);
        try
        {
            tab.SelectedEntry = tab.Entries.Single();
            var summary = LocalizationService.Text("Text.Preview.FolderSummary", "2", FileSystemEntry.FormatSize(1024));

            await WaitUntilAsync(() => tab.PreviewInfo.Contains(summary, StringComparison.Ordinal), "フォルダーの集計");

            Assert.StartsWith("target\n", tab.PreviewInfo);
            Assert.Equal("", tab.PreviewText);
            Assert.Null(tab.PreviewBitmap);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task UpdatePreview_フォルダーの集計中に選択が変わったら古い集計を反映しないこと() => OnUiThread(古い集計);

    private static async Task 古い集計()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("preview-folder-stale");
        var folder = temp.CreateSubDirectory("target");
        File.WriteAllBytes(Path.Combine(folder, "one.bin"), new byte[1000]);
        File.WriteAllBytes(temp.Combine("next.bin"), [1]);
        var tab = await OpenPreviewTabAsync(temp.Root);
        try
        {
            tab.SelectedEntry = tab.Entries.Single(entry => entry.Name == "target");
            tab.SelectedEntry = tab.Entries.Single(entry => entry.Name == "next.bin");

            await WaitUntilAsync(() => tab.PreviewInfo.StartsWith("next.bin\n", StringComparison.Ordinal), "次の情報の表示");
            await Task.Delay(500);

            Assert.StartsWith("next.bin\n", tab.PreviewInfo);
            Assert.DoesNotContain("target", tab.PreviewInfo);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task UpdatePreview_選択が無ければ空にし複数選択なら件数を表示すること() => OnUiThread(選択なしと複数選択);

    private static async Task 選択なしと複数選択()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("preview-multi");
        temp.CreateFile("a.txt");
        temp.CreateFile("b.txt");
        var tab = new TabViewModel(temp.Root, new ShellOptions());
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false);

            tab.SetPreviewEnabled(true);
            Assert.Equal("", tab.PreviewInfo);

            tab.SetSelection(tab.Entries.ToArray());
            tab.SetPreviewEnabled(true);
            Assert.Equal(LocalizationService.Text("Text.Status.ItemsSelected", 2), tab.PreviewInfo);
            Assert.Equal("", tab.PreviewText);
        }
        finally { tab.Detach(); }
    }

    // ---- ギャラリーのメタ情報 ----

    [Fact]
    public Task UpdateGalleryMetadata_ギャラリーで選んだファイルの情報を一覧へ反映すること() => OnUiThread(メタ情報反映);

    private static async Task メタ情報反映()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("gallery-metadata");
        var file = temp.CreateFile("note.txt", 16);
        var tab = new TabViewModel(temp.Root, new ShellOptions());
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false);
            var expected = ImageMetadataService.Read(file);

            tab.ViewMode = ViewMode.Gallery;

            await WaitUntilAsync(
                () => tab.GalleryMetadata.Count == expected.Count && (expected.Count > 0 || tab.GalleryMetadataEmpty),
                "メタ情報の反映");
            Assert.Equal(file, tab.SelectedEntry?.FullPath);
            Assert.Equal(
                expected.Select(item => (item.Label, item.Value)),
                tab.GalleryMetadata.Select(item => (item.Label, item.Value)));
            Assert.Equal(expected.Count == 0, tab.GalleryMetadataEmpty);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task UpdateGalleryMetadata_フォルダー選択とギャラリーを抜けたときは空で情報なし表示にしないこと() => OnUiThread(メタ情報クリア);

    private static async Task メタ情報クリア()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("gallery-metadata-clear");
        temp.CreateFile("note.txt", 16);
        var folder = temp.CreateSubDirectory("folder");
        var tab = new TabViewModel(temp.Root, new ShellOptions());
        try
        {
            await tab.NavigateToAsync(temp.Root, record: false);
            tab.ViewMode = ViewMode.Gallery;
            tab.SelectedEntry = tab.Entries.Single(entry => entry.FullPath == folder);
            await Task.Delay(300);

            Assert.Empty(tab.GalleryMetadata);
            Assert.False(tab.GalleryMetadataEmpty);

            tab.SelectedEntry = tab.Entries.Single(entry => entry.Name == "note.txt");
            await WaitUntilAsync(() => tab.GalleryMetadata.Count > 0 || tab.GalleryMetadataEmpty, "メタ情報の反映");

            tab.ViewMode = ViewMode.Details;

            Assert.Empty(tab.GalleryMetadata);
            Assert.False(tab.GalleryMetadataEmpty);
        }
        finally { tab.Detach(); }
    }

    // ---- ギャラリーの拡大の基準点 ----

    [Fact]
    public Task SetGalleryViewport_領域が変わったら拡大の基準点を新しい中心へ移すこと() => OnUiThread(基準点移動);

    private static void 基準点移動()
    {
        var tab = NewSettingsTab();
        try
        {
            tab.GalleryZoom = 2;
            tab.SetGalleryViewport(new Size(800, 600), 1.0);

            tab.SetGalleryViewport(new Size(400, 200), 1.0);

            var matrix = tab.GalleryImageTransform.Value;
            Assert.Equal(new Point(200, 100), matrix.Transform(new Point(200, 100)));
        }
        finally
        {
            tab.Detach();
        }
    }

    // ---- ギャラリーの回転 ----

    private static byte[] BuildPng(int width, int height, Func<int, int, uint> pixel)
    {
        var stride = width * 4;
        var raw = new byte[(stride + 1) * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(raw.AsSpan((y * (stride + 1)) + 1 + (x * 4)), pixel(x, y));
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 6;

        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(output, "IHDR", header);
        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        output.Write(number);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);

        var crc = 0xFFFFFFFFu;
        foreach (var value in typeBytes.Concat(data))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        BinaryPrimitives.WriteUInt32BigEndian(number, crc ^ 0xFFFFFFFFu);
        output.Write(number);
    }

    private static (int Width, int Height) PngSize(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
    }

    private static async Task<TabViewModel> OpenSelectedAsync(string root, string name)
    {
        var tab = new TabViewModel(root, new ShellOptions());
        await tab.NavigateToAsync(root, record: false);
        tab.SelectedEntry = tab.Entries.Single(entry => entry.Name == name);
        return tab;
    }

    [Fact]
    public Task RotateSelectedAsync_PNGは右回りと左回りで逆向きに回転して保存すること() => OnUiThread(PNG回転);

    private static async Task PNG回転()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rotate-png");
        var png = BuildPng(2, 1, (x, _) => x == 0 ? 0xFF0000FFu : 0x00FF00FFu);
        var right = temp.Combine("right.png");
        var left = temp.Combine("left.png");
        File.WriteAllBytes(right, png);
        File.WriteAllBytes(left, png);
        var rightTab = await OpenSelectedAsync(temp.Root, "right.png");
        var leftTab = await OpenSelectedAsync(temp.Root, "left.png");
        try
        {
            await rightTab.RotateSelectedRightCommand.ExecuteAsync(null);
            await leftTab.RotateSelectedLeftCommand.ExecuteAsync(null);

            Assert.Equal((1, 2), PngSize(right));
            Assert.Equal((1, 2), PngSize(left));
            Assert.NotEqual(File.ReadAllBytes(right), File.ReadAllBytes(left));
            Assert.NotEqual(png, File.ReadAllBytes(right));
        }
        finally
        {
            rightTab.Detach();
            leftTab.Detach();
        }
    }

    [Fact]
    public Task RotateSelectedAsync_回転できない拡張子は何も書き換えないこと() => OnUiThread(回転不可拡張子);

    private static async Task 回転不可拡張子()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rotate-unsupported");
        var file = temp.Combine("note.txt");
        File.WriteAllText(file, "keep");
        var tab = await OpenSelectedAsync(temp.Root, "note.txt");
        try
        {
            var status = tab.StatusText;

            await tab.RotateSelectedRightCommand.ExecuteAsync(null);

            Assert.False(tab.CanRotateSelected);
            Assert.Equal("keep", File.ReadAllText(file));
            Assert.Equal(status, tab.StatusText);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task RotateSelectedAsync_回転に失敗したら失敗を表示してファイルを保つこと() => OnUiThread(回転失敗);

    private static async Task 回転失敗()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rotate-failed");
        var file = temp.Combine("broken.png");
        byte[] broken = [1, 2, 3, 4];
        File.WriteAllBytes(file, broken);
        var tab = await OpenSelectedAsync(temp.Root, "broken.png");
        try
        {
            await tab.RotateSelectedLeftCommand.ExecuteAsync(null);

            Assert.True(tab.CanRotateSelected);
            Assert.Equal(broken, File.ReadAllBytes(file));
            Assert.Equal(LocalizationService.Text("Text.Gallery.RotateFailed"), tab.StatusText);
        }
        finally { tab.Detach(); }
    }

    [Fact]
    public Task RotateSelectedAsync_別タブが回転中の画像は二重に回さず失敗表示もしないこと() => OnUiThread(回転中の二重実行);

    private static async Task 回転中の二重実行()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rotate-busy");
        var png = BuildPng(2, 1, (_, _) => 0xFF0000FFu);
        var file = temp.Combine("busy.png");
        File.WriteAllBytes(file, png);
        var tab = await OpenSelectedAsync(temp.Root, "busy.png");
        var rotating = (ConcurrentDictionary<string, byte>)typeof(TabViewModel)
            .GetField("RotatingPaths", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        try
        {
            var status = tab.StatusText;
            Assert.True(rotating.TryAdd(file, 0));

            await tab.RotateSelectedRightCommand.ExecuteAsync(null);

            Assert.Equal(png, File.ReadAllBytes(file));
            Assert.Equal(status, tab.StatusText);
            Assert.True(rotating.ContainsKey(file));
        }
        finally
        {
            rotating.TryRemove(file, out _);
            tab.Detach();
        }
    }

    [Fact]
    public Task RotateSelectedAsync_回転後は実行中の登録を外して次の回転を受け付けること() => OnUiThread(連続回転);

    private static async Task 連続回転()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("rotate-twice");
        var file = temp.Combine("twice.png");
        File.WriteAllBytes(file, BuildPng(3, 1, (x, _) => (uint)x));
        var tab = await OpenSelectedAsync(temp.Root, "twice.png");
        try
        {
            await tab.RotateSelectedRightCommand.ExecuteAsync(null);
            Assert.Equal((1, 3), PngSize(file));

            await tab.RotateSelectedRightCommand.ExecuteAsync(null);

            Assert.Equal((3, 1), PngSize(file));
        }
        finally { tab.Detach(); }
    }
}
