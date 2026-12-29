using System.Diagnostics;

namespace Kiriha.Services;

/// <summary>閲覧中フォルダーを検索対象にせず、信頼できる実行ファイルだけを起動する。</summary>
internal static class TrustedProcessLauncher
{
    // cmd.exe の第2段解釈でコマンド連結・リダイレクトを許す文字。バッチファイル(.cmd/.bat)を起動すると
    // Windows は内部で cmd.exe を介するため、ArgumentList はこれらをエスケープできない（BatBadBut クラス）。
    private static readonly char[] CmdShellMetaChars = ['&', '|', '<', '>', '\n', '\r'];

    /// <param name="runAsAdmin">
    /// 管理者として起動する（ShellExecuteEx の "runas" verb）。昇格するのは<b>起動される側だけ</b>で、
    /// Kiriha 自身は通常権限のまま。エクスプローラーが非管理者のまま「管理者として実行」を出せるのと同じ仕組み。
    /// ユーザーが UAC を拒否すると <see cref="System.ComponentModel.Win32Exception"/>
    /// （<c>NativeErrorCode</c> = 1223 / ERROR_CANCELLED）が飛ぶので、呼び出し側はそれを失敗と区別する。
    /// </param>
    public static void Start(
        string fileName, IEnumerable<string> arguments, string workingDirectory, bool runAsAdmin = false)
    {
        Process.Start(CreateStartInfo(fileName, arguments, workingDirectory, runAsAdmin, hidden: false))?.Dispose();
    }

    /// <summary>起動して終了を待ち、終了コードを返す。窓は出さない。
    /// <paramref name="runAsAdmin"/> と UAC 取消（<see cref="System.ComponentModel.Win32Exception"/>、
    /// <c>NativeErrorCode</c> = 1223）の扱いは <see cref="Start"/> と同じ。</summary>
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

    /// <summary>標準入出力をつないで窓なしで動かすときの起動情報。実行ファイルは絶対パスだけを受け付ける。</summary>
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
            // 強制終了や異常終了でも、動画の読み書きをする子プロセスを残さない。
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

        // 解決先がバッチファイルの場合、外部由来のファイル名/パスに cmd メタ文字が含まれていると
        // 任意コマンド実行に化けうるため、そうした引数を含む起動は拒否する（多重防御）。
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
            // Verb は UseShellExecute = true が前提。空文字は「既定の verb」で従来どおりの起動になる。
            Verb = runAsAdmin ? "runas" : string.Empty,
        };
        if (hidden)
        {
            info.WindowStyle = ProcessWindowStyle.Hidden;
        }
        // explorer は「,」「=」を区切りと解釈するが、ArgumentList は空白の無い引数を引用符で囲まない。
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

        // 末尾の「\」は閉じ引用符を打ち消すので二重にする。
        var trailing = argument.Length - argument.TrimEnd('\\').Length;
        return $"\"{argument}{new string('\\', trailing)}\"";
    }

    private static string ResolveExecutable(string fileName)
        => ResolveExecutable(
            fileName,
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATHEXT"));

    /// <summary>テスト用に PATH と PATHEXT を引数で受ける。null は環境変数が未設定の場合と同じ扱い。</summary>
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
            // Windows Terminal はストアアプリのため、ユーザーごとの実行エイリアス置き場を正とする
            // （PATH 走査より先に解決し、PATH 先頭に置かれた同名の偽実行ファイルを避ける）
            "wt.exe" => Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "wt.exe"),
            _ => null,
        };
        if (trustedSystemPath is not null)
        {
            // 既知の実行ファイルは固定パスだけを正とし、PATH へは落とさない。
            // 落とすと「Windows Terminal 未インストール」のような正常な状態で PATH 上の同名が
            // 採用され、PATH 先頭を書き換えられるだけで任意コード起動になってしまう。
            // 見つからないときは例外にして、呼び出し側の代替手段（wt.exe → cmd.exe）へ渡す。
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
