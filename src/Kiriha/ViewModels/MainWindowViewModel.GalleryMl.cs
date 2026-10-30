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
            SettingsService.Save(_settings);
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
            SettingsService.Save(_settings);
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
                SetGalleryMlReady(false);
                _settings.GalleryMlEnabled = false;
                SettingsService.Save(_settings);
                NotifyMlPreparationState();
            }
        }
    }

    public bool IsGalleryMlReady => GalleryMlService.Enabled;
    public bool IsMlModelDownloading { get; private set; }
    public double MlModelDownloadFraction { get; private set; }
    public bool IsMlModelDownloadIndeterminate => !_mlDownloadReported;
    public string MlModelDownloadSizeText => $"{GalleryMlService.ModelDownloadSizeBytes(OptGalleryMlModel) / (1024d * 1024d):0} MiB";
    public string MlModelStatusText => _mlPreparationError is { } error
        ? LocalizationService.Text("Text.Settings.MlEnableFailed", error)
        : IsMlModelDownloading
            ? _mlDownloadReported
                ? LocalizationService.Text("Text.Settings.MlDownloading", MlModelDownloadFraction)
                : LocalizationService.Text("Text.Settings.MlPreparing")
            : LocalizationService.Text(IsGalleryMlReady ? "Text.Settings.MlReady" : "Text.Settings.MlOff");

    private void InitializeGalleryMl()
    {
        GalleryMlService.Model = OptGalleryMlModel;
        GalleryMlService.StrengthPercent = (int)OptGalleryMlStrengthPercent;
        GalleryMlService.MemoryMode = OptGalleryMlMemoryMode;
        _mlEnableRequested = _settings.GalleryMlEnabled;
        // 起動時には取得しない。保存済みONは、前回の準備成功時にだけ記録されている。
        GalleryMlService.Enabled = _settings.GalleryMlEnabled;
    }

    private void OnGalleryMlModelChanged()
    {
        _mlPreparationError = null;
        OnPropertyChanged(nameof(MlModelDownloadSizeText));
        if (_mlEnableRequested) _ = PrepareGalleryMlAsync();
        else NotifyMlPreparationState();
    }

    private async Task PrepareGalleryMlAsync()
    {
        StopMlPreparation();
        var generation = _mlPreparationGeneration;
        using var cancellation = new CancellationTokenSource();
        _mlPreparation = cancellation;
        var model = OptGalleryMlModel;
        SetGalleryMlReady(false);
        _settings.GalleryMlEnabled = false;
        SettingsService.Save(_settings);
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
            await GalleryMlService.PrepareModelAsync(model, progress, cancellation.Token);
            if (generation != _mlPreparationGeneration || cancellation.IsCancellationRequested) return;
            _settings.GalleryMlEnabled = true;
            SettingsService.Save(_settings);
            SetGalleryMlReady(true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // OFF・モデル変更・終了後の古い要求から、現在のスイッチやエラーを変更しない。
        }
        catch (Exception ex)
        {
            if (generation != _mlPreparationGeneration) return;
            _mlPreparationError = ex.Message;
            _mlEnableRequested = false;
            _settings.GalleryMlEnabled = false;
            SettingsService.Save(_settings);
            SetGalleryMlReady(false);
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
        foreach (var tab in Tabs) tab.RunGalleryMlCommand.NotifyCanExecuteChanged();
    }

    private void NotifyMlPreparationState()
    {
        OnPropertyChanged(nameof(IsMlModelDownloading));
        OnPropertyChanged(nameof(MlModelDownloadFraction));
        OnPropertyChanged(nameof(IsMlModelDownloadIndeterminate));
        OnPropertyChanged(nameof(MlModelStatusText));
    }
}
