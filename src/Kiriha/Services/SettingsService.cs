using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiriha.Services;

/// <summary>アプリ設定（AppStoragePaths.Directory 配下の settings.json に永続化）。</summary>
public sealed class AppSettings
{
    internal const double DefaultColNameWidth = 300;
    internal const double DefaultColModifiedWidth = 160;
    internal const double DefaultColCreatedWidth = 170;
    internal const double DefaultColTypeWidth = 140;
    internal const double DefaultColSizeWidth = 60;
    internal const double DefaultColLocationWidth = 200;
    internal const double DefaultSidebarWidth = 230;
    internal const double DefaultVerticalTabWidth = 240;
    internal const double DefaultVerticalTabHeight = 34;
    internal const double DefaultPreviewWidth = 280;
    internal const double DefaultGalleryStripHeight = 116;

    /// <summary>固定タブのパス（並び順どおり）。次回起動時に復元する。</summary>
    public List<string> PinnedPaths { get; set; } = new();

    /// <summary>設定タブを固定タブとして次回起動時も復元する。</summary>
    public bool PinnedSettingsTab { get; set; }

    public bool ShowHidden { get; set; }

    public bool ShowExtensions { get; set; }

    /// <summary>起動時に自動で更新をチェックするかどうか。</summary>
    public bool CheckUpdatesOnStartup { get; set; } = true;

    /// <summary>「このバージョンをスキップ」で無視した更新タグ（自動チェック時のみ有効）。</summary>
    public string IgnoreUpdateTag { get; set; } = "";

    /// <summary>エクスプローラーの「項目チェックボックス」相当。</summary>
    public bool ShowCheckBoxes { get; set; }

    /// <summary>お気に入りの内容（左ペインの「お気に入り」表示で使う）。</summary>
    public List<Kiriha.Models.BookmarkNode> Bookmarks { get; set; } = new();

    /// <summary>Kiriha のクイックアクセス表示順。Windows 側に存在する項目だけをこの順で並べる。</summary>
    public List<string> QuickAccessOrder { get; set; } = new();

    /// <summary>最後に使った表示モード（新規タブの既定）。</summary>
    public string DefaultViewMode { get; set; } = "Details";

    /// <summary>最後に使ったアイコンサイズ（マウスホイールで連続変更、新規タブの既定）。</summary>
    public double DefaultIconSize { get; set; } = 28;

    /// <summary>最後に使った並べ替え列（新規タブの既定）。</summary>
    public string DefaultSortKey { get; set; } = "Name";

    /// <summary>最後に使った並べ替え方向（新規タブの既定）。</summary>
    public bool DefaultSortAscending { get; set; } = true;

    /// <summary>前回のウィンドウサイズ（0 以下なら既定値を使う）。</summary>
    public double WindowWidth { get; set; }

    public double WindowHeight { get; set; }

    /// <summary>前回のウィンドウ位置（両方 0 なら OS 既定）。</summary>
    public int WindowX { get; set; } = int.MinValue;

    public int WindowY { get; set; } = int.MinValue;

    /// <summary>前回最大化で終了したか。</summary>
    public bool WindowMaximized { get; set; }

    /// <summary>終了時にウィンドウが表示されていたモニターの作業領域。
    /// 最大化時も同じモニターへ復元するために使う。</summary>
    public int WindowMonitorX { get; set; } = int.MinValue;

    public int WindowMonitorY { get; set; } = int.MinValue;

    public int WindowMonitorWidth { get; set; }

    public int WindowMonitorHeight { get; set; }

    /// <summary>ウィンドウのサイズと位置を保存して次回復元する（設定画面で切替、既定 ON）。</summary>
    public bool RememberWindowBounds { get; set; } = true;

    /// <summary>左ペインの表示状態。</summary>
    public bool ShowSidebar { get; set; } = true;

