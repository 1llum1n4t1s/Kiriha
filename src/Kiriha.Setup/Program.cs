using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Kiriha.Services;
using Microsoft.Win32.SafeHandles;

namespace Kiriha.Setup;

internal static partial class Program
{
    private const string PayloadName = "Kiriha.Setup.Payload.exe";
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;

    [STAThread]
    private static int Main(string[] args)
        => Run(args, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    // 検証側はこの入口へ隔離済みの保存先を渡す。製品には環境変数等の迂回経路を設けない。
    internal static int Run(string[] args, string localAppData)
    {
        var silent = args.TakeWhile(arg => arg != "--").Any(arg => arg is "-s" or "--silent");
        try
        {
            var help = IsHelpRequested(args);
            var installRoot = help ? null : ParseInstallRoot(args, localAppData);
            // 埋込不備はアプリを終了させる前にも検出する。
            using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadName)
                ?? throw new IOException("埋め込みのインストーラーがありません。");
            using var setupGuard = installRoot is null ? null : MutexLease.Acquire(@"Local\Kiriha.Setup");
            using var applicationGuard = installRoot is null ? null : StopAndLockApplication(installRoot);
            if (installRoot is not null)
            {
                Console.Error.WriteLine($"セットアップの対象: {installRoot}、保全開始: {DateTimeOffset.Now:O}");
                SetupUserDataBackup.Prepare(localAppData);
                using var restarted = FindInstalledApplications(installRoot);
                if (restarted.Items.Count != 0)
                    throw new IOException("データ保全中に Kiriha が再起動しました。終了してから再実行してください。");
            }
            var exitCode = RunPayload(payload, args);
            if (!help && exitCode == 0) SetupUserDataBackup.Commit(localAppData);
            if (help) Console.WriteLine(StartupErrorReporter.ReadText("Text.Setup.LaunchArgumentsUnsupported"));
            return exitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"セットアップを安全に開始できませんでした: {ex}");
            if (!silent) StartupErrorReporter.Show("Text.Setup.Failed", ex);
            return 1;
        }
    }

    private sealed class MutexLease : IDisposable
    {
        private readonly Mutex _mutex;

        private MutexLease(Mutex mutex) => _mutex = mutex;

        internal static MutexLease Acquire(string name)
        {
            var mutex = new Mutex(false, name);
            try
            {
                bool acquired;
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException($"セットアップの排他待機が時間切れになりました: {name}");
                return new MutexLease(mutex);
            }
            catch { mutex.Dispose(); throw; }
        }

        public void Dispose()
        {
            try { _mutex.ReleaseMutex(); }
            finally { _mutex.Dispose(); }
        }
    }

    private static MutexLease StopAndLockApplication(string installRoot)
    {
        StopInstalledApplication(installRoot);
        // 新版は Setup のゲートで待ち、旧版は既存の単一起動判定で終了する。
        return MutexLease.Acquire(@"Local\Kiriha.SingleInstance");
    }

    private static bool IsHelpRequested(string[] args)
    {
        for (var i = 0; i < args.Length && args[i] != "--"; i++)
        {
            if (args[i] is "-h" or "--help") return true;
            // 値と、区切り以降にアプリへ渡す引数を Setup の help と誤認しない。
            if (args[i] is "-t" or "--installto" or "-l" or "--log") i++;
        }
        return false;
    }

    private static string ParseInstallRoot(string[] args, string localAppData)
    {
        if (!Path.IsPathFullyQualified(localAppData))
            throw new IOException("ユーザーデータの基点が絶対パスではありません。");
        var root = Path.Combine(localAppData, "Kiriha");
        var hasTarget = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                // Velopack 1.2.161 は EXE_ARGS の型不一致で停止するため、保全前に安全に中止する。
                if (i + 1 < args.Length)
                    throw new ArgumentException(StartupErrorReporter.ReadText("Text.Setup.LaunchArgumentsUnsupported"));
                break;
            }
            if (arg is "-s" or "--silent" or "-v" or "--verbose") continue;
            if (arg is "-l" or "--log")
            {
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith('-'))
                    throw new ArgumentException("セットアップログの保存先がありません。");
                continue;
            }
            if (arg.StartsWith("--log=", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(arg[6..])) throw new ArgumentException("セットアップログの保存先がありません。");
                continue;
            }
            string value;
            if (arg is "-t" or "--installto")
            {
                if (++i >= args.Length || args[i].StartsWith('-'))
                    throw new ArgumentException("インストール先の指定がありません。");
                value = args[i];
            }
            else if (arg.StartsWith("--installto=", StringComparison.Ordinal)) value = arg[12..];
            else throw new ArgumentException($"保全手順が判断できないセットアップ引数です: {arg}");
            if (hasTarget || string.IsNullOrWhiteSpace(value))
                throw new ArgumentException("インストール先の指定が重複、または空です。");
            root = Path.GetFullPath(value);
            hasTarget = true;
        }
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var data = UserDataMigration.GetDataDirectory(localAppData);
        if (IsWithin(data, root) || IsWithin(root, data))
            throw new IOException("インストール先がユーザーデータの保存先と重なっています。");
        var backups = Path.GetFullPath(Path.Combine(localAppData, "Kiriha.SetupData"));
        if (IsWithin(backups, root) || IsWithin(root, backups))
            throw new IOException("インストール先がセットアップ保全の保存先と重なっています。");
        var oldData = Path.GetFullPath(Path.Combine(localAppData, "Kagayoi", "Kiriha"));
        var oldBackups = Path.GetFullPath(Path.Combine(localAppData, "Kagayoi", "Kiriha.SetupData"));
        if (IsWithin(oldData, root) || IsWithin(root, oldData)
            || IsWithin(oldBackups, root) || IsWithin(root, oldBackups))
            throw new IOException("インストール先が移行前のユーザーデータや保全先と重なっています。");
        EnsureSafePath(root);
        return root;
    }

    private static bool IsWithin(string path, string root)
        => path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

    private sealed record InstalledProcess(SafeProcessHandle Handle, int Id, long Created);

    private sealed class InstalledProcesses : IDisposable
    {
        internal List<InstalledProcess> Items { get; } = [];
        public void Dispose()
        {
            foreach (var item in Items) item.Handle.Dispose();
        }
    }

    private static unsafe InstalledProcesses FindInstalledApplications(string installRoot)
    {
        var result = new InstalledProcesses();
        try
        {
            var executable = Path.GetFullPath(Path.Combine(installRoot, "current", "Kiriha.exe"));
            foreach (var process in Process.GetProcessesByName("Kiriha"))
            {
                using (process)
                {
                    // ハンドルを閉じるまで PID の再利用と別プロセスへの終了要求を防ぐ。
                    var handle = OpenProcess(0x00100000 | 0x1000, 0, process.Id);
                    if (handle.IsInvalid)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        handle.Dispose();
                        if (error == 87) continue; // 列挙後に終了済み。
                        throw new Win32Exception(error, "Kiriha の実行元を確認できません。");
                    }
                    var retained = false;
                    try
                    {
                        if (WaitForSingleObject(handle, 0) == WaitObject0) continue;
                        var length = 32768u;
                        var buffer = new char[length];
                        fixed (char* path = buffer)
                        {
                            if (QueryFullProcessImageNameW(handle, 0, path, ref length) == 0)
                                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Kiriha の実行パスを確認できません。");
                        }
                        if (!Path.GetFullPath(new string(buffer, 0, (int)length)).Equals(executable, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (GetProcessTimes(handle, out var created, out _, out _, out _) == 0)
                            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Kiriha の開始時刻を確認できません。");
                        result.Items.Add(new(handle, process.Id, created));
                        retained = true;
                    }
                    finally { if (!retained) handle.Dispose(); }
                }
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private sealed class WindowSearch(int processId)
    {
        internal int ProcessId { get; } = processId;
        internal List<nint> Windows { get; } = [];
        internal Exception? Error { get; set; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CollectWindow(nint window, nint parameter)
    {
        var search = (WindowSearch)GCHandle.FromIntPtr(parameter).Target!;
        try
        {
            GetWindowThreadProcessId(window, out var id);
            // 非表示のトレイ格納ウィンドウも対象にし、所有される補助ウィンドウは除外する。
            if (id == search.ProcessId && GetWindow(window, 4) == 0) search.Windows.Add(window);
            return 1;
        }
        catch (Exception ex) { search.Error = ex; return 0; }
    }

    private static unsafe void StopInstalledApplication(string installRoot)
    {
        using var processes = FindInstalledApplications(installRoot);
        var timer = Stopwatch.StartNew();
        const int budget = 30000;
        foreach (var process in processes.Items)
        {
            if (WaitForSingleObject(process.Handle, 0) == WaitObject0) continue;
            Console.Error.WriteLine($"終了を要求する Kiriha: PID={process.Id}、開始時刻={DateTime.FromFileTimeUtc(process.Created):O}");
            var search = new WindowSearch(process.Id);
            var context = GCHandle.Alloc(search);
            try
            {
                if (EnumWindows(&CollectWindow, GCHandle.ToIntPtr(context)) == 0)
                    throw search.Error ?? new Win32Exception(Marshal.GetLastPInvokeError(), "Kiriha のウィンドウを確認できません。");
            }
            finally { context.Free(); }
            if (search.Windows.Count == 0 && WaitForSingleObject(process.Handle, 0) != WaitObject0)
                throw new IOException($"終了できる Kiriha ウィンドウがありません。PID={process.Id}, 開始時刻={process.Created}");
            foreach (var window in search.Windows)
            {
                if (WaitForSingleObject(process.Handle, 0) == WaitObject0) break;
                GetWindowThreadProcessId(window, out var currentId);
                if (currentId != process.Id)
                    throw new IOException("終了対象のウィンドウが入れ替わりました。");
                var remaining = budget - (int)timer.ElapsedMilliseconds;
                if (remaining <= 0) throw new IOException("Kiriha の終了待機が時間切れになりました。");
                if (SendMessageTimeoutW(window, 0x0010, 0, 0, 0x0001 | 0x0002,
                    (uint)Math.Min(5000, remaining), out _) == 0 && WaitForSingleObject(process.Handle, 0) != WaitObject0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Kiriha に終了要求を送信できません。");
            }
        }
        foreach (var process in processes.Items)
        {
            var remaining = Math.Max(0, budget - (int)timer.ElapsedMilliseconds);
            var status = WaitForSingleObject(process.Handle, (uint)remaining);
            if (status == WaitTimeout) throw new IOException("Kiriha が終了しませんでした。終了してからセットアップを再実行してください。");
            if (status != WaitObject0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "Kiriha の終了を確認できません。");
        }
    }

    private static int RunPayload(Stream resource, string[] args)
    {
        var directory = CreatePrivateTemporaryDirectory();
        var executable = Path.Combine(directory, "Kiriha.Setup.Payload.exe");
        try
        {
            byte[] expected;
            using (var output = new FileStream(executable, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                int length;
                while ((length = resource.Read(buffer)) != 0)
                {
                    output.Write(buffer.AsSpan(0, length));
                    hash.AppendData(buffer.AsSpan(0, length));
                }
                expected = hash.GetHashAndReset();
                output.Flush(flushToDisk: true);
            }
            EnsureSafePath(executable);
            // 内側のプロセスが終了するまで、第三者による書換え・削除を拒否する。
            using var verified = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!SHA256.HashData(verified).AsSpan().SequenceEqual(expected))
                throw new IOException("埋め込みのインストーラーと展開内容が一致しません。");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var inner = Process.Start(start) ?? throw new IOException("インストーラーを起動できません。");
            inner.WaitForExit();
            return inner.ExitCode;
        }
        finally
        {
            try
            {
                EnsureSafePath(executable);
                File.Delete(executable);
                EnsureSafePath(directory);
                Directory.Delete(directory, recursive: false);
            }
            catch (Exception ex) { Console.Error.WriteLine($"セットアップの一時ファイルを清掃できませんでした: {ex}"); }
        }
    }

    private static string CreatePrivateTemporaryDirectory()
    {
        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        EnsureSafePath(temporaryRoot);
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw new IOException("現在のユーザーを確認できません。");
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW($"O:{sid}D:P(A;;FA;;;{sid})(A;;FA;;;SY)", 1, out var descriptor, out _) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "セットアップ用フォルダーの権限を構成できません。");
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor, InheritHandle = 0 };
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var path = Path.Combine(temporaryRoot, "Kiriha.Setup." + Guid.NewGuid().ToString("N"));
                if (CreateDirectoryW(path, ref attributes) != 0)
                {
                    EnsureSafePath(path);
                    return path;
                }
                var error = Marshal.GetLastPInvokeError();
                if (error != 183) throw new Win32Exception(error, "セットアップ用フォルダーを作成できません。");
            }
            throw new IOException("セットアップ用の新しいフォルダーを確保できません。");
        }
        finally { LocalFree(descriptor); }
    }

    private static void EnsureSafePath(string path)
    {
        var chain = new Stack<string>();
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current)) chain.Push(current);
        while (chain.TryPop(out var current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"リンクを経由する保存先はセットアップに使用できません: {current}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal nint Descriptor;
        internal int InheritHandle;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, int inherit, int processId);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* name, ref uint length);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial int EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> callback, nint parameter);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out int processId);
    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint command);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SendMessageTimeoutW(nint window, uint message, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out nint descriptor, out uint size);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int CreateDirectoryW(string path, ref SecurityAttributes attributes);
    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}
