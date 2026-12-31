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

    /// <summary>H.265 の MP4 で保存するか。違えば FFV1 の MKV。設定から渡す。</summary>
    public bool Mp4 { get; set; } = true;

    /// <summary>先にノイズを除く強さ。設定から渡す。</summary>
    internal MlDenoise Denoise { get; set; }

    /// <summary>題名と本文を出して、続けてよいか尋ねる。画面側が設定する。</summary>
    internal Func<string, string, Task<bool>>? ConfirmRequested { get; set; }

    /// <summary>題名と本文を出して、先に縮小する大きさ（1080 か 720）を選んでもらう。取りやめたら 0。画面側が設定する。</summary>
    internal Func<string, string, Task<int>>? ShrinkRequested { get; set; }

    /// <summary>題名と本文を知らせる。失敗と完了は何時間も後になるので、消えない形で出す。</summary>
    internal Func<string, string, Task>? NoticeRequested { get; set; }

    /// <summary>ボタンの文字。進行中は割合を出す。</summary>
    public string ButtonText => !IsBusy
        ? LocalizationService.Text("Text.VideoEnhance.Button")
        : _progress?.Phase switch
        {
            VideoEnhancePhase.Downloading or VideoEnhancePhase.Processing => LocalizationService.Text("Text.VideoEnhance.ButtonRunning", ShownFraction),
            VideoEnhancePhase.Sending => LocalizationService.Text("Text.VideoEnhance.ButtonSending", ShownFraction),
            VideoEnhancePhase.Receiving => LocalizationService.Text("Text.VideoEnhance.ButtonReceiving", ShownFraction),
            _ => LocalizationService.Text("Text.VideoEnhance.Preparing"),
        };

    /// <summary>終わる前に 100% と出さないよう、切り捨てた割合。</summary>
    private double ShownFraction => Math.Floor((_progress?.Fraction ?? 0) * 100) / 100;

    public string TipText => IsBusy
        ? StatusText + "\n" + LocalizationService.Text("Text.VideoEnhance.CancelTip")
        : LocalizationService.Text("Text.VideoEnhance.Tip");

    /// <summary>進行中の状態。</summary>
    public string StatusText => _progress is { OnCpu: true }
        ? ProgressText + "\n" + LocalizationService.Text("Text.VideoEnhance.OnCpu")
        : ProgressText;

    private string ProgressText => _progress switch
    {
        null or { Phase: VideoEnhancePhase.Preparing } => LocalizationService.Text("Text.VideoEnhance.Preparing"),
        { Phase: VideoEnhancePhase.Connecting } => LocalizationService.Text("Text.Status.MlConnecting", _progress.Computer!),
        { Phase: VideoEnhancePhase.Queued } => LocalizationService.Text("Text.Status.MlQueued", _progress.Computer!, _progress.Position),
        { Phase: VideoEnhancePhase.Sending } => LocalizationService.Text("Text.VideoEnhance.Sending", _progress.Computer!, ShownFraction),
        { Phase: VideoEnhancePhase.Receiving } => LocalizationService.Text("Text.VideoEnhance.Receiving", _progress.Computer!, ShownFraction),
        { Phase: VideoEnhancePhase.Downloading, Computer: { } computer } => LocalizationService.Text("Text.VideoEnhance.RemoteDownloading",
            computer, _progress.Fraction),
        { Phase: VideoEnhancePhase.Downloading } => LocalizationService.Text("Text.VideoEnhance.Downloading", _progress.Fraction),
        { Computer: { } computer, Remaining: { } remaining } => LocalizationService.Text("Text.VideoEnhance.RemoteProcessingRemaining",
            computer, _name, _progress.Fraction, FormatDuration(remaining)),
        { Computer: { } computer } => LocalizationService.Text("Text.VideoEnhance.RemoteProcessing", computer, _name, _progress.Fraction),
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

        if (string.IsNullOrEmpty(path) || !GalleryMlService.Enabled || ConfirmRequested is not { } confirm)
        {
            Logger.Log($"動画の高画質化を始められません（対象「{path}」、AI機能 {GalleryMlService.Enabled}）", LogLevel.Warning);
            return;
        }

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
            var options = new VideoEnhanceOptions(Anime, Mp4, Denoise);
            VideoEnhanceResult? result;
            try
            {
                result = await RunAsync(path, options, title, confirm, progress, cancellation.Token);
            }
            catch (VideoEnhanceException ex) when (ex.Key == "Text.VideoEnhance.NotNeeded" && ShrinkRequested is not null)
            {
                _progress = null;
                NotifyText();
                var shrink = await ShrinkRequested(title, ex.Message + "\n\n" + LocalizationService.Text("Text.VideoEnhance.ShrinkOffer"));
                if (shrink == 0 || cancellation.IsCancellationRequested) return;
                result = await RunAsync(path, options with { Shrink = shrink }, title, confirm, progress, cancellation.Token);
            }

            if (result is null) return;
            notice = LocalizationService.Text("Text.VideoEnhance.Saved", Path.GetFileName(result.Path));
            if (result.IsIncomplete) notice += "\n\n" + LocalizationService.Text("Text.VideoEnhance.Incomplete");
        }
        catch (OperationCanceledException)
        {
        }
        catch (VideoEnhanceException ex)
        {
            Logger.Log($"動画の高画質化を行いませんでした（{path}）: {ex.Message}", LogLevel.Warning);
            notice = ex.Message;
        }
        catch (RemoteMlException ex)
        {
            Logger.LogException($"動画の高画質化を別の PC に任せられませんでした（{path}）", ex);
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

    /// <summary>設定に従って、別の PC かこの PC で変換する。確認で取りやめたら null。</summary>
    private async Task<VideoEnhanceResult?> RunAsync(string path, VideoEnhanceOptions options, string title, Func<string, string, Task<bool>> confirm,
        IProgress<VideoEnhanceProgress> progress, CancellationToken cancellationToken)
    {
        if (GalleryMlService.Remote is not { } remote) return await RunLocalAsync(path, options, title, confirm, progress, cancellationToken);
        try
        {
            return await RunRemoteAsync(path, remote, options, title, confirm, progress, cancellationToken);
        }
        catch (RemoteMlException ex) when (ex.Error == RemoteMlError.Unreachable && GalleryMlService.FallbackToLocal)
        {
            return await RunLocalAsync(path, options, title, confirm, progress, cancellationToken,
                LocalizationService.Text("Text.VideoEnhance.Fallback", remote.Name) + "\n\n");
        }
    }

    /// <summary>この PC で変換する。確認で取りやめたら null。</summary>
    private async Task<VideoEnhanceResult?> RunLocalAsync(string path, VideoEnhanceOptions options, string title, Func<string, string, Task<bool>> confirm,
        IProgress<VideoEnhanceProgress> progress, CancellationToken cancellationToken, string prefix = "")
    {
        _progress = null;
        NotifyText();
        var download = await Task.Run(VideoEnhanceFiles.MissingDownloadBytes, CancellationToken.None);
        if (download > 0)
        {
            if (!await confirm(title, prefix + LocalizationService.Text("Text.VideoEnhance.DownloadConfirm", (download + 999_999) / 1_000_000))) return null;
            prefix = "";
        }

        await VideoEnhanceService.PrepareAsync(progress, cancellationToken);
        _progress = null;
        NotifyText();
        var plan = await VideoEnhanceService.PlanAsync(path, options, cancellationToken);
        if (!await confirm(title, prefix + Describe(path, plan.Summary, options.Anime, plan.FreeBytes)) || cancellationToken.IsCancellationRequested) return null;
        return await VideoEnhanceService.RunAsync(plan, GalleryMlService.MemoryMode, progress, cancellationToken);
    }

    /// <summary>
    /// 別の PC に任せる。確認で取りやめたら null。送るのに時間がかかるので、確認は送る前に済ませ、
    /// 送った後は、除く音声や空き容量の不足が分かったときだけ尋ねる。
    /// </summary>
    private static async Task<VideoEnhanceResult?> RunRemoteAsync(string path, RemoteMlPeer remote, VideoEnhanceOptions options, string title,
        Func<string, string, Task<bool>> confirm, IProgress<VideoEnhanceProgress> progress, CancellationToken cancellationToken)
    {
        var (length, freeBytes) = await VideoEnhanceService.InspectAsync(path, options.Shrink, cancellationToken);
        if (!await confirm(title, LocalizationService.Text("Text.VideoEnhance.RemoteConfirm", Path.GetFileName(path), FormatGigabytes(length),
                remote.Name, KindText(options.Anime, options.Denoise), SaveText(options.Mp4))) || cancellationToken.IsCancellationRequested) return null;
        using var awake = new SleepBlocker("Kiriha: video enhancement");
        await using var job = await VideoEnhanceService.SendAsync(path, remote, GalleryMlService.RemoteFoundAddress, options, progress,
            cancellationToken);
        var needsConfirm = job.LowSpace || job.Summary.TracksDropped || VideoEnhanceService.MayRunOutOfSpace(job.Summary.EstimatedBytes, freeBytes);
        if (needsConfirm && (!await confirm(title, Describe(path, job.Summary, options.Anime, freeBytes, job.LowSpace ? job.Computer : null))
                || cancellationToken.IsCancellationRequested)) return null;
        return await VideoEnhanceService.ReceiveAsync(path, job, progress, cancellationToken);
    }

    /// <summary>動画の種類。ノイズを除くなら、次の行に強さも続ける。</summary>
    private static string KindText(bool anime, MlDenoise denoise)
    {
        var text = LocalizationService.Text(anime ? "Text.Settings.VideoKind.Anime" : "Text.Settings.VideoKind.General");
        return denoise == MlDenoise.None ? text
            : text + "\n" + LocalizationService.Text("Text.VideoEnhance.Denoise", LocalizationService.Text($"Text.Settings.VideoDenoise.{denoise}"));
    }

    /// <summary>保存の形式と、再生できるプレーヤーの説明。</summary>
    private static string SaveText(bool mp4)
        => LocalizationService.Text(mp4 ? "Text.VideoEnhance.SaveMp4" : "Text.VideoEnhance.SaveLossless");

    /// <summary>始める前に、できるものと必要な容量を示す文。</summary>
    /// <param name="fullComputer">空き容量が足りなくなる見込みの、任せる PC の名前。</param>
    internal static string Describe(string path, VideoEnhanceSummary summary, bool anime, long freeBytes, string? fullComputer = null)
    {
        var text = LocalizationService.Text("Text.VideoEnhance.Confirm", Path.GetFileName(path), summary.Size, summary.OutputSize,
            KindText(anime, summary.Denoise), FormatGigabytes(summary.EstimatedBytes), freeBytes < 0 ? "?" : FormatGigabytes(freeBytes), SaveText(summary.Mp4));
        if (summary.TracksDropped) text += "\n\n" + LocalizationService.Text("Text.VideoEnhance.TracksDropped", summary.Mp4 ? "MP4" : "MKV");
        if (VideoEnhanceService.MayRunOutOfSpace(summary.EstimatedBytes, freeBytes)) text += "\n\n" + LocalizationService.Text("Text.VideoEnhance.SpaceWarning");
        if (fullComputer is not null) text += "\n\n" + LocalizationService.Text("Text.VideoEnhance.RemoteSpaceWarning", fullComputer);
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
