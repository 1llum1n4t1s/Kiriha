using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

internal sealed partial class MediaViewerViewModel
{
    /// <summary>
    /// 画像の高画質化のボタンを出すか。静止画を見ていて、AI機能が有効なとき。変換中は中止できるように出す。
    /// </summary>
    public bool IsMlVisible
        => (GalleryMlService.Enabled || ImageEnhanceViewModel.Shared.IsBusy) && Current is { } entry && !TabViewModel.IsGalleryVideo(entry.FullPath);

    /// <summary>
    /// 動画の高画質化のボタンを出すか。動画を見ていて、AI機能が有効なとき。変換中は、AI機能の準備中や切替中でも
    /// 中止できるように出す。
    /// </summary>
    public bool IsVideoEnhanceVisible
        => (GalleryMlService.Enabled || VideoEnhanceViewModel.Shared.IsBusy)
           && Current is { } entry && TabViewModel.IsGalleryVideo(entry.FullPath);

    private bool _watchingEnhance;

    /// <summary>変換の開始と終了で、ボタンを出すかを取り直す。</summary>
    private void WatchEnhance()
    {
        if (_watchingEnhance || _disposed) return;
        _watchingEnhance = true;
        ImageEnhanceViewModel.Shared.PropertyChanged += OnEnhanceChanged;
        VideoEnhanceViewModel.Shared.PropertyChanged += OnEnhanceChanged;
    }

    /// <summary>閉じたら購読をやめる。進行中の変換は続ける。</summary>
    private void UnwatchEnhance()
    {
        ImageEnhanceViewModel.Shared.PropertyChanged -= OnEnhanceChanged;
        VideoEnhanceViewModel.Shared.PropertyChanged -= OnEnhanceChanged;
    }

    private void OnEnhanceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(EnhanceViewModel.IsBusy)) NotifyMlState();
    }

    /// <summary>表示中のファイルか、超解像の設定が変わったときに、ボタンの状態を取り直す。</summary>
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

    /// <summary>
    /// 表示中の静止画を超解像し、同じフォルダーへ別の PNG として保存する（ギャラリーと同じ <see cref="GalleryMlService"/>）。
    /// できた画像は元の画像の次へ並べる。処理中も前後へ送れる。
    /// 進行中に押すと中止する。ビューアーを閉じても続け、結果はメイン画面へ出す。
    /// </summary>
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

    /// <summary>保存した画像を並べる項目にする。共有の認証が拒否されて読めなくても、保存はできているので null にとどめる。</summary>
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