    /// <summary>左ペインの表示内容（<see cref="Kiriha.Models.SidebarMode"/> の名前）。
    /// 空文字は未設定で、旧 <see cref="SidebarShowTree"/> から移行する。</summary>
    public string SidebarMode { get; set; } = "";

    /// <summary>旧バージョンの「ツリー表示」フラグ。<see cref="SidebarMode"/> へ移行済みだが、
    /// 既存の settings.json がまだ持っているため読み取り用に残す（移行後は false に固定する）。</summary>
    public bool SidebarShowTree { get; set; }

    /// <summary>ツリー表示を現在のフォルダーへ自動追従させる
    /// （VS の「アクティブ ドキュメントとの同期」トグル。既定はオン）。</summary>
    public bool SidebarTreeSyncActive { get; set; } = true;

    /// <summary>左ペインの幅。</summary>
    public double SidebarWidth { get; set; } = DefaultSidebarWidth;

    /// <summary>垂直タブバーの幅。</summary>
    public double VerticalTabWidth { get; set; } = DefaultVerticalTabWidth;

    /// <summary>タブ 1 行の高さ（厚み）。設定タブから変更する。</summary>
    public double VerticalTabHeight { get; set; } = DefaultVerticalTabHeight;

    /// <summary>プレビューペインの表示状態（Alt+P）。</summary>
    public bool ShowPreviewPane { get; set; }

    /// <summary>プレビューペインの幅（境界の Thumb ドラッグで変更）。</summary>
    public double PreviewWidth { get; set; } = DefaultPreviewWidth;

    /// <summary>ギャラリー表示の下部サムネイルストリップの高さ（Thumb ドラッグで変更、全タブ共通）。</summary>
    public double GalleryStripHeight { get; set; } = DefaultGalleryStripHeight;

    /// <summary>ギャラリー動画の音量（0.0〜1.0、全タブ共通）。</summary>
    public double VideoVolume { get; set; } = 0.7;

    /// <summary>ギャラリー動画のミュート状態（全タブ共通）。</summary>
    public bool VideoMuted { get; set; }

    /// <summary>ギャラリー動画の再生速度（1.0 が等速、全タブ共通）。</summary>
    public double VideoRate { get; set; } = 1.0;

    /// <summary>ステータスバーの表示状態（表示メニューで切替）。</summary>
    public bool ShowStatusBar { get; set; } = true;

    /// <summary>コンパクトビュー（行の高さを詰める。表示メニューで切替、新規タブの既定）。</summary>
    public bool CompactView { get; set; }

    /// <summary>タブのダブルクリック動作（None / Pin / Close）。</summary>
    public string TabDoubleClickAction { get; set; } = "None";

    /// <summary>タブのホイールクリック動作（None / Pin / Close）。既定はこれまで通り閉じる。</summary>
    public string TabMiddleClickAction { get; set; } = "Close";

    /// <summary>通常タブが固定タブと同じフォルダーへ移動したとき、固定タブへ統合する（既定 ON）。</summary>
    public bool AvoidDuplicateTabs { get; set; } = true;

    /// <summary>フォルダー背景のダブルクリック動作（None / Up / Refresh）。</summary>
    public string BackgroundDoubleClickAction { get; set; } = "None";

    /// <summary>フォルダー背景のホイールクリック動作（None / Up / Refresh）。</summary>
    public string BackgroundMiddleClickAction { get; set; } = "None";

    /// <summary>フォルダーツリーからのドラッグ開始を禁止する。</summary>
    public bool SidebarTreeDragDisabled { get; set; }

    /// <summary>フォルダーツリーへのドロップ受け入れを禁止する。</summary>
    public bool SidebarTreeDropDisabled { get; set; }

    /// <summary>テーマ（System / Light / Dark）。</summary>
    public string ThemePreference { get; set; } = "System";

    /// <summary>UI 表示言語のロケールキー（例: "ja_JP"）。空文字は「自動判定」で、
    /// 初回インストール直後はこれになる（OS の UI 言語から LocalizationService が決める）。</summary>
    public string Locale { get; set; } = "";

