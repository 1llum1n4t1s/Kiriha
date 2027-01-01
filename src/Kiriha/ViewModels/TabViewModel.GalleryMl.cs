using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

public partial class TabViewModel
{
    private static bool CanEnhanceImage(FileSystemEntry? entry)
        => GalleryMlService.Enabled && entry is { IsDirectory: false } && GalleryMlService.SupportsPath(entry.FullPath);

    private bool CanRunGalleryMl()
        => !_isDetached && IsGalleryView && (ImageEnhanceViewModel.Shared.IsBusy || (!_lastListLoadFailed && CanEnhanceImage(SelectedEntry)));

    [RelayCommand(CanExecute = nameof(CanRunGalleryMl), AllowConcurrentExecutions = true)]
    private async Task RunGalleryMlAsync()
    {
        if (ImageEnhanceViewModel.Shared.IsBusy) ImageEnhanceViewModel.Shared.Cancel();
        else if (CanRunGalleryMl()) await EnhanceImageAsync(SelectedEntry!.FullPath);
    }

    private bool CanEnhanceSelection()
        => !_isDetached && !_lastListLoadFailed && GalleryMlService.Enabled && _selection is [{ IsDirectory: false } entry]
           && (IsGalleryVideo(entry.FullPath) ? !VideoEnhanceViewModel.Shared.IsBusy
               : !ImageEnhanceViewModel.Shared.IsBusy && CanEnhanceImage(entry));

    [RelayCommand(CanExecute = nameof(CanEnhanceSelection), AllowConcurrentExecutions = true)]
    private async Task EnhanceSelectionAsync()
    {
        if (!CanEnhanceSelection()) return;
        var path = _selection[0].FullPath;
        if (IsGalleryVideo(path)) await VideoEnhanceViewModel.Shared.ToggleCommand.ExecuteAsync(path);
        else await EnhanceImageAsync(path);
    }

    internal void NotifyEnhanceState()
    {
        RunGalleryMlCommand.NotifyCanExecuteChanged();
        EnhanceSelectionCommand.NotifyCanExecuteChanged();
    }

    private async Task EnhanceImageAsync(string source)
    {
        var model = GalleryMlService.Model;
        try
        {
            var output = await ImageEnhanceViewModel.Shared.RunAsync(source, model);
            Notify("Text.Status.MlSaved", Path.GetFileName(output));
        }
        catch (OperationCanceledException)
        {
            Notify("Text.Status.MlCanceled");
        }
        catch (GalleryMlBusyException)
        {
            Notify("Text.Status.MlBusy");
        }
        catch (Exception ex)
        {
            Logger.LogException($"画像の超解像に失敗しました（元画像: {source}、モデル: {GalleryMlService.ModelDisplayName(model)}）", ex);
            Notify("Text.Status.MlFailed", ex.Message);
        }

        void Notify(string key, params object?[] arguments)
        {
            if (_isDetached) ImageEnhanceViewModel.Shared.NoticeRequested?.Invoke(key, arguments);
            else SetStatus(key, arguments);
        }
    }
}
