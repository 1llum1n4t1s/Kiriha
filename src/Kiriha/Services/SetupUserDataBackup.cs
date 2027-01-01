using System.Security.Cryptography;
using System.Text;

namespace Kiriha.Services;

internal static class SetupUserDataBackup
{
    private const string CompleteMarker = "legacy-migration-complete.txt";
    private const string RelocationMarker = "kagayoi-data-relocated.txt";
    private const string RelocatedData = "relocated-user-data";

    internal static void Initialize(string localAppData)
    {
        var root = GetBackupRoot(localAppData);
        WithStorageLock(localAppData, root, () =>
        {
            EnsureSafePath(root);
            var complete = IsLegacyMigrationComplete(root);
            var pending = ReadMarker(root, "pending.txt");
            if (!complete)
                MigrateInstallState(localAppData, UserDataMigration.GetDataDirectory(localAppData));
            CommitPending(localAppData, root, pending);
            if (!complete && pending is null) WriteMarker(root, CompleteMarker, "1");
        });
    }

    internal static void Prepare(string localAppData)
    {
        if (StorageLayout.HasSeparateBackups(localAppData))
            throw StartupErrorReporter.Tag(new IOException("旧・新の複数のセットアップ保全先があります。両方のデータを確認してください。"),
                "Text.Startup.Detail.DuplicateData",
                Path.Combine(localAppData, "Kiriha.SetupData") + "\n" + Path.Combine(StorageLayout.Root(localAppData), "SetupData"));
        var root = GetBackupRoot(localAppData);
        WithStorageLock(localAppData, root, () =>
        {
            EnsureSafePath(root);
            Directory.CreateDirectory(root);
            EnsureSafePath(root);
            var pending = ReadMarker(root, "pending.txt");
            var complete = IsLegacyMigrationComplete(root);
            if (complete && pending is null) return;
            var identity = Guid.NewGuid().ToString("N");
            var snapshot = Path.Combine(root, identity);

            if (!complete) MigrateInstallState(localAppData, snapshot);
            else
            {
                EnsureSafePath(snapshot);
                Directory.CreateDirectory(snapshot);
                EnsureSafePath(snapshot);
            }
            if (pending is not null) UserDataMigration.Migrate(Path.Combine(root, pending), snapshot);
            WriteMarker(root, "pending.txt", identity);
        });
    }

    internal static void Commit(string localAppData)
    {
        var root = GetBackupRoot(localAppData);
        WithStorageLock(localAppData, root, () =>
        {
            EnsureSafePath(root);
            if (!Directory.Exists(root))
            {
                if (File.Exists(root))
                    throw StartupErrorReporter.Tag(new IOException("セットアップ保全先がフォルダーではありません。"), "Text.Startup.Detail.NotFolder", root);
                return;
            }
            var pending = ReadMarker(root, "pending.txt");
            _ = IsLegacyMigrationComplete(root);
            CommitPending(localAppData, root, pending);
        });
    }

