using CommunityToolkit.Mvvm.Input;
using Kiriha.Services;

namespace Kiriha.ViewModels;

internal sealed partial class MediaViewerViewModel
{
    /// <summary>閉じたら超解像も中止する（タブを閉じたときのギャラリーと同じ）。</summary>
    private readonly CancellationTokenSource _mlCts = new();

    private bool _mlProcessing;

    /// <summary>超解像のボタンを出すか。設定で有効にし、モデルの準備が済んでいて、静止画を見ているとき。</summary>
    public bool IsMlVisible
        => GalleryMlService.Enabled && Current is { } entry && !TabViewModel.IsGalleryVideo(entry.FullPath);

    /// <summary>
    /// 動画の高画質化のボタンを出すか。動画を見ていて、AI機能が有効なとき。変換中は、AI機能の準備中や切替中でも
    /// 中止できるように出す。
    /// </summary>
    public bool IsVideoEnhanceVisible
        => (GalleryMlService.Enabled || VideoEnhanceViewModel.Shared.IsBusy)
           && Current is { } entry && TabViewModel.IsGalleryVideo(entry.FullPath);

    private bool _watchingVideoEnhance;

    /// <summary>変換の開始と終了で、ボタンを出すかを取り直す。閉じたら購読をやめる。</summary>
    private void WatchVideoEnhance()
    {
        if (_watchingVideoEnhance || _disposed) return;
        _watchingVideoEnhance = true;
        var shared = VideoEnhanceViewModel.Shared;
        shared.PropertyChanged += OnVideoEnhanceChanged;
        _mlCts.Token.Register(() => shared.PropertyChanged -= OnVideoEnhanceChanged);
    }

    private void OnVideoEnhanceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(VideoEnhanceViewModel.IsBusy)) OnPropertyChanged(nameof(IsVideoEnhanceVisible));
    }

    /// <summary>表示中のファイルか、超解像の設定が変わったときに、ボタンの状態を取り直す。</summary>
    public void NotifyMlState()
    {
        WatchVideoEnhance();
        OnPropertyChanged(nameof(IsMlVisible));
        OnPropertyChanged(nameof(IsVideoEnhanceVisible));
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
        var progress = new Progress<GalleryMlProgress>(value =>
        {
            if (_disposed || !_mlProcessing)
            {
                return;
            }

            var (key, arguments) = GalleryMlService.StatusText(modelName, value);
            ShowNotice(LocalizationService.Text(key, arguments), keep: true);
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
