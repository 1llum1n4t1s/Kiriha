using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

internal enum VirtualPasteInvocationResult
{
    NotApplicable,
    Invoked,
    Failed,
}

/// <summary>
/// 「タブの選択」ではなく<b>渡されたパス</b>に対して働くファイル操作。
/// </summary>
/// <remarks>
/// ファイル一覧の切り取り / 削除 / 名前の変更は <see cref="TabViewModel"/> の選択ベースのコマンドだが、
/// ツリー・お気に入り・クイックアクセス・アドレスバー・タブから同じ操作を出すときは対象が選択と一致しない。
/// 統一コンテキストメニュー（<see cref="BuildCommonPathEntries"/>）はどの場所から開かれてもここを通す。
/// <para>
/// 元はツリー専用（MainWindow.TreeMenu.cs）にあった実装で、メニュー統一に合わせて場所非依存にした。
/// </para>
/// </remarks>
public partial class MainWindow
{
    /// <summary>
    /// ドライブ直下（<c>C:\</c>）やネットワーク共有のルート（<c>\\server\share</c>）か。
    /// IFileOperation へ渡すと中身の一括操作になるため変更系を出さない判定。
    /// </summary>
    /// <remarks>
    /// 判定は <see cref="WindowsPathIdentity.IsRoot"/> ただ 1 つ。ドラッグ側にも同じ意図の別実装
    /// （<c>IsDriveRootPath</c>）があったが、そちらだけが正規化を通しており、末尾区切り付きの
    /// UNC ルートで「ドラッグは弾くのにメニューは通す」という食い違いになっていた。
    /// </remarks>
    private static bool IsDriveRoot(string path) => WindowsPathIdentity.IsRoot(path);

    /// <summary>指定パス群をクリップボードへ載せる（切り取り / コピー）。</summary>
    private void SetPathClipboard(MainWindowViewModel vm, IReadOnlyList<string> paths, bool cut)
    {
        if (paths.Count == 0)
        {
            return;
        }

        if (!ClipboardFileService.SetFiles(paths, cut))
        {
            ReportPathFailure(vm, cut ? "Text.Command.Cut" : "Text.Common.Copy", "Text.Clipboard.WriteFailed");
            return;
        }

        foreach (var tab in vm.Tabs)
        {
            tab.NotifyClipboardChanged();
        }

        SetPathStatus(vm, cut ? "Text.Clipboard.Cut" : "Text.Clipboard.Copied", paths.Count);
    }

    /// <summary>指定パス群をテキストとしてコピーする（1 行 1 パス、エクスプローラーと同じ引用符付き）。</summary>
    private async Task CopyPathsTextAsync(MainWindowViewModel vm, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || vm.SelectedTab is not { } tab)
        {
            return;
        }