    /// <summary>新しいタブで開く既定フォルダー（空ならユーザーフォルダー）。</summary>
    public string StartupPath { get; set; } = "";

    /// <summary>終了時に開いていたタブを次回復元する（Chrome の「前回開いていたページ」相当）。</summary>
    public bool RestoreAllTabs { get; set; }

    /// <summary>終了時に開いていたタブのパス（RestoreAllTabs 用）。</summary>
    public List<string> OpenTabPaths { get; set; } = new();

    /// <summary>終了時に設定タブ（固定ではない）が開いていたか（RestoreAllTabs 用）。</summary>
    public bool OpenSettingsTab { get; set; }

    /// <summary>終了時に選択していたタブが設定タブだったか（次回起動時の選択状態復元用）。</summary>
    public bool LastSelectedTabIsSettings { get; set; }

    /// <summary>終了時に選択していたタブのパス（設定タブの場合は空。次回起動時の選択状態復元用）。</summary>
    public string LastSelectedTabPath { get; set; } = "";

    /// <summary>詳細表示の列幅（ヘッダーの Thumb ドラッグで変更、次回起動時に復元）。</summary>
    public double ColNameWidth { get; set; } = DefaultColNameWidth;

    public double ColModifiedWidth { get; set; } = DefaultColModifiedWidth;

    public double ColCreatedWidth { get; set; } = DefaultColCreatedWidth;

    public double ColTypeWidth { get; set; } = DefaultColTypeWidth;

    public double ColSizeWidth { get; set; } = DefaultColSizeWidth;

    /// <summary>詳細表示の列幅既定値を移行した世代。0 は v1.0.71 以前の既定値。</summary>
    public int DetailColumnDefaultsVersion { get; set; }

    /// <summary>「場所」列（再帰検索結果でだけ表示）の幅。次回起動時に復元。</summary>
    public double ColLocationWidth { get; set; } = DefaultColLocationWidth;

    /// <summary>詳細表示の列の表示 / 非表示（ヘッダー右クリックで切替、次回起動時に復元）。</summary>
    public bool ShowColModified { get; set; } = true;

    public bool ShowColCreated { get; set; }

    public bool ShowColType { get; set; } = true;

    public bool ShowColSize { get; set; } = true;

    /// <summary>ファイル一覧で使うアイコンセット。未設定なら旧 UseMaterialIcons から移行する。</summary>
    public string? IconSet { get; set; }

    /// <summary>v1.0.17 以前の設定から移行するために保持する旧フラグ。</summary>
    public bool UseMaterialIcons { get; set; }

    /// <summary>右クリックメニューの実装方式（<see cref="Kiriha.Models.ContextMenuStyle"/> の enum 名）。
    /// 未設定・不正値は既定の Modern として扱う。</summary>
    public string? ContextMenuStyle { get; set; }

    /// <summary>ウィンドウにアクリル（半透明ぼかし）効果を使う（Lhamiel / RealTimeTranslator と同等、設定画面で切替）。</summary>
    public bool UseAcrylicBackground { get; set; } = true;

    /// <summary>ギャラリー表示の画像・動画に RCAS の鮮鋭化を掛ける（拡大時のぼけ対策、既定 ON）。</summary>
    public bool SharpenGallery { get; set; } = true;

    /// <summary>鮮鋭化の強さ（SharpenStrength の名前。Low / Normal / High / Max）。</summary>
    public string SharpenStrength { get; set; } = "Normal";

    /// <summary>ギャラリーの超解像に使うモデル。</summary>
    public string GalleryMlModel { get; set; } = "RealEsrgan";

    /// <summary>AI超解像の利用を明示的に有効にしたか。モデル準備成功後にだけ保存する。</summary>
    public bool GalleryMlEnabled { get; set; }

    /// <summary>通常拡大した原画像に対するML結果の適用率（0～100）。</summary>
    public int GalleryMlStrengthPercent { get; set; } = 100;

