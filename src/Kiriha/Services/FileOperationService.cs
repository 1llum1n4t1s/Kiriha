using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Kiriha.Services;

internal enum FileOperationOutcome
{
    Success,
    Cancelled,
    Failed,
}

/// <summary>ファイル操作の結果。<paramref name="FailedPath"/> は項目別の失敗が起きた実パス
/// （フォルダーを削除したときは配下の使用中ファイル）。ロック元プロセスの検出に使う。
/// <paramref name="ShellShowedErrorUi"/> は、利用者がすでに理由を見たため失敗ダイアログを重ねない印
/// （Shell が標準のエラー UI を出した場合）。
/// <paramref name="FailureDetail"/> は、完全削除で消せなかった項目の「パス（エラー）」の一覧（表示済みの文字列）。
/// <paramref name="ItemFailurePaths"/> は、IFileOperation が項目別に報告した失敗の元パスの全件（項目名を取れなかった失敗は空文字）。
/// 項目別の失敗が無い失敗では空、IFileOperation を経由しない結果では null。</summary>
internal readonly record struct FileOperationResult(
    FileOperationOutcome Outcome,
    int NativeErrorCode,
    string? FailedPath = null,
    bool ShellShowedErrorUi = false,
    string? FailureDetail = null,
    IReadOnlyList<string>? ItemFailurePaths = null)
{
    public bool IsSuccess => Outcome == FileOperationOutcome.Success;
    public bool IsCancelled => Outcome == FileOperationOutcome.Cancelled;
}

/// <summary>
/// IFileOperation（Explorer 本体と同じ COM API）によるファイル操作。ごみ箱への削除・進捗ダイアログ・
/// 名前競合ダイアログなど Windows 標準（エクスプローラー同等）の UI/挙動になる。
/// COM インスタンスごとに独立しているため、コピー中に別のコピーを始めるなど複数操作を並行実行できる。
/// </summary>
internal static partial class FileOperationService
{
    private static nint _ownerWindow;
    private static long _operationSequence;

    public static void SetOwnerWindow(nint owner)
        => Interlocked.Exchange(ref _ownerWindow, owner);

    /// <summary>開始したファイル操作の通し番号。ステータスバーの操作エラーが「その後に別の操作が始まっていない
    /// 最新の結果」かを判定するために使う（新しい操作の成功が監視の差分だけで反映される経路でも、
    /// 古いエラー表示を残さない）。</summary>
    internal static long OperationSequence => Interlocked.Read(ref _operationSequence);
    private const uint FofAllowUndo = 0x0040;
    private const uint FofRenameOnCollision = 0x0008;
    /// <summary>削除を「ごみ箱へ」にする（FOFX_RECYCLEONDELETE）。FOF_ALLOWUNDO と併せて指定する。</summary>
    private const uint FofxRecycleOnDelete = 0x00080000;
    /// <summary>エラー発生時にシェル標準の「使用中のファイル」再試行ダイアログを出さず、即座に HRESULT を返す
    /// （FOFX_EARLYFAILURE）。これを指定しないと共有違反時にシェルが独自ダイアログでブロックしてしまい、
    /// PerformOperations はユーザーがそこでキャンセルするまで ERROR_SHARING_VIOLATION を返せない
    /// ―― つまり呼び出し側（ロック中プロセスを検出して終了確認する処理）に制御が渡らない。
    /// 実測で確認済み: FOFX_EARLYFAILURE 単体では「使用中のファイル」ダイアログは抑制されない。
    /// FOF_NOERRORUI と併用して初めてダイアログなしで即座に HRESULT が返る
    /// （FOF_NOERRORUI 単体だとエラーは「無視して続行」扱いになってしまうため、両方が必要）。</summary>
    private const uint FofxEarlyFailure = 0x00100000;
    /// <summary>エラー時にシェルのエラー UI（使用中ダイアログ等）を出さない（FOF_NOERRORUI）。</summary>
    private const uint FofNoErrorUi = 0x0400;
    /// <summary>エラー UI を抑止していても、必要な管理者権限の確認は Windows に表示させる。</summary>
    private const uint FofxShowElevationPrompt = 0x00040000;

    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IidIFileOperation = new("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8");
    private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    /// <summary>ユーザーが進捗ダイアログでキャンセルしたときに PerformOperations が返す HRESULT。</summary>
    private const int CoprocErrorCancelled = unchecked((int)0x80270000);
    /// <summary>HRESULT_FROM_WIN32(ERROR_CANCELLED)。権限の確認を断ったときなどに返る。</summary>
    private const int Win32ErrorCancelled = unchecked((int)0x800704C7);
    private const int CopyEngineSharingViolationSource = unchecked((int)0x80270027);
    private const int CopyEngineSharingViolationDestination = unchecked((int)0x80270028);

    /// <summary>コピーまたは移動。競合時はエクスプローラー標準のダイアログが出る。</summary>
    public static FileOperationResult CopyOrMove(
        IReadOnlyList<string> sources,
        string destDir,
        bool move,
        bool renameOnCollision = false,
        List<FileOperationTransfer>? completed = null)
    {
        // 認証が拒否される宛先へ項目ごとの存在確認を続けると、アカウントがロックされ得るため、最初の 1 回で止める。
        try
        {
            _ = NetworkAuthenticationError.DirectoryExists(destDir);
        }
        catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is { } code)
        {
            Interlocked.Increment(ref _operationSequence);
            Logger.Log($"宛先への認証が拒否されたため、ファイル操作を始めませんでした: code={code}, to={destDir}", LogLevel.Warning);
            return new FileOperationResult(FileOperationOutcome.Failed, code);
        }

