using System.Security.Cryptography;
using System.Text;

namespace Kiriha.Services;

/// <summary>セットアップの成否をまたいで旧データを保持し、成功後にだけ新しい保存先へ補完する。</summary>
internal static class SetupUserDataBackup
{
    private const string CompleteMarker = "legacy-migration-complete.txt";

    internal static void Initialize(string localAppData)
    {
        var root = GetBackupRoot(localAppData);
        WithLock(root, () =>
        {
            EnsureSafePath(root);
            var complete = IsLegacyMigrationComplete(root);
            var pending = ReadMarker(root, "pending.txt");
            if (!complete)
                UserDataMigration.Migrate(Path.Combine(localAppData, "Kiriha"), UserDataMigration.GetDataDirectory(localAppData));
            CommitPending(localAppData, root, pending);
            if (!complete && pending is null) WriteMarker(root, CompleteMarker, "1");
        });
    }

    internal static void Prepare(string localAppData)
    {
        var root = GetBackupRoot(localAppData);
        WithLock(root, () =>
        {
            EnsureSafePath(root);
            Directory.CreateDirectory(root);
            EnsureSafePath(root);
            var pending = ReadMarker(root, "pending.txt");
            var complete = IsLegacyMigrationComplete(root);
            if (complete && pending is null) return;
            var identity = Guid.NewGuid().ToString("N");
            var snapshot = Path.Combine(root, identity);

            // 再試行では現在の旧データを優先し、前回の保全分は不足したファイルだけを補う。
            // 全コピーのハッシュ照合が済むまで、前回の pending は変更しない。
            if (!complete) UserDataMigration.Migrate(Path.Combine(localAppData, "Kiriha"), snapshot);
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
        WithLock(root, () =>
        {
            EnsureSafePath(root);
            if (!Directory.Exists(root))
            {
                if (File.Exists(root)) throw new IOException("セットアップ保全先がフォルダーではありません。");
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
        // 既存の新データを優先する。失敗時は pending とスナップショットを残して再開する。
        UserDataMigration.Migrate(Path.Combine(root, pending), UserDataMigration.GetDataDirectory(localAppData));
        WriteMarker(root, CompleteMarker, "1");
        try { WriteMarker(root, "last-success.txt", pending); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 手動復旧用の索引だけで、確定済みの設定の起動を妨げない。実体は保持する。
            Console.Error.WriteLine($"最後の保全先を記録できませんでした（保全データ: {Path.Combine(root, pending)}）: {ex.Message}");
        }
        var marker = Path.Combine(root, "pending.txt");
        EnsureSafePath(marker);
        File.Delete(marker);
        // 最後に成功したスナップショットは手動復旧用に保持し、自動的には再導入しない。
    }

    private static bool IsLegacyMigrationComplete(string root)
    {
        var marker = Path.Combine(root, CompleteMarker);
        EnsureSafePath(marker);
        try
        {
            using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != 1 || stream.ReadByte() != '1')
                throw new IOException("旧データ移行の完了記録が不正です。");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string GetBackupRoot(string localAppData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localAppData);
        if (!Path.IsPathFullyQualified(localAppData))
            throw new ArgumentException("ユーザーデータの基点が絶対パスではありません。", nameof(localAppData));
        return Path.GetFullPath(Path.Combine(localAppData, "Kagayoi", "Kiriha.SetupData"));
    }

    private static void WithLock(string root, Action action)
    {
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Global\Kiriha.SetupUserDataBackup." + identity);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("別のプロセスがセットアップ用データを保全しています。");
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
            throw new IOException("セットアップ保全の記録がファイルではありません。");
        // 記録は GUID のみ。パスや余分な空白を受け入れず、保全ルートの外を参照しない。
        using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != 32) throw new IOException("セットアップ保全の記録が不正です。");
        using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false);
        var identity = reader.ReadToEnd();
        if (!Guid.TryParseExact(identity, "N", out var guid))
            throw new IOException("セットアップ保全の記録が不正です。");
        identity = guid.ToString("N");
        var snapshot = Path.Combine(root, identity);
        EnsureSafePath(snapshot);
        if (!Directory.Exists(snapshot)) throw new IOException("セットアップ保全データが見つかりません。");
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
    {
        var chain = new Stack<string>();
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            chain.Push(current);
        while (chain.TryPop(out var current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"リンクを経由する保存先はセットアップ保全に使用できません: {current}");
        }
    }
}
