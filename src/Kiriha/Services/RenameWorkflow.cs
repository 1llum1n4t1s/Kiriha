namespace Kiriha.Services;

/// <summary>改名の実行結果の区分。</summary>
internal enum RenameStatus
{
    Renamed,
    Failed,
    Cancelled,
    /// <summary>大文字・小文字の変更の 2 段目が失敗し、元の名前へ戻した。</summary>
    RevertedToOriginal,
    /// <summary>元の名前へも戻せず、一時名のまま残った。</summary>
    StuckAsTemporary,
}

/// <param name="ActualPath">成功時の実際の改名先。</param>
/// <param name="TemporaryName">一時名のまま残ったときのその名前。</param>
internal sealed record RenameOutcome(
    RenameStatus Status, int NativeErrorCode = 0, string ActualPath = "", string TemporaryName = "");

/// <summary>ファイル・フォルダーの改名の実行部分。入力の検査と存在確認、状態表示は呼び出し側が行う。</summary>
internal static class RenameWorkflow
{
    /// <summary>
    /// 入力された名前を、Windows が実際に付ける名前（前後の空白と、末尾の点を除いたもの）にする。変えなくてよければ null。
    /// 末尾の点を残したまま既存の項目を探すと、自分自身を同名の別の項目と取り違える。
    /// </summary>
    public static string? NormalizeNewName(string input, string currentName)
    {
        var name = input.Trim();
        if (input == currentName || name == currentName) return null;
        name = name.TrimEnd('.', ' ');
        return name.Length == 0 || name == currentName ? null : name;
    }

    /// <summary>大文字・小文字だけの変更か。同じ実体を指すため、移動先の存在確認はできない。</summary>
    public static bool IsCaseOnly(string path, string newPath)
        => string.Equals(path, newPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>改名し、成功したら Ctrl+Z の履歴へ 1 件積む。</summary>
    public static async Task<RenameOutcome> RenameAsync(string path, string newPath)
    {
        if (!IsCaseOnly(path, newPath))
        {
            var completed = new List<FileOperationTransfer>();
            var result = await Task.Run(() => FileOperationService.Rename(path, newPath, completed));
            if (!result.IsSuccess)
            {
                return Failure(result.IsCancelled, result.NativeErrorCode);
            }

            FileUndoService.RecordMoved(completed);
            return new(RenameStatus.Renamed, ActualPath: completed.FirstOrDefault()?.DestinationPath ?? newPath);
        }

        var temporary = Path.Combine(Path.GetDirectoryName(newPath)!, $".kiriha-rename-{Guid.NewGuid():N}");
        var first = await Task.Run(() => FileOperationService.Rename(path, temporary));
        if (!first.IsSuccess)
        {
            return Failure(first.IsCancelled, first.NativeErrorCode);
        }

        var renamed = new List<FileOperationTransfer>();
        var second = await Task.Run(() => FileOperationService.Rename(temporary, newPath, renamed));
        if (!second.IsSuccess)
        {
            var rollback = await Task.Run(() => FileOperationService.Rename(temporary, path));
            return rollback.IsSuccess
                ? new(RenameStatus.RevertedToOriginal)
                : new(RenameStatus.StuckAsTemporary, rollback.NativeErrorCode, TemporaryName: Path.GetFileName(temporary));
        }

        var actual = renamed.FirstOrDefault()?.DestinationPath;
        if (actual is not null)
        {
            FileUndoService.RecordMoved([new FileOperationTransfer(path, actual)]);
        }

        return new(RenameStatus.Renamed, ActualPath: actual ?? newPath);
    }

    private static RenameOutcome Failure(bool cancelled, int nativeErrorCode)
        => new(cancelled ? RenameStatus.Cancelled : RenameStatus.Failed, nativeErrorCode);
}
