using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Services;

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
        var progress = new Progress<GalleryMlProgress>(value =>
        {
            if (_isDetached || !IsMlProcessing) return;
            var (key, arguments) = GalleryMlService.StatusText(modelName, value);
            SetStatus(key, arguments);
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
        catch (Exception ex)
        {
            Logger.LogException($"画像の超解像に失敗しました（元画像: {source}、モデル: {modelName}）", ex);
            if (!_isDetached) SetStatus("Text.Status.MlFailed", ex.Message);
        }
        finally
        {
            IsMlProcessing = false;
        }
    }
}