        await CopyPathTextAsync(tab, string.Join(Environment.NewLine, paths.Select(p => $"\"{p}\"")));
    }

    /// <summary>指定フォルダーへ貼り付ける（一覧の貼り付けと同じ規則：切り取りなら移動、同一フォルダーなら自動リネーム）。</summary>
    private async Task PasteIntoFolderAsync(MainWindowViewModel vm, string dest)
    {
        if (!ClipboardFileService.TryGetFiles(out var files, out var isCut, out var clipboardSequence))
        {
            ReportPathFailure(vm, "Text.Command.Paste", "Text.Clipboard.ReadFailed");
            return;
        }

        var virtualPaste = TryInvokeVirtualPaste(
            files,
            files.Count == 0 && ClipboardFileService.HasVirtualFiles(),
            dest,
            destination => ShellContextMenuService.InvokeDirectoryBackgroundVerb(0, destination, "paste"));
        if (virtualPaste == VirtualPasteInvocationResult.Failed)
        {
            ReportPathFailure(vm, "Text.Command.Paste", "Text.Clipboard.VirtualPasteFailed");
            return;
        }

        if (virtualPaste == VirtualPasteInvocationResult.Invoked)
        {
            foreach (var tab in vm.Tabs.Where(tab =>
                         !tab.IsSettingsTab && WindowsPathIdentity.Instance.Equals(tab.CurrentPath, dest)))
            {
                RefreshAfterShellOperation(tab);
            }

            foreach (var delayMs in (int[])[500, 2000])
            {
                await Task.Delay(delayMs);
                await vm.RefreshSidebarTreeAsync();
            }

            return;
        }

        if (files.Count == 0)
        {
            return;
        }

        var sameDir = !isCut && files.Any(f => WindowsPathIdentity.Instance.Equals(Path.GetDirectoryName(f), dest));
        var completed = new List<FileOperationTransfer>();
        var result = await Task.Run(() => FileOperationService.CopyOrMove(
            files,
            dest,
            move: isCut,
            renameOnCollision: sameDir,
            completed: completed));
        FileUndoService.RecordCompletedTransfers(completed, isCut);
        if (!result.IsSuccess)
        {
            await AfterPathMutationAsync(vm);

            if (!result.IsCancelled)
            {
                ReportPathError(vm, "Text.Command.Paste", "Text.Op.PasteFailed", result.NativeErrorCode);
            }

            return;
        }

        if (isCut)
        {
            ClipboardFileService.ClearIfUnchanged(clipboardSequence);
        }

        await AfterPathMutationAsync(vm);
    }

    /// <summary>
    /// ローカルパスを持たない RDP / Outlook の仮想ファイルだけがある場合、フォルダー背景の
    /// Shell paste verb へ委譲する。CF_HDROP が同時にある場合は通常のファイル操作を優先する。
    /// </summary>
    internal static VirtualPasteInvocationResult TryInvokeVirtualPaste(
        IReadOnlyCollection<string> files,
        bool hasVirtualFiles,
        string destination,
        Func<string, bool> invokePaste)
    {
        if (files.Count > 0 || !hasVirtualFiles)
        {
            return VirtualPasteInvocationResult.NotApplicable;
        }

        return invokePaste(destination)
            ? VirtualPasteInvocationResult.Invoked
            : VirtualPasteInvocationResult.Failed;
    }

    /// <summary>
    /// 指定パスの名前をダイアログで変更する。ファイル一覧のインライン編集が使えない場所
    /// （ツリー・お気に入り・クイックアクセス・アドレスバー・タブ）からの「名前の変更」はここを通る。
    /// </summary>
    private async Task RenamePathAsync(MainWindowViewModel vm, string path)
    {
        var oldName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        if (oldName.Length == 0)
        {
            return;
        }

        var newName = await PromptTextAsync(LocalizationService.Text("Text.Command.Rename"), oldName);
        if (newName is null)
        {
            return;
        }

        if (RenameWorkflow.NormalizeNewName(newName, oldName) is not { } normalized
            || Path.GetDirectoryName(path) is not { } dir)
        {
            return;
        }

        newName = normalized;

        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ReportPathFailure(vm, "Text.Command.Rename", "Text.Rename.InvalidChars");
            return;
        }

        var newPath = Path.Combine(dir, newName);
        if (!RenameWorkflow.IsCaseOnly(path, newPath))
        {
            bool exists;
            try
            {
                exists = await Task.Run(() =>
                {
                    NetworkAuthenticationError.ThrowIfDenied(dir, automatic: false);
                    return NetworkAuthenticationError.ItemExists(newPath);
                });
            }
            catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(newPath, ex))
            {
                Logger.LogException($"名前の変更先を確認できませんでした: {newPath}", ex);
                ReportPathError(vm, "Text.Command.Rename", "Text.Op.RenameFailed",
                    NetworkAuthenticationError.GetCode(ex) ?? 0);
                return;
            }

            if (exists)
            {
                ReportPathFailure(vm, "Text.Command.Rename", "Text.Rename.AlreadyExists", newName);
                return;
            }
        }

        var outcome = await RenameWorkflow.RenameAsync(path, newPath);
        switch (outcome.Status)
        {
            case RenameStatus.Cancelled:
                return;
            case RenameStatus.Failed:
                ReportPathError(vm, "Text.Command.Rename", "Text.Op.RenameFailed", outcome.NativeErrorCode);
                return;
            case RenameStatus.RevertedToOriginal:
                ReportPathFailure(vm, "Text.Command.Rename", "Text.Rename.RevertedToOriginal");
                break;
            case RenameStatus.StuckAsTemporary:
                ReportPathFailure(vm, "Text.Command.Rename", "Text.Rename.StuckAsTemporary", outcome.TemporaryName);
                break;
            default:
                vm.FollowRename(path, outcome.ActualPath);
                break;
        }

        await AfterPathMutationAsync(vm);
    }

    /// <summary>指定パス群をごみ箱へ送る（Ctrl+Z で戻せる）。</summary>
    private static async Task DeletePathsAsync(MainWindowViewModel vm, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        var recycled = new List<RecycledItem>();
        var targets = paths.ToList();
        var (result, permanentlyDeleted) = await DeleteWorkflow.DeleteWithPermanentFallbackAsync(
            targets, permanent: false, recycled);

        FileUndoService.RecordDeleted(recycled);

        if (!result.IsSuccess)
        {
            await AfterPathMutationAsync(vm);
            if (!result.IsCancelled)
            {
                if (permanentlyDeleted > 0)
                {
                    SetPathErrorStatus(vm, "Text.Op.PermanentDeletedPartial", permanentlyDeleted, result.NativeErrorCode);
                }
                else
                {
                    SetPathErrorStatus(vm, "Text.Op.DeleteFailed", result.NativeErrorCode);
                }

                await DeleteWorkflow.ReportDeleteFailureAsync(targets, result);
            }
            else if (permanentlyDeleted > 0)
            {
                SetPathStatus(vm, "Text.Op.PermanentDeleted", permanentlyDeleted);
            }

            return;
        }

        await AfterPathMutationAsync(vm);
        if (permanentlyDeleted > 0)
        {
            SetPathStatus(vm, "Text.Op.PermanentDeleted", permanentlyDeleted);
        }
    }

    /// <summary>
    /// パス指定の操作でフォルダー構成を変えた後の反映。ツリーはファイル監視を持たないので明示的に再列挙し、
    /// 表示中のタブは（監視が効かない場合の保険として）フォルダー一覧を読み直す。
    /// </summary>
    private static async Task AfterPathMutationAsync(MainWindowViewModel vm)
    {
        await vm.RefreshSidebarTreeAsync();
        if (vm.SelectedTab is { IsSettingsTab: false } tab)
        {
            RefreshAfterShellOperation(tab);
        }
    }

    private static void SetPathStatus(MainWindowViewModel vm, string key, params object?[] arguments)
    {
        if (vm.SelectedTab is { IsSettingsTab: false } tab)
        {
            tab.SetStatus(key, arguments);
        }
    }

    /// <summary>失敗を知らせる。設定タブではステータスバーが見えないので、OK だけのダイアログにする。</summary>
    private void ReportPathFailure(MainWindowViewModel vm, string titleKey, string key, params object?[] arguments)
    {
        if (vm.SelectedTab is { IsSettingsTab: false } tab)
        {
            tab.SetStatus(key, arguments);
            return;
        }

        _ = ConfirmAsync(
            LocalizationService.Text(titleKey), LocalizationService.Text(key, arguments), showCancel: false);
    }

    /// <summary>Windows の機能へ渡さなかった項目を知らせる（<see cref="ShellContextMenuService.ReportProblem"/>）。</summary>
    internal void ReportShellProblem(IReadOnlyList<string> paths, int denialCode)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var (key, argument) = denialCode != 0
            ? ("Text.Shell.AuthenticationDenied", new System.ComponentModel.Win32Exception(denialCode).Message)
            : ("Text.Shell.NameSkipped", string.Join(", ", paths.Select(path => $"\"{Path.GetFileName(path)}\"")));
        ReportPathFailure(vm, "Text.Common.Open", key, argument);
    }

    private void ReportPathError(MainWindowViewModel vm, string titleKey, string key, int code)
    {
        if (vm.SelectedTab is { IsSettingsTab: false } tab)
        {
            tab.SetStatusError(key, code);
            return;
        }

        ReportPathFailure(vm, titleKey, key, DeleteWorkflow.FormatOpError(code));
    }

    private static void SetPathErrorStatus(MainWindowViewModel vm, string key, int code)
    {
        if (vm.SelectedTab is { IsSettingsTab: false } tab)
        {
            tab.SetStatusError(key, code);
        }
    }

    private static void SetPathErrorStatus(MainWindowViewModel vm, string key, int count, int code)
    {
        if (vm.SelectedTab is { IsSettingsTab: false } tab)
        {
            tab.SetStatusError(key, count, code);
        }
    }

}
