using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>Restart Manager が報告する、パスを使用中（ロック中）のプロセスの情報。
/// DeleteWorkflow.DeleteLockedByProcessRequested のイベント引数にも使う。
/// StartTimeUtc は Kill 前の PID 再利用チェック用（確認ダイアログ表示中にロック元プロセスが
/// 終了し、その PID が別プロセスへ再利用されると無関係なプロセスを終了しかねないため）。</summary>
public readonly record struct LockingProcessInfo(string ProcessName, int ProcessId, DateTime StartTimeUtc);

/// <summary>Restart Manager の RM_APP_TYPE 相当。</summary>
internal enum RestartManagerApplicationType
{
    Unknown = 0,
    MainWindow = 1,
    OtherWindow = 2,
    Service = 3,
    Explorer = 4,
    Console = 5,
    Critical = 1000,
}

/// <summary>
/// Windows Restart Manager API（Rstrtmgr.dll）で、指定パスを使用中のプロセスを調べる。
/// ファイル削除が ERROR_SHARING_VIOLATION(32) / ERROR_LOCK_VIOLATION(33) で失敗したときに、
/// ロック元の検出と、利用者が確認したプロセスの終了・終了待機を担当する。
/// セッション開始や API 呼び出しに失敗しても例外は投げず、空リストを返す
/// （呼び出し元の削除失敗フローを壊さないため）。
/// </summary>
internal static partial class ProcessLockService
{
    private const int CchRmSessionKey = 32;
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;
    private const int ErrorSuccess = 0;
    private const int ErrorMoreData = 234;

    /// <summary>
    /// Kiriha から終了を提案してよい Restart Manager の分類か。
    /// 未分類・サービス・Explorer・Critical は、強制終了すると OS や無関係な機能へ
    /// 波及しかねないため対象外にする。
    /// </summary>
    internal static bool CanTerminate(RestartManagerApplicationType applicationType)
        => applicationType is RestartManagerApplicationType.MainWindow
            or RestartManagerApplicationType.OtherWindow
            or RestartManagerApplicationType.Console;

