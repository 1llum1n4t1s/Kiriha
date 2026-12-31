using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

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
        if (_disposed || IsFileBusy || !_items.Contains(entry))
        {
            return null;
        }

        if (RenameWorkflow.NormalizeNewName(newName, entry.Name) is not { } normalized || Path.GetDirectoryName(entry.FullPath) is not { } folder)
        {
            return null;
        }

        newName = normalized;
        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ShowNotice(LocalizationService.Text("Text.Rename.InvalidChars"));
            return null;
        }

        IsFileBusy = true;
        try
        {
            var newPath = Path.Combine(folder, newName);
            if (!RenameWorkflow.IsCaseOnly(entry.FullPath, newPath))
            {
                bool exists;
                try
                {
                    exists = await Task.Run(() =>
                    {
                        NetworkAuthenticationError.ThrowIfDenied(folder, automatic: false);
                        return NetworkAuthenticationError.ItemExists(newPath);
                    });
                }
                catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(newPath, ex))
                {
                    Logger.LogException($"名前の変更先を確認できませんでした: {newPath}", ex);
                    ShowNotice(LocalizationService.Text(
                        "Text.Op.RenameFailed", DeleteWorkflow.FormatOpError(NetworkAuthenticationError.GetCode(ex) ?? 0)));
                    return null;
                }

                if (exists)
                {
                    ShowNotice(LocalizationService.Text("Text.Rename.AlreadyExists", newName));
                    return null;
                }
            }

            var released = ReferenceEquals(Current, entry) && ReleaseVideoForExternalOperation();
            var outcome = await RenameWorkflow.RenameAsync(entry.FullPath, newPath);
            if (outcome.Status == RenameStatus.Renamed)
            {
                if (await ReplaceEntryAsync(entry, outcome.ActualPath, []) is { } denial) ShowNotice(denial);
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

    /// <summary>元に戻す・やり直すで名前が変わった（旧パス、新パス）。お気に入りや開いているタブの追従に使う。</summary>
    public event Action<string, string>? RenamedByHistory;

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
            if (_disposed || closeRequests != _closeRequests)
            {
                return;
            }

            FileSystemEntry? released = null;
            var run = await FileHistoryExecutor.RunLatestAsync(undo, history =>
            {
                if (Current is { } current
                    && history.CreatedPaths
                        .Concat(history.Transfers.Select(t => undo ? t.DestinationPath : t.SourcePath))
                        .Contains(current.FullPath, WindowsPathIdentity.Instance)
                    && ReleaseVideoForExternalOperation())
                {
                    released = current;
                }
            });
            if (run is not var (history, execution))
            {
                return;
            }

            foreach (var (oldPath, newPath) in TabViewModel.RenamedPairs(execution.Counterpart, undo))
            {
                RenamedByHistory?.Invoke(oldPath, newPath);
            }

            if (_disposed)
            {
                return;
            }

            string? denial;
            try
            {
                denial = await ApplyHistoryAsync(history, execution, undo);
            }
            catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
            {
                Logger.Log($"共有の認証が拒否されたため、ビューアーの並びの更新を止めました ({ex.Message})", LogLevel.Warning);
                denial = ex.Message;
            }

            if (_disposed)
            {
                return;
            }

            if (released is not null && ReferenceEquals(Current, released))
            {
                ShowCurrent();
            }

            if (execution.CompletedCount > 0)
            {
                FilesChanged?.Invoke(this, EventArgs.Empty);
                ShowNotice(LocalizationService.Text(undo ? "Text.Op.Undone" : "Text.Op.Redone", execution.CompletedCount));
            }

            if (denial is not null) ShowNotice(denial);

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

    /// <summary>実行した履歴に並びを合わせる。共有の認証が拒否されて表示できない項目があれば、その理由を返す。</summary>
    private async Task<string?> ApplyHistoryAsync(FileHistoryEntry history, HistoryExecutionResult execution, bool undo)
    {
        string? denial = null;
        switch (history.Kind)
        {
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
                    var restored = await CreateItem(path);
                    if (_disposed || !ReferenceEquals(_items, items))
                    {
                        return null;
                    }

                    if (restored is { } item)
                    {
                        Index = InsertEntry(position, item);
                    }
                }

                break;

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

            case FileHistoryOperationKind.Moved:
                var deniedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var transfer in execution.Counterpart?.Transfers ?? [])
                {
                    var (from, to) = undo
                        ? (transfer.DestinationPath, transfer.SourcePath)
                        : (transfer.SourcePath, transfer.DestinationPath);
                    if (FindItem(from) is { } item)
                    {
                        denial = await ReplaceEntryAsync(item, to, deniedRoots) ?? denial;
                    }
                }

                break;
        }

        return denial;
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

    /// <summary>送り先に並べる項目を作る処理。テストでは認証を拒否する共有の代わりに差し替える。</summary>
    internal Func<string, Task<FileSystemEntry?>> CreateItem { get; set; } = CreateItemAsync;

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
        catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(path, ex))
        {
            throw;
        }
    });

    /// <summary>項目を差し込み、その位置を返す。表示中のファイルは変えない。</summary>
    private int InsertEntry(int position, FileSystemEntry entry)
    {
        position = Math.Clamp(position, 0, _items.Count);
        _items.Insert(position, entry);
        if (position <= _index)
        {
            _index++;
        }

        Thumbs.Insert(position, new ViewerThumb(entry, _thumbsDenied));
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(Index));
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(CanMovePrevious));
        OnPropertyChanged(nameof(CanMoveNext));
        return position;
    }

    /// <summary>
    /// パスが変わった項目を差し替える。画像・動画でなくなったら送り先から外す。共有の認証が拒否されたら、
    /// 表示できない項目として並べ、理由を返す。<paramref name="deniedRoots"/> の共有は、もう試さない。
    /// </summary>
    private async Task<string?> ReplaceEntryAsync(FileSystemEntry entry, string newPath, HashSet<string> deniedRoots)
    {
        FileSystemEntry? item = null;
        string? denial = null;
        var root = NetworkAuthenticationError.GetAccessRoot(newPath) ?? Path.GetPathRoot(newPath) ?? "";
        var unavailable = deniedRoots.Contains(root);
        try
        {
            if (!unavailable) item = await CreateItem(newPath);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(newPath, ex))
        {
            Logger.Log($"名前を変えたファイルを読めません: {newPath} ({ex.Message})", LogLevel.Warning);
            denial = ex.Message;
            deniedRoots.Add(NetworkAuthenticationError.GetAccessRoot(newPath) ?? root);
            unavailable = true;
        }

        if (unavailable)
        {
            var name = Path.GetFileName(newPath);
            item = new FileSystemEntry
            {
                Name = name,
                DisplayName = name,
                FullPath = newPath,
                IsDirectory = false,
                Size = entry.Size,
                Modified = entry.Modified,
            };
        }

        var position = _items.IndexOf(entry);
        if (_disposed || position < 0)
        {
            return denial;
        }

        if (item is null)
        {
            RemoveEntry(entry);
            return null;
        }

        _items[position] = item;
        Thumbs[position].Dispose();
        Thumbs[position] = new ViewerThumb(item, _thumbsDenied);
        FilesChanged?.Invoke(this, EventArgs.Empty);
        if (position == _index)
        {
            if (unavailable) ShowCurrentUnavailable(item);
            else ShowCurrent();
        }

        return denial;
    }
}
