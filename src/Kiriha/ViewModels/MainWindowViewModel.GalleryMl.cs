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
                ImageEnhanceViewModel.Shared.Cancel();
                SetGalleryMlReady(false);
                _settings.GalleryMlEnabled = false;
                SaveSettings();
                NotifyMlPreparationState();
            }
        }
    }

    public bool IsGalleryMlReady => GalleryMlService.Enabled;

    public bool IsVideoEnhanceVisible => IsGalleryMlReady || VideoEnhanceViewModel.Shared.IsBusy;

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

    internal static string BuildMlModelStatusText(
        string? error, bool isDownloading, bool downloadReported, double downloadFraction, bool isReady)
        => error is not null
            ? LocalizationService.Text("Text.Settings.MlEnableFailed", error)
            : isDownloading
                ? downloadReported
                    ? LocalizationService.Text("Text.Settings.MlDownloading", downloadFraction)
                    : LocalizationService.Text("Text.Settings.MlPreparing")
                : LocalizationService.Text(isReady ? "Text.Settings.MlReady" : "Text.Settings.MlOff");

    internal Func<string, IProgress<SuperResolutionProgress>?, CancellationToken, Task> PrepareMlModel { get; set; }
        = GalleryMlService.PrepareModelAsync;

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
            ImageEnhanceViewModel.Shared.Cancel();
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
