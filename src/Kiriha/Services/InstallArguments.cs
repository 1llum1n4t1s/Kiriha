namespace Kiriha.Services;

internal static class InstallArguments
{
    internal static string[] PayloadArguments(string[] args, string root)
    {
        var forwarded = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--") break;
            if (args[i] is "-t" or "--installto") { i++; continue; }
            if (args[i].StartsWith("--installto=", StringComparison.Ordinal)) continue;
            forwarded.Add(args[i]);
        }
        forwarded.Add("--installto");
        forwarded.Add(root);
        if (args.Contains("--")) forwarded.Add("--");
        return forwarded.ToArray();
    }

    internal static string ParseInstallRoot(string[] args, string localAppData)
    {
        if (!Path.IsPathFullyQualified(localAppData))
            throw new IOException("ユーザーデータの基点が絶対パスではありません。");
        var root = StorageLayout.App(localAppData);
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
        if (root.Equals(StorageLayout.Root(localAppData), StringComparison.OrdinalIgnoreCase)) root = StorageLayout.App(localAppData);
        var data = Path.Combine(StorageLayout.Root(localAppData), "UserData");
        if (IsWithin(data, root) || IsWithin(root, data))
            throw new IOException("インストール先がユーザーデータの保存先と重なっています。");
        var backups = Path.GetFullPath(Path.Combine(localAppData, "Kiriha.SetupData"));
        if (IsWithin(backups, root) || IsWithin(root, backups))
            throw new IOException("インストール先がセットアップ保全の保存先と重なっています。");
        var nestedBackups = Path.Combine(StorageLayout.Root(localAppData), "SetupData");
        var flatData = Path.Combine(localAppData, "Kiriha.UserData");
        var staging = StorageLayout.Staging(localAppData);
        if (IsWithin(nestedBackups, root) || IsWithin(root, nestedBackups) || IsWithin(flatData, root) || IsWithin(root, flatData)
            || IsWithin(staging, root) || IsWithin(root, staging))
            throw new IOException("インストール先がユーザーデータまたは保全先と重なっています。");
        var oldData = Path.GetFullPath(Path.Combine(localAppData, "Kagayoi", "Kiriha"));
        var oldBackups = Path.GetFullPath(Path.Combine(localAppData, "Kagayoi", "Kiriha.SetupData"));
        if (IsWithin(oldData, root) || IsWithin(root, oldData)
            || IsWithin(oldBackups, root) || IsWithin(root, oldBackups))
            throw new IOException("インストール先が移行前のユーザーデータや保全先と重なっています。");
        StorageLayout.EnsureSafePath(root);
        return root;
    }

    private static bool IsWithin(string path, string root)
        => path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

}
