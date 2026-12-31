using System.ComponentModel;
using Kiriha.Services;
using LlmChamber.SuperResolution;

namespace Kiriha.ViewModels;

public partial class MainWindowViewModel
{
    private bool _mlEnableRequested;
    private CancellationTokenSource? _mlPreparation;
    private long _mlPreparationGeneration;
    private bool _mlDownloadReported;
    private string? _mlPreparationError;

    public double OptGalleryMlStrengthPercent
    {
        get => Math.Clamp(_settings.GalleryMlStrengthPercent, 0, 100);
        set
        {
            var normalized = double.IsFinite(value) ? (int)Math.Round(Math.Clamp(value, 0, 100)) : 100;
            if (OptGalleryMlStrengthPercent == normalized) return;
            _settings.GalleryMlStrengthPercent = normalized;
            GalleryMlService.StrengthPercent = normalized;
            ScheduleSettingsSave();
            OnPropertyChanged();
        }
    }

    public string OptGalleryMlMemoryMode
    {
        get => GalleryMlService.NormalizeMemoryMode(_settings.GalleryMlMemoryMode);
        set
        {
            var normalized = GalleryMlService.NormalizeMemoryMode(value);
            if (OptGalleryMlMemoryMode == normalized) return;
            _settings.GalleryMlMemoryMode = normalized;
            GalleryMlService.MemoryMode = normalized;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>高画質化する動画の種類（General / Anime）。向いているモデルが違う。</summary>
    public string OptVideoEnhanceKind
    {
        get => _settings.VideoEnhanceKind == "Anime" ? "Anime" : "General";
        set
        {
            var normalized = value == "Anime" ? "Anime" : "General";
            if (OptVideoEnhanceKind == normalized) return;
            _settings.VideoEnhanceKind = normalized;
            VideoEnhanceViewModel.Shared.Anime = normalized == "Anime";
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>高画質化した動画の保存形式（Mp4 / Lossless）。</summary>
    public string OptVideoEnhanceFormat
    {
        get => _settings.VideoEnhanceFormat == "Lossless" ? "Lossless" : "Mp4";
        set
        {
            var normalized = value == "Lossless" ? "Lossless" : "Mp4";
            if (OptVideoEnhanceFormat == normalized) return;
            _settings.VideoEnhanceFormat = normalized;
            VideoEnhanceViewModel.Shared.Mp4 = normalized == "Mp4";
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>画像の超解像の前にノイズを除く強さ（None / Weak / Strong）。</summary>
    public string OptGalleryMlDenoise
    {
        get => MlDenoiseExtensions.Parse(_settings.GalleryMlDenoise).ToString();
        set
        {
            var denoise = MlDenoiseExtensions.Parse(value);
            if (OptGalleryMlDenoise == denoise.ToString()) return;
            _settings.GalleryMlDenoise = denoise.ToString();
            GalleryMlService.Denoise = denoise;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>動画の高画質化の前にノイズを除く強さ（None / Weak / Strong）。</summary>
    public string OptVideoEnhanceDenoise
    {
        get => MlDenoiseExtensions.Parse(_settings.VideoEnhanceDenoise).ToString();
        set
        {
            var denoise = MlDenoiseExtensions.Parse(value);
            if (OptVideoEnhanceDenoise == denoise.ToString()) return;
            _settings.VideoEnhanceDenoise = denoise.ToString();
            VideoEnhanceViewModel.Shared.Denoise = denoise;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>スイッチの要求状態。取得が完了するまでは実行を許可しない。</summary>
    public bool OptGalleryMlEnabled
    {
        get => _mlEnableRequested;
        set
        {
            if (_mlEnableRequested == value) return;
            _mlEnableRequested = value;
            _mlPreparationError = null;
            OnPropertyChanged();
            if (value)
            {
                _ = PrepareGalleryMlAsync();
            }
            else
            {
                StopMlPreparation();
                VideoEnhanceViewModel.Shared.Cancel();
                SetGalleryMlReady(false);
                _settings.GalleryMlEnabled = false;
                SaveSettings();
                NotifyMlPreparationState();
            }
        }
    }

    public bool IsGalleryMlReady => GalleryMlService.Enabled;

    /// <summary>動画の高画質化のボタンを出せるか。AI機能の準備中や切替中も、進行中の変換は中止できるようにする。</summary>
    public bool IsVideoEnhanceVisible => IsGalleryMlReady || VideoEnhanceViewModel.Shared.IsBusy;

    /// <summary>画像の高画質化のボタンを出せるか。進行中は中止できるように出す。</summary>
    public bool IsImageEnhanceVisible => IsGalleryMlReady || ImageEnhanceViewModel.Shared.IsBusy;

    private void OnEnhanceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(EnhanceViewModel.IsBusy)) NotifyEnhanceState();
    }

    private void NotifyEnhanceState()
    {
        OnPropertyChanged(nameof(IsVideoEnhanceVisible));
        OnPropertyChanged(nameof(IsImageEnhanceVisible));
        foreach (var tab in Tabs) tab.NotifyEnhanceState();
    }

    public bool IsMlModelDownloading { get; private set; }
    public double MlModelDownloadFraction { get; private set; }
    public bool IsMlModelDownloadIndeterminate => !_mlDownloadReported;
    public string MlModelDownloadSizeText => $"{GalleryMlService.ModelDownloadSizeBytes(OptGalleryMlModel) / (1024d * 1024d):0} MiB";
    public string MlModelStatusText => BuildMlModelStatusText(
        _mlPreparationError, IsMlModelDownloading, _mlDownloadReported, MlModelDownloadFraction, IsGalleryMlReady);

    /// <summary>モデル準備の状態から設定画面の案内文を選ぶ。失敗、取得中（進捗あり・なし）、準備完了、オフの順に優先する。</summary>
    internal static string BuildMlModelStatusText(
        string? error, bool isDownloading, bool downloadReported, double downloadFraction, bool isReady)
        => error is not null
            ? LocalizationService.Text("Text.Settings.MlEnableFailed", error)
            : isDownloading
                ? downloadReported
                    ? LocalizationService.Text("Text.Settings.MlDownloading", downloadFraction)
                    : LocalizationService.Text("Text.Settings.MlPreparing")
                : LocalizationService.Text(isReady ? "Text.Settings.MlReady" : "Text.Settings.MlOff");

    /// <summary>モデルの取得処理。テストでネットワークへ出ないよう差し替えられる。</summary>
    internal Func<string, IProgress<SuperResolutionProgress>?, CancellationToken, Task> PrepareMlModel { get; set; }
        = GalleryMlService.PrepareModelAsync;

    /// <summary>前回残った書きかけの片付け。テストが保存先を戻す前に完了を待つために持つ。</summary>
    internal Task LeftoverCleanup { get; private set; } = Task.CompletedTask;

    private void InitializeGalleryMl()
    {
        GalleryMlService.Model = OptGalleryMlModel;
        GalleryMlService.StrengthPercent = (int)OptGalleryMlStrengthPercent;
        GalleryMlService.MemoryMode = OptGalleryMlMemoryMode;
        VideoEnhanceViewModel.Shared.Anime = OptVideoEnhanceKind == "Anime";
        VideoEnhanceViewModel.Shared.Mp4 = OptVideoEnhanceFormat == "Mp4";
        VideoEnhanceViewModel.Shared.Denoise = MlDenoiseExtensions.Parse(_settings.VideoEnhanceDenoise);
        GalleryMlService.Denoise = MlDenoiseExtensions.Parse(_settings.GalleryMlDenoise);
        VideoEnhanceViewModel.Shared.PropertyChanged += OnEnhanceChanged;
        ImageEnhanceViewModel.Shared.PropertyChanged += OnEnhanceChanged;
        ImageEnhanceViewModel.Shared.NoticeRequested = (key, arguments) => SelectedTab?.SetStatus(key, arguments);
        LeftoverCleanup = Task.Run(VideoEnhanceService.CleanLeftover);
        _mlEnableRequested = _settings.GalleryMlEnabled;
        InitializeRemoteMl();
        GalleryMlService.Enabled = _settings.GalleryMlEnabled;
    }

    private void OnGalleryMlModelChanged()
    {
        _mlPreparationError = null;
        OnPropertyChanged(nameof(MlModelDownloadSizeText));
        if (_mlEnableRequested) _ = PrepareGalleryMlAsync();
        else NotifyMlPreparationState();
    }

    internal async Task PrepareGalleryMlAsync()
    {
        StopMlPreparation();
        if (IsMlRemoteSelected)
        {
            _mlPreparationError = null;
            _settings.GalleryMlEnabled = true;
            SaveSettings();
            SetGalleryMlReady(true);
            NotifyMlPreparationState();
            return;
        }

        var generation = _mlPreparationGeneration;
        using var cancellation = new CancellationTokenSource();
        _mlPreparation = cancellation;
        var model = OptGalleryMlModel;
        SetGalleryMlReady(false);
        _settings.GalleryMlEnabled = false;
        SaveSettings();
        IsMlModelDownloading = true;
        MlModelDownloadFraction = 0;
        _mlDownloadReported = false;
        NotifyMlPreparationState();
        var progress = new Progress<SuperResolutionProgress>(value =>
        {
            if (generation != _mlPreparationGeneration || cancellation.IsCancellationRequested) return;
            _mlDownloadReported = true;
            MlModelDownloadFraction = value.DownloadFraction;
            NotifyMlPreparationState();
        });
        try
        {
            await PrepareMlModel(model, progress, cancellation.Token);
            if (generation != _mlPreparationGeneration || cancellation.IsCancellationRequested) return;
            _settings.GalleryMlEnabled = true;
            SaveSettings();
            SetGalleryMlReady(true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (generation != _mlPreparationGeneration) return;
            _mlPreparationError = ex.Message;
            _mlEnableRequested = false;
            _settings.GalleryMlEnabled = false;
            SaveSettings();
            SetGalleryMlReady(false);
            VideoEnhanceViewModel.Shared.Cancel();
            OnPropertyChanged(nameof(OptGalleryMlEnabled));
            Logger.LogException("MLモデルを準備できませんでした", ex);
        }
        finally
        {
            if (generation == _mlPreparationGeneration)
            {
                _mlPreparation = null;
                IsMlModelDownloading = false;
                NotifyMlPreparationState();
            }
        }
    }

    private void StopMlPreparation()
    {
        _mlPreparationGeneration++;
        _mlPreparation?.Cancel();
        _mlPreparation = null;
        IsMlModelDownloading = false;
    }

    private void SetGalleryMlReady(bool ready)
    {
        GalleryMlService.Enabled = ready;
        OnPropertyChanged(nameof(IsGalleryMlReady));
        NotifyEnhanceState();
    }

    private void NotifyMlPreparationState()
    {
        OnPropertyChanged(nameof(IsMlModelDownloading));
        OnPropertyChanged(nameof(MlModelDownloadFraction));
        OnPropertyChanged(nameof(IsMlModelDownloadIndeterminate));
        OnPropertyChanged(nameof(MlModelStatusText));
    }
}
