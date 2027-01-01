namespace Kiriha.Services;

internal static class StorageLayout
{
    internal static string Root(string local) => Path.GetFullPath(Path.Combine(local, "Kiriha"));
    internal static string App(string local) => Path.Combine(Root(local), "App");
    internal static string Staging(string local) => Path.GetFullPath(Path.Combine(local, "Kiriha.InstallMigration"));
    internal static string Marker(string local) => Path.Combine(Root(local), "storage-layout.txt");

    internal static bool UsesLegacyStorage(string local)
    {
        EnsureSafePath(Root(local));
        EnsureSafePath(Staging(local));
        EnsureSafePath(Marker(local));
        if (Directory.Exists(Marker(local))) throw StartupErrorReporter.Tag(new IOException("保存先の移行記録がファイルではありません。"));
        if (File.Exists(Marker(local)))
        {
            if (File.ReadAllText(Marker(local)) != "1") throw StartupErrorReporter.Tag(new IOException("保存先の移行記録が不正です。"));
            return false;
        }
        return File.Exists(Path.Combine(Root(local), "Update.exe"))
            || Directory.Exists(Staging(local))
            || (Directory.Exists(App(local)) && (HasSeparateBackups(local) || !Directory.Exists(Path.Combine(Root(local), "SetupData"))));
    }

    internal static bool HasSeparateBackups(string local)
        => Directory.Exists(Path.Combine(Root(local), "SetupData")) && Directory.Exists(Path.Combine(local, "Kiriha.SetupData"));

    internal static string Data(string local) => UsesLegacyStorage(local)
        ? Path.GetFullPath(Path.Combine(local, "Kiriha.UserData")) : Path.Combine(Root(local), "UserData");
    internal static string Backup(string local) => UsesLegacyStorage(local)
        ? Path.GetFullPath(Path.Combine(local, "Kiriha.SetupData")) : Path.Combine(Root(local), "SetupData");

    internal static void RelocateInstall(string local)
    {
        var root = Root(local);
        var staging = Staging(local);
        var app = App(local);
        EnsureSafePath(root);
        EnsureSafePath(staging);
        EnsureSafePath(app);
        if (File.Exists(Path.Combine(root, "Update.exe")))
        {
            if (Directory.Exists(staging) || File.Exists(staging)
                || new[] { "App", "UserData", "SetupData" }.Any(name => Directory.Exists(Path.Combine(root, name)) || File.Exists(Path.Combine(root, name))))
                throw StartupErrorReporter.Tag(new IOException("旧インストール先に新保存先または移行中のデータが存在します。"),
                    "Text.Startup.Detail.DuplicateData", root + "\n" + staging);
            EnsureSafeTree(root);
            Directory.Move(root, staging);
        }
        if (!Directory.Exists(staging))
        {
            if (File.Exists(staging))
                throw StartupErrorReporter.Tag(new IOException("移行中の保存先がフォルダーではありません。"), "Text.Startup.Detail.NotFolder", staging);
            return;
        }
        if (Directory.Exists(app) || File.Exists(app))
            throw StartupErrorReporter.Tag(new IOException("旧インストールと移行先が両方あります。"), "Text.Startup.Detail.DuplicateData", staging + "\n" + app);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw StartupErrorReporter.Tag(new IOException("インストール移行中に親フォルダーへ別のデータが作成されました。"),
                "Text.Startup.Detail.DuplicateData", root + "\n" + staging);
        EnsureSafeTree(staging);
        Directory.CreateDirectory(root);
        Directory.Move(staging, app);
    }

    internal static void ConfirmInstall(string local)
    {
        var root = Root(local);
        var marker = Marker(local);
        EnsureSafePath(root);
        Directory.CreateDirectory(root);
        EnsureSafePath(root);
        var temporary = Path.Combine(root, ".storage-layout." + Guid.NewGuid().ToString("N") + ".tmp");
        EnsureSafePath(temporary);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte((byte)'1');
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
                Console.Error.WriteLine($"保存先の移行記録の一時ファイルを削除できませんでした: {ex.Message}");
            }
        }
    }

    internal static bool IsWithin(string path, string root)
        => path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

    internal static void EnsureSafeTree(string directory) => EnsureSafeTree(directory, EnsureSafePath);

    internal static void EnsureSafeTree(string directory, Action<string> ensure)
    {
        ensure(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            ensure(entry);
            if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0) EnsureSafeTree(entry, ensure);
        }
    }

    internal static void EnsureNoLink(string path, string linkMessage)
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
                throw StartupErrorReporter.Tag(new IOException($"{linkMessage}: {current}"), "Text.Startup.Detail.LinkedPath", current);
        }
    }

    internal static void EnsureSafePath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw StartupErrorReporter.Tag(new IOException("保存先には絶対パスが必要です。"));
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw StartupErrorReporter.Tag(new IOException($"リンクを経由する保存先は使用できません: {current}"),
                        "Text.Startup.Detail.LinkedPath", current);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