    /// <summary>ML推論の分割サイズ（Low / Normal / High）。</summary>
    public string GalleryMlMemoryMode { get; set; } = "Normal";

    /// <summary>高画質化する動画の種類（General / Anime）。</summary>
    public string VideoEnhanceKind { get; set; } = "General";

    /// <summary>超解像の演算を任せる PC の識別子（<see cref="GalleryMlHosts"/> の Id）。空ならこの PC で演算する。</summary>
    public string GalleryMlRemoteId { get; set; } = "";

    /// <summary>任せる PC につながらないとき、この PC で演算する。</summary>
    public bool GalleryMlFallbackToLocal { get; set; } = true;

    /// <summary>演算を任せられるように登録した PC。</summary>
    public List<RemoteMlPeer> GalleryMlHosts { get; set; } = new();

    /// <summary>
    /// 登録した住所でつながらず、探して見つけた住所（<see cref="GalleryMlHosts"/> の Id ごと。無ければ項目なし）。
    /// 入力した住所は上書きしない。
    /// </summary>
    public Dictionary<string, string> GalleryMlFoundAddresses { get; set; } = new();

    /// <summary>許可した PC からの超解像を、この PC で演算する。</summary>
    public bool GalleryMlLend { get; set; }

    /// <summary>この PC の GPU を使うことを許可した PC。</summary>
    public List<RemoteMlPeer> GalleryMlClients { get; set; } = new();

    /// <summary>動画の早送り・巻き戻し 1 回あたりの秒数（既定 1 秒）。</summary>
    public double VideoSeekSeconds { get; set; } = 1.0;

    /// <summary>Kiriha 内で画像をダブルクリックしたとき、別ウィンドウのビューアーで開く（既定 ON）。
    /// Windows の関連付けには関与しない（エクスプローラーからの起動は従来どおり）。
    /// キー名は旧「ギャラリーで開く」のまま（変えると既存利用者の値が既定へ戻るため）。</summary>
    public bool OpenImagesInGallery { get; set; } = true;

    /// <summary>Kiriha 内で動画をダブルクリックしたとき、別ウィンドウのビューアーで開く（既定 ON）。</summary>
    public bool OpenVideosInGallery { get; set; } = true;

    /// <summary>ビューアーの前回のウィンドウ幅（DIP。0 以下は未保存）。</summary>
    public double ViewerWindowWidth { get; set; }

    /// <summary>ビューアーの前回のウィンドウ高さ（DIP。0 以下は未保存）。</summary>
    public double ViewerWindowHeight { get; set; }

    /// <summary>ビューアーの前回のウィンドウ位置 X（物理ピクセル。<see cref="int.MinValue"/> は未保存）。</summary>
    public int ViewerWindowX { get; set; } = int.MinValue;

    /// <summary>ビューアーの前回のウィンドウ位置 Y（物理ピクセル。<see cref="int.MinValue"/> は未保存）。</summary>
    public int ViewerWindowY { get; set; } = int.MinValue;

    /// <summary>ビューアーを最大化したまま閉じたか。</summary>
    public bool ViewerWindowMaximized { get; set; }

    /// <summary>ターミナルを管理者として起動する（既定 OFF）。Kiriha 自身は昇格しない
    /// （詳細は <see cref="TerminalLauncher.RunAsAdmin"/>）。</summary>
    public bool RunTerminalAsAdmin { get; set; }

    /// <summary>「新規ファイル作成」の一覧に出す項目（保存順に並ぶ）。プロパティが無い旧設定は初期項目（<see cref="NewFileItemRules.CreateDefaults"/>）になり、
    /// 空の配列は空のまま保つ。この PC の ShellNew 登録は保存せず、実行時に走査して後ろへ足す。</summary>
    public List<Kiriha.Models.NewFileItemSetting> NewFileItems { get; set; } = NewFileItemRules.CreateDefaults();

