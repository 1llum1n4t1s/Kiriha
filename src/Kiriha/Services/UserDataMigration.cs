using System.Security.Cryptography;
using System.Text;

namespace Kiriha.Services;

/// <summary>インストール先と共有していた旧データを、削除されない専用の保存先へ保全する。</summary>
internal static class UserDataMigration
{
    private static readonly HashSet<string> StateFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "settings.json", "settings.json.bak", "folder-views.json", "folder-views.json.bak"
    };

    internal static string GetDataDirectory(string localAppData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localAppData);
        if (!Path.IsPathFullyQualified(localAppData))
            throw StartupErrorReporter.Tag(new ArgumentException("ユーザーデータの基点が絶対パスではありません。", nameof(localAppData)));
        return StorageLayout.Data(localAppData);
    }

    /// <summary>原本と移行先の既存ファイルは変更しない。失敗時は起動せず、次回同じ処理を再開する。</summary>
    internal static void Migrate(string legacyDirectory, string dataDirectory)
        => Migrate(legacyDirectory, dataDirectory, allFiles: false);

    internal static void MigrateAll(string legacyDirectory, string dataDirectory)
        => Migrate(legacyDirectory, dataDirectory, allFiles: true);

    internal static void MigrateInstallState(string legacyDirectory, string dataDirectory)
        => Migrate(legacyDirectory, dataDirectory, allFiles: false, allowChild: true);

    private static void Migrate(string legacyDirectory, string dataDirectory, bool allFiles, bool allowChild = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        if (!Path.IsPathFullyQualified(legacyDirectory) || !Path.IsPathFullyQualified(dataDirectory))
            throw StartupErrorReporter.Tag(new ArgumentException("ユーザーデータの移行には絶対パスが必要です。"));
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(legacyDirectory));
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        if (StorageLayout.IsWithin(source, destination) || (StorageLayout.IsWithin(destination, source) && !allowChild))
            throw StartupErrorReporter.Tag(new IOException("旧データと新データの保存先が同じ、または入れ子になっています。"));

        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(destination.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Global\Kiriha.UserDataMigration." + identity);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw StartupErrorReporter.Tag(new IOException("別のプロセスがユーザーデータを移行しています。"), "Text.Startup.Detail.Busy");

            EnsureSafePath(source);
            EnsureSafePath(destination);
            Directory.CreateDirectory(destination);
            EnsureSafePath(destination);
            var sourceAttributes = GetAttributesOrNull(source);
            if (sourceAttributes is null) return;
            if ((sourceAttributes.Value & FileAttributes.Directory) == 0)
                throw StartupErrorReporter.Tag(new IOException("旧データの保存先がフォルダーではありません。"), "Text.Startup.Detail.NotFolder", source);

            MigrateFiles(source, destination, allFiles);
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
        }
    }

    private static void MigrateFiles(string source, string destination, bool allFiles)
    {
        var files = EnumerateFiles(source, allFiles);
        var opened = new List<(string RelativePath, FileStream Stream)>();
        var staged = new List<(string TemporaryPath, string TargetPath)>();
        try
        {
            foreach (var relative in files)
            {
                var target = Path.Combine(destination, relative);
                EnsureSafePath(target);
                var attributes = GetAttributesOrNull(target);
                if (attributes is not null)
                {
                    if ((attributes.Value & FileAttributes.Directory) != 0)
                        throw StartupErrorReporter.Tag(new IOException($"データファイルの移行先にフォルダーがあります: {target}"),
                            "Text.Startup.Detail.NotFile", target);
                    continue;
                }
                var original = Path.Combine(source, relative);
                EnsureSafePath(original);
                opened.Add((relative, new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read)));
            }

            foreach (var (relative, original) in opened)
            {
                var target = Path.Combine(destination, relative);
                var parent = Path.GetDirectoryName(target)!;
                EnsureSafePath(target);
                Directory.CreateDirectory(parent);
                EnsureSafePath(parent);
                var temporary = Path.Combine(parent, ".kiriha-migration-" + Guid.NewGuid().ToString("N") + ".tmp");
                staged.Add((temporary, target));
                using var copy = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                original.CopyTo(copy);
                copy.Flush(flushToDisk: true);
                original.Position = 0;
                copy.Position = 0;
                if (!SHA256.HashData(original).AsSpan().SequenceEqual(SHA256.HashData(copy)))
                    throw StartupErrorReporter.Tag(new IOException($"ユーザーデータのコピー内容が一致しません: {relative}"),
                        "Text.Startup.Detail.SourceChanged", source);
            }

            if (!files.SequenceEqual(EnumerateFiles(source, allFiles), StringComparer.OrdinalIgnoreCase))
                throw StartupErrorReporter.Tag(new IOException("移行中に旧データのファイル構成が変更されました。"),
                    "Text.Startup.Detail.SourceChanged", source);

            foreach (var (temporary, target) in staged)
            {
                EnsureSafePath(target);
                var attributes = GetAttributesOrNull(target);
                if (attributes is null) File.Move(temporary, target, overwrite: false);
                else if ((attributes.Value & FileAttributes.Directory) != 0)
                    throw StartupErrorReporter.Tag(new IOException($"データファイルの移行先にフォルダーがあります: {target}"),
                        "Text.Startup.Detail.NotFile", target);
            }
            if (!files.SequenceEqual(EnumerateFiles(source, allFiles), StringComparer.OrdinalIgnoreCase))
                throw StartupErrorReporter.Tag(new IOException("移行中に旧データのファイル構成が変更されました。"),
                    "Text.Startup.Detail.SourceChanged", source);
        }
        finally
        {
            foreach (var (_, stream) in opened) stream.Dispose();
            foreach (var (temporary, _) in staged)
            {
                EnsureSafePath(temporary);
                File.Delete(temporary);
            }
        }
    }

    private static string[] EnumerateDataFiles(string source)
    {
        EnsureSafePath(source);
        var files = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            var name = Path.GetFileName(entry);
            if (StateFiles.Contains(name) || IsCorruptFile(name))
            {
                EnsureRegularFile(entry);
                files.Add(name);
            }
            else if (name.Equals("logs", StringComparison.OrdinalIgnoreCase))
            {
                EnsureSafePath(entry);
                if ((File.GetAttributes(entry) & FileAttributes.Directory) == 0)
                    throw StartupErrorReporter.Tag(new IOException("旧ログの保存先がフォルダーではありません。"), "Text.Startup.Detail.NotFolder", entry);
                EnumerateLogs(source, entry, files);
            }
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files.ToArray();
    }

    private static string[] EnumerateFiles(string source, bool allFiles)
    {
        if (!allFiles) return EnumerateDataFiles(source);
        EnsureSafePath(source);
        var files = new List<string>();
        EnumerateLogs(source, source, files);
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files.ToArray();
    }

    private static void EnumerateLogs(string source, string directory, List<string> files)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            EnsureSafePath(entry);
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) != 0) EnumerateLogs(source, entry, files);
            else files.Add(Path.GetRelativePath(source, entry));
        }
    }

    private static bool IsCorruptFile(string name)
        => name.StartsWith("settings-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".corrupt.json", StringComparison.OrdinalIgnoreCase);

    private static void EnsureRegularFile(string path)
    {
        EnsureSafePath(path);
        if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
            throw StartupErrorReporter.Tag(new IOException($"旧データファイルがフォルダーになっています: {path}"), "Text.Startup.Detail.NotFile", path);
    }

    private static FileAttributes? GetAttributesOrNull(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void EnsureSafePath(string path)
        => StorageLayout.EnsureNoLink(path, "リンクを経由するユーザーデータは自動移行できません");
}
