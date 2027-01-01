using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Media;
using Kiriha.Models;

namespace Kiriha.Services;

internal sealed class NewFileCatalog : IDisposable
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(60);

    private readonly Func<IReadOnlyList<NewFileItemSetting>> _getUserItems;
    private readonly Func<CancellationToken, IReadOnlyList<ShellNewEntry>> _scan;
    private readonly Func<string, IImage?> _loadIcon;
    private readonly Func<DateTimeOffset> _now;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private readonly TaskCompletionSource _firstScanCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, IImage?> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _iconRequests = new(StringComparer.OrdinalIgnoreCase);

    private volatile IReadOnlyList<ShellNewEntry> _windowsEntries = [];
    private DateTimeOffset? _lastScan;
    private Task? _running;

    public NewFileCatalog(
        Func<IReadOnlyList<NewFileItemSetting>> getUserItems,
        Func<CancellationToken, IReadOnlyList<ShellNewEntry>> scan,
        Func<string, IImage?> loadIcon,
        Func<DateTimeOffset> now)
    {
        _getUserItems = getUserItems;
        _scan = scan;
        _loadIcon = loadIcon;
        _now = now;
    }

    public event Action<string>? IconLoaded;

    public bool HasScanned => _firstScanCompleted.Task.IsCompleted;

    public void StartRefresh() => _ = RefreshAsync();

    public void RefreshIfStale()
    {
        lock (_gate)
        {
            if (_running is not null || (_lastScan is { } last && _now() - last <= RefreshInterval))
            {
                return;
            }
        }

        StartRefresh();
    }

    public Task RefreshAsync()
    {
        lock (_gate)
        {
            if (_running is { } running)
            {
                return running;
            }

            if (_lifetime.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            var userExtensions = _getUserItems().Select(GetExtension).OfType<string>().ToList();
            return _running = Task.Run(() => RunScan(userExtensions));
        }
    }

    private static string? GetExtension(NewFileItemSetting item)
        => !string.IsNullOrEmpty(item.Preset)
            ? NewFileItemRules.FindPreset(item.Preset)?.Extension
            : item.Extension is { Length: > 0 } extension ? extension : null;

    public async Task WaitForFirstScanAsync(TimeSpan timeout)
    {
        if (HasScanned)
        {
            return;
        }

        await Task.WhenAny(_firstScanCompleted.Task, Task.Delay(timeout));
    }

    public IReadOnlyList<NewFileChoice> GetChoices()
    {
        var choices = new List<NewFileChoice>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _getUserItems())
        {
            if (!string.IsNullOrEmpty(item.Preset))
            {
                if (NewFileItemRules.FindPreset(item.Preset) is { } preset && used.Add(preset.Extension))
                {
                    choices.Add(new NewFileChoice(
                        preset.DisplayName,
                        preset.Extension,
                        preset.StemKey,
                        NewFileContent.Empty,
                        IsFromWindows: false,
                        GetIcon(preset.Extension)));
                }

                continue;
            }

            if (item.Name is { Length: > 0 } name && item.Extension is { Length: > 0 } extension && used.Add(extension))
            {
                choices.Add(new NewFileChoice(name, extension, null, NewFileContent.Empty, false, GetIcon(extension)));
            }
        }

        var windows = _windowsEntries
            .Where(entry => !used.Contains(entry.Extension))
            .Select(entry => new NewFileChoice(
                entry.DisplayName, entry.Extension, null, entry.Content, IsFromWindows: true, GetIcon(entry.Extension)))
            .OrderBy(choice => choice.DisplayName, new CultureNameComparer())
            .ToList();
        choices.AddRange(windows);
        return choices;
    }

    public IImage? TryGetCachedIcon(string extension)
        => _icons.TryGetValue(extension, out var icon) ? icon : null;

    public IImage? GetIcon(string extension)
    {
        if (_icons.TryGetValue(extension, out var icon))
        {
            return icon;
        }

        RequestIcon(extension);
        return null;
    }

    public void RequestIcon(string extension)
    {
        if (_lifetime.IsCancellationRequested || _icons.ContainsKey(extension) || !_iconRequests.TryAdd(extension, 0))
        {
            return;
        }

        _ = Task.Run(() =>
        {
            IImage? icon = null;
            try
            {
                icon = _loadIcon(extension);
            }
            catch (Exception ex)
            {
                Logger.Log($"新規ファイルのアイコンを取得できませんでした: {extension} ({ex.Message})", LogLevel.Debug);
            }

            _icons[extension] = icon;
            IconLoaded?.Invoke(extension);
        });
    }

    public void Dispose() => _lifetime.Cancel();

    private void RunScan(IReadOnlyList<string> userExtensions)
    {
        try
        {
            var entries = _scan(_lifetime.Token);
            _windowsEntries = entries;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Log($"ShellNew の走査に失敗しました（前回の結果を使い続けます）: {ex.Message}", LogLevel.Warning);
        }
        finally
        {
            lock (_gate)
            {
                _lastScan = _now();
                _running = null;
            }

            _firstScanCompleted.TrySetResult();
        }

        PrefetchIcons(userExtensions);
    }

    private void PrefetchIcons(IReadOnlyList<string> userExtensions)
    {
        foreach (var extension in userExtensions)
        {
            RequestIcon(extension);
        }

        foreach (var entry in _windowsEntries)
        {
            RequestIcon(entry.Extension);
        }
    }

    private sealed class CultureNameComparer : IComparer<string>
    {
        public int Compare(string? x, string? y)
            => string.Compare(x, y, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase);
    }
}