        // 同名の項目は移動前に 1 件ずつ調べるので、その前に移動元の共有の認証を確かめる。
        if (CheckShareAuthentication(sources) is { } denied)
        {
            return denied;
        }

        var sink = new FileOperationTrackingSink();
        // 同じ名前のフォルダーは 1 つの宛先へ混ざる。移動後は調べられないので先に控える。
        List<string> sameNameFolders = move
            ? [.. sources.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .SelectMany(group => group)
                .Where(Directory.Exists)]
            : [];
        var sourceSet = sources.ToHashSet(WindowsPathIdentity.Instance);
        // 既存項目を上書き・結合した場合に履歴の Undo がその項目を消してしまわないよう、
        // 操作前から存在した出力先は履歴化しない。自動改名された出力先は別パスなので残せる。
        var existingDestinations = sources
            .Select(source => Path.Combine(destDir, Path.GetFileName(source)))
            .Where(path => File.Exists(path) || Directory.Exists(path))
            .ToHashSet(WindowsPathIdentity.Instance);

        var skipped = new List<string>();
        var result = Execute(
            FofAllowUndo | (renameOnCollision ? FofRenameOnCollision : 0),
            move ? "移動" : "コピー",
            (operation, destination) =>
            {
                foreach (var source in sources)
                {
                    if (ResolveOrSkip(source, CreateShellItem, skipped) is not { } item)
                    {
                        continue;
                    }

                    var hr = move
                        ? operation.MoveItem(item, destination!, null, 0)
                        : operation.CopyItem(item, destination!, null, 0);
                    if (hr < 0)
                    {
                        return hr;
                    }
                }

                return QueueResult(skipped, sources.Count);
            },
            destDir,
            sink,
            sources.Count,
            sources.FirstOrDefault());
        result = ReportSkipped(result, skipped, sources.Count);

        if (completed is not null)
        {
            var transfers = move ? sink.Moved : sink.Copied;
            List<FileOperationTransfer> created = [.. transfers.Where(transfer =>
                sourceSet.Contains(transfer.SourcePath)
                && !existingDestinations.Contains(transfer.DestinationPath))];
            completed.AddRange(move
                ? MarkCollidedMoves(created, [.. sameNameFolders.Except(skipped)], destDir, Directory.Exists)
                : created);
        }

