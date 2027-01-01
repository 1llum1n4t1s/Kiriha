using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiriha.Services;

internal sealed class FolderViewSettings
{
    public string Path { get; set; } = "";

    public string ViewMode { get; set; } = "Details";

    public double IconSize { get; set; } = 28;

    public string SortKey { get; set; } = "Name";

    public bool SortAscending { get; set; } = true;

    public Dictionary<string, double> ColumnWidths { get; set; } = [];

    public long UpdatedUtcTicks { get; set; }
}

internal sealed class FolderViewSettingsStore
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }
    public List<FolderViewSettings> Folders { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(FolderViewSettingsStore))]
internal sealed partial class FolderViewSettingsJsonContext : JsonSerializerContext;

internal sealed class FolderViewSettingsService : IDisposable
{
    private const int MaxEntries = 4096;
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(750);
    private static string SettingsDirectory => AppStoragePaths.Directory;
    private static string SettingsPath => Path.Combine(SettingsDirectory, "folder-views.json");
    private static string BackupPath => SettingsPath + ".bak";

    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private readonly Dictionary<string, FolderViewSettings> _settings = new(WindowsPathIdentity.Instance);
    private readonly Timer _saveTimer;
    private readonly HashSet<string> _unpreserved = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;
    private bool _disposed;

    public FolderViewSettingsService()
        : this(File.ReadAllText)
    {
    }

    internal FolderViewSettingsService(Func<string, string> readText)
    {
        Load(readText);
        _saveTimer = new Timer(static state => ((FolderViewSettingsService)state!).SavePending(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (_dirty)
        {
            _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    public bool TryGet(string path, out FolderViewSettings settings)
    {
        var normalizedPath = NormalizePath(path);
        lock (_gate)
        {
            if (_settings.TryGetValue(normalizedPath, out var stored))
            {
                settings = Clone(stored);
                return true;
            }
        }

        settings = null!;
        return false;
    }

    public void Set(string path, FolderViewSettings settings)
    {
        var normalizedPath = NormalizePath(path);
        if (normalizedPath.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_settings.TryGetValue(normalizedPath, out var current)
                && HasSameViewSettings(current, settings))
            {
                return;
            }

            if (!_settings.ContainsKey(normalizedPath) && _settings.Count >= MaxEntries)
            {
                RemoveOldestEntries();
            }

            var stored = Clone(settings);
            stored.Path = normalizedPath;
            stored.UpdatedUtcTicks = DateTime.UtcNow.Ticks;
            _settings[normalizedPath] = stored;
            _dirty = true;
            ScheduleSave();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _settings.Clear();
            _dirty = true;
            ScheduleSave();
        }
    }

    public void ReplaceDefaultColumnWidth(string key, double oldDefault, double newDefault)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var changed = false;
            foreach (var settings in _settings.Values)
            {
                if (settings.ColumnWidths.TryGetValue(key, out var width) && width.Equals(oldDefault))
                {
                    settings.ColumnWidths[key] = newDefault;
                    changed = true;
                }
            }

            if (changed)
            {
                _dirty = true;
                ScheduleSave();
            }
        }
    }

    private void ScheduleSave()
    {
        if (_disposed)
        {
            return;
        }

        _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
    }

    public void Flush()
        => SavePending();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _saveTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        SavePending();
        _saveTimer.Dispose();
    }

    private void Load(Func<string, string> readText)
    {
        var store = TryLoad(SettingsPath, readText, isBackup: false) ?? TryLoad(BackupPath, readText, isBackup: true);
        if (store is null)
        {
            return;
        }

        if (store.SchemaVersion < FolderViewSettingsStore.CurrentSchemaVersion)
        {
            _dirty = true;
            return;
        }

        foreach (var entry in store.Folders)
        {
            var normalizedPath = NormalizePath(entry.Path);
            if (normalizedPath.Length == 0)
            {
                continue;
            }

            if (_settings.TryGetValue(normalizedPath, out var existing)
                && existing.UpdatedUtcTicks >= entry.UpdatedUtcTicks)
            {
                _dirty = true;
                continue;
            }

            var stored = Clone(entry);
            stored.Path = normalizedPath;
            if (_settings.ContainsKey(normalizedPath))
            {
                _dirty = true;
            }

            _settings[normalizedPath] = stored;
        }

        if (_settings.Count > MaxEntries)
        {
            RemoveOldestEntries(_settings.Count - MaxEntries);
            _dirty = true;
        }
    }

