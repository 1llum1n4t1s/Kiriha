using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

// 切り取り・名前の変更・元に戻す / やり直す。処理はファイル一覧と同じサービスを使い、ここは送り先の一覧を合わせる。
internal sealed partial class MediaViewerViewModel
{
    /// <summary>ごみ箱へ送った項目の元の位置。元に戻したときに同じ所へ並べ直す。</summary>
    private readonly List<(string Path, int Position)> _removed = [];

    /// <summary>表示中のファイルを切り取る（貼り付けた先へ移動する）。</summary>
    public void CutCurrent()
    {
        if (Current is { } entry)
        {
            ShowNotice(ClipboardFileService.SetFiles([entry.FullPath], cut: true)
                ? LocalizationService.Text("Text.Clipboard.Cut", 1)
                : LocalizationService.Text("Text.Clipboard.WriteFailed"));
        }
    }

    /// <summary>
    /// <paramref name="entry"/> の名前を変える。入力の検査はファイル一覧（<see cref="TabViewModel.CommitRenameAsync"/>）と同じ。
    /// </summary>
    /// <returns>実際に変わったときは新しいパス、そうでなければ null。</returns>
    public async Task<string?> RenameAsync(FileSystemEntry entry, string newName)
    {
        // 前後に空白を持つ実在の名前を、未編集の確定で改名しない
        if (_disposed || IsFileBusy || newName == entry.Name || !_items.Contains(entry))
        {
            return null;
        }

        newName = newName.Trim();
        if (newName.Length == 0 || newName == entry.Name || Path.GetDirectoryName(entry.FullPath) is not { } folder)
        {
            return null;
        }

        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ShowNotice(LocalizationService.Text("Text.Rename.InvalidChars"));
            return null;
        }

