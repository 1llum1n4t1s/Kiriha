namespace Kiriha.Services;

internal static class PasteWorkflow
{
    public static async Task<FileOperationResult> PasteFilesAsync(
        IReadOnlyList<string> files, string destination, bool isCut, uint clipboardSequence)
    {
        var sameDir = !isCut && files.Any(f => WindowsPathIdentity.Instance.Equals(
            Path.GetDirectoryName(f), destination));

        var completed = new List<FileOperationTransfer>();
        var started = FileUndoService.MarkStart();
        var result = await Task.Run(() => FileOperationService.CopyOrMove(
            files,
            destination,
            move: isCut,
            renameOnCollision: sameDir,
            completed: completed));
        FileUndoService.RecordCompletedTransfers(completed, isCut, started);
        if (result.IsSuccess && isCut) ClipboardFileService.ClearIfUnchanged(clipboardSequence);
        return result;
    }
}
