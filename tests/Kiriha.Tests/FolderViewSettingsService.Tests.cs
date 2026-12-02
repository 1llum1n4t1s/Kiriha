using System.Collections.Concurrent;
using System.Text.Json;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// フォルダー別表示設定（<see cref="FolderViewSettingsService"/>）の壊れ耐性・世代移行・並行性・確定保存。
/// 実ユーザーのデータは <see cref="AppStorageScope"/> で隔離する。
/// </summary>
[Collection(AppStorageCollection.Name)]
public class FolderViewSettingsServiceTests
{
    private const string SamplePath = @"C:\Kiriha.Tests\folderview-sample";

    // ---- 壊れ耐性（chaos）----

    /// @severity=high
    [Fact]
    public void 壊れたフォルダー別設定ファイルでも例外を投げず空として扱うこと()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.FolderViewsPath, """{"Folders": [ { """);

        using var service = new FolderViewSettingsService();

        Assert.False(service.TryGet(SamplePath, out _));
    }

    /// @severity=high
    /// @description 保存との競合などによる一時的な共有違反で、古いバックアップへ戻らないこと。
    [Fact]
    public void 一時的な読み取り失敗の後は本体を採用すること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(
            scope.FolderViewsPath,
            """{"SchemaVersion":1,"Folders":[{"Path":"C:/primary","UpdatedUtcTicks":200}]}""");
        File.WriteAllText(
            scope.FolderViewsPath + ".bak",
            """{"SchemaVersion":1,"Folders":[{"Path":"C:/backup","UpdatedUtcTicks":100}]}""");
        var failed = false;

        using var service = new FolderViewSettingsService(path =>
        {
            if (!failed)
            {
                failed = true;
                throw new IOException("一時的な共有違反");
            }

            return File.ReadAllText(path);
        });

        Assert.True(service.TryGet(@"C:\primary", out _));
        Assert.False(service.TryGet(@"C:\backup", out _));
    }

    /// @severity=high
    /// @description 新しい列幅モデルと整合しない既存ユーザーのフォルダー別設定は、
    /// 個別変換せず全件切り捨て、現行世代の空ストアへ一度だけ移行する。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 旧世代のフォルダー別設定を全件切り捨てて現行世代へ移行すること(bool backupから読み込む)
    {
        using var scope = new AppStorageScope();
        const string oldStore = """
            {"Folders":[
              {"Path":"C:/old","ViewMode":"Icons","IconSize":160,"SortKey":"Size","SortAscending":false,"ColumnWidths":{"Name":640},"UpdatedUtcTicks":100}
            ]}
            """;
        if (backupから読み込む)
        {
            File.WriteAllText(scope.FolderViewsPath, """{"Folders": [ 壊れた""");
            File.WriteAllText(scope.FolderViewsPath + ".bak", oldStore);
        }
        else
        {
            File.WriteAllText(scope.FolderViewsPath, oldStore);
        }

        using var service = new FolderViewSettingsService();

        Assert.False(service.TryGet(@"C:\old", out _));
        service.Flush();

        var migrated = TestFolderView.ReadStore(scope.FolderViewsPath);
        Assert.Equal(FolderViewSettingsStore.CurrentSchemaVersion, migrated.SchemaVersion);
        Assert.Empty(migrated.Folders);
    }

    /// @severity=high
    /// @description 現行世代でも ColumnWidths を省略したエントリや手書きの null が混ざる可能性がある。
    /// 読み込みで落ちず、空の列幅として正規化した後も列幅の変更を保存できること。
    [Fact]
    public void 現行世代で列幅を持たない設定でも読み書きできること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(
            scope.FolderViewsPath,
            """
            {"SchemaVersion":1,"Folders":[
              {"Path":"C:/old","ViewMode":"Details","IconSize":28,"SortKey":"Name","SortAscending":true,"UpdatedUtcTicks":100},
              {"Path":"C:/null","ViewMode":"Details","IconSize":28,"SortKey":"Name","SortAscending":true,"ColumnWidths":null,"UpdatedUtcTicks":100}
            ]}
            """);

        using var service = new FolderViewSettingsService();

        Assert.True(service.TryGet(@"C:\old", out var old));
        Assert.Empty(old.ColumnWidths);
        Assert.True(service.TryGet(@"C:\null", out var nulled));
        Assert.Empty(nulled.ColumnWidths);

        service.Set(@"C:\old", new FolderViewSettings
        {
            ViewMode = "Details",
            IconSize = 28,
            SortKey = "Name",
            SortAscending = true,
            ColumnWidths = new Dictionary<string, double> { ["Name"] = 420 },
        });
        service.Flush();

        Assert.True(service.TryGet(@"C:\old", out var updated));
        Assert.Equal(420, updated.ColumnWidths["Name"]);

        var reloaded = TestFolderView.ReadStore(scope.FolderViewsPath).Folders
            .Single(folder => folder.Path == @"C:\old");
        Assert.Equal(420, reloaded.ColumnWidths["Name"]);
    }

    /// @severity=med
    /// @description サイズ列の旧既定値だけを新しい既定値へ移し、手動調整済みの幅は維持する。
    [Fact]
    public void サイズ列の旧既定幅だけを60pxへ移行すること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(
            scope.FolderViewsPath,
            """
            {"SchemaVersion":1,"Folders":[
              {"Path":"C:/default","ColumnWidths":{"Size":100},"UpdatedUtcTicks":200},
              {"Path":"C:/custom","ColumnWidths":{"Size":140},"UpdatedUtcTicks":100}
            ]}
            """);

        using var service = new FolderViewSettingsService();
        service.ReplaceDefaultColumnWidth("Size", 100, 60);
        service.Flush();

        Assert.True(service.TryGet(@"C:\default", out var defaultWidth));
        Assert.Equal(60, defaultWidth.ColumnWidths["Size"]);
        Assert.True(service.TryGet(@"C:\custom", out var customWidth));
        Assert.Equal(140, customWidth.ColumnWidths["Size"]);
    }

    /// @severity=high
    /// @description 区切り文字統一の強化以前に C:/work と C:\work の両方が記録されていた場合、
    /// 読み込み時に同じキーへ畳まれる。保存は新しい順に並ぶため素朴に代入すると古い方が勝ってしまう。
    /// 並び順に関わらず更新日時が新しいエントリが残ること。
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 正規化で畳まれるとき並び順に関わらず最新の設定が残ること(bool newestFirst)
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(
            scope.FolderViewsPath,
            newestFirst ? """
            {"SchemaVersion":1,"Folders":[
              {"Path":"C:/work","ViewMode":"Icons","IconSize":160,"SortKey":"Size","SortAscending":false,"UpdatedUtcTicks":200},
              {"Path":"C:\\work","ViewMode":"List","IconSize":24,"SortKey":"Name","SortAscending":true,"UpdatedUtcTicks":100}
            ]}
            """ : """
            {"SchemaVersion":1,"Folders":[
              {"Path":"C:\\work","ViewMode":"List","IconSize":24,"SortKey":"Name","SortAscending":true,"UpdatedUtcTicks":100},
              {"Path":"C:/work","ViewMode":"Icons","IconSize":160,"SortKey":"Size","SortAscending":false,"UpdatedUtcTicks":200}
            ]}
            """);

        using var service = new FolderViewSettingsService();

        Assert.True(service.TryGet(@"C:\work", out var stored));
        Assert.Equal("Icons", stored.ViewMode);
        Assert.Equal(160, stored.IconSize);
    }

    /// @severity=med
    [Fact]
    public void 壊れたフォルダー別設定はバックアップから復旧されること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.FolderViewsPath, """{"Folders": [ 壊れた""");
        File.WriteAllText(
            scope.FolderViewsPath + ".bak",
            "{\"SchemaVersion\":1,\"Folders\":[{\"Path\":" + JsonSerializer.Serialize(SamplePath)
                + ",\"ViewMode\":\"Icons\",\"IconSize\":160,\"SortKey\":\"Size\",\"SortAscending\":false,\"UpdatedUtcTicks\":123}]}");

        using var service = new FolderViewSettingsService();

        Assert.True(service.TryGet(SamplePath, out var stored));
        Assert.Equal("Icons", stored.ViewMode);
        Assert.Equal(160, stored.IconSize);
        Assert.False(stored.SortAscending);
    }

    /// @severity=high
    /// @description JSON としては有効でもルート配列が null の設定は破損扱いにし、
    /// 起動を止めずバックアップへ切り替えること。
    [Fact]
    public void フォルダー配列がnullならバックアップから復旧されること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.FolderViewsPath, """{"SchemaVersion":1,"Folders":null}""");
        File.WriteAllText(
            scope.FolderViewsPath + ".bak",
            "{\"SchemaVersion\":1,\"Folders\":[{\"Path\":" + JsonSerializer.Serialize(SamplePath)
                + ",\"ViewMode\":\"List\",\"IconSize\":24,\"SortKey\":\"Name\",\"SortAscending\":true,\"UpdatedUtcTicks\":123}]}");

        using var service = new FolderViewSettingsService();

        Assert.True(service.TryGet(SamplePath, out var stored));
        Assert.Equal("List", stored.ViewMode);
        Assert.Equal(24, stored.IconSize);
    }

    /// <summary>現行世代の項目が空 Path・null だと本体全体を破損扱いにし、辞書へ取り込む前にバックアップへ戻す。</summary>
    [Theory]
    [InlineData("""{"SchemaVersion":1,"Folders":[{"Path":"C:/primary","UpdatedUtcTicks":200},{"Path":"  ","UpdatedUtcTicks":100}]}""")]
    [InlineData("""{"SchemaVersion":1,"Folders":[{"Path":"C:/primary","UpdatedUtcTicks":200},null]}""")]
    public void 空のPathやnull項目を含む本体は破損としてバックアップから復旧すること(string primary)
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.FolderViewsPath, primary);
        File.WriteAllText(
            scope.FolderViewsPath + ".bak",
            """{"SchemaVersion":1,"Folders":[{"Path":"C:/backup","UpdatedUtcTicks":100}]}""");

        using var service = new FolderViewSettingsService();

        Assert.True(service.TryGet(@"C:\backup", out _));
        Assert.False(service.TryGet(@"C:\primary", out _));
    }

    [Fact]
    public void 読み取り失敗が再試行の上限を超えて続けば本体を諦めてバックアップへ切り替えること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(
            scope.FolderViewsPath,
            """{"SchemaVersion":1,"Folders":[{"Path":"C:/primary","UpdatedUtcTicks":200}]}""");
        File.WriteAllText(
            scope.FolderViewsPath + ".bak",
            """{"SchemaVersion":1,"Folders":[{"Path":"C:/backup","UpdatedUtcTicks":100}]}""");
        var primaryReads = 0;

        using var service = new FolderViewSettingsService(path =>
        {
            if (path == scope.FolderViewsPath)
            {
                primaryReads++;
                throw new IOException("共有違反が続く");
            }

            return File.ReadAllText(path);
        });

        Assert.Equal(4, primaryReads);
        Assert.True(service.TryGet(@"C:\backup", out _));
        Assert.False(service.TryGet(@"C:\primary", out _));
    }

    [Fact]
    public void I_O以外の読み取り失敗は再試行せずバックアップへ切り替えること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(
            scope.FolderViewsPath,
            """{"SchemaVersion":1,"Folders":[{"Path":"C:/primary","UpdatedUtcTicks":200}]}""");
        File.WriteAllText(
            scope.FolderViewsPath + ".bak",
            """{"SchemaVersion":1,"Folders":[{"Path":"C:/backup","UpdatedUtcTicks":100}]}""");
        var primaryReads = 0;

        using var service = new FolderViewSettingsService(path =>
        {
            if (path == scope.FolderViewsPath)
            {
                primaryReads++;
                throw new UnauthorizedAccessException("アクセス拒否");
            }

            return File.ReadAllText(path);
        });

        Assert.Equal(1, primaryReads);
        Assert.True(service.TryGet(@"C:\backup", out _));
    }

    /// @description 重複を1件に畳んだ結果は、次の保存でファイルへも反映する。
    [Fact]
    public void 読み込みで畳んだ重複は保存で1件へ書き戻されること()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(
            scope.FolderViewsPath,
            """
            {"SchemaVersion":1,"Folders":[
              {"Path":"C:/work","ViewMode":"Icons","UpdatedUtcTicks":200},
              {"Path":"C:\\work","ViewMode":"List","UpdatedUtcTicks":100}
            ]}
            """);

        using var service = new FolderViewSettingsService();
        service.Flush();

        var folder = Assert.Single(TestFolderView.ReadStore(scope.FolderViewsPath).Folders);
        Assert.Equal("Icons", folder.ViewMode);
    }

    [Fact]
    public void 読み込みで上限を超えた分は古い順に捨てて書き戻すこと()
    {
        using var scope = new AppStorageScope();
        var store = new FolderViewSettingsStore
        {
            SchemaVersion = FolderViewSettingsStore.CurrentSchemaVersion,
            Folders = Enumerable.Range(1, 4097)
                .Select(index => new FolderViewSettings { Path = $@"C:\Kiriha.Tests\load-cap\{index}", UpdatedUtcTicks = index })
                .ToList(),
        };
        File.WriteAllText(
            scope.FolderViewsPath,
            JsonSerializer.Serialize(store, FolderViewSettingsJsonContext.Default.FolderViewSettingsStore));

        using var service = new FolderViewSettingsService();
        service.Flush();

        Assert.False(service.TryGet(@"C:\Kiriha.Tests\load-cap\1", out _));
        Assert.True(service.TryGet(@"C:\Kiriha.Tests\load-cap\2", out _));
        Assert.Equal(4096, TestFolderView.ReadStore(scope.FolderViewsPath).Folders.Count);
    }

    // ---- 変更の記録（Set / Clear / ReplaceDefaultColumnWidth）----

    [Fact]
    public void 空のパスへの設定は記録せず保存もしないこと()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();

        service.Set("", TestFolderView.Variant(0));
        service.Flush();

        Assert.False(File.Exists(scope.FolderViewsPath));
    }

    /// @description 同じ内容の再設定は更新時刻を進めず、保存も走らせない（保存が走れば .bak ができる）。
    [Fact]
    public void 同じ内容を再設定しても更新時刻を変えず再保存しないこと()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();
        service.Set(SamplePath, TestFolderView.Variant(0));
        service.Flush();
        Assert.True(service.TryGet(SamplePath, out var first));

        service.Set(SamplePath, TestFolderView.Variant(0));
        service.Flush();

        Assert.True(service.TryGet(SamplePath, out var second));
        Assert.Equal(first.UpdatedUtcTicks, second.UpdatedUtcTicks);
        Assert.False(File.Exists(scope.FolderViewsPath + ".bak"));
    }

    [Fact]
    public void 内容を変えて再設定すると新しい内容へ置き換わること()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();
        service.Set(SamplePath, TestFolderView.Variant(0));

        service.Set(SamplePath, TestFolderView.Variant(1));

        Assert.True(service.TryGet(SamplePath, out var stored));
        Assert.Equal("List", stored.ViewMode);
        Assert.Equal(24, stored.IconSize);
    }

    [Fact]
    public void 上限に達した状態で新しいパスを足すと古い一部を捨てること()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();
        for (var index = 0; index <= 4096; index++)
        {
            service.Set($@"C:\Kiriha.Tests\cap-sync\{index}", TestFolderView.Variant(index));
        }

        service.Flush();

        // 4096 件に達した時点で 512 件（上限の 1/8）を捨ててから 1 件足す。
        Assert.Equal(3585, TestFolderView.ReadStore(scope.FolderViewsPath).Folders.Count);
        Assert.True(service.TryGet(@"C:\Kiriha.Tests\cap-sync\4096", out _));
    }

    [Fact]
    public void 全消去して保存すると空の現行世代が書かれること()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();
        service.Set(SamplePath, TestFolderView.Variant(0));
        service.Flush();

        service.Clear();
        service.Flush();

        var store = TestFolderView.ReadStore(scope.FolderViewsPath);
        Assert.Equal(FolderViewSettingsStore.CurrentSchemaVersion, store.SchemaVersion);
        Assert.Empty(store.Folders);
    }

    private const string UnchangedStore =
        """{"SchemaVersion":1,"Folders":[{"Path":"C:/default","ColumnWidths":{"Size":100},"UpdatedUtcTicks":200}]}""";

    [Fact]
    public void 旧既定幅と一致する列が無ければ保存し直さないこと()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.FolderViewsPath, UnchangedStore);
        using var service = new FolderViewSettingsService();

        service.ReplaceDefaultColumnWidth("Size", 140, 60);
        service.Flush();

        Assert.Equal(UnchangedStore, File.ReadAllText(scope.FolderViewsPath));
    }

    [Fact]
    public void 破棄後の列幅の移行は記憶も保存も変えないこと()
    {
        using var scope = new AppStorageScope();
        File.WriteAllText(scope.FolderViewsPath, UnchangedStore);
        var service = new FolderViewSettingsService();
        service.Dispose();

        service.ReplaceDefaultColumnWidth("Size", 100, 60);
        service.Flush();

        Assert.True(service.TryGet(@"C:\default", out var stored));
        Assert.Equal(100, stored.ColumnWidths["Size"]);
        Assert.Equal(UnchangedStore, File.ReadAllText(scope.FolderViewsPath));
    }

    // ---- 保存（Flush）の失敗と繰り返し ----

    /// @description 書けなかった分は保留のまま残し、次の Flush で書き直す。
    [Fact]
    public void 保存に失敗しても例外を投げず次のFlushで書き直すこと()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();
        Directory.CreateDirectory(scope.FolderViewsPath);
        service.Set(SamplePath, TestFolderView.Variant(0));

        var failed = Record.Exception(service.Flush);
        Directory.Delete(scope.FolderViewsPath);
        service.Flush();

        Assert.Null(failed);
        var folder = Assert.Single(TestFolderView.ReadStore(scope.FolderViewsPath).Folders);
        Assert.Equal(SamplePath, folder.Path, ignoreCase: true);
        Assert.Empty(Directory.GetFiles(scope.Directory, "*.tmp"));
    }

    /// @description 変更が無ければ二度目の Flush はファイルを書き換えない（書き換えれば .bak ができる）。
    [Fact]
    public void 続けてFlushしても二度目は書き込まないこと()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();
        service.Set(SamplePath, TestFolderView.Variant(0));
        service.Flush();

        service.Flush();

        Assert.False(File.Exists(scope.FolderViewsPath + ".bak"));
    }

    // ---- 並行性（concurrency）----

    /// @severity=high
    [Fact]
    public async Task 同一パスへ並行更新してもTryGetが一貫したスナップショットを返すこと()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();
        const string path = @"C:\Kiriha.Tests\concurrent";
        service.Set(path, TestFolderView.Variant(0));

        var failures = new ConcurrentBag<string>();
        const int writers = 2;
        using var start = new Barrier(writers + 1);
        using var writersDone = new CountdownEvent(writers);

        var writerTasks = Enumerable.Range(0, writers).Select(index => Task.Run(() =>
        {
            start.SignalAndWait();
            try
            {
                for (var round = 0; round < 500; round++)
                {
                    service.Set(path, TestFolderView.Variant(round + index));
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
                if (!service.TryGet(path, out var current))
                {
                    failures.Add("更新中に設定が取得できなくなりました");
                    break;
                }

                if (!TestFolderView.IsConsistent(current))
                {
                    failures.Add($"混ざった内容を取得しました: {current.ViewMode}/{current.IconSize}");
                    break;
                }
            }
        });

        await Task.WhenAll(writerTasks.Append(readerTask));
        Assert.Empty(failures);

        Assert.True(service.TryGet(path, out var last));
        Assert.True(TestFolderView.IsConsistent(last));
        service.Flush();
    }

    /// @severity=high
    [Fact]
    public async Task 並行更新後のFlushで保留中の全件がファイルへ書き出されること()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();

        const int threads = 8;
        const int perThread = 50;
        using var start = new Barrier(threads);
        await Task.WhenAll(Enumerable.Range(0, threads).Select(thread => Task.Run(() =>
        {
            start.SignalAndWait();
            for (var index = 0; index < perThread; index++)
            {
                service.Set($@"C:\Kiriha.Tests\flush\{thread}\{index}", TestFolderView.Variant(index));
            }
        })));

        service.Flush();

        var store = TestFolderView.ReadStore(scope.FolderViewsPath);
        Assert.Equal(threads * perThread, store.Folders.Count);
        Assert.All(store.Folders, folder => Assert.True(TestFolderView.IsConsistent(folder)));
        Assert.Empty(Directory.GetFiles(scope.Directory, "*.tmp"));
    }

    /// @severity=med
    [Fact]
    public async Task 並行更新と全消去を混在させてもFlush後のファイルが整合していること()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();

        const int writers = 6;
        using var start = new Barrier(writers + 1);
        using var writersDone = new CountdownEvent(writers);

        var writerTasks = Enumerable.Range(0, writers).Select(thread => Task.Run(() =>
        {
            start.SignalAndWait();
            try
            {
                for (var index = 0; index < 200; index++)
                {
                    service.Set($@"C:\Kiriha.Tests\chaos\{thread}\{index}", TestFolderView.Variant(index));
                }
            }
            finally
            {
                writersDone.Signal();
            }
        })).ToArray();

        var clearTask = Task.Run(() =>
        {
            start.SignalAndWait();
            while (!writersDone.IsSet)
            {
                service.Clear();
            }
        });

        await Task.WhenAll(writerTasks.Append(clearTask));
        service.Flush();

        var store = TestFolderView.ReadStore(scope.FolderViewsPath);
        Assert.All(store.Folders, folder =>
        {
            Assert.NotEqual("", folder.Path);
            Assert.True(TestFolderView.IsConsistent(folder));
        });
        Assert.Equal(
            store.Folders.Select(folder => folder.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            store.Folders.Count);
        Assert.Empty(Directory.GetFiles(scope.Directory, "*.tmp"));
    }

    /// @severity=high
    /// @description 終了処理は ShutdownRequested で Dispose → その後 MainWindow.OnClosing 経由で
    /// Flush が走る順序になり得る。破棄後の Flush / Set / Clear が例外を投げると終了処理が中断して
    /// ウィンドウ位置などの保存が飛ぶため投げないこと。さらに、破棄時点の保留分が確実に書き出され、
    /// 破棄後の Set / Clear が「書き切った内容」を上書きしないこと（特に Clear による全消去）。
    [Fact]
    public void 破棄後のFlushやSetが例外を投げず保存済みの内容を壊さないこと()
    {
        using var scope = new AppStorageScope();
        const string beforeDispose = @"C:\Kiriha.Tests\after-dispose";
        const string afterDispose = @"C:\Kiriha.Tests\after-dispose2";

        var service = new FolderViewSettingsService();
        service.Set(beforeDispose, TestFolderView.Variant(0));

        service.Dispose();
        service.Dispose(); // 二重破棄も安全

        // 破棄後の呼び出しはいずれも例外を投げず、保存内容も変えない
        service.Flush();
        service.Set(afterDispose, TestFolderView.Variant(1));
        service.Clear();
        service.Flush();

        var store = TestFolderView.ReadStore(scope.FolderViewsPath);

        // 破棄時点の保留分は書き切られている（後続の Clear で消えていない）
        var persisted = Assert.Single(store.Folders);
        Assert.Equal(beforeDispose, persisted.Path, ignoreCase: true);
        Assert.True(TestFolderView.IsConsistent(persisted));

        // 破棄後に Set したエントリは永続化されない
        Assert.DoesNotContain(
            store.Folders,
            folder => folder.Path.Equals(afterDispose, StringComparison.OrdinalIgnoreCase));
    }

    /// @severity=low
    [Fact]
    public async Task 上限を超える並行更新でもエントリ数が上限以内に保たれること()
    {
        using var scope = new AppStorageScope();
        using var service = new FolderViewSettingsService();

        const int threads = 4;
        const int perThread = 1300; // 合計 5200 件 > MaxEntries(4096)
        using var start = new Barrier(threads);
        await Task.WhenAll(Enumerable.Range(0, threads).Select(thread => Task.Run(() =>
        {
            start.SignalAndWait();
            for (var index = 0; index < perThread; index++)
            {
                service.Set($@"C:\Kiriha.Tests\cap\{thread}\{index}", TestFolderView.Variant(index));
            }
        })));

        service.Flush();

        var store = TestFolderView.ReadStore(scope.FolderViewsPath);
        Assert.InRange(store.Folders.Count, 1, 4096);
        Assert.Equal(
            store.Folders.Select(folder => folder.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            store.Folders.Count);
    }
}

