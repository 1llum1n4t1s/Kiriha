using System.Diagnostics;

namespace Kiriha.Services;

internal static class TrustedProcessLauncher
{
    private static readonly char[] CmdShellMetaChars = ['&', '|', '<', '>', '\n', '\r'];

    public static void Start(
        string fileName, IEnumerable<string> arguments, string workingDirectory, bool runAsAdmin = false)
    {
        Process.Start(CreateStartInfo(fileName, arguments, workingDirectory, runAsAdmin, hidden: false))?.Dispose();
    }

    public static async Task<int> RunAndWaitAsync(
        string fileName, IEnumerable<string> arguments, string workingDirectory, bool runAsAdmin,
        CancellationToken cancellationToken = default)
    {
        using var process = Process.Start(
                CreateStartInfo(fileName, arguments, workingDirectory, runAsAdmin, hidden: true))
            ?? throw new InvalidOperationException($"プロセスを起動できませんでした: {fileName}");
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }

    internal static ProcessStartInfo CreatePipedStartInfo(
        string executable, IEnumerable<string> arguments, string workingDirectory, bool redirectInput, bool redirectOutput)
    {
        if (!Path.IsPathFullyQualified(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"実行ファイルは絶対パスで指定してください: {executable}");
        }

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            KillOnParentExit = true,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = redirectOutput,
            RedirectStandardError = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        if (redirectOutput)
        {
            info.StandardOutputEncoding = System.Text.Encoding.UTF8;
        }

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    internal static ProcessStartInfo CreateStartInfo(
        string fileName, IEnumerable<string> arguments, string workingDirectory, bool runAsAdmin, bool hidden)
    {
        var executable = ResolveExecutable(fileName);
        var args = arguments.ToArray();

        var isBatch = executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                      || executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        if (isBatch && Array.Exists(args, a => a.IndexOfAny(CmdShellMetaChars) >= 0))
        {
            throw new InvalidOperationException(
                $"安全でない文字を含む引数のため、バッチファイルの起動を中止しました: {executable}");
        }

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            WorkingDirectory = workingDirectory,
            Verb = runAsAdmin ? "runas" : string.Empty,
        };
        if (hidden)
        {
            info.WindowStyle = ProcessWindowStyle.Hidden;
        }
        if (Path.GetFileName(executable).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
            && Array.Exists(args, a => a.IndexOfAny([',', '=']) >= 0 && !a.Any(char.IsWhiteSpace)))
        {
            info.Arguments = string.Join(' ', args.Select(QuoteExplorerArgument));
            return info;
        }

        foreach (var argument in args)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    private static string QuoteExplorerArgument(string argument)
    {
        if (argument.Contains('"'))
        {
            throw new InvalidOperationException($"引用符を含む引数は渡せません: {argument}");
        }

        var trailing = argument.Length - argument.TrimEnd('\\').Length;
        return $"\"{argument}{new string('\\', trailing)}\"";
    }

    private static string ResolveExecutable(string fileName)
        => ResolveExecutable(
            fileName,
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATHEXT"));

    internal static string ResolveExecutable(string fileName, string? pathVariable, string? pathExtVariable)
    {
        var systemDirectory = Environment.SystemDirectory;
        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var trustedSystemPath = fileName.ToLowerInvariant() switch
        {
            "cmd.exe" => Path.Combine(systemDirectory, "cmd.exe"),
            "notepad.exe" => Path.Combine(systemDirectory, "notepad.exe"),
            "powershell.exe" => Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            "icacls.exe" => Path.Combine(systemDirectory, "icacls.exe"),
            "explorer.exe" => Path.Combine(windowsDirectory, "explorer.exe"),
            "wt.exe" => Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "wt.exe"),
            _ => null,
        };
        if (trustedSystemPath is not null)
        {
            return File.Exists(trustedSystemPath)
                ? trustedSystemPath
                : throw new FileNotFoundException($"実行ファイルが見つかりません: {trustedSystemPath}");
        }

        if (Path.IsPathRooted(fileName) && File.Exists(fileName))
        {
            return Path.GetFullPath(fileName);
        }

        var extensions = Path.HasExtension(fileName)
            ? [""]
            : (pathExtVariable ?? ".EXE;.CMD;.BAT")
                .Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var directory in (pathVariable ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory.Trim().Trim('"'), fileName + extension);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        throw new FileNotFoundException($"実行ファイルが見つかりません: {fileName}");
    }
}