    /// <summary>最小化時にタスクバーではなくタスクトレイに格納する（Discord と同等の挙動、既定 OFF）。</summary>
    public bool MinimizeToTray { get; set; }

    /// <summary>起動時にウィンドウを表示せずタスクトレイに格納した状態で開始する（Discord と同等の挙動、既定 OFF）。</summary>
    public bool StartMinimizedToTray { get; set; }
}

/// <summary>Native AOT 用の JSON source generator コンテキスト。</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

public static class SettingsService
{
    // 置き場は AppStoragePaths が正本（テストが実ユーザーの設定を壊さないよう差し替え可能）。
    private static string SettingsPath => Path.Combine(AppStoragePaths.Directory, "settings.json");
    private static string BackupPath => SettingsPath + ".bak";

    /// <summary>一時的に開けないときの再試行の間隔。Save の置き換えやウイルス対策の走査の間は読めない。
    /// 起動時に UI スレッドで待つので、本体とバックアップを合わせて 300ms 以内にする。</summary>
    private static readonly int[] ReadRetryDelaysMilliseconds = [20, 40, 80];

    /// <summary>読み込めず、中身が分からないままのファイル。上書きする前に別名へ写す。</summary>
    private static readonly ConcurrentDictionary<string, byte> Unpreserved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>読み込みを再試行し、存在しない（null）と読めなかった（例外なし・false）を分ける。</summary>
    internal static bool TryReadStored(string path, Func<string, string> readText, string label, out string? text)
    {
        text = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                text = readText(path);
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       && attempt < ReadRetryDelaysMilliseconds.Length)
            {
                Logger.Log($"{label}を読み込めませんでした（再試行します）: {ex.Message}", LogLevel.Debug);
                Thread.Sleep(ReadRetryDelaysMilliseconds[attempt]);
            }
            catch (Exception ex)
            {
                Logger.LogException($"{label}を読み込めませんでした: {path}", ex);
                return false;
            }
        }
    }

    /// <summary>ファイルを「名前-日時.corrupt.json」へ写す。読み取りを拒否されて写せなければ改名する
    /// （共有違反の間は改名もしない）。元が無ければ何もせず成功にする。</summary>
    internal static bool TryPreserveCopy(string path)
    {
        try
        {
            var source = path.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;
            var copy = Path.Combine(
                Path.GetDirectoryName(path)!,
                $"{Path.GetFileNameWithoutExtension(source)}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid().ToString("N")[..4]}.corrupt.json");
            try
            {
                File.Copy(path, copy, overwrite: false);
            }
            catch (UnauthorizedAccessException)
            {
                // 読み取りだけの拒否は待っても直らないので、保存を止め続けないようにする。
                File.Move(path, copy, overwrite: false);
            }

            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException($"読み込めなかったファイルを退避できませんでした: {path}", ex);
            return false;
        }
    }

    public static AppSettings Load()
    {
        // 本体 → バックアップの順に試す。本体が「壊れている」場合だけでなく「存在しない」場合も
        // バックアップを見る: Save の File.Replace は本体を .bak へ移してから一時ファイルを本体名へ
        // 置き換えるため、その途中でプロセスが落ちると「本体なし + 正常な .bak」だけが残り、
        // 以前はバックアップを無視して設定が既定値へ戻っていた。
        if (TryLoadFrom(SettingsPath, isBackup: false) is { } primary)
        {
            return primary;
        }

        if (TryLoadFrom(BackupPath, isBackup: true) is { } backup)
        {
            Logger.Log("設定バックアップを採用して復旧しました");
            return backup;
        }

        return new AppSettings();
    }

    /// <summary>指定ファイルから設定を読む。読めない・壊れている場合は null。</summary>
    private static AppSettings? TryLoadFrom(string path, bool isBackup)
    {
        var label = isBackup ? "設定バックアップ" : "設定ファイル";
        if (!TryReadStored(path, File.ReadAllText, label, out var text))
        {
            // 内容が壊れた証拠はないので、ここでは写さず、上書きする前に写す。
            Unpreserved[path] = 0;
            return null;
        }

        if (text is null)
        {
            return null;
        }

        try
        {
            return Normalize(JsonSerializer.Deserialize(text, SettingsJsonContext.Default.AppSettings)
                             ?? new AppSettings());
        }
        catch (JsonException ex)
        {
            // 内容が本当に壊れているときだけ退避する（正常なファイルで *.corrupt.json を増やさない）。
            Logger.LogException($"{label}の内容が壊れています", ex);
            if (!isBackup && !TryPreserveCopy(path))
            {
                Unpreserved[path] = 0;
            }

            return null;
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            foreach (var path in new[] { SettingsPath, BackupPath })
            {
                if (!Unpreserved.ContainsKey(path)) continue;
                if (!TryPreserveCopy(path))
                {
                    Logger.Log("読み込めなかった設定を退避できないため、保存を見送りました", LogLevel.Warning);
                    return;
                }

                Unpreserved.TryRemove(path, out _);
            }

            // 書き込みは AtomicFile に任せる（一時ファイル → 置き換え、失敗時は移動で退避）。
            // ReplaceFile を実装しないファイルシステムでも保存が黙って落ちないようにするため、
            // 自前の File.Replace 直書きはやめてこちらに寄せている。
            var json = JsonSerializer.SerializeToUtf8Bytes(settings, SettingsJsonContext.Default.AppSettings);
            AtomicFile.WriteAllBytes(SettingsPath, json, BackupPath);
        }
        catch (Exception ex)
        {
            Logger.LogException("設定ファイルを保存できませんでした", ex);
        }
    }

    /// <summary>JSON の明示 null はプロパティ初期値を上書きするため、起動コードが列挙する
    /// コレクションを必ず非 null に戻す。null 要素も同時に除き、設定同期・手編集に耐える。</summary>
    private static AppSettings Normalize(AppSettings settings)
    {
        settings.PinnedPaths = settings.PinnedPaths?.OfType<string>().ToList() ?? [];
        settings.OpenTabPaths = settings.OpenTabPaths?.OfType<string>().ToList() ?? [];
        settings.Bookmarks = settings.Bookmarks?.OfType<Kiriha.Models.BookmarkNode>().ToList() ?? [];
        NormalizeBookmarkChildren(settings.Bookmarks);
        settings.QuickAccessOrder = settings.QuickAccessOrder?.OfType<string>().ToList() ?? [];
        settings.NewFileItems = NewFileItemRules.Normalize(settings.NewFileItems);
        settings.GalleryMlRemoteId ??= "";
        settings.GalleryMlHosts = NormalizePeers(settings.GalleryMlHosts);
        settings.GalleryMlClients = NormalizePeers(settings.GalleryMlClients);
        settings.GalleryMlFoundAddresses = settings.GalleryMlFoundAddresses?
            .Where(pair => !string.IsNullOrEmpty(pair.Value)).ToDictionary() ?? [];
        return settings;
    }

    /// <summary>識別子の無い項目と重複を除く。</summary>
    private static List<RemoteMlPeer> NormalizePeers(List<RemoteMlPeer>? peers)
    {
        var result = peers?.OfType<RemoteMlPeer>().Where(peer => !string.IsNullOrEmpty(peer.Id)).DistinctBy(peer => peer.Id).ToList() ?? [];
        foreach (var peer in result)
        {
            peer.Name ??= "";
            peer.Address ??= "";
        }

        return result;
    }

    private static void NormalizeBookmarkChildren(List<Kiriha.Models.BookmarkNode> bookmarks)
    {
        foreach (var node in bookmarks)
        {
            if (node.Children is { } children)
            {
                node.Children = children.OfType<Kiriha.Models.BookmarkNode>().ToList();
                NormalizeBookmarkChildren(node.Children);
            }
        }
    }
}