/// <summary>FolderViewSettings の相関付きバリアントと、永続化ファイルの読み戻しヘルパー。</summary>
internal static class TestFolderView
{
    public static FolderViewSettings Variant(int seed)
    {
        var iconsView = seed % 2 == 0;
        return new FolderViewSettings
        {
            ViewMode = iconsView ? "Icons" : "List",
            IconSize = iconsView ? 96 : 24,
            SortKey = iconsView ? "Size" : "Name",
            SortAscending = iconsView,
        };
    }

    /// <summary>4つのプロパティが同一バリアント由来か（＝torn read が起きていないか）。</summary>
    public static bool IsConsistent(FolderViewSettings settings)
    {
        if (settings.ViewMode != "Icons" && settings.ViewMode != "List")
        {
            return false;
        }

        var iconsView = settings.ViewMode == "Icons";
        return settings.IconSize.Equals(iconsView ? 96d : 24d)
               && settings.SortKey == (iconsView ? "Size" : "Name")
               && settings.SortAscending == iconsView;
    }

    public static FolderViewSettingsStore ReadStore(string path)
    {
        Assert.True(File.Exists(path), $"フォルダー別表示設定が保存されていません: {path}");
        var store = JsonSerializer.Deserialize(
            File.ReadAllText(path),
            FolderViewSettingsJsonContext.Default.FolderViewSettingsStore);
        Assert.NotNull(store);
        return store!;
    }
}