    private FolderViewSettingsStore? TryLoad(string path, Func<string, string> readText, bool isBackup)
    {
        if (!SettingsService.TryReadStored(path, readText, "フォルダー別表示設定", out var text))
        {
            _unpreserved.Add(path);
            return null;
        }

        if (text is null)
        {
            return null;
        }

        try
        {
            var store = JsonSerializer.Deserialize(text, FolderViewSettingsJsonContext.Default.FolderViewSettingsStore);
            if (store?.Folders is null)
            {
                throw new JsonException("Folders が null のフォルダー別表示設定は読み込めません。");
            }

            if (store.SchemaVersion >= FolderViewSettingsStore.CurrentSchemaVersion
                && store.Folders.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Path)))
            {
                throw new JsonException("項目または Path が空のフォルダー別表示設定は読み込めません。");
            }

            return store;
        }
        catch (JsonException ex)
        {
            Logger.LogException($"フォルダー別表示設定の内容が壊れています: {path}", ex);
            if (!isBackup && !SettingsService.TryPreserveCopy(path))
            {
                _unpreserved.Add(path);
            }

            return null;
        }
    }

    private void SavePending()
    {
        lock (_writeGate)
        {
            FolderViewSettingsStore store;
            lock (_gate)
            {
                if (!_dirty)
                {
                    return;
                }

                if (!_disposed)
                {
                    _saveTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }

                store = new FolderViewSettingsStore
                {
                    SchemaVersion = FolderViewSettingsStore.CurrentSchemaVersion,
                    Folders = _settings.Values
                        .OrderByDescending(value => value.UpdatedUtcTicks)
                        .Select(Clone)
                        .ToList(),
                };
                _dirty = false;
            }

            if (!TrySave(store))
            {
                lock (_gate)
                {
                    _dirty = true;
                }
            }
        }
    }

    private bool TrySave(FolderViewSettingsStore store)
    {
        try
        {
            foreach (var path in _unpreserved.ToArray())
            {
                if (!SettingsService.TryPreserveCopy(path))
                {
                    Logger.Log("読み込めなかったフォルダー別表示設定を退避できないため、保存を見送りました", LogLevel.Warning);
                    return false;
                }

                _unpreserved.Remove(path);
            }

            var json = JsonSerializer.SerializeToUtf8Bytes(
                store,
                FolderViewSettingsJsonContext.Default.FolderViewSettingsStore);
            AtomicFile.WriteAllBytes(SettingsPath, json, BackupPath);
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException("フォルダー別表示設定を保存できませんでした", ex);
            return false;
        }
    }

    private void RemoveOldestEntries(int count = MaxEntries / 8)
    {
        foreach (var path in _settings
                     .OrderBy(pair => pair.Value.UpdatedUtcTicks)
                     .Take(count)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _settings.Remove(path);
        }
    }

    private static string NormalizePath(string path)
        => WindowsPathIdentity.Normalize(path);

    private static bool HasSameViewSettings(FolderViewSettings left, FolderViewSettings right)
        => left.ViewMode == right.ViewMode
           && left.IconSize.Equals(right.IconSize)
           && left.SortKey == right.SortKey
           && left.SortAscending == right.SortAscending
           && HasSameColumnWidths(left.ColumnWidths, right.ColumnWidths);

    private static bool HasSameColumnWidths(Dictionary<string, double> left, Dictionary<string, double> right)
        => left.Count == right.Count
           && left.All(pair => right.TryGetValue(pair.Key, out var width) && width.Equals(pair.Value));

    private static FolderViewSettings Clone(FolderViewSettings source)
        => new()
        {
            Path = source.Path,
            ViewMode = source.ViewMode,
            IconSize = source.IconSize,
            SortKey = source.SortKey,
            SortAscending = source.SortAscending,
            ColumnWidths = source.ColumnWidths is null ? [] : new Dictionary<string, double>(source.ColumnWidths),
            UpdatedUtcTicks = source.UpdatedUtcTicks,
        };
}
