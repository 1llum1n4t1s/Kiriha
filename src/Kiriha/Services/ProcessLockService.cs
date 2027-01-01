using System.IO.Enumeration;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Kiriha.Services;

public readonly record struct LockingProcessInfo(string ProcessName, int ProcessId, DateTime StartTimeUtc);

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

internal static partial class ProcessLockService
{
    private const int CchRmSessionKey = 32;
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;
    private const int ErrorSuccess = 0;
    private const int ErrorMoreData = 234;

    internal static bool CanTerminate(RestartManagerApplicationType applicationType)
        => applicationType is RestartManagerApplicationType.MainWindow
            or RestartManagerApplicationType.OtherWindow
            or RestartManagerApplicationType.Console;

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

    internal const int MaxExpandedFolderFiles = 2000;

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

    internal static List<string> ExpandToFiles(IReadOnlyList<string> paths, int maxFolderFiles)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(WindowsPathIdentity.Instance);
        var expanded = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.None,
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

            if (DirectoryLink.IsLink(new DirectoryInfo(path)))
            {
                continue;
            }

            var found = new FileSystemEnumerable<string>(
                path, (ref FileSystemEntry entry) => entry.ToSpecifiedFullPath(), options)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && !DirectoryLink.IsLink(ref entry),
                ShouldRecursePredicate = (ref FileSystemEntry entry) => !DirectoryLink.IsLink(ref entry),
            };
            foreach (var file in found)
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
                    if (ProcessLockService.IsProtectedProcessName(proc.ProcessName))
                    {
                        continue;
                    }

                    if (proc.StartTime.ToUniversalTime() != process.StartTimeUtc)
                    {
                        continue;
                    }

                    proc.Kill();
                    Logger.Log($"ロック元のプロセスへ終了を要求しました: {process.ProcessName} (PID {process.ProcessId})");
                    terminatedProcesses.Add(proc);
                    proc = null;
                }
                catch (ArgumentException)
                {
                }
                catch (Win32Exception ex)
                {
                    Logger.Log(
                        $"ロック元のプロセスを終了できませんでした: {process.ProcessName} (PID {process.ProcessId}), win32={ex.NativeErrorCode}",
                        LogLevel.Warning);
                }
                catch (InvalidOperationException)
                {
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
                    using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await Task.WhenAll(terminatedProcesses.Select(
                        process => process.WaitForExitAsync(exitTimeout.Token)));
                }
                catch (OperationCanceledException)
                {
                    Logger.Log("ロック元のプロセスが期限内に終了しませんでした", LogLevel.Warning);
                }
                catch (InvalidOperationException)
                {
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

            uint procInfoCount = 0;
            RmProcessInfo[]? processInfo = null;
            hr = RmGetList(sessionHandle, out var procInfoNeeded, ref procInfoCount, null, out _);
            for (var attempt = 0; hr == ErrorMoreData && attempt < 4; attempt++)
            {
                processInfo = new RmProcessInfo[procInfoNeeded];
                procInfoCount = procInfoNeeded;
                hr = RmGetList(sessionHandle, out procInfoNeeded, ref procInfoCount, processInfo, out _);
            }

            if (hr != ErrorSuccess || processInfo is null)
            {
                return [];
            }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public uint ProcessId;
        public uint StartTimeLow;
        public uint StartTimeHigh;
    }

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