    private static void CommitPending(string localAppData, string root, string? pending)
    {
        if (pending is null) return;
        UserDataMigration.Migrate(Path.Combine(root, pending), UserDataMigration.GetDataDirectory(localAppData));
        WriteMarker(root, CompleteMarker, "1");
        try { WriteMarker(root, "last-success.txt", pending); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"最後の保全先を記録できませんでした（保全データ: {Path.Combine(root, pending)}）: {ex.Message}");
        }
        var marker = Path.Combine(root, "pending.txt");
        EnsureSafePath(marker);
        File.Delete(marker);
    }

    private static bool IsLegacyMigrationComplete(string root) => IsComplete(root, CompleteMarker);

    private static void MigrateInstallState(string local, string destination)
    {
        UserDataMigration.MigrateInstallState(StorageLayout.Root(local), destination);
        if (Directory.Exists(StorageLayout.App(local)))
            UserDataMigration.MigrateInstallState(StorageLayout.App(local), destination);
        if (Directory.Exists(StorageLayout.Staging(local)))
            UserDataMigration.MigrateInstallState(StorageLayout.Staging(local), destination);
    }

    private static bool IsComplete(string root, string name)
    {
        var marker = Path.Combine(root, name);
        EnsureSafePath(marker);
        try
        {
            using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != 1 || stream.ReadByte() != '1')
                throw StartupErrorReporter.Tag(new IOException("旧データ移行の完了記録が不正です。"));
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string GetBackupRoot(string localAppData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localAppData);
        if (!Path.IsPathFullyQualified(localAppData))
            throw StartupErrorReporter.Tag(new ArgumentException("ユーザーデータの基点が絶対パスではありません。", nameof(localAppData)));
        return StorageLayout.Backup(localAppData);
    }

    private static void WithStorageLock(string localAppData, string root, Action action)
    {
        var oldRoot = Path.GetFullPath(Path.Combine(localAppData, "Kagayoi", "Kiriha.SetupData"));
        var flatRoot = Path.GetFullPath(Path.Combine(localAppData, "Kiriha.SetupData"));
        WithLock(oldRoot, () => WithLock(flatRoot, () => WithLock(root, () =>
        {
            if (!root.Equals(flatRoot, StringComparison.OrdinalIgnoreCase))
            {
                AdoptBackupRoot(oldRoot, flatRoot, root);
                RelocateStorage(Path.Combine(localAppData, "Kiriha.UserData"), flatRoot, root,
                    UserDataMigration.GetDataDirectory(localAppData), "flat-data-relocated.txt", "relocated-flat-user-data", removeParent: false);
            }
            RelocateStorage(Path.Combine(localAppData, "Kagayoi", "Kiriha"), oldRoot, root,
                UserDataMigration.GetDataDirectory(localAppData), RelocationMarker, RelocatedData, removeParent: true);
            action();
        })));
    }

    private static void AdoptBackupRoot(string oldRoot, string flatRoot, string root)
    {
        var existing = new List<string>();
        foreach (var candidate in new[] { oldRoot, flatRoot, root })
        {
            EnsureSafePath(candidate);
            if (File.Exists(candidate))
                throw StartupErrorReporter.Tag(new IOException("セットアップ保全先がフォルダーではありません。"), "Text.Startup.Detail.NotFolder", candidate);
            if (!Directory.Exists(candidate)) continue;
            EnsureSafeTree(candidate);
            existing.Add(candidate);
        }
        if (existing.Count > 1)
            throw StartupErrorReporter.Tag(new IOException("旧・新の複数のセットアップ保全先があります。両方のデータを確認してください。"),
                "Text.Startup.Detail.DuplicateData", string.Join("\n", existing));
        if (existing.Count == 0 || existing[0].Equals(root, StringComparison.OrdinalIgnoreCase)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        EnsureSafePath(root);
        Directory.Move(existing[0], root);
    }

    private static void RelocateStorage(string oldData, string oldRoot, string root, string data,
        string relocationMarker, string relocatedData, bool removeParent)
    {
        EnsureSafePath(oldRoot);
        EnsureSafePath(root);
        if (Directory.Exists(oldRoot))
        {
            if (Directory.Exists(root) || File.Exists(root))
                throw StartupErrorReporter.Tag(new IOException("旧・新両方にセットアップ保全先があります。両方のデータを確認してください。"),
                    "Text.Startup.Detail.DuplicateData", oldRoot + "\n" + root);
            EnsureSafeTree(oldRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(root)!);
            Directory.Move(oldRoot, root);
        }
        else if (File.Exists(oldRoot))
            throw StartupErrorReporter.Tag(new IOException("旧セットアップ保全先がフォルダーではありません。"), "Text.Startup.Detail.NotFolder", oldRoot);

        var snapshot = Path.Combine(root, relocatedData);
        EnsureSafePath(oldData);
        EnsureSafePath(data);
        EnsureSafePath(snapshot);
        if (IsComplete(root, relocationMarker))
        {
            if (removeParent) RemoveEmptyOldParent(oldRoot);
            return;
        }

        if (Directory.Exists(oldData))
        {
            EnsureSafeTree(oldData);
            if (!Directory.Exists(data) && !File.Exists(data) && !Directory.Exists(snapshot) && !File.Exists(snapshot))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(data)!);
                Directory.Move(oldData, data);
                WriteMarker(root, relocationMarker, "1");
                if (removeParent) RemoveEmptyOldParent(oldRoot);
                return;
            }

            if (Directory.Exists(snapshot) || File.Exists(snapshot))
                throw StartupErrorReporter.Tag(new IOException("移行元と移行中の保全データが両方あります。両方のデータを確認してください。"),
                    "Text.Startup.Detail.DuplicateData", oldData + "\n" + snapshot);
            Directory.CreateDirectory(root);
            EnsureSafePath(root);
            Directory.Move(oldData, snapshot);
        }
        else if (File.Exists(oldData))
            throw StartupErrorReporter.Tag(new IOException("旧ユーザーデータの保存先がフォルダーではありません。"), "Text.Startup.Detail.NotFolder", oldData);

        if (Directory.Exists(snapshot))
        {
            UserDataMigration.MigrateAll(snapshot, data);
            WriteMarker(root, relocationMarker, "1");
        }
        else if (File.Exists(snapshot))
            throw StartupErrorReporter.Tag(new IOException("移行中の保全データがフォルダーではありません。"), "Text.Startup.Detail.NotFolder", snapshot);
        if (removeParent) RemoveEmptyOldParent(oldRoot);
    }

    private static void RemoveEmptyOldParent(string oldRoot)
    {
        var parent = Path.GetDirectoryName(oldRoot)!;
        EnsureSafePath(parent);
        try { Directory.Delete(parent, recursive: false); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void EnsureSafeTree(string directory) => StorageLayout.EnsureSafeTree(directory, EnsureSafePath);

    private static void WithLock(string root, Action action)
    {
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Global\Kiriha.SetupUserDataBackup." + identity);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw StartupErrorReporter.Tag(new IOException("別のプロセスがセットアップ用データを保全しています。"), "Text.Startup.Detail.Busy");
            action();
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
        }
    }

    private static string? ReadMarker(string root, string name)
    {
        var marker = Path.Combine(root, name);
        EnsureSafePath(marker);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(marker); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if ((attributes & FileAttributes.Directory) != 0)
            throw StartupErrorReporter.Tag(new IOException("セットアップ保全の記録がファイルではありません。"));
        using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != 32) throw StartupErrorReporter.Tag(new IOException("セットアップ保全の記録が不正です。"));
        using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false);
        var identity = reader.ReadToEnd();
        if (!Guid.TryParseExact(identity, "N", out var guid))
            throw StartupErrorReporter.Tag(new IOException("セットアップ保全の記録が不正です。"));
        identity = guid.ToString("N");
        var snapshot = Path.Combine(root, identity);
        EnsureSafePath(snapshot);
        if (!Directory.Exists(snapshot)) throw StartupErrorReporter.Tag(new IOException("セットアップ保全データが見つかりません。"));
        return identity;
    }

    private static void WriteMarker(string root, string name, string identity)
    {
        EnsureSafePath(root);
        Directory.CreateDirectory(root);
        EnsureSafePath(root);
        var marker = Path.Combine(root, name);
        var temporary = Path.Combine(root, "." + Guid.NewGuid().ToString("N") + ".tmp");
        EnsureSafePath(temporary);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.ASCII.GetBytes(identity));
                stream.Flush(flushToDisk: true);
            }
            EnsureSafePath(marker);
            File.Move(temporary, marker, overwrite: true);
        }
        finally
        {
            try
            {
                EnsureSafePath(temporary);
                File.Delete(temporary);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"セットアップ保全の一時記録を削除できませんでした: {ex.Message}");
            }
        }
    }

    private static void EnsureSafePath(string path)
        => StorageLayout.EnsureNoLink(path, "リンクを経由する保存先はセットアップ保全に使用できません");
}
