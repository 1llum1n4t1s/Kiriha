using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Kiriha.Services;

/// <summary>ごみ箱へ入った項目 1 件。<see cref="RecycledParsingName"/> は「ごみ箱名前空間での」解析名で、
/// 実ファイルパス（$R…）ではない。復元はごみ箱の項目のまま移動する必要があるため、こちらを持つ。</summary>
internal sealed record RecycledItem(string OriginalPath, string RecycledParsingName);

/// <summary>IFileOperation が実際に完了させた移動・コピー・名前変更 1 件。
/// <see cref="DestinationPath"/> は名前衝突の自動改名を含む実際の出力先であるため、
/// 元に戻す / やり直す履歴は要求時の推測パスではなくこちらを正本にする。</summary>
internal sealed record FileOperationTransfer(string SourcePath, string DestinationPath);

/// <summary>
/// IFileOperation の項目別完了通知を記録するシンク。成功した実パスは操作履歴に、失敗した HRESULT は
/// 呼び出し側のエラー判定に渡す。PerformOperations の全体 HRESULT だけでは、FOF_NOERRORUI 中の
/// 個別失敗を成功と取り違え得るため、必ず Post* の結果も正本にする。
/// </summary>
[GeneratedComClass]
internal sealed partial class FileOperationTrackingSink : IFileOperationProgressSink
{
    private const int SigdnFilesysPath = unchecked((int)0x80058000);
    private const int SigdnDesktopAbsoluteParsing = unchecked((int)0x80028000);

    public List<RecycledItem> Recycled { get; } = [];

    public List<FileOperationTransfer> Copied { get; } = [];

    public List<FileOperationTransfer> Moved { get; } = [];

    public List<FileOperationTransfer> Renamed { get; } = [];

    private readonly Lock _failureGate = new();
    private readonly Dictionary<string, int> _itemFailures = new(WindowsPathIdentity.Instance);
    private int? _finishFailureHResult;

    /// <summary>項目別の失敗が発生した元パス。全体完了通知だけの失敗では空。</summary>
    public string? FirstFailurePath
    {
        get
        {
            lock (_failureGate)
            {
                var path = _itemFailures.Keys.FirstOrDefault();
                return string.IsNullOrEmpty(path) ? null : path;
            }
        }
    }

    /// <summary>まだ成功が確認できていない項目の失敗、または全体完了の失敗 HRESULT。</summary>
    public int? FirstFailureHResult
    {
        get
        {
            lock (_failureGate)
            {
                return _itemFailures.Count > 0 ? _itemFailures.First().Value : _finishFailureHResult;
            }
        }
    }

    public int PostDeleteItem(uint flags, IShellItem item, int deleteResult, IShellItem? newlyCreated)
    {
        RememberItemResult(deleteResult, item, newlyCreated);

        // newlyCreated はごみ箱へ入った後の姿。完全削除ではここが null になる。
        if (deleteResult >= 0
            && newlyCreated is not null
            && GetName(item, SigdnFilesysPath) is { Length: > 0 } original
            && GetName(newlyCreated, SigdnDesktopAbsoluteParsing) is { Length: > 0 } recycled)
        {
            Recycled.Add(new RecycledItem(original, recycled));
        }

        return 0;
    }

    public int PostRenameItem(uint flags, IShellItem item, string newName, int renameResult, IShellItem? newlyCreated)
    {
        RecordTransfer(Renamed, item, renameResult, newlyCreated);
        return 0;
    }

    public int PostMoveItem(uint flags, IShellItem item, IShellItem destinationFolder, string? newName, int moveResult, IShellItem? newlyCreated)
    {
        RecordTransfer(Moved, item, moveResult, newlyCreated);
        return 0;
    }

    public int PostCopyItem(uint flags, IShellItem item, IShellItem destinationFolder, string? newName, int copyResult, IShellItem? newlyCreated)
    {
        RecordTransfer(Copied, item, copyResult, newlyCreated);
        return 0;
    }

    private void RecordTransfer(List<FileOperationTransfer> target, IShellItem item, int result, IShellItem? newlyCreated)
    {
        RememberItemResult(result, item, newlyCreated);
        // ごみ箱からの復元では通常のファイルシステムパスが $R 実体を指し得るため、
        // 履歴照合に使う DesktopAbsoluteParsing 名を優先する。通常の項目では同じ実パスになる。
        var source = GetName(item, SigdnDesktopAbsoluteParsing);
        if (source.Length == 0)
        {
            source = GetName(item, SigdnFilesysPath);
        }

        if (result < 0
            || newlyCreated is null
            || source.Length == 0
            || GetName(newlyCreated, SigdnFilesysPath) is not { Length: > 0 } destination)
        {
            return;
        }

        target.Add(new FileOperationTransfer(source, destination));
    }

