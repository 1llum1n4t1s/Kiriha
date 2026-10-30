using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Services;
using LlmChamber.SuperResolution;

namespace Kiriha.ViewModels;

public partial class TabViewModel
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunGalleryMlCommand))]
    private bool _isMlProcessing;

    private bool CanRunGalleryMl()
        => GalleryMlService.Enabled && !_isDetached && !IsMlProcessing && IsGalleryView
           && SelectedEntry is { IsDirectory: false } entry && GalleryMlService.SupportsPath(entry.FullPath);

    [RelayCommand(CanExecute = nameof(CanRunGalleryMl))]
    private async Task RunGalleryMlAsync()
    {
        if (!CanRunGalleryMl() || SelectedEntry is not { } entry) return;
        var source = entry.FullPath;
        var model = GalleryMlService.Model;
        var modelName = GalleryMlService.ModelDisplayName(model);
        IsMlProcessing = true;
        SetStatus("Text.Status.MlPreparing");
        var progress = new Progress<SuperResolutionProgress>(value =>
        {
            if (_isDetached || !IsMlProcessing) return;
            if (value.Stage == SuperResolutionStage.DownloadingModel)
                SetStatus("Text.Status.MlDownloading", modelName, value.DownloadFraction);
            else
                SetStatus("Text.Status.MlProcessing", modelName, value.CompletedTiles, value.TotalTiles);
        });
        try
        {
            var output = await GalleryMlService.RunAsync(source, model, progress, _lifetimeCts.Token);
            if (!_isDetached) SetStatus("Text.Status.MlSaved", Path.GetFileName(output));
        }
        catch (OperationCanceledException)
        {
            if (!_isDetached) SetStatus("Text.Status.MlCanceled");
        }
        catch (GalleryMlBusyException)
        {
            if (!_isDetached) SetStatus("Text.Status.MlBusy");
        }
        catch (GalleryMlImageTooLargeException)
        {
            if (!_isDetached) SetStatus("Text.Status.MlTooLarge");
        }
        catch (GalleryMlOutputTooLargeException)
        {
            if (!_isDetached) SetStatus("Text.Status.MlOutputTooLarge");
        }
        catch (Exception ex)
        {
            Logger.Log($"画像の超解像に失敗しました: {ex}");
            if (!_isDetached) SetStatus("Text.Status.MlFailed", ex.Message);
        }
        finally
        {
            IsMlProcessing = false;
        }
    }
}
