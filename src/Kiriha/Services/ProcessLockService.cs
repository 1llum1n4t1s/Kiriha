using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>Restart Manager が報告する、パスを使用中（ロック中）のプロセスの情報。
/// TabViewModel.DeleteLockedByProcessRequested のイベント引数に使うため public。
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
/// 「どのプロセスが使用中か」を利用者に見せるためだけに使う（プロセスの終了はここでは行わない）。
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

    /// <summary>指定パスを使用中のプロセスを列挙する。1 件も見つからない・API が使えない場合は空。</summary>
    public static IReadOnlyList<LockingProcessInfo> GetLockingProcesses(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return [];
        }

        try
        {
            return GetLockingProcessesCore(paths);
        }
        catch (Exception ex)
        {
            Logger.LogException("Restart Manager でロック中プロセスを検出できませんでした", ex);
            return [];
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
