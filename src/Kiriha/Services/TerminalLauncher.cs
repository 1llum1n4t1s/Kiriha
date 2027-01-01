using System.ComponentModel;
using System.Text;

namespace Kiriha.Services;

internal static class TerminalLauncher
{
    private const int ErrorCancelled = 1223;

    public static bool RunAsAdmin { get; set; }

    public static string? TryOpen(string folderPath)
        => TryOpen(folderPath, RunAsAdmin, TrustedProcessLauncher.Start);

    internal static string? TryOpen(
        string folderPath, bool admin, Action<string, IEnumerable<string>, string, bool> start)
    {
        if (folderPath.Length == 0 || folderPath == FileSystemService.ComputerPath)
        {
            return null;
        }

        try
        {
            start("wt.exe", ["-d", folderPath.Replace(";", "\\;")], folderPath, admin);
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Log($"Windows Terminal を起動できませんでした（標準のシェルで開きます）: {ex.Message}", LogLevel.Debug);
        }

        try
        {
            if (admin || folderPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var command = "Set-Location -LiteralPath '" + folderPath.Replace("'", "''") + "'";
                var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
                start("powershell.exe",
                    ["-NoLogo", "-NoProfile", "-NoExit", "-EncodedCommand", encoded],
                    Environment.SystemDirectory, admin);
            }
            else
            {
                start("cmd.exe", [], folderPath, admin);
            }
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.LogException($"ターミナルを開けませんでした: {folderPath}", ex);
            return ex.Message;
        }
    }
}
