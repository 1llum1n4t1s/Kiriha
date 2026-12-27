using CommunityToolkit.Mvvm.Input;
using Kiriha.Services;
using LlmChamber.SuperResolution;

namespace Kiriha.ViewModels;

internal sealed partial class MediaViewerViewModel
{
    /// <summary>閉じたら超解像も中止する（タブを閉じたときのギャラリーと同じ）。</summary>
    private readonly CancellationTokenSource _mlCts = new();

    private bool _mlProcessing;

    /// <summary>超解像のボタンを出すか。設定で有効にし、モデルの準備が済んでいて、静止画を見ているとき。</summary>
    public bool IsMlVisible
        => GalleryMlService.Enabled && Current is { } entry && !TabViewModel.IsGalleryVideo(entry.FullPath);

    /// <summary>表示中のファイルか、超解像の設定が変わったときに、ボタンの状態を取り直す。</summary>
    public void NotifyMlState()
    {
        OnPropertyChanged(nameof(IsMlVisible));
        RunMlCommand.NotifyCanExecuteChanged();
    }

    private bool CanRunMl()
        => !_disposed && !_mlProcessing && IsMlVisible && GalleryMlService.SupportsPath(Current!.FullPath);

    /// <summary>
    /// 表示中の静止画を超解像し、同じフォルダーへ別の PNG として保存する（ギャラリーと同じ <see cref="GalleryMlService"/>）。
    /// できた画像は元の画像の次へ並べる。処理中も前後へ送れる。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRunMl))]
    private async Task RunMlAsync()
    {
        if (!CanRunMl() || Current is not { } entry)
        {
            return;
        }

        var model = GalleryMlService.Model;
        var modelName = GalleryMlService.ModelDisplayName(model);
        _mlProcessing = true;
        NotifyMlState();
        ShowNotice(LocalizationService.Text("Text.Status.MlPreparing"), keep: true);
        var progress = new Progress<SuperResolutionProgress>(value =>
        {
            if (_disposed || !_mlProcessing)
            {
                return;
            }

            ShowNotice(
                value.Stage == SuperResolutionStage.DownloadingModel
                    ? LocalizationService.Text("Text.Status.MlDownloading", modelName, value.DownloadFraction)
                    : LocalizationService.Text("Text.Status.MlProcessing", modelName, value.CompletedTiles, value.TotalTiles),
                keep: true);
        });

        string notice;
        try
        {
            var output = await GalleryMlService.RunAsync(entry.FullPath, model, progress, _mlCts.Token);
            notice = LocalizationService.Text("Text.Status.MlSaved", Path.GetFileName(output));
            if (await CreateItemAsync(output) is { } item && !_disposed)
            {
                // 処理中に一覧ごと差し替わっていたら、別のフォルダーの一覧へは混ぜない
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
            notice = LocalizationService.Text("Text.Status.MlCanceled");
        }
        catch (GalleryMlBusyException)
        {
            notice = LocalizationService.Text("Text.Status.MlBusy");
        }
        catch (Exception ex)
        {
            Logger.LogException($"画像の超解像に失敗しました（元画像: {entry.FullPath}、モデル: {modelName}）", ex);
            notice = LocalizationService.Text("Text.Status.MlFailed", ex.Message);
        }

        _mlProcessing = false;
        if (!_disposed)
        {
            NotifyMlState();
            ShowNotice(notice);
        }
    }
}
