using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiriha.Services;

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

    public List<string> PinnedPaths { get; set; } = new();

    public bool PinnedSettingsTab { get; set; }

    public bool ShowHidden { get; set; }

    public bool ShowExtensions { get; set; }

    public bool CheckUpdatesOnStartup { get; set; } = true;

    public string IgnoreUpdateTag { get; set; } = "";

    public bool ShowCheckBoxes { get; set; }

    public List<Kiriha.Models.BookmarkNode> Bookmarks { get; set; } = new();

    public List<string> QuickAccessOrder { get; set; } = new();

    public string DefaultViewMode { get; set; } = "Details";

    public double DefaultIconSize { get; set; } = 28;

    public string DefaultSortKey { get; set; } = "Name";

    public bool DefaultSortAscending { get; set; } = true;

    public double WindowWidth { get; set; }

    public double WindowHeight { get; set; }

    public int WindowX { get; set; } = int.MinValue;

    public int WindowY { get; set; } = int.MinValue;

    public bool WindowMaximized { get; set; }

    public int WindowMonitorX { get; set; } = int.MinValue;

    public int WindowMonitorY { get; set; } = int.MinValue;

    public int WindowMonitorWidth { get; set; }

    public int WindowMonitorHeight { get; set; }

    public bool RememberWindowBounds { get; set; } = true;

    public bool ShowSidebar { get; set; } = true;

    public string SidebarMode { get; set; } = "";

    public bool SidebarShowTree { get; set; }

    public bool SidebarTreeSyncActive { get; set; } = true;

    public double SidebarWidth { get; set; } = DefaultSidebarWidth;

    public double VerticalTabWidth { get; set; } = DefaultVerticalTabWidth;

    public double VerticalTabHeight { get; set; } = DefaultVerticalTabHeight;

    public bool ShowPreviewPane { get; set; }

    public double PreviewWidth { get; set; } = DefaultPreviewWidth;

    public double GalleryStripHeight { get; set; } = DefaultGalleryStripHeight;

    public double VideoVolume { get; set; } = 0.7;

    public bool VideoMuted { get; set; }

    public double VideoRate { get; set; } = 1.0;

    public bool ShowStatusBar { get; set; } = true;

    public bool CompactView { get; set; }

    public string TabDoubleClickAction { get; set; } = "None";

    public string TabMiddleClickAction { get; set; } = "Close";

    public bool AvoidDuplicateTabs { get; set; } = true;

    public string BackgroundDoubleClickAction { get; set; } = "None";

    public string BackgroundMiddleClickAction { get; set; } = "None";

    public bool SidebarTreeDragDisabled { get; set; }

    public bool SidebarTreeDropDisabled { get; set; }

    public string ThemePreference { get; set; } = "System";

    public string Locale { get; set; } = "";

    public string StartupPath { get; set; } = "";

    public bool RestoreAllTabs { get; set; }

    public List<string> OpenTabPaths { get; set; } = new();

    public bool OpenSettingsTab { get; set; }

    public bool LastSelectedTabIsSettings { get; set; }

    public string LastSelectedTabPath { get; set; } = "";

    public double ColNameWidth { get; set; } = DefaultColNameWidth;

    public double ColModifiedWidth { get; set; } = DefaultColModifiedWidth;

    public double ColCreatedWidth { get; set; } = DefaultColCreatedWidth;

    public double ColTypeWidth { get; set; } = DefaultColTypeWidth;

    public double ColSizeWidth { get; set; } = DefaultColSizeWidth;

    public int DetailColumnDefaultsVersion { get; set; }

    public double ColLocationWidth { get; set; } = DefaultColLocationWidth;

    public bool ShowColModified { get; set; } = true;

    public bool ShowColCreated { get; set; }

    public bool ShowColType { get; set; } = true;

    public bool ShowColSize { get; set; } = true;

    public string? IconSet { get; set; }

    public bool UseMaterialIcons { get; set; }

    public string? ContextMenuStyle { get; set; }

    public bool UseAcrylicBackground { get; set; } = true;

    public bool SharpenGallery { get; set; } = true;

    public string SharpenStrength { get; set; } = "Normal";

    public string GalleryMlModel { get; set; } = "RealEsrgan";

    public bool GalleryMlEnabled { get; set; }

    public int GalleryMlStrengthPercent { get; set; } = 100;

    public string GalleryMlMemoryMode { get; set; } = "Normal";

    public string VideoEnhanceKind { get; set; } = "General";

    public string VideoEnhanceFormat { get; set; } = "Mp4";

    public string GalleryMlDenoise { get; set; } = "None";

    public string VideoEnhanceDenoise { get; set; } = "None";

    public string GalleryMlRemoteId { get; set; } = "";

    public bool GalleryMlFallbackToLocal { get; set; } = true;

    public List<RemoteMlPeer> GalleryMlHosts { get; set; } = new();

    public Dictionary<string, string> GalleryMlFoundAddresses { get; set; } = new();

    public bool GalleryMlLend { get; set; }

    public List<RemoteMlPeer> GalleryMlClients { get; set; } = new();

    public double VideoSeekSeconds { get; set; } = 1.0;

    public bool OpenImagesInGallery { get; set; } = true;

    public bool OpenVideosInGallery { get; set; } = true;

    public double ViewerWindowWidth { get; set; }

    public double ViewerWindowHeight { get; set; }

    public int ViewerWindowX { get; set; } = int.MinValue;

    public int ViewerWindowY { get; set; } = int.MinValue;

    public bool ViewerWindowMaximized { get; set; }

    public bool RunTerminalAsAdmin { get; set; }

    public List<Kiriha.Models.NewFileItemSetting> NewFileItems { get; set; } = NewFileItemRules.CreateDefaults();

    public bool MinimizeToTray { get; set; }

    public bool StartMinimizedToTray { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

public static class SettingsService
{
    private static string SettingsPath => Path.Combine(AppStoragePaths.Directory, "settings.json");
    private static string BackupPath => SettingsPath + ".bak";

    private static readonly int[] ReadRetryDelaysMilliseconds = [20, 40, 80];

    private static readonly ConcurrentDictionary<string, byte> Unpreserved = new(StringComparer.OrdinalIgnoreCase);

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

    private static AppSettings? TryLoadFrom(string path, bool isBackup)
    {
        var label = isBackup ? "設定バックアップ" : "設定ファイル";
        if (!TryReadStored(path, File.ReadAllText, label, out var text))
        {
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

            var json = JsonSerializer.SerializeToUtf8Bytes(settings, SettingsJsonContext.Default.AppSettings);
            AtomicFile.WriteAllBytes(SettingsPath, json, BackupPath);
        }
        catch (Exception ex)
        {
            Logger.LogException("設定ファイルを保存できませんでした", ex);
        }
    }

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
