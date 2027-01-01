using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace Kiriha.Services;

public static partial class WindowsIntegrationService
{
    private const string AppName = "Kiriha";

    internal const string ContextMenuVerb = AppName;

    private static string MenuLabel => LocalizationService.Text("Text.Integration.OpenWithKiriha");
    private const int ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0x0000;

    private static string RunKeyPath => AppStoragePaths.RegistryPath(@"Software\Microsoft\Windows\CurrentVersion\Run");
    private static string AssociationBackupPath => AppStoragePaths.RegistryPath(@"Software\Kiriha\ExplorerAssociationBackup");

    private const string BackgroundClassName = @"Directory\Background";

    private static string[] ShellRoots => [ShellClassPath("Directory"), ShellClassPath(BackgroundClassName)];

    private static string ShellClassPath(string className)
        => AppStoragePaths.RegistryPath($@"Software\Classes\{className}\shell");

    private static readonly string[] DefaultOpenClasses = ["Directory", "Drive"];

    private const string PathExpansion = "%V";

    private static string? ExePath => Environment.ProcessPath;

    public static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(AppName) is string;
        }
        catch
        {
            return false;
        }
    }

    public static void SetStartupEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (key is null)
            {
                return;
            }

            if (enabled)
            {
                if (ExePath is { } exe)
                {
                    key.SetValue(AppName, $"\"{exe}\"");
                }
            }
            else
            {
                key.DeleteValue(AppName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Logger.LogException($"スタートアップ登録の変更に失敗しました (enabled={enabled})", ex);
        }
    }

    public static bool IsExplorerMenuEnabled()
    {
        try
        {
            using var currentUser = OpenCurrentUser();
            return ShellRoots.All(root => HasVerbCommand(currentUser, root));
        }
        catch
        {
            return false;
        }
    }

    public static bool SetExplorerMenuEnabled(bool enabled)
        => ApplyShellRegistrationSafely(
            contextMenu: enabled,
            defaultApp: IsDefaultFolderAppEnabled(),
            failureMessage: $"右クリックメニュー登録の変更に失敗しました (enabled={enabled})");

    public static bool IsDefaultFolderAppEnabled()
    {
        try
        {
            using var currentUser = OpenCurrentUser();
            return DefaultOpenClasses.All(className =>
                IsDefaultVerb(currentUser, className)
                && HasVerbCommand(currentUser, ShellClassPath(className)));
        }
        catch
        {
            return false;
        }
    }

    public static bool SetDefaultFolderAppEnabled(bool enabled)
        => ApplyShellRegistrationSafely(
            contextMenu: IsExplorerMenuEnabled(),
            defaultApp: enabled,
            failureMessage: $"既定のフォルダーアプリ設定を変更できませんでした (enabled={enabled})");

    public static bool DisableShellIntegration()
        => ApplyShellRegistrationSafely(
            contextMenu: false,
            defaultApp: false,
            failureMessage: "エクスプローラー統合を解除できませんでした");

    public static void RepairShellRegistration()
    {
        try
        {
            using var currentUser = OpenCurrentUser();
            var missing = new List<string>();

            foreach (var className in DefaultOpenClasses)
            {
                var shellPath = ShellClassPath(className);
                if (IsDefaultVerb(currentUser, className) && !HasVerbCommand(currentUser, shellPath))
                {
                    missing.Add(shellPath);
                }
            }

            var directoryShell = ShellClassPath("Directory");
            if (HasVerbCommand(currentUser, ShellClassPath(BackgroundClassName))
                && !HasVerbCommand(currentUser, directoryShell)
                && !missing.Contains(directoryShell))
            {
                missing.Add(directoryShell);
            }

            if (missing.Count == 0)
            {
                return;
            }

            var exe = ExePath ?? throw new InvalidOperationException("実行ファイルのパスを取得できません");
            Logger.Log(
                $"エクスプローラー統合の verb キーが失われていたため作り直します: {string.Join(", ", missing)}",
                LogLevel.Warning);
            foreach (var shellPath in missing)
            {
                WriteVerb(currentUser, shellPath, wanted: true, exe);
            }

            SHChangeNotify(ShcneAssocChanged, ShcnfIdList, 0, 0);
        }
        catch (Exception ex)
        {
            Logger.LogException("エクスプローラー統合の登録を点検できませんでした", ex);
        }
    }

    internal static Task RefreshMenuLabelAsync()
    {
        var label = MenuLabel;
        string[] shellPaths = [.. ShellRoots, ShellClassPath("Drive")];
        return Task.Run(() =>
        {
            try
            {
                using var currentUser = OpenCurrentUser();
                var changed = false;
                foreach (var shellPath in shellPaths.Where(path => HasVerbCommand(currentUser, path)))
                {
                    using var verb = currentUser.OpenSubKey($@"{shellPath}\{AppName}", writable: true);
                    if (verb is null || verb.GetValue(null) as string == label) continue;
                    verb.SetValue(null, label);
                    changed = true;
                }

                if (changed) SHChangeNotify(ShcneAssocChanged, ShcnfIdList, 0, 0);
            }
            catch (Exception ex)
            {
                Logger.LogException("右クリックメニューの表示名を更新できませんでした", ex);
            }
        });
    }

    private static bool ApplyShellRegistrationSafely(bool contextMenu, bool defaultApp, string failureMessage)
    {
        var previousMenu = IsExplorerMenuEnabled();
        var previousDefault = IsDefaultFolderAppEnabled();
        try
        {
            ApplyShellRegistration(contextMenu, defaultApp);

            if (IsExplorerMenuEnabled() != contextMenu || IsDefaultFolderAppEnabled() != defaultApp)
            {
                throw new IOException("エクスプローラー統合の検証結果が要求状態と一致しません");
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException(failureMessage, ex);
            TryRollbackShellRegistration(previousMenu, previousDefault);
            return false;
        }
    }

    private static void ApplyShellRegistration(bool contextMenu, bool defaultApp)
    {
        var exe = contextMenu || defaultApp
            ? ExePath ?? throw new InvalidOperationException("実行ファイルのパスを取得できません")
            : null;

        using var currentUser = OpenCurrentUser();

        WriteVerb(currentUser, ShellClassPath("Directory"), contextMenu || defaultApp, exe);
        WriteVerb(currentUser, ShellClassPath(BackgroundClassName), contextMenu, exe);
        WriteVerb(currentUser, ShellClassPath("Drive"), defaultApp, exe);

        foreach (var className in DefaultOpenClasses)
        {
            WriteDefaultVerb(currentUser, className, defaultApp);
        }

        if (!defaultApp)
        {
            currentUser.DeleteSubKeyTree(AssociationBackupPath, throwOnMissingSubKey: false);
        }

        SHChangeNotify(ShcneAssocChanged, ShcnfIdList, 0, 0);
    }

    private static void TryRollbackShellRegistration(bool contextMenu, bool defaultApp)
    {
        try
        {
            ApplyShellRegistration(contextMenu, defaultApp);
        }
        catch (Exception ex)
        {
            Logger.LogException("エクスプローラー統合の登録を変更前の状態へ戻せませんでした", ex);
        }
    }

    private static void WriteVerb(RegistryKey currentUser, string shellPath, bool wanted, string? exe)
    {
        var verbPath = $@"{shellPath}\{AppName}";
        if (!wanted)
        {
            currentUser.DeleteSubKeyTree(verbPath, throwOnMissingSubKey: false);
            return;
        }

        using var verb = currentUser.CreateSubKey(verbPath)
            ?? throw new IOException($"レジストリキーを作成できません: {verbPath}");
        verb.SetValue(null, MenuLabel);
        verb.SetValue("Icon", $"\"{exe}\"");
        using var command = verb.CreateSubKey("command")
            ?? throw new IOException($"command キーを作成できません: {verbPath}");
        command.SetValue(null, $"\"{exe}\" \"{PathExpansion}\"");
    }

    private static void WriteDefaultVerb(RegistryKey currentUser, string className, bool enabled)
    {
        var shellPath = ShellClassPath(className);
        if (!enabled)
        {
            using var existing = currentUser.OpenSubKey(shellPath, writable: true);
            if (existing is not null
                && string.Equals(existing.GetValue(null) as string, AppName, StringComparison.OrdinalIgnoreCase))
            {
                RestoreOriginalDefault(currentUser, className, existing);
            }

            return;
        }

        using var shell = currentUser.CreateSubKey(shellPath)
            ?? throw new IOException($"レジストリキーを作成できません: {shellPath}");
        SaveOriginalDefault(currentUser, className, shell);
        shell.SetValue(null, AppName);
    }

    private static bool IsDefaultVerb(RegistryKey currentUser, string className)
    {
        using var shell = currentUser.OpenSubKey(ShellClassPath(className));
        return string.Equals(shell?.GetValue(null) as string, AppName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasVerbCommand(RegistryKey currentUser, string shellPath)
    {
        using var command = currentUser.OpenSubKey($@"{shellPath}\{AppName}\command");
        return command?.GetValue(null) is string value && value.Length > 0;
    }

    private static RegistryKey OpenCurrentUser()
        => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);

    private static void SaveOriginalDefault(RegistryKey currentUser, string className, RegistryKey shell)
    {
        var original = shell.GetValue(null) as string;
        if (string.Equals(original, AppName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var backup = currentUser.CreateSubKey($@"{AssociationBackupPath}\{className}");
        if (backup is null)
        {
            return;
        }

        backup.SetValue("Captured", 1, RegistryValueKind.DWord);
        backup.SetValue("HadUserDefault", original is null ? 0 : 1, RegistryValueKind.DWord);
        if (original is not null)
        {
            backup.SetValue("OriginalDefault", original, RegistryValueKind.String);
        }
        else
        {
            backup.DeleteValue("OriginalDefault", throwOnMissingValue: false);
        }
    }

    private static void RestoreOriginalDefault(RegistryKey currentUser, string className, RegistryKey shell)
    {
        using var backup = currentUser.OpenSubKey($@"{AssociationBackupPath}\{className}");
        if (backup?.GetValue("HadUserDefault") is int hadUserDefault && hadUserDefault == 1
            && backup.GetValue("OriginalDefault") is string original)
        {
            shell.SetValue(null, original);
        }
        else
        {
            shell.DeleteValue(string.Empty, throwOnMissingValue: false);
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int wEventId, uint uFlags, nint dwItem1, nint dwItem2);
}