        IsFileBusy = true;
        try
        {
            var newPath = Path.Combine(folder, newName);
            // 大文字・小文字だけの変更は、変更先の存在確認が自分自身に一致する
            if (!RenameWorkflow.IsCaseOnly(entry.FullPath, newPath)
                && await Task.Run(() => File.Exists(newPath) || Directory.Exists(newPath)))
            {
                ShowNotice(LocalizationService.Text("Text.Rename.AlreadyExists", newName));
                return null;
            }

            // 再生中の動画はファイルを掴んでいるので、先に止める
            var released = ReferenceEquals(Current, entry) && ReleaseVideoForExternalOperation();
            var outcome = await RenameWorkflow.RenameAsync(entry.FullPath, newPath);
            if (outcome.Status == RenameStatus.Renamed)
            {
                try
                {
                    await ReplaceEntryAsync(entry, outcome.ActualPath);
                }
                catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
                {
                    Logger.Log($"名前を変えたファイルを読めません: {outcome.ActualPath} ({ex.Message})", LogLevel.Warning);
                }

                return outcome.ActualPath;
            }

            if (_disposed)
            {
                return null;
            }

            if (outcome.Status == RenameStatus.StuckAsTemporary)
            {
                RemoveEntry(entry);
            }
            else if (released && ReferenceEquals(Current, entry))
            {
                ShowCurrent();
            }

            if (outcome.Status != RenameStatus.Cancelled)
            {
                ShowNotice(outcome.Status switch
                {
                    RenameStatus.RevertedToOriginal => LocalizationService.Text("Text.Rename.RevertedToOriginal"),
                    RenameStatus.StuckAsTemporary => LocalizationService.Text("Text.Rename.StuckAsTemporary", outcome.TemporaryName),
                    _ => LocalizationService.Text("Text.Op.RenameFailed", DeleteWorkflow.FormatOpError(outcome.NativeErrorCode)),
                });
            }

            return null;
        }
        finally
        {
            IsFileBusy = false;
        }
    }

    /// <summary>
    /// 直近のファイル操作を元に戻す（Ctrl+Z）・やり直す（Ctrl+Y）。履歴はアプリ全体で 1 本なので、
    /// 一覧で行った操作も対象になる。結果に合わせて送り先の一覧も直し、戻した画像を表示する。
    /// </summary>
    public async Task ExecuteHistoryAsync(bool undo)
    {
        if (_disposed || IsFileBusy)
        {
            return;
        }

        IsFileBusy = true;
        var closeRequests = _closeRequests;
        await TabViewModel.FileHistoryGate.WaitAsync();
        try
        {
            // 順番を待つ間に閉じられたら進めない（そのあと開き直されていても、閉じる前の操作は取りやめのまま）
            if (_disposed || closeRequests != _closeRequests)
            {
                return;
            }

            FileSystemEntry? released = null;
            var run = await FileHistoryExecutor.RunLatestAsync(undo, history =>
            {
                // 再生中の動画はファイルを掴んでいるので、対象に入っていれば先に止める
                if (Current is { } current
                    && history.CreatedPaths
                        .Concat(history.Transfers.Select(t => undo ? t.DestinationPath : t.SourcePath))
                        .Contains(current.FullPath, WindowsPathIdentity.Instance)
                    && ReleaseVideoForExternalOperation())
                {
                    released = current;
                }
            });
            if (run is not var (history, execution) || _disposed)
            {
                return;
            }

            try
            {
                await ApplyHistoryAsync(history, execution, undo);
            }
            catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
            {
                // 最初の拒否で残りを止める。並びは古いままでも、実在する項目は外さない
                Logger.Log($"共有の認証が拒否されたため、ビューアーの並びの更新を止めました ({ex.Message})", LogLevel.Warning);
            }

            if (_disposed)
            {
                return;
            }

            // 動かせなかった動画は頭から出し直す
            if (released is not null && ReferenceEquals(Current, released))
            {
                ShowCurrent();
            }

            if (execution.CompletedCount > 0)
            {
                FilesChanged?.Invoke(this, EventArgs.Empty);
                ShowNotice(LocalizationService.Text(undo ? "Text.Op.Undone" : "Text.Op.Redone", execution.CompletedCount));
            }

            if (execution.OperationResult is { IsSuccess: false, IsCancelled: false } failure)
            {
                ShowNotice(LocalizationService.Text(
                    undo ? "Text.Op.UndoFailed" : "Text.Op.RedoFailed",
                    DeleteWorkflow.FormatOpError(failure.NativeErrorCode)));
            }
        }
        finally
        {
            TabViewModel.FileHistoryGate.Release();
            IsFileBusy = false;
        }
    }

    private async Task ApplyHistoryAsync(FileHistoryEntry history, HistoryExecutionResult execution, bool undo)
    {
        switch (history.Kind)
        {
            // ごみ箱から戻った: このビューアーで消したものなら元の位置へ並べ直す
            case FileHistoryOperationKind.Deleted:
                var items = _items;
                foreach (var path in execution.Counterpart?.CreatedPaths ?? [])
                {
                    var index = _removed.FindLastIndex(r => WindowsPathIdentity.Instance.Equals(r.Path, path));
                    if (index < 0)
                    {
                        continue;
                    }

                    var position = _removed[index].Position;
                    _removed.RemoveAt(index);
                    var restored = await CreateItemAsync(path);
                    // 待っている間に別の一覧が開かれたら、そちらへは混ぜない
                    if (_disposed || !ReferenceEquals(_items, items))
                    {
                        return;
                    }

                    if (restored is { } item)
                    {
                        Index = InsertEntry(position, item);
                    }
                }

                break;

            // 作成の取り消し・削除のやり直しで消えた
            case FileHistoryOperationKind.Created:
                var remaining = execution.Remaining?.CreatedPaths ?? [];
                foreach (var path in history.CreatedPaths.Except(remaining, WindowsPathIdentity.Instance))
                {
                    if (FindItem(path) is { } item)
                    {
                        RememberRemoved(item);
                        RemoveEntry(item);
                    }
                }

                break;

            // 反対操作の履歴が持つ「実際の出力先」を使う（競合で別名になることがあるため）
            case FileHistoryOperationKind.Moved:
                foreach (var transfer in execution.Counterpart?.Transfers ?? [])
                {
                    var (from, to) = undo
                        ? (transfer.DestinationPath, transfer.SourcePath)
                        : (transfer.SourcePath, transfer.DestinationPath);
                    if (FindItem(from) is { } item)
                    {
                        await ReplaceEntryAsync(item, to);
                    }
                }

                break;
        }
    }

    private FileSystemEntry? FindItem(string path)
        => _items.Find(e => WindowsPathIdentity.Instance.Equals(e.FullPath, path));

    private void RememberRemoved(FileSystemEntry entry)
    {
        var position = _items.IndexOf(entry);
        if (position >= 0)
        {
            _removed.Add((entry.FullPath, position));
        }
    }

    /// <summary>送り先に並べる項目を作る。画像・動画でない、または読めなければ null。共有の認証の拒否は例外のまま返す。</summary>
    private static Task<FileSystemEntry?> CreateItemAsync(string path) => Task.Run(() =>
    {
        if (!TabViewModel.IsGalleryImage(path) && !TabViewModel.IsGalleryVideo(path))
        {
            return null;
        }

        try
        {
            var file = new FileInfo(path);
            return new FileSystemEntry
            {
                Name = file.Name,
                DisplayName = file.Name,
                FullPath = file.FullName,
                IsDirectory = false,
                Size = file.Length,
                Modified = file.LastWriteTime,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   && NetworkAuthenticationError.GetCode(ex) is null)
        {
            Logger.Log($"ビューアーへ並べるファイルを読めません: {path} ({ex.Message})", LogLevel.Debug);
            return null;
        }
    });

    /// <summary>項目を差し込み、その位置を返す。表示中のファイルは変えない。</summary>
    private int InsertEntry(int position, FileSystemEntry entry)
    {
        position = Math.Clamp(position, 0, _items.Count);
        _items.Insert(position, entry);
        // フィルムストリップが選択位置を書き戻す前に合わせる（RemoveEntry と同じ理由）
        if (position <= _index)
        {
            _index++;
        }

        Thumbs.Insert(position, new ViewerThumb(entry));
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(Index));
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(CanMovePrevious));
        OnPropertyChanged(nameof(CanMoveNext));
        return position;
    }

    /// <summary>パスが変わった項目を差し替える。画像・動画でなくなったら送り先から外す。</summary>
    private async Task ReplaceEntryAsync(FileSystemEntry entry, string newPath)
    {
        var item = await CreateItemAsync(newPath);
        var position = _items.IndexOf(entry);
        if (_disposed || position < 0)
        {
            return;
        }

        if (item is null)
        {
            RemoveEntry(entry);
            return;
        }

        _items[position] = item;
        Thumbs[position].Dispose();
        Thumbs[position] = new ViewerThumb(item);
        FilesChanged?.Invoke(this, EventArgs.Empty);
        if (position == _index)
        {
            ShowCurrent();
        }
    }
}
