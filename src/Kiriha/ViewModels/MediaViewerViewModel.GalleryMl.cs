using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

internal sealed partial class MediaViewerViewModel
{
    public bool IsMlVisible
        => (GalleryMlService.Enabled || ImageEnhanceViewModel.Shared.IsBusy) && Current is { } entry && !TabViewModel.IsGalleryVideo(entry.FullPath);

    public bool IsVideoEnhanceVisible
        => (GalleryMlService.Enabled || VideoEnhanceViewModel.Shared.IsBusy)
           && Current is { } entry && TabViewModel.IsGalleryVideo(entry.FullPath);

    private bool _watchingEnhance;

    private void WatchEnhance()
    {
        if (_watchingEnhance || _disposed) return;
        _watchingEnhance = true;
        ImageEnhanceViewModel.Shared.PropertyChanged += OnEnhanceChanged;
        VideoEnhanceViewModel.Shared.PropertyChanged += OnEnhanceChanged;
    }

    private void UnwatchEnhance()
    {
        ImageEnhanceViewModel.Shared.PropertyChanged -= OnEnhanceChanged;
        VideoEnhanceViewModel.Shared.PropertyChanged -= OnEnhanceChanged;
    }

    private void OnEnhanceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(EnhanceViewModel.IsBusy)) NotifyMlState();
    }

    public void NotifyMlState()
    {
        WatchEnhance();
        OnPropertyChanged(nameof(IsMlVisible));
        OnPropertyChanged(nameof(IsVideoEnhanceVisible));
        RunMlCommand.NotifyCanExecuteChanged();
    }

    private bool CanRunMl()
        => !_disposed && IsMlVisible
           && (ImageEnhanceViewModel.Shared.IsBusy || GalleryMlService.SupportsPath(Current!.FullPath));

    [RelayCommand(CanExecute = nameof(CanRunMl), AllowConcurrentExecutions = true)]
    private async Task RunMlAsync()
    {
        if (ImageEnhanceViewModel.Shared.IsBusy)
        {
            ImageEnhanceViewModel.Shared.Cancel();
            return;
        }

        if (!CanRunMl() || Current is not { } entry)
        {
            return;
        }

        var model = GalleryMlService.Model;
        (string Key, object?[] Arguments) notice;
        try
        {
            var output = await ImageEnhanceViewModel.Shared.RunAsync(entry.FullPath, model);
            notice = ("Text.Status.MlSaved", [Path.GetFileName(output)]);
            if (!_disposed && await CreateSavedItemAsync(output) is { } item && !_disposed)
            {
                var position = _items.IndexOf(entry);
                if (position >= 0)
                {
                    InsertEntry(position + 1, item);
                }

                FilesChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            notice = ("Text.Status.MlCanceled", []);
        }
        catch (GalleryMlBusyException)
        {
            notice = ("Text.Status.MlBusy", []);
        }
        catch (Exception ex)
        {
            Logger.LogException($"画像の超解像に失敗しました（元画像: {entry.FullPath}、モデル: {GalleryMlService.ModelDisplayName(model)}）", ex);
            notice = ("Text.Status.MlFailed", [ex.Message]);
        }

        if (_disposed) ImageEnhanceViewModel.Shared.NoticeRequested?.Invoke(notice.Key, notice.Arguments);
        else ShowNotice(LocalizationService.Text(notice.Key, notice.Arguments));
    }

    private async Task<FileSystemEntry?> CreateSavedItemAsync(string path)
    {
        try
        {
            return await CreateItem(path);
        }
        catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
        {
            Logger.Log($"保存した画像を並べられません: {path} ({ex.Message})", LogLevel.Warning);
            return null;
        }
    }
}
