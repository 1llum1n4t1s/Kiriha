using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Services;

namespace Kiriha.ViewModels;

/// <summary>
/// 動画の高画質化のボタン。変換は長く続くので、タブやビューアーを閉じても止めず、アプリ全体で 1 件だけ進める。
/// ギャラリーとビューアーは同じものを表示し、進行中に押すと中止する。
/// </summary>
internal sealed partial class VideoEnhanceViewModel : ObservableObject
{
    public static VideoEnhanceViewModel Shared { get; } = new();

    private CancellationTokenSource? _cancellation;
    private VideoEnhanceProgress? _progress;
    private string _name = "";

    public VideoEnhanceViewModel() => LocalizationService.Changed += (_, _) => NotifyText();

    /// <summary>進行中か（確認の表示中も含む）。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>対象をアニメ・イラストとして扱うか。設定から渡す。</summary>
    public bool Anime { get; set; }

    /// <summary>題名と本文を出して、続けてよいか尋ねる。画面側が設定する。</summary>
    internal Func<string, string, Task<bool>>? ConfirmRequested { get; set; }

    /// <summary>題名と本文を知らせる。失敗と完了は何時間も後になるので、消えない形で出す。</summary>
    internal Func<string, string, Task>? NoticeRequested { get; set; }

    /// <summary>ボタンの文字。進行中は割合を出す。</summary>
    public string ButtonText => !IsBusy
        ? LocalizationService.Text("Text.VideoEnhance.Button")
        : _progress is null
            ? LocalizationService.Text("Text.VideoEnhance.Preparing")
            : LocalizationService.Text("Text.VideoEnhance.ButtonRunning", Math.Floor(_progress.Fraction * 100) / 100);

    public string TipText => IsBusy
        ? StatusText + "\n" + LocalizationService.Text("Text.VideoEnhance.CancelTip")
        : LocalizationService.Text("Text.VideoEnhance.Tip");

    /// <summary>進行中の状態。</summary>
    public string StatusText => _progress switch
    {
        null => LocalizationService.Text("Text.VideoEnhance.Preparing"),
        { Phase: VideoEnhancePhase.Downloading } => LocalizationService.Text("Text.VideoEnhance.Downloading", _progress.Fraction),
        { Remaining: { } remaining } => LocalizationService.Text("Text.VideoEnhance.ProcessingRemaining",
            _name, _progress.Fraction, FormatDuration(remaining)),
        _ => LocalizationService.Text("Text.VideoEnhance.Processing", _name, _progress.Fraction),
    };

    /// <summary>進行中の処理へ中止を伝えたか。</summary>
    internal bool IsCancelRequested => _cancellation?.IsCancellationRequested ?? false;

    /// <summary>進行中なら中止する。確認の表示中や準備中も含む。</summary>
    public void Cancel() => _cancellation?.Cancel();

    /// <summary>止まっていれば <paramref name="path"/> の変換を始め、進行中なら中止する。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleAsync(string? path)
    {
        if (IsBusy)
        {
            _cancellation?.Cancel();
            return;
        }

        if (string.IsNullOrEmpty(path) || !GalleryMlService.Enabled || ConfirmRequested is not { } confirm) return;
        using var cancellation = new CancellationTokenSource();
        using var held = GalleryMlService.HoldProcessing();
        _cancellation = cancellation;
        _progress = null;
        _name = Path.GetFileName(path);
        IsBusy = true;
        NotifyText();
        var title = LocalizationService.Text("Text.VideoEnhance.Title");
        string? notice = null;
        try
        {
            var progress = new Progress<VideoEnhanceProgress>(value =>
            {
                if (!ReferenceEquals(_cancellation, cancellation)) return;
                _progress = value;
                NotifyText();
            });
            var anime = Anime;
            var download = await Task.Run(VideoEnhanceFiles.MissingDownloadBytes);
            if (download > 0
                && !await confirm(title, LocalizationService.Text("Text.VideoEnhance.DownloadConfirm", (download + 999_999) / 1_000_000))) return;
            await VideoEnhanceService.PrepareAsync(progress, cancellation.Token);
            _progress = null;
            NotifyText();
            var plan = await VideoEnhanceService.PlanAsync(path, anime, cancellation.Token);
            if (!await confirm(title, Describe(plan)) || cancellation.IsCancellationRequested) return;
            var result = await VideoEnhanceService.RunAsync(plan, GalleryMlService.MemoryMode, progress, cancellation.Token);
            notice = LocalizationService.Text("Text.VideoEnhance.Saved", Path.GetFileName(result.Path));
            if (result.IsIncomplete) notice += "\n\n" + LocalizationService.Text("Text.VideoEnhance.Incomplete");
        }
        catch (OperationCanceledException)
        {
            // 自分で止めた結果なので、知らせない。ボタンが元に戻る。
        }
        catch (VideoEnhanceException ex)
        {
            notice = ex.Message;
        }
        catch (Exception ex)
        {
            Logger.LogException($"動画の高画質化に失敗しました（{path}）", ex);
            notice = LocalizationService.Text("Text.VideoEnhance.Failed", ex.Message);
        }
        finally
        {
            _cancellation = null;
            _progress = null;
            IsBusy = false;
            NotifyText();
        }

        if (notice is not null && NoticeRequested is { } show) await show(title, notice);
    }

    /// <summary>始める前に、できるものと必要な容量を示す文。</summary>
    internal static string Describe(VideoEnhancePlan plan)
    {
        var info = plan.Info;
        var estimate = VideoEnhanceService.EstimateBytes(plan);
        var text = LocalizationService.Text("Text.VideoEnhance.Confirm",
            Path.GetFileName(plan.Source),
            $"{info.Width}×{info.Height} {info.Rate.Display} fps", $"{plan.OutputWidth}×{plan.OutputHeight} {plan.OutputRate.Display} fps",
            LocalizationService.Text(plan.Anime ? "Text.Settings.VideoKind.Anime" : "Text.Settings.VideoKind.General"),
            FormatGigabytes(estimate), plan.FreeBytes < 0 ? "?" : FormatGigabytes(plan.FreeBytes));
        if (info.Extras.Any(extra => extra.Encoder is null)) text += "\n\n" + LocalizationService.Text("Text.VideoEnhance.TracksDropped");
        if (VideoEnhanceService.MayRunOutOfSpace(plan)) text += "\n\n" + LocalizationService.Text("Text.VideoEnhance.SpaceWarning");
        return text;
    }

    private static string FormatGigabytes(long bytes) => $"{Math.Max(0.1, bytes / (1024d * 1024 * 1024)):0.#} GB";

    private static string FormatDuration(TimeSpan value) => $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}";

    private void NotifyText()
    {
        OnPropertyChanged(nameof(ButtonText));
        OnPropertyChanged(nameof(TipText));
        OnPropertyChanged(nameof(StatusText));
    }
}
