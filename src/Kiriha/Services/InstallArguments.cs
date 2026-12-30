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
            throw StartupErrorReporter.Tag(new IOException("ユーザーデータの基点が絶対パスではありません。"));
        var root = StorageLayout.App(localAppData);
        var hasTarget = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                if (i + 1 < args.Length)
                    throw new ArgumentException(StartupErrorReporter.ReadText("Text.Setup.LaunchArgumentsUnsupported"));
                break;
            }
            if (arg is "-s" or "--silent" or "-v" or "--verbose") continue;
            if (arg is "-l" or "--log")
            {
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith('-'))
                    throw InvalidArgument("セットアップログの保存先がありません。", arg);
                continue;
            }
            if (arg.StartsWith("--log=", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(arg[6..])) throw InvalidArgument("セットアップログの保存先がありません。", arg);
                continue;
            }
            string value;
            if (arg is "-t" or "--installto")
            {
                if (++i >= args.Length || args[i].StartsWith('-'))
                    throw InvalidArgument("インストール先の指定がありません。", arg);
                value = args[i];
            }
            else if (arg.StartsWith("--installto=", StringComparison.Ordinal)) value = arg[12..];
            else throw InvalidArgument($"保全手順が判断できないセットアップ引数です: {arg}", arg);
            if (hasTarget || string.IsNullOrWhiteSpace(value))
                throw InvalidArgument("インストール先の指定が重複、または空です。", arg);
            root = Path.GetFullPath(value);
            hasTarget = true;
        }
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (root.Equals(StorageLayout.Root(localAppData), StringComparison.OrdinalIgnoreCase)) root = StorageLayout.App(localAppData);
        var data = Path.Combine(StorageLayout.Root(localAppData), "UserData");
        if (StorageLayout.IsWithin(data, root) || StorageLayout.IsWithin(root, data))
            throw Overlap("インストール先がユーザーデータの保存先と重なっています。", root);
        var backups = Path.GetFullPath(Path.Combine(localAppData, "Kiriha.SetupData"));
        if (StorageLayout.IsWithin(backups, root) || StorageLayout.IsWithin(root, backups))
            throw Overlap("インストール先がセットアップ保全の保存先と重なっています。", root);
        var nestedBackups = Path.Combine(StorageLayout.Root(localAppData), "SetupData");
        var flatData = Path.Combine(localAppData, "Kiriha.UserData");
        var staging = StorageLayout.Staging(localAppData);
        if (StorageLayout.IsWithin(nestedBackups, root) || StorageLayout.IsWithin(root, nestedBackups)
            || StorageLayout.IsWithin(flatData, root) || StorageLayout.IsWithin(root, flatData)
            || StorageLayout.IsWithin(staging, root) || StorageLayout.IsWithin(root, staging))
            throw Overlap("インストール先がユーザーデータまたは保全先と重なっています。", root);
        var oldData = Path.GetFullPath(Path.Combine(localAppData, "Kagayoi", "Kiriha"));
        var oldBackups = Path.GetFullPath(Path.Combine(localAppData, "Kagayoi", "Kiriha.SetupData"));
        if (StorageLayout.IsWithin(oldData, root) || StorageLayout.IsWithin(root, oldData)
            || StorageLayout.IsWithin(oldBackups, root) || StorageLayout.IsWithin(root, oldBackups))
            throw Overlap("インストール先が移行前のユーザーデータや保全先と重なっています。", root);
        StorageLayout.EnsureSafePath(root);
        return root;
    }

    private static ArgumentException InvalidArgument(string message, string argument)
        => StartupErrorReporter.Tag(new ArgumentException(message), "Text.Startup.Detail.InvalidArguments", argument);

    private static IOException Overlap(string message, string root)
        => StartupErrorReporter.Tag(new IOException(message), "Text.Startup.Detail.InstallOverlap", root);
}