        return result;
    }

    /// <summary>
    /// 同じ宛先へ重なった移動のうち、元に戻せないものに <see cref="FileOperationTransfer.Undoable"/> = false を付ける。
    /// 置き換えたファイルは最後の 1 件だけが中身の持ち主で、混ざったフォルダーはどれも元の中身へ分けられない。
    /// 途中で失敗すると完了通知が 1 件しか来ないので、同名フォルダーが複数ある宛先は件数によらず外す。
    /// 件数は呼び出し側が完了の判定に使うため、取り除かない。
    /// </summary>
    internal static List<FileOperationTransfer> MarkCollidedMoves(
        IReadOnlyList<FileOperationTransfer> completed,
        IReadOnlyList<string> sourceFolders,
        string destDir,
        Func<string, bool> isDirectory)
    {
        var mergedFolders = sourceFolders
            .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => Path.Combine(destDir, group.Key!))
            .ToHashSet(WindowsPathIdentity.Instance);
        var last = new Dictionary<string, int>(WindowsPathIdentity.Instance);
        var counts = new Dictionary<string, int>(WindowsPathIdentity.Instance);
        for (var i = 0; i < completed.Count; i++)
        {
            var destination = completed[i].DestinationPath;
            last[destination] = i;
            counts[destination] = counts.GetValueOrDefault(destination) + 1;
        }

        return [.. completed.Select((transfer, i) =>
        {
            var destination = transfer.DestinationPath;
            var collided = mergedFolders.Contains(destination)
                || (counts[destination] > 1 && (i != last[destination] || isDirectory(destination)));
            return collided ? transfer with { Undoable = false } : transfer;
        })];
    }

    /// <summary>
    /// 対象の共有ごとに 1 回だけ認証を確かめ、拒否ならその失敗を返す。項目の数だけ試すとアカウントがロックされ得るため、
    /// 削除と履歴は Shell や存在確認へ渡す前にここを通す。ローカルのパスには触れない。
    /// </summary>
    internal static FileOperationResult? CheckShareAuthentication(IEnumerable<string> paths)
    {
        var roots = new HashSet<string>(WindowsPathIdentity.Instance);
        foreach (var path in paths)
        {
            if (NetworkAuthenticationError.GetAccessRoot(path) is not { } root || !roots.Add(root))
            {
                continue;
            }

            try
            {
                NetworkAuthenticationError.ThrowIfAccessDenied(path, automatic: false);
            }
            catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is { } code)
            {
                Interlocked.Increment(ref _operationSequence);
                Logger.Log($"共有への認証が拒否されたため、ファイル操作を始めませんでした: code={code}, path={path}", LogLevel.Warning);
                return new FileOperationResult(FileOperationOutcome.Failed, code, path);
            }
        }

        return null;
    }

    /// <summary>解析名の指す項目が無いと Shell が答えるか。</summary>
    internal static bool IsShellItemMissing(string parsingName)
    {
        var hr = ComApartment.SHCreateItemFromParsingName(parsingName, 0, IidIShellItem, out var pointer);
        if (pointer != 0)
        {
            Marshal.Release(pointer);
        }

        return hr is unchecked((int)0x80070002) or unchecked((int)0x80070003);
    }

    /// <summary>ごみ箱へ削除（Explorer 同様 Undo 可能）。permanent = true で完全削除（システム確認あり）。
    /// <paramref name="recycled"/> を渡すと、ごみ箱へ入った項目（Ctrl+Z の復元元）を受け取れる。
    /// <paramref name="showErrorUi"/> = true は、黙って試した 1 回目が使用中以外の理由で止まった後の
    /// 続行用。エクスプローラーと同じくシェル標準のエラー / 権限確認ダイアログを出し、
    /// 最初の失敗で全体を打ち切らない（<see cref="GetInteractiveDeleteOperationFlags"/> 参照）。</summary>
    public static FileOperationResult DeleteToRecycleBin(
        IReadOnlyList<string> sources,
        bool permanent = false,
        List<RecycledItem>? recycled = null,
        bool showErrorUi = false)
        => Delete(
            sources,
            showErrorUi ? GetInteractiveDeleteOperationFlags(permanent) : GetDeleteOperationFlags(permanent),
            showErrorUi ? "削除（標準UIで続行）" : "削除",
            recycled);

    /// <summary><see cref="DeleteToRecycleBin"/> の本体。テストはシェルの確認を出さないフラグを足して呼ぶ。</summary>
    internal static FileOperationResult Delete(
        IReadOnlyList<string> sources,
        uint flags,
        string operationName,
        List<RecycledItem>? recycled)
    {
        // 完全削除でも項目別の失敗 HRESULT が必要。これを拾わないと FOF_NOERRORUI 下の
        // 共有違反を成功扱いにして、ロック元プロセスを閉じる確認へ到達できない。
        var sink = new FileOperationTrackingSink();
        var skipped = new List<string>();
        var result = Execute(
            flags,
            operationName,
            (operation, _) =>
            {
                foreach (var source in sources)
                {
                    if (ResolveOrSkip(source, ResolvePhysicalShellItem, skipped) is not { } item)
                    {
                        continue;
                    }

                    (t_shellItems ??= []).Add(item);
                    // 失敗時の診断用に、キューへ積む STA スレッド上で Shell 情報を控える（失敗しても削除は続ける）。
                    FileOperationDiagnostics.Track(source, item);
                    var hr = operation.DeleteItem(item, 0);
                    if (hr < 0)
                    {
                        return hr;
                    }
                }

                return QueueResult(skipped, sources.Count);
            },
            destination: null,
            sink,
            sources.Count,
            sources.FirstOrDefault());
        result = ReportSkipped(result, skipped, sources.Count);

        // 成否に関わらず回収する。FOFX_EARLYFAILURE は「最初の失敗で中断」なので、
        // 複数選択のうち先に処理された項目は既にごみ箱へ入っている。成功時だけ受け取っていたときは、
        // その部分成功が呼び出し側へ渡らず Ctrl+Z で戻せなかった（＝ごみ箱から手で戻すしかなかった）。
        // シンクは deleteResult >= 0 かつごみ箱側の項目が取れたものだけを積むので、
        // 失敗した項目が混ざることはない（FileOperationTrackingSink.PostDeleteItem 参照）。
        if (recycled is not null)
        {
            recycled.AddRange(sink.Recycled);
        }

        return result;
    }

    /// <summary>ごみ箱の項目を元の場所へ戻す（Ctrl+Z の実体）。
    /// ごみ箱名前空間の項目のまま移動するため、エクスプローラーで「元に戻す」を選んだときと同じく
    /// $I 側の記録も片付く（$R ファイルを実パスとして move すると、その記録が孤立して残る）。</summary>
    public static FileOperationResult RestoreFromRecycleBin(
        IReadOnlyList<RecycledItem> items,
        List<FileOperationTransfer>? restored = null)
    {
        var sink = new FileOperationTrackingSink();
        var skipped = new List<string>();
        var result = Execute(
            FofAllowUndo,
            "元に戻す",
            (operation, _) =>
            {
                foreach (var item in items)
                {
                    if (Path.GetDirectoryName(item.OriginalPath) is not { Length: > 0 } destinationDir)
                    {
                        continue;
                    }

                    // 復元先を指せない項目だけを残し、ほかの項目は戻す。
                    if (ResolveOrSkip(destinationDir, CreateShellItem, skipped) is not { } destination)
                    {
                        continue;
                    }

                    var hr = operation.MoveItem(
                        CreateShellItem(item.RecycledParsingName),
                        destination,
                        Path.GetFileName(item.OriginalPath),
                        0);
                    if (hr < 0)
                    {
                        return hr;
                    }
                }

                return QueueResult(skipped, items.Count);
            },
            destination: null,
            sink,
            items.Count,
            items.Count > 0 ? items[0].OriginalPath : null);
        result = ReportSkipped(result, skipped, items.Count);

        restored?.AddRange(sink.Moved);
        return result;
    }

    /// <summary>ごみ箱を空にする（システム確認ダイアログあり）。</summary>
    public static void EmptyRecycleBin(nint hwnd)
    {
        // 確認の取消や、すでに空の場合も失敗の HRESULT が返るため、成否を決めつけず値だけを残す。
        var hr = SHEmptyRecycleBinW(hwnd, 0, 0);
        Logger.Log($"ごみ箱を空にする操作が終わりました: hr=0x{hr:X8}");
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHEmptyRecycleBinW(nint hwnd, nint pszRootPath, uint flags);

    /// <summary>名前の変更。</summary>
    public static FileOperationResult Rename(
        string source,
        string newPath,
        List<FileOperationTransfer>? renamed = null)
    {
        var sink = new FileOperationTrackingSink();
        var result = Execute(
            FofAllowUndo,
            "名前の変更",
            (operation, _) => operation.RenameItem(CreateShellItem(source), Path.GetFileName(newPath), 0),
            destination: null,
            sink,
            itemCount: 1,
            $"{source} -> {Path.GetFileName(newPath)}");

        renamed?.AddRange(sink.Renamed);
        return result;
    }

    // 使用中エラーは独自の再試行へ返すが、Program Files 配下などの削除で必要な
    // 権限昇格まで抑止しない。通常削除と完全削除の両方で同じ確認経路を使う。
    internal static uint GetDeleteOperationFlags(bool permanent)
        => (permanent ? 0 : FofAllowUndo | FofxRecycleOnDelete)
            | FofxEarlyFailure | FofNoErrorUi | FofxShowElevationPrompt;

    /// <summary>
    /// 1 回目（<see cref="GetDeleteOperationFlags"/>）が使用中以外の理由で止まった後、残りを続ける削除のフラグ。
    ///
    /// 1 回目は共有違反を独自のロック解除フローへ返すため FOFX_EARLYFAILURE | FOF_NOERRORUI で黙って試すが、
    /// その組み合わせでは「管理者の権限が必要」「パスが見つからない」等でも何も表示せず最初の 1 件で全体が止まり、
    /// 利用者には削除が突然終わったようにしか見えなかった。続行時はこの 2 つを外し、エクスプローラーと同じ
    /// 「スキップ / 再試行 / 続行（権限昇格）」のシェル標準ダイアログに判断を委ねる。
    /// 削除確認（FOF_NOCONFIRMATION）は省略しない。確認が 2 回目にもう一度出得るが、
    /// 省略すると「ごみ箱に入らないため完全に削除します」等の重要な確認まで自動で承諾されてしまうため。
    /// </summary>
    internal static uint GetInteractiveDeleteOperationFlags(bool permanent)
        => (permanent ? 0 : FofAllowUndo | FofxRecycleOnDelete) | FofxShowElevationPrompt;

    /// <summary>
    /// 黙って試した削除の失敗を、シェル標準 UI 付きの続行へ回すべきか。
    /// 共有違反も含める: ロック中プロセスを閉じる独自フローを先に通した後もまだ失敗している場合
    /// （終了を提案できるロック元が見つからない・終了後も解放されない）は、エクスプローラーと同じ
    /// 「使用中」ダイアログを出さないと、利用者には何も起きなかったようにしか見えない。
    /// 独自の確認で利用者が拒否した場合は取消（Cancelled）になっているので、ダイアログを重ねない。
    /// </summary>
    internal static bool ShouldContinueDeleteWithShellUi(FileOperationResult result)
        => result.Outcome == FileOperationOutcome.Failed;

    /// <summary>履歴の元に戻す / やり直し用に、各項目を指定した正確なパスへ移動または改名する。</summary>
    public static FileOperationResult MoveToPaths(
        IReadOnlyList<FileOperationTransfer> transfers,
        List<FileOperationTransfer>? completed = null)
    {
        var sink = new FileOperationTrackingSink();
        var skipped = new List<string>();
        var result = Execute(
            FofAllowUndo,
            "履歴移動",
            (operation, _) =>
            {
                foreach (var transfer in transfers)
                {
                    var destinationDirectory = Path.GetDirectoryName(transfer.DestinationPath);
                    if (destinationDirectory is not { Length: > 0 })
                    {
                        return unchecked((int)0x80070057); // E_INVALIDARG
                    }

                    // 改名の新しい名前は Shell 項目を作らないので、ここで確かめる。
                    ThrowIfPathWouldChange(transfer.DestinationPath);
                    var sameParent = WindowsPathIdentity.Instance.Equals(
                        Path.GetDirectoryName(transfer.SourcePath), destinationDirectory);
                    var name = Path.GetFileName(transfer.DestinationPath);
                    if (ResolveOrSkip(transfer.SourcePath, CreateShellItem, skipped) is not { } source)
                    {
                        continue;
                    }

                    int hr;
                    if (sameParent)
                    {
                        // 改名は親を指す必要が無い。末尾が空白の親は、中の項目を指せても親そのものは指せない。
                        hr = operation.RenameItem(source, name, 0);
                    }
                    else if (ResolveOrSkip(destinationDirectory, CreateShellItem, skipped) is { } destination)
                    {
                        hr = operation.MoveItem(source, destination, name, 0);
                    }
                    else
                    {
                        continue;
                    }

                    if (hr < 0)
                    {
                        return hr;
                    }
                }

                return QueueResult(skipped, transfers.Count);
            },
            destination: null,
            sink,
            transfers.Count,
            transfers.Count > 0 ? $"{transfers[0].SourcePath} -> {transfers[0].DestinationPath}" : null);
        result = ReportSkipped(result, skipped, transfers.Count);

        if (completed is not null)
        {
            completed.AddRange(sink.Moved);
            completed.AddRange(sink.Renamed);
        }

        return result;
    }

    /// <summary>エクスプローラーの「プロパティ」ダイアログを表示する。</summary>
    public static void ShowProperties(string path)
    {
        var info = new ShellExecuteInfo
        {
            Size = (uint)Marshal.SizeOf<ShellExecuteInfo>(),
            Mask = 0x0000000C, // SEE_MASK_INVOKEIDLIST（shellapi.h の 0x0C。SEE_MASK_IDLIST 0x04 を含む。プロセスハンドルは受け取らない）
            Verb = Marshal.StringToHGlobalUni("properties"),
            File = Marshal.StringToHGlobalUni(path),
            Show = 1,
        };
        try
        {
            ShellExecuteExW(ref info);
        }
        finally
        {
            Marshal.FreeHGlobal(info.Verb);
            Marshal.FreeHGlobal(info.File);
        }
    }

    /// <summary>Win32 または Shell Copy Engine が返す共有違反か。</summary>
    internal static bool IsSharingViolation(int code)
        => code is 32 or 33
            || code is CopyEngineSharingViolationSource or CopyEngineSharingViolationDestination;

    /// <summary>
    /// ファイル操作の主要なエラーコードを利用者向けの日本語説明へ変換する。
    /// 未知のコードは空文字を返し、呼び出し元は生コード表示のままにする。
    ///
    /// 旧 SHFileOperationW 時代のコピーエンジン固有コード（DE_SAMEFILE=0x71 / DE_INVALIDFILES=0x7C）は
    /// Win32 エラーと数値衝突するため扱わない。Shell Copy Engine 固有値の共有違反とアクセス拒否は、
    /// 対応する Win32 エラーと同じ説明を返す。
    /// </summary>
    public static string DescribeError(int code)
    {
        if (IsSharingViolation(code))
        {
            return LocalizationService.Text("Text.Error.SharingViolation");
        }

        return code switch
        {
            740 or unchecked((int)0x80270002)
                => LocalizationService.Text("Text.Error.ElevationRequired"),     // Win32 / Copy Engine の昇格要求
            1 or unchecked((int)0x80070001)
                => LocalizationService.Text("Text.Error.InvalidFunction"),      // ERROR_INVALID_FUNCTION / HRESULT_FROM_WIN32(1)
            2 or 3 => LocalizationService.Text("Text.Error.PathNotFound"),      // ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND
            5 or unchecked((int)0x80270021) or unchecked((int)0x80270022)
                => LocalizationService.Text("Text.Error.AccessDenied"),         // Win32 / Copy Engine のアクセス拒否
            19 => LocalizationService.Text("Text.Error.WriteProtected"),        // ERROR_WRITE_PROTECT
            80 => LocalizationService.Text("Text.Error.FileExists"),            // ERROR_FILE_EXISTS
            112 => LocalizationService.Text("Text.Error.DiskFull"),             // ERROR_DISK_FULL
            123 => LocalizationService.Text("Text.Error.InvalidName"),          // ERROR_INVALID_NAME
            206 => LocalizationService.Text("Text.Error.PathTooLong"),          // ERROR_FILENAME_EXCED_RANGE
            _ => string.Empty,
        };
    }

    /// <summary>1 回のファイル操作を専用の STA スレッド上で実行する。
    /// IFileOperation はインスタンスごとに独立しているため、この呼び出し同士は並行して走ってよい
    /// （コピー中に別のコピーを始められる）。STA なのは進捗ダイアログがメッセージポンプを必要とするため。</summary>
    private static FileOperationResult Execute(
        uint flags,
        string operationName,
        Func<IFileOperation, IShellItem?, int> queue,
        string? destination,
        IFileOperationProgressSink? sink,
        int itemCount,
        string? firstItem)
    {
        Interlocked.Increment(ref _operationSequence);
        var timer = Stopwatch.StartNew();
        var result = new FileOperationResult(FileOperationOutcome.Failed, 0);
        Exception? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                result = ExecuteCore(
                    flags,
                    operationName,
                    queue,
                    destination,
                    sink,
                    Interlocked.CompareExchange(ref _ownerWindow, 0, 0));
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
            Name = $"Kiriha-FileOperation-{operationName}",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error is not null)
        {
            Logger.LogException($"ファイル操作を実行できませんでした: {operationName}", error);
            return new FileOperationResult(FileOperationOutcome.Failed, ToErrorCode(Marshal.GetHRForException(error)));
        }

        // 失敗の詳細は ExecuteCore が WARN で残す。ここでは成否を問わず、いつ何をしたかを 1 操作 1 行で残す。
        // 所要時間には、シェルの確認や競合のダイアログで待った時間も含まれる。
        Logger.Log(
            $"ファイル操作が終わりました: 操作={operationName}, 結果={result.Outcome}, 件数={itemCount}, 所要={timer.ElapsedMilliseconds}ms, 先頭={firstItem}, to={destination}");
        return result;
    }

    private static FileOperationResult ExecuteCore(
        uint flags,
        string operationName,
        Func<IFileOperation, IShellItem?, int> queue,
        string? destination,
        IFileOperationProgressSink? sink,
        nint ownerWindow)
    {
        var initializeResult = ComApartment.Initialize(ComApartment.ApartmentThreaded, out var shouldUninitialize);
        if (ComApartment.IsFailure(initializeResult))
        {
            return Fail(operationName, initializeResult, destination);
        }

        IFileOperation? operation = null;
        uint? adviseCookie = null;
        try
        {
            var hr = ComApartment.CoCreateInstance(
                ClsidFileOperation,
                0,
                ClsctxInprocServer,
                IidIFileOperation,
                out var operationPointer);
            if (hr < 0 || operationPointer == 0)
            {
                return Fail(operationName, hr, destination);
            }

            // UniqueInstance で包まないと、finally の ComRelease.Release が COM 参照を落とせない。
            operation = ComRelease.Wrap<IFileOperation>(operationPointer);

            hr = operation.SetOperationFlags(flags);
            if (hr < 0)
            {
                return Fail(operationName, hr, destination);
            }

            if (ownerWindow != 0)
            {
                hr = operation.SetOwnerWindow(ownerWindow);
                if (hr < 0)
                {
                    return Fail(operationName, hr, destination);
                }
            }

            // シンクは操作単位で 1 回だけ登録する（項目ごとの DeleteItem に渡す必要はない）。
            // FOF_NOERRORUI 下の個別失敗と履歴の実パスはここからしか得られないため、登録できない
            // 操作を続行して成功扱いにはしない。
            if (sink is not null)
            {
                hr = operation.Advise(sink, out var sinkCookie);
                if (hr < 0)
                {
                    return Fail(operationName, hr, destination);
                }

                adviseCookie = sinkCookie;
            }

            var destinationItem = destination is null ? null : CreateShellItem(destination);

            hr = queue(operation, destinationItem);
            if (hr < 0)
            {
                return Fail(operationName, hr, destination);
            }

            var performTimer = Stopwatch.StartNew();
            hr = operation.PerformOperations();
            performTimer.Stop();
            var getAbortedResult = operation.GetAnyOperationsAborted(out var aborted);
            var completion = ClassifyCompletion(
                hr,
                getAbortedResult,
                aborted,
                (sink as FileOperationTrackingSink)?.FirstFailureHResult);
            if (completion.Outcome == FileOperationOutcome.Failed)
            {
                // フォルダー削除では選択したパスではなく配下のファイルが使用中になる。
                // Restart Manager はフォルダーを登録しても使用元を返さないため、実際に失敗した項目を持たせる。
                var trackingSink = sink as FileOperationTrackingSink;
                var summary = trackingSink?.Snapshot();
                completion = completion with
                {
                    FailedPath = trackingSink?.FirstFailurePath,
                    ShellShowedErrorUi = ShellShowedErrorUiFor(flags, summary?.Failures.Count ?? 0),
                    ItemFailurePaths = summary?.Failures.Select(failure => failure.Path ?? string.Empty).ToList(),
                };
                Logger.Log(
                    $"IFileOperation 失敗: 操作={operationName}, code={completion.NativeErrorCode}（{DescribeError(completion.NativeErrorCode)}）, perform=0x{hr:X8}, aborted={aborted}, from={trackingSink?.FirstFailurePath}, to={destination}",
                    LogLevel.Warning);
                // 診断は削除（Track した操作）だけ。コピー・移動では項目情報が無く、項目数=不明の記録になるため出さない。
                if (summary is not null && FileOperationDiagnostics.HasTracked)
                {
                    LogDiagnostics(flags, ownerWindow, performTimer.ElapsedMilliseconds, summary);
                }
            }

            return completion;
        }
        finally
        {
            // COM オブジェクトは、この専用 STA スレッドが終わる前に手放す。
            // 放置すると解放がファイナライザ（MTA）へ回り、生成元のアパートメントが
            // 既に無い状態で解放されることになる。
            if (adviseCookie is { } cookie && operation is not null)
            {
                operation.Unadvise(cookie);
            }

            ReleaseShellItems();
            FileOperationDiagnostics.ClearTracked();
            ComRelease.Release(operation);
            if (shouldUninitialize)
            {
                ComApartment.CoUninitialize();
            }
        }
    }

    /// <summary>失敗時の診断を WARN として 1 回の書き出しで残す。診断の収集で例外を外へ出さない。</summary>
    private static void LogDiagnostics(uint flags, nint ownerWindow, long performMilliseconds, FileOperationSinkSummary summary)
    {
        try
        {
            var diagnostics = FileOperationDiagnostics.Collect(flags, ownerWindow != 0, performMilliseconds, summary);
            Logger.Log(FileOperationDiagnostics.Format(diagnostics), LogLevel.Warning);
        }
        catch (Exception ex)
        {
            Logger.LogException("IFileOperation 診断を収集できませんでした", ex);
        }
    }

    /// <summary>シェルがすでにエラー UI を出したか。FOF_NOERRORUI が無く、項目別の失敗が 1 件以上ある場合。</summary>
    internal static bool ShellShowedErrorUiFor(uint flags, int itemFailureCount)
        => (flags & FofNoErrorUi) == 0 && itemFailureCount > 0;

    /// <summary>エラーコードの表示用整形。負の値（HRESULT）は <c>0x{X8}</c>、それ以外は 10 進数。</summary>
    internal static string FormatHResult(int code)
        => code < 0 ? $"0x{code:X8}" : code.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static FileOperationResult Fail(string operationName, int hr, string? destination)
    {
        var code = ToErrorCode(hr);
        // StatusText は次の操作で消えるため、事後調査用にログへも必ず残す
        Logger.Log(
            $"IFileOperation 失敗: 操作={operationName}, hr=0x{hr:X8}, code={code}（{DescribeError(code)}）, to={destination}",
            LogLevel.Warning);
        return new FileOperationResult(FileOperationOutcome.Failed, code);
    }

    /// <summary>HRESULT を利用者に見せるエラーコードへ変換する。
    /// HRESULT_FROM_WIN32 形式（0x8007xxxx）なら Win32 エラー番号を取り出し、
    /// それ以外（コピーエンジン固有エラー等）は HRESULT をそのまま数値として見せる。</summary>
    internal static FileOperationResult ClassifyCompletion(
        int performOperationsResult,
        int getAnyOperationsAbortedResult,
        bool aborted,
        int? itemFailureHResult)
    {
        // FOF_NOERRORUI 中は全体 HRESULT や中断フラグだけでは項目別失敗が消えることがある。
        // ProgressSink の実操作 HRESULT を先に見ると、共有違反を Restart Manager の経路へ渡せる。
        if (itemFailureHResult is { } itemFailure)
        {
            return itemFailure is CoprocErrorCancelled or Win32ErrorCancelled
                ? new FileOperationResult(FileOperationOutcome.Cancelled, 0)
                : new FileOperationResult(FileOperationOutcome.Failed, ToErrorCode(itemFailure));
        }

        if (performOperationsResult is CoprocErrorCancelled or Win32ErrorCancelled)
        {
            return new FileOperationResult(FileOperationOutcome.Cancelled, 0);
        }

        if (performOperationsResult < 0)
        {
            return new FileOperationResult(FileOperationOutcome.Failed, ToErrorCode(performOperationsResult));
        }

        if (getAnyOperationsAbortedResult < 0)
        {
            return new FileOperationResult(FileOperationOutcome.Failed, ToErrorCode(getAnyOperationsAbortedResult));
        }

        return aborted
            ? new FileOperationResult(FileOperationOutcome.Cancelled, 0)
            : new FileOperationResult(FileOperationOutcome.Success, 0);
    }

    internal static int ToErrorCode(int hr)
        => (hr & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) ? hr & 0xFFFF : hr;

    /// <summary>1 回の操作で作った IShellItem。操作ごとに専用 STA スレッドが立つので
    /// スレッド単位で持ち、そのスレッドが終わる前（ExecuteCore の finally）にまとめて解放する。</summary>
    [ThreadStatic]
    private static List<IShellItem>? t_shellItems;

    /// <summary>
    /// ファイルパスが、解析で別の名前へ変わらないか。末尾が「.」や空白の名前は取り除かれ、隣の別項目を指し得る。
    /// 区切りの書き方の違いは同じとみなし、完全修飾でない解析名（ごみ箱・shell:）は対象にしない。
    /// 途中の階層がその形のときは文字列では決まらないので、作った Shell 項目のパスで確かめる
    /// （<see cref="HasTrimmableFolder"/>）。
    /// </summary>
    internal static bool IsExactPath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            return true;
        }

        var written = AsWritten(path);
        if (IsTrimmable(written[(written.LastIndexOf('\\') + 1)..]))
        {
            return false;
        }

        if (HasTrimmableFolder(written))
        {
            return true;
        }

        // 「~」を含むと GetFullPath は 8.3 形式の短い名前を長い名前へ展開するので、比べられない。
        return written.Contains('~')
               || string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), written, StringComparison.OrdinalIgnoreCase);
    }

    private static string AsWritten(string path)
        => Path.TrimEndingDirectorySeparator(path.Replace('/', '\\'));

    private static bool IsTrimmable(string name)
        => name.EndsWith('.') || name.EndsWith(' ');

    /// <summary>途中の階層に、末尾が「.」や空白の名前があるか。「.」「..」は含めない。</summary>
    private static bool HasTrimmableFolder(string path)
        => Path.IsPathFullyQualified(path)
           && AsWritten(path).Split('\\')[..^1].Any(name => name is not ("." or "..") && IsTrimmable(name));

    private static void ThrowPathWouldChange(string path)
        => throw new IOException($"名前が別の項目として解釈されるため操作しません: {path}", InvalidNameHResult);

    private const int InvalidNameHResult = unchecked((int)0x8007007B);

    /// <summary>複数選択のうち Shell が正しく指せない名前の項目だけを控えて null を返し、残りの操作を続ける。</summary>
    internal static IShellItem? ResolveOrSkip(string path, Func<string, IShellItem> resolve, List<string> skipped)
    {
        try
        {
            return resolve(path);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(path, ex))
        {
            // 後に続く存在確認や再試行も同じ共有を試さないよう、控えてから全体を止める。
            throw;
        }
        catch (Exception ex) when (ex.HResult == InvalidNameHResult || HasTrimmableFolder(path))
        {
            // 途中の階層がその形のときは、隣の有無や種類によって「見つからない」「引数が不正」など別の失敗で現れる。
            Logger.Log(ex.Message, LogLevel.Warning);
            skipped.Add(path);
            return null;
        }
    }

    /// <summary>積める項目が 1 件も無ければ、何も実行せずに名前の失敗で終える。</summary>
    private static int QueueResult(List<string> skipped, int total)
        => skipped.Count > 0 && skipped.Count == total ? InvalidNameHResult : 0;

    /// <summary>
    /// 飛ばした項目を失敗として知らせる。取消と、まだ利用者に見せていない残りの失敗（共有違反の再試行などが
    /// 使う）はそのまま返す。残りの失敗を Shell が表示済みなら、まだ伝えていない飛ばした項目のほうを返す。
    /// </summary>
    internal static FileOperationResult ReportSkipped(FileOperationResult result, IReadOnlyList<string> skipped, int total)
        => skipped.Count == 0
           || result.IsCancelled
           || (!result.IsSuccess && !result.ShellShowedErrorUi && skipped.Count < total)
            ? result
            : new FileOperationResult(
                FileOperationOutcome.Failed,
                ToErrorCode(InvalidNameHResult),
                skipped[0],
                ItemFailurePaths: skipped);

    private static void ThrowIfPathWouldChange(string path)
    {
        if (!IsExactPath(path))
        {
            ThrowPathWouldChange(path);
        }
    }

    private static IShellItem CreateShellItem(string path)
    {
        ThrowIfPathWouldChange(path);
        var hr = ComApartment.SHCreateItemFromParsingName(path, 0, IidIShellItem, out var pointer);
        var item = WrapShellItem(hr, pointer);
        (t_shellItems ??= []).Add(item);
        if (HasTrimmableFolder(path) && !ShellItemMatchesPath(item, AsWritten(path)))
        {
            ThrowPathWouldChange(path);
        }

        return item;
    }

    /// <summary>
    /// Shell API の結果を確認し、所有ポインターを UniqueInstance の RCW へ包む。
    /// 失敗時もポインターは解放する。RCW は呼び出し側が <see cref="ComRelease.Release"/> する。
    /// </summary>
    private static IShellItem WrapShellItem(int hr, nint pointer)
    {
        if (hr < 0 || pointer == 0)
        {
            if (pointer != 0)
            {
                Marshal.Release(pointer);
            }

            Marshal.ThrowExceptionForHR(hr < 0 ? hr : unchecked((int)0x80004005));
        }

        return ComRelease.Wrap<IShellItem>(pointer);
    }

    /// <summary>削除対象の実パスに一致する Shell 項目を返す。呼び出し側が COM 参照を解放する。</summary>
    internal static unsafe IShellItem ResolvePhysicalShellItem(string path)
    {
        ThrowIfPathWouldChange(path);
        // GetFullPath は途中の階層の末尾の「.」を取り除くので、その形のパスは書かれたまま解決する。
        var fullPath = HasTrimmableFolder(path) ? AsWritten(path) : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var children = new Stack<(string Name, string Path)>();
        var candidate = fullPath;
        IShellItem? current = null;
        try
        {
            while (true)
            {
                var hr = ComApartment.SHCreateItemFromParsingName(candidate, 0, IidIShellItem, out var pointer);
                if (hr >= 0 && pointer != 0)
                {
                    current = WrapShellItem(hr, pointer);
                    if (ShellItemMatchesPath(current, candidate))
                    {
                        break;
                    }

                    ComRelease.Release(current);
                    current = null;
                }
                else if (pointer != 0)
                {
                    Marshal.Release(pointer);
                }

                // 認証の拒否は、親へ遡って試し直さず、コードを保って止める。
                if (hr < 0
                    && Marshal.GetExceptionForHR(hr) is { } failure
                    && NetworkAuthenticationError.GetCode(failure) is not null)
                {
                    throw failure;
                }

                var parent = Path.GetDirectoryName(candidate);
                if (string.IsNullOrEmpty(parent) || WindowsPathIdentity.Instance.Equals(parent, candidate))
                {
                    throw new IOException($"削除対象の実パスを解決できません: {fullPath}");
                }

                children.Push((Path.GetFileName(candidate), candidate));
                candidate = parent;
            }

            while (children.TryPop(out var child))
            {
                var parentPointer = ComInterfaceMarshaller<IShellItem>.ConvertToUnmanaged(current!);
                IShellItem next;
                try
                {
                    var hr = SHCreateItemFromRelativeName((nint)parentPointer, child.Name, 0, IidIShellItem, out var pointer);
                    next = WrapShellItem(hr, pointer);
                }
                finally
                {
                    ComInterfaceMarshaller<IShellItem>.Free(parentPointer);
                }

                ComRelease.Release(current);
                current = next;
                if (!ShellItemMatchesPath(current, child.Path))
                {
                    throw new IOException($"削除対象の実パスを解決できません: {fullPath}");
                }
            }

            var result = current;
            current = null;
            return result!;
        }
        finally
        {
            ComRelease.Release(current);
        }
    }

    private static bool ShellItemMatchesPath(IShellItem item, string expected)
    {
        const int sigdnFileSystemPath = unchecked((int)0x80058000);
        var hr = item.GetDisplayName(sigdnFileSystemPath, out var name);
        try
        {
            if (hr < 0 || name == 0)
            {
                return false;
            }

            var actual = Marshal.PtrToStringUni(name);
            return actual is not null && WindowsPathIdentity.Instance.Equals(
                HasTrimmableFolder(expected) ? actual : Path.GetFullPath(actual), expected);
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    /// <summary>このスレッドで作った COM オブジェクトを、CoUninitialize より先に手放す。</summary>
    private static void ReleaseShellItems()
    {
        if (t_shellItems is not { } items)
        {
            return;
        }

        foreach (var item in items)
        {
            ComRelease.Release(item);
        }

        items.Clear();
    }

    private const uint ClsctxInprocServer = 0x1;

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromRelativeName(
        nint parent,
        string name,
        nint bindContext,
        in Guid interfaceId,
        out nint shellItem);

    [StructLayout(LayoutKind.Sequential)]
    private struct ShellExecuteInfo
    {
        public uint Size;
        public uint Mask;
        public nint Hwnd;
        public nint Verb;
        public nint File;
        public nint Parameters;
        public nint Directory;
        public int Show;
        public nint InstApp;
        public nint IdList;
        public nint Class;
        public nint KeyClass;
        public uint HotKey;
        public nint IconOrMonitor;
        public nint Process;
    }

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShellExecuteExW(ref ShellExecuteInfo info);
}

/// <summary>Explorer 本体と同じファイル操作 COM。メソッドは vtable 順に並べる必要があるため、
/// 使わないメソッドも省略せず宣言する（使わないものは引数を nint のままにしてある）。</summary>
[GeneratedComInterface]
[Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
internal partial interface IFileOperation
{
    [PreserveSig]
    int Advise(IFileOperationProgressSink sink, out uint cookie);

    [PreserveSig]
    int Unadvise(uint cookie);

    [PreserveSig]
    int SetOperationFlags(uint flags);

    [PreserveSig]
    int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);

    [PreserveSig]
    int SetProgressDialog(nint popupDialog);

    [PreserveSig]
    int SetProperties(nint propertiesArray);

    [PreserveSig]
    int SetOwnerWindow(nint owner);

    [PreserveSig]
    int ApplyPropertiesToItem(IShellItem item);

    [PreserveSig]
    int ApplyPropertiesToItems(nint items);

    [PreserveSig]
    int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName, nint sink);

    [PreserveSig]
    int RenameItems(nint items, [MarshalAs(UnmanagedType.LPWStr)] string newName);

    [PreserveSig]
    int MoveItem(IShellItem item, IShellItem destinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, nint sink);

    [PreserveSig]
    int MoveItems(nint items, IShellItem destinationFolder);

    [PreserveSig]
    int CopyItem(IShellItem item, IShellItem destinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? copyName, nint sink);

    [PreserveSig]
    int CopyItems(nint items, IShellItem destinationFolder);

    [PreserveSig]
    int DeleteItem(IShellItem item, nint sink);

    [PreserveSig]
    int DeleteItems(nint items);

    [PreserveSig]
    int NewItem(
        IShellItem destinationFolder,
        uint fileAttributes,
        [MarshalAs(UnmanagedType.LPWStr)] string name,
        [MarshalAs(UnmanagedType.LPWStr)] string? templateName,
        nint sink);

    [PreserveSig]
    int PerformOperations();

    [PreserveSig]
    int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
}