    /// <summary>RM の分類が誤っていた場合にも終了してはいけない OS プロセス名。</summary>
    internal static bool IsProtectedProcessName(string processName)
        => processName.Equals("System", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("Registry", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("smss", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("csrss", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("wininit", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("logonui", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("lsass", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("services", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("winlogon", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("svchost", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("explorer", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("dwm", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("MsMpEng", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("SearchIndexer", StringComparison.OrdinalIgnoreCase);

    /// <summary>フォルダーを展開して Restart Manager へ渡すファイル数の上限。巨大なツリーで
    /// 削除失敗の後処理が長く止まらないようにする（RM の登録・照会もファイル数に比例して重くなる）。</summary>
    internal const int MaxExpandedFolderFiles = 2000;

    /// <summary>指定パスを使用中のプロセスを列挙する。1 件も見つからない・API が使えない場合は空。</summary>
    public static IReadOnlyList<LockingProcessInfo> GetLockingProcesses(IReadOnlyList<string> paths)
    {
        try
        {
            var files = ExpandToFiles(paths, MaxExpandedFolderFiles);
            if (files.Count == 0)
            {
                return [];
            }

            return GetLockingProcessesCore(files);
        }
        catch (Exception ex)
        {
            Logger.LogException("Restart Manager でロック中プロセスを検出できませんでした", ex);
            return [];
        }
    }

    /// <summary>
    /// Restart Manager はファイル専用で、フォルダーを渡すと使用元を返さない（混ざると全体が 0 件になる）。
    /// そのためフォルダーは配下のファイルへ展開して問い合わせる。ごみ箱が使えるドライブではフォルダーの
    /// ごみ箱移動がフォルダー単位で失敗し、IFileOperation が失敗元としてフォルダー自身を返すので、
    /// この展開が無いと中のファイルを掴んでいるプロセスを見つけられない。
    /// 再解析ポイント（ジャンクション等）の先へは潜らない（削除対象の外を数えないため）。
    /// 展開したファイルの合計は <paramref name="maxFolderFiles"/> で打ち切る。指定されたファイル自体は常に含める。
    /// </summary>
    internal static List<string> ExpandToFiles(IReadOnlyList<string> paths, int maxFolderFiles)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(WindowsPathIdentity.Instance);
        var expanded = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // 隠し・システムファイルも掴まれ得るので既定の除外（Hidden | System）は外し、
            // 再解析ポイントだけを除外して配下へ潜らないようにする。
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        foreach (var path in paths)
        {
            if (!Directory.Exists(path))
            {
                if (seen.Add(path))
                {
                    files.Add(path);
                }

                continue;
            }

            // フォルダー自体が再解析ポイントなら、その先は削除対象の実体ではないので展開しない。
            if (new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                if (expanded >= maxFolderFiles)
                {
                    break;
                }

                if (seen.Add(file))
                {
                    files.Add(file);
                    expanded++;
                }
            }
        }

        return files;
    }

    /// <summary>利用者が確認したロック元だけへ終了要求を出し、共通上限で終了を待つ。</summary>
    internal static async Task TerminateLockingProcessesAsync(IReadOnlyList<LockingProcessInfo> lockingProcesses)
    {
        var terminatedProcesses = new List<Process>();
        try
        {
            foreach (var process in lockingProcesses)
            {
                Process? proc = null;
                try
                {
                    proc = Process.GetProcessById(process.ProcessId);
                    // Restart Manager の分類を通過していても、OS の重要プロセス名なら終了しない。
                    // 分類値やシェル拡張側の報告が不正確だった場合の最後の防御。
                    if (ProcessLockService.IsProtectedProcessName(proc.ProcessName))
                    {
                        continue;
                    }

                    // 確認ダイアログ表示中にロック元プロセスが終了し、同じ PID が別プロセスへ
                    // 再利用されている可能性がある。開始時刻が一致する場合だけ終了する。
                    if (proc.StartTime.ToUniversalTime() != process.StartTimeUtc)
                    {
                        continue;
                    }

                    // Restart Manager がロック元として列挙した PID だけを終了する。子孫を一括終了すると、
                    // そのプロセスが起動した別用途のヘルパーまで巻き込みうる。子プロセス自身もロック元なら
                    // Restart Manager が別項目として返すため、このループで個別に扱える。
                    proc.Kill();
                    Logger.Log($"ロック元のプロセスへ終了を要求しました: {process.ProcessName} (PID {process.ProcessId})");
                    terminatedProcesses.Add(proc);
                    proc = null;
                }
                catch (ArgumentException)
                {
                    // 対象プロセスが既に終了している。他のプロセスの終了は続行する。
                }
                catch (Win32Exception ex)
                {
                    // 権限不足などで終了できなかった。他のプロセスの終了は続行する。
                    Logger.Log(
                        $"ロック元のプロセスを終了できませんでした: {process.ProcessName} (PID {process.ProcessId}), win32={ex.NativeErrorCode}",
                        LogLevel.Warning);
                }
                catch (InvalidOperationException)
                {
                    // Kill 呼び出し時点で既に終了していた場合など。他のプロセスの終了は続行する。
                }
                finally
                {
                    proc?.Dispose();
                }
            }

            if (terminatedProcesses.Count > 0)
            {
                try
                {
                    // Kill は非同期なので、固定時間を空けるだけではハンドル解放前に再試行しうる。
                    // 全プロセスへ終了要求を出し終えてから、件数に依存しない共通上限で終了を待つ。
                    using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await Task.WhenAll(terminatedProcesses.Select(
                        process => process.WaitForExitAsync(exitTimeout.Token)));
                }
                catch (OperationCanceledException)
                {
                    // 終了しないプロセスがあっても無限待機せず、従来どおり削除の再試行へ進む。
                    Logger.Log("ロック元のプロセスが期限内に終了しませんでした", LogLevel.Warning);
                }
                catch (InvalidOperationException)
                {
                    // 待機開始までにプロセス情報が無効になっても、削除の再試行は妨げない。
                }
            }
        }
        finally
        {
            foreach (var process in terminatedProcesses)
            {
                process.Dispose();
            }
        }
    }

    private static unsafe IReadOnlyList<LockingProcessInfo> GetLockingProcessesCore(IReadOnlyList<string> paths)
    {
        var sessionKeyBuffer = stackalloc char[CchRmSessionKey + 1];
        var hr = RmStartSession(out var sessionHandle, 0, sessionKeyBuffer);
        if (hr != ErrorSuccess)
        {
            return [];
        }

        try
        {
            hr = RegisterFiles(sessionHandle, paths);
            if (hr != ErrorSuccess)
            {
                return [];
            }

            // 1 回目: 件数だけ問い合わせる（rgAffectedApps は null、pnProcInfo は 0 のまま渡す）。
            // 通常 ERROR_MORE_DATA が返り、pnProcInfoNeeded に必要な配列長が書き込まれる。
            uint procInfoNeeded = 0;
            uint procInfoCount = 0;
            hr = RmGetList(sessionHandle, out procInfoNeeded, ref procInfoCount, null, out _);
            if ((hr != ErrorSuccess && hr != ErrorMoreData) || procInfoNeeded == 0)
            {
                return [];
            }

            // 2 回目: 必要件数ぶんの配列を確保して取り直す。
            var processInfo = new RmProcessInfo[procInfoNeeded];
            procInfoCount = procInfoNeeded;
            hr = RmGetList(sessionHandle, out procInfoNeeded, ref procInfoCount, processInfo, out _);
            if (hr != ErrorSuccess)
            {
                return [];
            }

            // 自プロセス（Kiriha 自身）が万一含まれていても終了対象からは除く。
            // 誤って自分自身を kill する事故を避けるための保険。
            var currentProcessId = Environment.ProcessId;
            var result = new List<LockingProcessInfo>((int)procInfoCount);
            for (var i = 0; i < procInfoCount; i++)
            {
                var pid = (int)processInfo[i].Process.ProcessId;
                if (pid != currentProcessId && CanTerminate(processInfo[i].ApplicationType))
                {
                    var fileTime = ((long)processInfo[i].Process.StartTimeHigh << 32) | processInfo[i].Process.StartTimeLow;
                    var startTimeUtc = fileTime > 0 ? DateTime.FromFileTimeUtc(fileTime) : DateTime.MinValue;
                    result.Add(new LockingProcessInfo(processInfo[i].GetAppName(), pid, startTimeUtc));
                }
            }

            return result;
        }
        finally
        {
            RmEndSession(sessionHandle);
        }
    }

    /// <summary>削除対象パスを、このセッションが監視するファイルリソースとして登録する。
    /// LPCWSTR* はネイティブ文字列へのポインタ配列を手動で組み立てて渡す。</summary>
    private static int RegisterFiles(uint sessionHandle, IReadOnlyList<string> paths)
    {
        var fileNames = new nint[paths.Count];
        try
        {
            for (var i = 0; i < paths.Count; i++)
            {
                fileNames[i] = Marshal.StringToHGlobalUni(paths[i]);
            }

            return RmRegisterResources(sessionHandle, (uint)fileNames.Length, fileNames, 0, 0, 0, 0);
        }
        finally
        {
            foreach (var handle in fileNames)
            {
                if (handle != 0)
                {
                    Marshal.FreeHGlobal(handle);
                }
            }
        }
    }

    /// <summary>RM_UNIQUE_PROCESS 相当。FILETIME（8 バイト）は値を使わないが、
    /// ネイティブ側と構造体サイズ・オフセットを一致させるためフィールドとして持つ。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public uint ProcessId;
        public uint StartTimeLow;
        public uint StartTimeHigh;
    }

    /// <summary>RM_PROCESS_INFO 相当。文字列は WCHAR の固定長バッファ（fixed）で受け、
    /// マーシャリングは行わずネイティブと同一メモリレイアウトのまま配列を pin して渡す。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        public fixed char AppNameBuffer[CchRmMaxAppName + 1];
        public fixed char ServiceShortNameBuffer[CchRmMaxSvcName + 1];
        public RestartManagerApplicationType ApplicationType;
        public uint AppStatus;
        public uint TsSessionId;
        public int Restartable;

        /// <summary>strAppName を null 終端文字列として取り出す。</summary>
        public string GetAppName()
        {
            fixed (char* p = AppNameBuffer)
            {
                return new string(p);
            }
        }
    }

    [LibraryImport("rstrtmgr.dll")]
    private static unsafe partial int RmStartSession(out uint sessionHandle, uint sessionFlags, char* sessionKey);

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmRegisterResources(
        uint sessionHandle,
        uint fileCount,
        nint[]? fileNames,
        uint applicationCount,
        nint applications,
        uint serviceCount,
        nint serviceNames);

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmGetList(
        uint sessionHandle,
        out uint procInfoNeeded,
        ref uint procInfo,
        RmProcessInfo[]? affectedApps,
        out uint rebootReasons);

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmEndSession(uint sessionHandle);
}
