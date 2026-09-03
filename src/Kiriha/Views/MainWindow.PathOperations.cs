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
    private static void SetPathClipboard(MainWindowViewModel vm, IReadOnlyList<string> paths, bool cut)
    {
        if (paths.Count == 0)
        {
            return;
        }

        if (!ClipboardFileService.SetFiles(paths, cut))
        {
            SetPathStatus(vm, LocalizationService.Text("Text.Clipboard.WriteFailed"));
            return;
        }

        // 貼り付けの活性状態は各タブが持っているので、まとめて再評価させる
        foreach (var tab in vm.Tabs)
        {
            tab.NotifyClipboardChanged();
        }

        SetPathStatus(vm, LocalizationService.Text(cut ? "Text.Clipboard.Cut" : "Text.Clipboard.Copied", paths.Count));
    }

    /// <summary>指定パス群をテキストとしてコピーする（1 行 1 パス、エクスプローラーと同じ引用符付き）。</summary>
    private async Task CopyPathsTextAsync(MainWindowViewModel vm, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || vm.SelectedTab is not { IsSettingsTab: false } tab)
        {
            return;
        }

        await CopyPathTextAsync(tab, string.Join(Environment.NewLine, paths.Select(p => $"\"{p}\"")));
    }

    /// <summary>指定フォルダーへ貼り付ける（一覧の貼り付けと同じ規則：切り取りなら移動、同一フォルダーなら自動リネーム）。</summary>
    private static async Task PasteIntoFolderAsync(MainWindowViewModel vm, string dest)
    {
        if (!ClipboardFileService.TryGetFiles(out var files, out var isCut))
        {
            return;
        }

        var virtualPaste = TryInvokeVirtualPaste(
            files,
            files.Count == 0 && ClipboardFileService.HasVirtualFiles(),
            dest,
            destination => ShellContextMenuService.InvokeDirectoryBackgroundVerb(0, destination, "paste"));
        if (virtualPaste == VirtualPasteInvocationResult.Failed)
        {
            SetPathStatus(vm, LocalizationService.Text("Text.Clipboard.VirtualPasteFailed"));
            return;
        }

        if (virtualPaste == VirtualPasteInvocationResult.Invoked)
        {
            // Shell の貼り付けは非同期で完了する。該当フォルダーのタブは監視または既存の
            // 時限再読み込みへ任せ、監視を持たないツリーは時間差で再列挙する。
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
        if (isCut)
        {
            FileUndoService.RecordMoved(completed);
        }
        else
        {
            FileUndoService.RecordCreated(completed.Select(transfer => transfer.DestinationPath).ToArray());
        }
        if (!result.IsSuccess)
        {
            if (!result.IsCancelled)
            {
                SetPathStatus(vm, LocalizationService.Text("Text.Op.PasteFailed", FormatPathOpError(result.NativeErrorCode)));
            }

            if (completed.Count > 0)
            {
                await AfterPathMutationAsync(vm);
            }

            return;
        }

        if (isCut)
        {
            ClipboardFileService.Clear();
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

        newName = newName.Trim();
        var dir = Path.GetDirectoryName(path);
        if (newName.Length == 0 || newName == oldName || dir is null)
        {
            return;
        }

        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            SetPathStatus(vm, LocalizationService.Text("Text.Rename.InvalidChars"));
            return;
        }

        var newPath = Path.Combine(dir, newName);
        if (Directory.Exists(newPath) || File.Exists(newPath))
        {
            SetPathStatus(vm, LocalizationService.Text("Text.Rename.AlreadyExists", newName));
            return;
        }

        // IFileOperation は同期ブロッキングなので、UI スレッドから呼ぶと固まる
        var completedRename = new List<FileOperationTransfer>();
        var result = await Task.Run(() => FileOperationService.Rename(path, newPath, completedRename));
        if (!result.IsSuccess)
        {
            if (!result.IsCancelled)
            {
                SetPathStatus(vm, LocalizationService.Text("Text.Op.RenameFailed", FormatPathOpError(result.NativeErrorCode)));
            }

            return;
        }

        FileUndoService.RecordMoved(completedRename);

        // お気に入りは実体名を表示するので、パスが変わったら登録側も追従させる
        var actualPath = completedRename.FirstOrDefault()?.DestinationPath ?? newPath;
        vm.UpdateBookmarkPaths(path, actualPath);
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
        var result = await Task.Run(() => FileOperationService.DeleteToRecycleBin(targets, permanent: false, recycled));
        if (!result.IsSuccess)
        {
            // 一覧の削除（TabViewModel.DeleteCoreAsync）と同じく、使用中エラーならロック中プロセスを
            // 閉じてからの再試行を試みる。ツリー / お気に入り経由には選択中タブが無いこともあるため
            // MainWindowViewModel.SelectedTab（null 許容）をそのまま渡す。
            result = await TabViewModel.RetryAfterClosingLockingProcessesAsync(
                vm.SelectedTab, targets, permanent: false, recycled, result);
        }

        // 一覧の削除（TabViewModel.DeleteCoreAsync）と同じく、失敗時でも部分成功分は Ctrl+Z で戻せるように
        // 積んでおく（複数指定の一部だけ消えて中断した分も実際に戻せるようにする）。
        FileUndoService.RecordDeleted(recycled);

        if (!result.IsSuccess)
        {
            if (!result.IsCancelled)
            {
                SetPathStatus(vm, LocalizationService.Text("Text.Op.DeleteFailed", FormatPathOpError(result.NativeErrorCode)));
            }

            // 部分的に消えているならツリーと一覧の見た目が実体と食い違うので反映する。
            if (recycled.Count > 0)
            {
                await AfterPathMutationAsync(vm);
            }

            return;
        }

        await AfterPathMutationAsync(vm);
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

    private static void SetPathStatus(MainWindowViewModel vm, string text)
    {
        if (vm.SelectedTab is { IsSettingsTab: false } tab)
        {
            tab.StatusText = text;
        }
    }

    /// <summary>ファイル操作エラーを「エラー 206: パスが長すぎます」の形式に整形する。</summary>
    private static string FormatPathOpError(int code)
    {
        var desc = FileOperationService.DescribeError(code);
        return desc.Length > 0
            ? LocalizationService.Text("Text.Error.CodeWithDesc", code, desc)
            : LocalizationService.Text("Text.Error.Code", code);
    }
}
