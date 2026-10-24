using System.ComponentModel;

namespace Kiriha.Services;

/// <summary>選択された PowerShell スクリプトだけを、信頼できるホストで管理者として実行する。</summary>
internal static class PowerShellScriptLauncher
{
    private const int ErrorCancelled = 1223;

    public static bool CanRunAsAdmin(IReadOnlyList<string> paths)
        => paths.Count == 1
           && Path.IsPathFullyQualified(paths[0])
           && string.Equals(Path.GetExtension(paths[0]), ".ps1", StringComparison.OrdinalIgnoreCase)
           && File.Exists(paths[0]);

    /// <summary>起動失敗時だけメッセージを返す。UAC の取消時には再起動や代替ホストへの切替を行わない。</summary>
    public static string? TryRunAsAdmin(string scriptPath)
    {
        try
        {
            if (!CanRunAsAdmin([scriptPath]))
            {
                throw new FileNotFoundException(null, scriptPath);
            }

            var path = Path.GetFullPath(scriptPath);
            TrustedProcessLauncher.Start(ResolvePowerShellExecutable(),
                ["-NoLogo", "-NoProfile", "-NoExit", "-File", path],
                Path.GetDirectoryName(path)!, runAsAdmin: true);
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.LogException("PowerShell スクリプトを管理者として起動できませんでした", ex);
            return ex.Message;
        }
    }

    private static string ResolvePowerShellExecutable()
    {
        // 閲覧先や PATH 上の同名 exe を昇格させない。PowerShell 7 の標準配置と Store の
        // 正規エイリアスを優先し、どちらも無い環境だけ Windows PowerShell へ切り替える。
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "PowerShell", "7", "pwsh.exe");
        if (File.Exists(installed)) return installed;

        var storeAlias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "pwsh.exe");
        return File.Exists(storeAlias) ? storeAlias : "powershell.exe";
    }
}
