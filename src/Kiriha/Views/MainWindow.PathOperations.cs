using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

internal enum VirtualPasteInvocationResult
{
    NotApplicable,
    Invoked,
    Failed,
}

public partial class MainWindow
{
    private static bool IsDriveRoot(string path) => WindowsPathIdentity.IsRoot(path);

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

    private async Task CopyPathsTextAsync(MainWindowViewModel vm, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || vm.SelectedTab is not { } tab)
        {
            return;
        }

        await CopyPathTextAsync(tab, string.Join(Environment.NewLine, paths.Select(p => $"\"{p}\"")));
    }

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
            FileUndoService.Clear();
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

        var result = await PasteWorkflow.PasteFilesAsync(files, dest, isCut, clipboardSequence);
        if (!result.IsSuccess)
        {
            await AfterPathMutationAsync(vm);

            if (!result.IsCancelled)
            {
                ReportPathError(vm, "Text.Command.Paste", "Text.Op.PasteFailed", result.NativeErrorCode);
            }

            return;
        }

        await AfterPathMutationAsync(vm);
    }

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

        var plan = RenameWorkflow.PlanRename(path, newName, oldName);
        if (plan.Folder is null)
        {
            return;
        }

        if (plan.Status == RenamePlanStatus.InvalidChars)
        {
            ReportPathFailure(vm, "Text.Command.Rename", "Text.Rename.InvalidChars");
            return;
        }

        var newPath = plan.NewPath;
        var target = await RenameWorkflow.CheckTargetAsync(path, plan);
        if (target.Status == RenameTargetStatus.Denied)
        {
            ReportPathError(vm, "Text.Command.Rename", "Text.Op.RenameFailed", target.NativeErrorCode);
            return;
        }

        if (target.Status == RenameTargetStatus.AlreadyExists)
        {
            ReportPathFailure(vm, "Text.Command.Rename", "Text.Rename.AlreadyExists", plan.Name);
            return;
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
