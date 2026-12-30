using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>セットアップの実際の登録先を確認し、インストール先移動で変わる既存の起動登録を補正する。</summary>
internal static partial class InstallRegistrationMigration
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Kiriha";

    internal static void VerifyAndRepair(string installRoot, string legacyRoot, RegistryKey currentUser)
    {
        if (!Path.IsPathFullyQualified(installRoot) || !Path.IsPathFullyQualified(legacyRoot))
            throw StartupErrorReporter.Tag(new ArgumentException("インストール先の確認には絶対パスが必要です。"));
        installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        legacyRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(legacyRoot));
        using (var uninstall = currentUser.OpenSubKey(UninstallKey))
        {
            var updater = Path.Combine(installRoot, "Update.exe");
            if (uninstall?.GetValue("InstallLocation") is not string location
                || !location.Equals(installRoot, StringComparison.OrdinalIgnoreCase)
                || !EqualsValue(uninstall, "UninstallString", $"\"{updater}\" --uninstall")
                || !EqualsValue(uninstall, "QuietUninstallString", $"\"{updater}\" --uninstall --silent"))
                throw StartupErrorReporter.Tag(
                    new IOException("新しいインストール先の登録を確認できません。データは従来の保存先に保持しています。セットアップを再実行してください。"),
                    "Text.Startup.Detail.RegistrationUnverified");
        }

        var oldExe = Path.Combine(legacyRoot, "current", "Kiriha.exe");
        var newExe = Path.Combine(installRoot, "current", "Kiriha.exe");
        Rewrite(currentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "Kiriha", $"\"{oldExe}\"", $"\"{newExe}\"");
        Rewrite(currentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "Kiriha", oldExe, $"\"{newExe}\"");
        var shellChanged = false;
        foreach (var shellClass in new[] { "Directory", @"Directory\Background", "Drive" })
        {
            var verb = $@"Software\Classes\{shellClass}\shell\Kiriha";
            shellChanged |= Rewrite(currentUser, verb, "Icon", $"\"{oldExe}\"", $"\"{newExe}\"");
            shellChanged |= Rewrite(currentUser, verb + @"\command", null,
                $"\"{oldExe}\" \"%V\"", $"\"{newExe}\" \"%V\"");
        }
        if (shellChanged) SHChangeNotify(0x08000000, 0, 0, 0);
    }

    private static bool EqualsValue(RegistryKey key, string name, string expected)
        => key.GetValue(name) is string actual && actual.Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static bool Rewrite(RegistryKey root, string path, string? name, string before, string after)
    {
        using var key = root.OpenSubKey(path, writable: true);
        if (key?.GetValue(name) is not string value || !value.Equals(before, StringComparison.OrdinalIgnoreCase)) return false;
        key.SetValue(name, after, RegistryValueKind.String);
        return true;
    }

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(uint eventId, uint flags, nint item1, nint item2);
}