    private void RememberItemResult(int result, IShellItem item, IShellItem? newlyCreated)
    {
        var path = GetName(item, SigdnDesktopAbsoluteParsing);
        lock (_failureGate)
        {
            if (result < 0)
            {
                if (path.Length == 0)
                {
                    // 元項目を特定できない通知は、別項目の失敗で上書きしない。
                    _itemFailures.TryAdd(path, result);
                }
                else
                {
                    _itemFailures[path] = result;
                }
            }
            else if (path.Length > 0 && (result == 0 || newlyCreated is not null))
            {
                // 昇格前の REQUIRES_ELEVATION に続き、同じ項目の成功が通知される。
                // フォルダーをごみ箱へ移した成功は S_OK ではなく 0x00270008 の場合もある。
                // 戻り先の実項目が無い pending / skip 通知だけでは失敗を解消しない。
                _itemFailures.Remove(path);
            }
        }
    }

    private static string GetName(IShellItem? item, int kind)
    {
        if (item is null || item.GetDisplayName(kind, out var pointer) < 0 || pointer == 0)
        {
            return "";
        }

        try
        {
            return Marshal.PtrToStringUni(pointer) ?? "";
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    // ここから下は使わないが、vtable の並びを保つために実装は省略できない。
    public int StartOperations() => 0;

    public int FinishOperations(int result)
    {
        lock (_failureGate)
        {
            _finishFailureHResult = result < 0 ? result : null;
        }
        return 0;
    }

    public int PreRenameItem(uint flags, IShellItem item, string newName) => 0;

    public int PreMoveItem(uint flags, IShellItem item, IShellItem destinationFolder, string? newName) => 0;

    public int PreCopyItem(uint flags, IShellItem item, IShellItem destinationFolder, string? newName) => 0;

    public int PreDeleteItem(uint flags, IShellItem item) => 0;

    public int PreNewItem(uint flags, IShellItem destinationFolder, string? newName) => 0;

    public int PostNewItem(uint flags, IShellItem destinationFolder, string? newName, string? templateName, uint fileAttributes, int newResult, IShellItem? newItem) => 0;

    public int UpdateProgress(uint workTotal, uint workSoFar) => 0;

    public int ResetTimer() => 0;

    public int PauseTimer() => 0;

    public int ResumeTimer() => 0;
}

/// <summary>IFileOperation の進捗通知。メソッドは vtable 順に並べる必要があるため、
/// 使わないものも省略せず宣言する。</summary>
[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
internal partial interface IFileOperationProgressSink
{
    [PreserveSig]
    int StartOperations();

    [PreserveSig]
    int FinishOperations(int result);

    [PreserveSig]
    int PreRenameItem(uint flags, IShellItem item, string newName);

    [PreserveSig]
    int PostRenameItem(uint flags, IShellItem item, string newName, int renameResult, IShellItem? newlyCreated);

    [PreserveSig]
    int PreMoveItem(uint flags, IShellItem item, IShellItem destinationFolder, string? newName);

    [PreserveSig]
    int PostMoveItem(uint flags, IShellItem item, IShellItem destinationFolder, string? newName, int moveResult, IShellItem? newlyCreated);

    [PreserveSig]
    int PreCopyItem(uint flags, IShellItem item, IShellItem destinationFolder, string? newName);

    [PreserveSig]
    int PostCopyItem(uint flags, IShellItem item, IShellItem destinationFolder, string? newName, int copyResult, IShellItem? newlyCreated);

    [PreserveSig]
    int PreDeleteItem(uint flags, IShellItem item);

    [PreserveSig]
    int PostDeleteItem(uint flags, IShellItem item, int deleteResult, IShellItem? newlyCreated);

    [PreserveSig]
    int PreNewItem(uint flags, IShellItem destinationFolder, string? newName);

    [PreserveSig]
    int PostNewItem(uint flags, IShellItem destinationFolder, string? newName, string? templateName, uint fileAttributes, int newResult, IShellItem? newItem);

    [PreserveSig]
    int UpdateProgress(uint workTotal, uint workSoFar);

    [PreserveSig]
    int ResetTimer();

    [PreserveSig]
    int PauseTimer();

    [PreserveSig]
    int ResumeTimer();
}
