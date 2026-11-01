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
        => Run(args, localAppData, Microsoft.Win32.Registry.CurrentUser);

    internal static int Run(string[] args, string localAppData, Microsoft.Win32.RegistryKey currentUser,
        Action<string, string[]>? restart = null)
    {
        // 専用モードの後ろはアプリへ戻す引数であり、内側Setupの引数には渡さない。
        var automaticMigration = args.FirstOrDefault() == "--migrate-storage";
        var restartArgs = automaticMigration ? args.Skip(1).ToArray() : [];
        if (automaticMigration) args = ["--silent"];
        // 隔離検証の入口では、実ユーザーのSetup・単一起動mutexにも触れない。
        var mutexPrefix = @"Local\Kiriha";
        if (!Path.GetFullPath(localAppData).Equals(Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)), StringComparison.OrdinalIgnoreCase))
            mutexPrefix += ".Isolated." + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(localAppData).ToUpperInvariant())));
        var silent = args.TakeWhile(arg => arg != "--").Any(arg => arg is "-s" or "--silent");
        try
        {
            var help = IsHelpRequested(args);
            var installRoot = help ? null : InstallArguments.ParseInstallRoot(args, localAppData);
            // 埋込不備はアプリを終了させる前にも検出する。
            using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadName)
                ?? throw new IOException("埋め込みのインストーラーがありません。");
            using var setupGuard = installRoot is null ? null : MutexLease.Acquire(mutexPrefix + ".Setup");
            var roots = installRoot is null ? [] : InstallRoots(installRoot, localAppData);
            using var applicationGuard = installRoot is null ? null : StopAndLockApplication(roots, mutexPrefix + ".SingleInstance");
            if (installRoot is not null)
            {
                Console.Error.WriteLine($"セットアップの対象: {installRoot}、保全開始: {DateTimeOffset.Now:O}");
                SetupUserDataBackup.Prepare(localAppData);
                using var restarted = FindInstalledApplications(roots);
                if (restarted.Items.Count != 0)
                    throw new IOException("データ保全中に Kiriha が再起動しました。終了してから再実行してください。");
                if (installRoot.Equals(StorageLayout.App(localAppData), StringComparison.OrdinalIgnoreCase))
                    StorageLayout.RelocateInstall(localAppData);
                else if (StorageLayout.UsesLegacyStorage(localAppData))
                    throw new IOException("旧インストールが残っています。先に既定の保存先へセットアップしてください。");
            }
            var exitCode = RunPayload(payload, installRoot is null ? args : InstallArguments.PayloadArguments(args, installRoot));
            if (!help && exitCode != 0)
                throw new IOException($"インストーラーが終了コード {exitCode} で終了しました。同じ Setup を再実行してください。移動済みのアプリは Kiriha\\App\\current に保持しています。");
            if (!help && exitCode == 0)
            {
                InstallRegistrationMigration.VerifyAndRepair(installRoot!, StorageLayout.Root(localAppData), currentUser);
                StorageLayout.ConfirmInstall(localAppData);
                SetupUserDataBackup.Commit(localAppData);
                if (automaticMigration)
                {
                    var executable = Path.Combine(installRoot!, "current", "Kiriha.exe");
                    if (restart is not null) restart(executable, restartArgs);
                    else
                    {
                        var start = new ProcessStartInfo(executable) { UseShellExecute = false,
                            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
                        foreach (var argument in restartArgs) start.ArgumentList.Add(argument);
                        using var process = Process.Start(start) ?? throw new IOException("保存先移行後のKirihaを起動できません。");
                    }
                }
            }
            if (help) Console.WriteLine(StartupErrorReporter.ReadText("Text.Setup.LaunchArgumentsUnsupported"));
            return exitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"セットアップを安全に開始できませんでした。同じ Setup を再実行してください。移動済みのアプリは Kiriha\\App\\current に保持しています: {ex}");
            // 自動移行では元アプリが既に終了している場合がある。失敗を無表示にしない。
            if ((!silent || automaticMigration) && mutexPrefix == @"Local\Kiriha") StartupErrorReporter.Show("Text.Setup.Failed", ex);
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

    private static string[] InstallRoots(string root, string local)
        => root.Equals(StorageLayout.App(local), StringComparison.OrdinalIgnoreCase)
            ? [root, StorageLayout.Root(local), StorageLayout.Staging(local)] : [root];

    private static MutexLease StopAndLockApplication(string[] installRoots, string instanceMutex)
    {
        foreach (var installRoot in installRoots) StopInstalledApplication(installRoot);
        // 更新後アプリの起動時点では、旧rootを作業ディレクトリにしたUpdate.exeが残る場合がある。
        using (var updaters = FindInstalledApplications(installRoots, updaters: true))
        {
            var timer = Stopwatch.StartNew();
            foreach (var updater in updaters.Items)
            {
                var result = WaitForSingleObject(updater.Handle, (uint)Math.Max(0, 30000 - (int)timer.ElapsedMilliseconds));
                if (result == WaitTimeout) throw new IOException("更新処理が終了していないため、保存先を移動しませんでした。");
                if (result != WaitObject0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "更新処理の終了を確認できません。");
            }
        }
        // 新版は Setup のゲートで待ち、旧版は既存の単一起動判定で終了する。
        return MutexLease.Acquire(instanceMutex);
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

    private sealed record InstalledProcess(SafeProcessHandle Handle, int Id, long Created);

    private sealed class InstalledProcesses : IDisposable
    {
        internal List<InstalledProcess> Items { get; } = [];
        public void Dispose()
        {
            foreach (var item in Items) item.Handle.Dispose();
        }
    }

    private static InstalledProcesses FindInstalledApplications(string installRoot) => FindInstalledApplications([installRoot]);

    private static unsafe InstalledProcesses FindInstalledApplications(string[] installRoots, bool updaters = false)
    {
        var result = new InstalledProcesses();
        try
        {
            var executables = installRoots.Select(root => Path.GetFullPath(updaters
                ? Path.Combine(root, "Update.exe") : Path.Combine(root, "current", "Kiriha.exe"))).ToArray();
            foreach (var executable in executables) StorageLayout.EnsureSafePath(executable);
            // 同名の他製品を全列挙すると、無関係な保護プロセスの照会拒否でも停止してしまう。
            // 実際の対象ファイルを使用中のPIDだけを取得し、保持したハンドルで識別情報を再確認する。
            foreach (var process in RestartManagerProcesses.Find(executables))
            {
                // ハンドルを閉じるまで PID の再利用と別プロセスへの終了要求を防ぐ。
                var handle = OpenProcess(0x00100000 | 0x1000, 0, process.ProcessId);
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
                    if (GetProcessTimes(handle, out var created, out _, out _, out _) == 0)
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), "Kiriha の開始時刻を確認できません。");
                    if (created != process.CreationTime) continue; // 終了後に PID が再利用された。
                    var length = 32768u;
                    var buffer = new char[length];
                    fixed (char* path = buffer)
                    {
                        if (QueryFullProcessImageNameW(handle, 0, path, ref length) == 0)
                            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Kiriha の実行パスを確認できません。");
                    }
                    if (!executables.Contains(Path.GetFullPath(new string(buffer, 0, (int)length)), StringComparer.OrdinalIgnoreCase))
                        continue;
                    result.Items.Add(new(handle, process.ProcessId, created));
                    retained = true;
                }
                finally { if (!retained) handle.Dispose(); }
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
            // 自動移行の元アプリは画面を作らず、Setup起動直後に自然終了する。
            // ウィンドウがない場合も下のハンドル待機で同じ上限時間だけ終了を待つ。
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
