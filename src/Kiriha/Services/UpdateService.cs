using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Kiriha.Models;
using Kiriha.Views;
using Velopack;
using Velopack.Sources;

namespace Kiriha.Services;

/// <summary>
/// Velopack による自動更新（Lhamiel と同方式）。
/// Cloudflare R2 の静的ホスティングを配信元とし、SimpleWebSource が
/// {baseUrl}/releases.{channel}.json と nupkg を取得する。
/// UI は VelopackUpdateDialog.Avalonia がダウンロード / 適用 / 再起動まで誘導する。
/// </summary>
public static class UpdateService
{
    /// <summary>
    /// 更新配信元のベース URL。改ざん防止のためハードコード固定（Lhamiel と同方針）。
    /// </summary>
    public const string CanonicalUpdateBaseUrl = "https://kiriha.kagayoi.com";

    /// <summary>自動チェックのタイムアウト（半開き TCP / DNS 異常で長時間ロックされるのを防ぐ）。</summary>
    private static readonly TimeSpan AutomaticCheckTimeout = TimeSpan.FromSeconds(30);

    /// <summary>起動時自動チェックと手動チェックの並走を防ぎ、待たせた手動の要求を控える。</summary>
    private static readonly UpdateCheckGate Gate = new();

    /// <summary>更新ダイアログが開いたか。自動チェックが結果を見せたかの判定に使う。</summary>
    private static bool _dialogShown;

    static UpdateService()
        => Window.WindowOpenedEvent.AddClassHandler<VelopackUpdateDialog.UpdateDialogWindow>((_, _) => _dialogShown = true);

    /// <summary>Settings から UpdateManager を組み立てる共通ファクトリ。</summary>
    private static UpdateManager BuildUpdateManager()
        => new IdleUpdateManager(new SimpleWebSource(CanonicalUpdateBaseUrl));

    /// <summary>
    /// 更新を確認し、更新がある場合は VelopackUpdateDialog でダウンロード / 適用までを誘導する。
    /// </summary>
    /// <param name="owner">ダイアログのオーナーウィンドウ。</param>
    /// <param name="settings">共有 AppSettings（IgnoreUpdateTag の読み書きに使用）。</param>
    /// <param name="manually">
    /// true: 手動チェック（最新版でも結果ダイアログを表示、無視タグは無視、タイムアウト無し）。
    /// false: 自動チェック（更新がある場合のみ表示、IgnoreUpdateTag と一致したら何も表示しない）。
    /// </param>
    public static void Check4Update(Window? owner, AppSettings settings, bool manually = false)
    {
        if (!Gate.TryBegin(manually, () => Check4Update(owner, settings, manually: true)))
        {
            return;
        }

        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            _dialogShown = false;
            try
            {
                var mgr = BuildUpdateManager();

                if (!mgr.IsInstalled)
                {
                    Logger.Log(
                        $"Velopack 管理下のインストールではないため更新チェックをスキップしました: ProcessPath={Environment.ProcessPath ?? "(unknown)"}",
                        LogLevel.Info);
                    if (manually && owner is not null)
                    {
                        await ShowInfoAsync(
                            owner, settings.UseAcrylicBackground,
                            LocalizationService.Text("Text.Update.NotInstalled"));
                    }

                    return;
                }

                if (manually && owner is not null && (GalleryMlService.IsProcessing || FileOperationService.IsRunning))
                {
                    await ShowInfoAsync(
                        owner, settings.UseAcrylicBackground,
                        LocalizationService.Text(GalleryMlService.IsProcessing
                            ? "Text.Update.Processing"
                            : "Text.Update.FileOperationRunning"));
                    return;
                }

                var options = new VelopackUpdateDialog.UpdateDialogOptions
                {
                    Strings = KirihaUpdateStrings.Instance,
                    IgnoredTagName = settings.IgnoreUpdateTag,
                    ChromeMode = settings.UseAcrylicBackground
                        ? VelopackUpdateDialog.WindowChromeMode.Custom
                        : VelopackUpdateDialog.WindowChromeMode.System,
                };
                options.VersionIgnored += tag =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        settings.IgnoreUpdateTag = tag;
                        SettingsService.Save(settings);
                        Logger.Log($"IgnoreUpdateTag を保存: {tag}", LogLevel.Warning);
                    });
                options.ErrorOccurred += ex =>
                    Logger.Log($"Velopack 更新失敗: {ex.GetType().Name}: {ex.Message}", LogLevel.Warning);

                Logger.Log($"Velopack 更新チェック開始: manually={manually}, baseUrl={CanonicalUpdateBaseUrl}");

