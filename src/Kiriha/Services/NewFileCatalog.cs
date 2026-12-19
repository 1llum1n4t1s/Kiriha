using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Media;
using Kiriha.Models;

namespace Kiriha.Services;

/// <summary>
/// 「新規ファイル作成」の一覧の元になる項目を持つ。
/// 利用者が設定画面で管理する項目（組み込み項目を含む）と、この PC の ShellNew 走査結果を統合する。
/// 走査はレジストリを大量に読むので UI スレッドでは行わず、結果はメニューを開くたびに手元のものを即表示する。
/// </summary>
/// <remarks>
/// 一覧に出る順は、利用者の項目（保存順）→ Windows の項目（現在のカルチャの表示名順）。
/// 同じ拡張子は利用者の項目が優先され、Windows 側は落とす（利用者の項目は空のファイルを作る）。
/// アイコンは拡張子ごとにプロセスの間保持し、足した拡張子は背景で取得して次回から使う。
/// </remarks>
internal sealed class NewFileCatalog : IDisposable
{
    /// <summary>前回の走査からこの時間を超えていれば、次にメニューを開いたときに背景で再走査する。</summary>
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

    /// <param name="getUserItems">利用者の項目（組み込み項目を含む保存済みの一覧）。</param>
    /// <param name="scan">この PC の ShellNew を走査する（背景スレッドで呼ばれる）。</param>
    /// <param name="loadIcon">拡張子のアイコンを取得する（背景スレッドで呼ばれる）。取れなければ null。</param>
    /// <param name="now">現在時刻（再走査の判定用。テストで差し替える）。</param>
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

    /// <summary>アイコンを取得できたとき（取得に失敗して null で確定したときも）、その拡張子を知らせる。呼び出しスレッドは背景。</summary>
    public event Action<string>? IconLoaded;

    /// <summary>初回の走査が終わったか（失敗して空のままのときも true）。</summary>
    public bool HasScanned => _firstScanCompleted.Task.IsCompleted;

    /// <summary>走査を背景で始める。すでに実行中なら何もしない。</summary>
    public void StartRefresh() => _ = RefreshAsync();

    /// <summary>前回の走査から <see cref="RefreshInterval"/> を超えていて、実行中でなければ背景で再走査する。</summary>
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

    /// <summary>走査を背景で行い、終わるまで待つ。実行中ならその完了を待つ。失敗しても例外にせず、前回の結果を使い続ける。</summary>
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

            // 利用者の項目は UI スレッドで書き換わるので、背景へ渡す前にここで写しを取る。
            var userExtensions = _getUserItems().Select(GetExtension).OfType<string>().ToList();
            return _running = Task.Run(() => RunScan(userExtensions));
        }
    }

    /// <summary>項目の拡張子。組み込み項目は表の値、未知の組み込み識別子と不正な項目は null。</summary>
    private static string? GetExtension(NewFileItemSetting item)
        => !string.IsNullOrEmpty(item.Preset)
            ? NewFileItemRules.FindPreset(item.Preset)?.Extension
            : item.Extension is { Length: > 0 } extension ? extension : null;

    /// <summary>初回の走査が終わるのを最大 <paramref name="timeout"/> 待つ。待ち切れなくても例外にはしない。</summary>
    public async Task WaitForFirstScanAsync(TimeSpan timeout)
    {
        if (HasScanned)
        {
            return;
        }

        await Task.WhenAny(_firstScanCompleted.Task, Task.Delay(timeout));
    }

    /// <summary>現在の一覧を組み立てる。足りないアイコンは背景で取得し、次回から使う。</summary>
    public IReadOnlyList<NewFileChoice> GetChoices()
    {
        var choices = new List<NewFileChoice>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _getUserItems())
        {
            if (!string.IsNullOrEmpty(item.Preset))
            {
                // 未知の組み込み識別子（新しい版が保存したもの）は、表示せず保存だけ残す。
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

    /// <summary>取得済みのアイコン。まだ（または取得に失敗）なら null。取得は始めない。</summary>
    public IImage? TryGetCachedIcon(string extension)
        => _icons.TryGetValue(extension, out var icon) ? icon : null;

    /// <summary>取得済みのアイコン。まだなら null を返し、背景で取得を始める。</summary>
    public IImage? GetIcon(string extension)
    {
        if (_icons.TryGetValue(extension, out var icon))
        {
            return icon;
        }

        RequestIcon(extension);
        return null;
    }

    /// <summary>拡張子のアイコンを背景で取得する。取得済み・取得中なら何もしない。</summary>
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

            // 取れなかったものも null で確定させ、メニューを開くたびに再試行しない。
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
            // 終了時の中断。結果は使わない。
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

    /// <summary>走査後に、一覧へ出るすべての拡張子のアイコンを背景で用意する（メニューを開いた時点で絵が揃っているように）。</summary>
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

    /// <summary>現在のカルチャで、大小文字を無視して比べる。</summary>
    private sealed class CultureNameComparer : IComparer<string>
    {
        public int Compare(string? x, string? y)
            => string.Compare(x, y, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase);
    }
}
