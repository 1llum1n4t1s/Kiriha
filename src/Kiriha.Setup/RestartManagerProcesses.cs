using System.ComponentModel;
using System.Runtime.InteropServices;
using Kiriha.Services;

namespace Kiriha.Setup;

/// <summary>指定した実ファイルを使用しているプロセスだけを識別する。</summary>
internal static partial class RestartManagerProcesses
{
    internal readonly record struct Identity(int ProcessId, long CreationTime);
    private const int ErrorMoreData = 234;

    internal static unsafe IReadOnlyList<Identity> Find(IReadOnlyList<string> paths)
    {
        var existing = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                    throw StartupErrorReporter.Tag(new IOException($"実行ファイルがフォルダーです: {path}"), "Text.Startup.Detail.NotFile", path);
                existing.Add(path);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        if (existing.Count == 0) return [];

        var key = stackalloc char[33];
        var status = RmStartSession(out var session, 0, key);
        if (status != 0) throw new Win32Exception(status, "実行中プロセスの確認を開始できません。");
        try
        {
            var names = new nint[existing.Count];
            try
            {
                for (var i = 0; i < existing.Count; i++) names[i] = Marshal.StringToHGlobalUni(existing[i]);
                status = RmRegisterResources(session, (uint)names.Length, names, 0, 0, 0, 0);
            }
            finally
            {
                foreach (var name in names) if (name != 0) Marshal.FreeHGlobal(name);
            }
            if (status != 0) throw new Win32Exception(status, "実行ファイルの使用状況を登録できません。");

            for (var attempt = 0; attempt < 4; attempt++)
            {
                uint count = 0;
                status = RmGetList(session, out var needed, ref count, null, out var reason);
                if (reason != 0) throw StartupErrorReporter.Tag(new IOException($"実行ファイルの使用状況を安全に確認できません: 0x{reason:X}"));
                if (status == 0)
                {
                    if (needed != 0 || count != 0) throw StartupErrorReporter.Tag(new IOException("実行中プロセスの件数を確認できません。"));
                    return [];
                }
                if (status != ErrorMoreData) throw new Win32Exception(status, "実行中プロセスを確認できません。");
                if (needed == 0) throw StartupErrorReporter.Tag(new IOException("実行中プロセスの件数を確認できません。"));
                var processes = new RmProcessInfo[needed];
                count = needed;
                status = RmGetList(session, out _, ref count, processes, out reason);
                if (reason != 0) throw StartupErrorReporter.Tag(new IOException($"実行ファイルの使用状況を安全に確認できません: 0x{reason:X}"));
                if (status == ErrorMoreData) continue;
                if (status != 0) throw new Win32Exception(status, "実行中プロセスを確認できません。");
                var result = new List<Identity>((int)count);
                for (var i = 0; i < count; i++)
                {
                    var process = processes[i].Process;
                    var created = ((long)process.StartTimeHigh << 32) | process.StartTimeLow;
                    if (process.ProcessId == 0 || created <= 0) throw StartupErrorReporter.Tag(new IOException("実行中プロセスの識別情報が不正です。"));
                    result.Add(new Identity(checked((int)process.ProcessId), created));
                }
                return result;
            }
            throw StartupErrorReporter.Tag(new IOException("実行中プロセスの一覧が変化し続けたため、移行を中止しました。"), "Text.Startup.Detail.AppNotExited");
        }
        finally { _ = RmEndSession(session); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess { public uint ProcessId, StartTimeLow, StartTimeHigh; }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        public fixed char AppName[256];
        public fixed char ServiceName[64];
        public int ApplicationType;
        public uint AppStatus, SessionId;
        public int Restartable;
    }

    [LibraryImport("rstrtmgr.dll")]
    private static unsafe partial int RmStartSession(out uint session, uint flags, char* key);
    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmRegisterResources(uint session, uint fileCount, nint[] fileNames,
        uint processCount, nint processes, uint serviceCount, nint services);
    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmGetList(uint session, out uint needed, ref uint count,
        RmProcessInfo[]? processes, out uint rebootReasons);
    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmEndSession(uint session);
}