                CancellationTokenSource? autoCts = manually ? null : new CancellationTokenSource(AutomaticCheckTimeout);
                try
                {
                    if (manually)
                    {
                        await VelopackUpdateDialog.UpdateDialogWindow.ShowAsync(
                            owner is { IsVisible: true } ? owner : null, mgr, options, manualCheck: true, CancellationToken.None);
                    }
                    else
                    {
                        await CheckAutomaticallyAsync(owner, mgr, options, autoCts!.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    Logger.Log(
                        $"自動更新チェックがタイムアウトしました（{AutomaticCheckTimeout.TotalSeconds:F0} 秒）",
                        LogLevel.Warning);
                    return;
                }
                finally
                {
                    autoCts?.Dispose();
                }

                Logger.Log($"Velopack 更新チェック完了: manually={manually}");
            }
            catch (Exception ex)
            {
                Logger.LogException("更新チェック失敗", ex);
            }
            finally
            {
                Gate.Complete(_dialogShown)?.Invoke();
            }
        });
    }

    /// <summary>
    /// 自動確認。確認してから表示先を決める。ライブラリの一括呼び出しは確認前のオーナーを使うため、
    /// 確認中にトレイへ格納されると <c>ShowDialog</c> が例外になり通知が出ない。
    /// 更新があり、無視した版でないときだけ表示する。更新は確認なしで再起動するため、AI の処理中は次の確認へ回す。
    /// </summary>
    private static async Task CheckAutomaticallyAsync(
        Window? owner,
        UpdateManager manager,
        VelopackUpdateDialog.UpdateDialogOptions options,
        CancellationToken cancellationToken)
    {
        var viewModel = new VelopackUpdateDialog.UpdateDialogViewModel(manager, options);
        try
        {
            await viewModel.CheckAsync(manualCheck: false, cancellationToken);
            if (viewModel.State != VelopackUpdateDialog.UpdateState.Available
                || IsIgnoredVersion(viewModel.AvailableTagName, options.IgnoredTagName))
            {
                return;
            }

            if (GalleryMlService.IsProcessing || FileOperationService.IsRunning)
            {
                Logger.Log("AI の処理かファイル操作の実行中のため、更新の知らせを次の確認へ回しました");
                return;
            }

            await ShowUnderVisibleOwnerAsync(owner, new VelopackUpdateDialog.UpdateDialogWindow(viewModel));
        }
        finally
        {
            viewModel.Dispose();
            await viewModel.WaitForDownloadCompletionAsync();
        }
    }

    /// <summary>無視した版か。前後の空白と先頭の v / V の有無は区別しない（ライブラリと同じ比較）。</summary>
    internal static bool IsIgnoredVersion(string? available, string? ignored)
    {
        if (string.IsNullOrEmpty(available) || string.IsNullOrEmpty(ignored)) return false;
        return WithoutPrefix(available).SequenceEqual(WithoutPrefix(ignored));

        static ReadOnlySpan<char> WithoutPrefix(string tag)
        {
            var value = tag.AsSpan().Trim();
            return value is ['v' or 'V', ..] ? value[1..] : value;
        }
    }

    /// <summary>
    /// オーナーが表示中ならモーダルで、非表示や未指定なら独立ウィンドウで開き、閉じるまで待つ。
    /// 非表示のオーナーを前面へ戻すことはしない。
    /// </summary>
    internal static async Task ShowUnderVisibleOwnerAsync(Window? owner, Window dialog)
    {
        if (owner is { IsVisible: true })
        {
            await dialog.ShowDialog(owner);
            return;
        }

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Closed += (_, _) => closed.TrySetResult();
        dialog.Show();
        await closed.Task;
    }

    private static async Task ShowInfoAsync(Window owner, bool useAcrylic, string message)
    {
        var ok = new Button
        {
            Content = LocalizationService.Text("Text.Common.Close"),
            IsDefault = true,
            MinWidth = 100,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var dialog = new ThemedDialogWindow(useAcrylic)
        {
            Title = KirihaUpdateStrings.Instance.Title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner.IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            CanResize = false,
            DialogContent = new TextBlock { Text = message, FontSize = 14, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
            DialogActions = ok,
        };
        ok.Click += (_, _) => dialog.Close();
        await ShowUnderVisibleOwnerAsync(owner, dialog);
    }
}

/// <summary>
/// ダウンロードの後、AI の処理が終わるまで適用へ進ませない。更新ダイアログはダウンロードが終わるとすぐ確認なしで再起動するので、
/// ダイアログを開いた後に始まった処理（別の PC から受けた演算を含む）が中断されるため。ダイアログを閉じると待つのをやめる。
/// </summary>
internal sealed class IdleUpdateManager(IUpdateSource source) : UpdateManager(source)
{
    public override async Task DownloadUpdatesAsync(
        UpdateInfo updates, Action<int>? progress = null, CancellationToken cancelToken = default)
    {
        await base.DownloadUpdatesAsync(updates, progress, cancelToken).ConfigureAwait(false);
        await WaitUntilIdleAsync(
            IsBusyForRestart,
            waiting => Dispatcher.UIThread.Post(() => KirihaUpdateStrings.Instance.IsWaitingForProcessing = waiting),
            TimeSpan.FromMilliseconds(500),
            cancelToken).ConfigureAwait(false);
    }

    /// <summary>再起動してはいけない処理があるか。直前の判定なので、始まったばかりの操作も待つ。</summary>
    internal static bool IsBusyForRestart() => GalleryMlService.IsProcessing || FileOperationService.HasPending;

    internal static async Task WaitUntilIdleAsync(
        Func<bool> isBusy, Action<bool> setWaiting, TimeSpan interval, CancellationToken cancellationToken)
    {
        if (!isBusy()) return;
        try
        {
            do
            {
                setWaiting(true);
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }
            while (isBusy());
        }
        finally
        {
            setWaiting(false);
        }
    }
}

/// <summary>更新確認を 1 件ずつにする。自動チェック中の手動の要求は控え、自動チェックが何も見せずに
/// 終わったときだけ実行する（結果を見せたなら、もう一度確認してダイアログを重ねない）。</summary>
internal sealed class UpdateCheckGate
{
    private readonly Lock _lock = new();
    private bool _isChecking;
    private bool _isManual;
    private Action? _pendingManual;

    public bool TryBegin(bool manually, Action runManual)
    {
        lock (_lock)
        {
            if (!_isChecking)
            {
                _isChecking = true;
                _isManual = manually;
                return true;
            }

            if (manually && !_isManual) _pendingManual = runManual;
            return false;
        }
    }

    /// <summary>確認を終え、続けて実行する手動の確認があれば返す。</summary>
    public Action? Complete(bool shownToUser)
    {
        lock (_lock)
        {
            var pending = shownToUser ? null : _pendingManual;
            _isChecking = false;
            _pendingManual = null;
            return pending;
        }
    }
}
