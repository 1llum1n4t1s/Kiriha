using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>
/// Windows へのスタートアップ登録 / エクスプローラー右クリックメニュー登録を扱う。
/// すべて HKCU（現在のユーザー）配下への書き込みで完結し、管理者権限は不要。
/// 設定の真実の源はレジストリ側にあり、設定画面のチェック状態は現在のレジストリ状態を都度読んで反映する。
/// </summary>
public static partial class WindowsIntegrationService
{
    private const string AppName = "Kiriha";

    /// <summary>エクスプローラーへ登録する verb 名（レジストリのキー名がそのまま正規 verb になる）。
    /// Kiriha 自身のシェルメニューからこの項目を取り除くのに <see cref="ShellContextMenuService"/> が使う。</summary>
    internal const string ContextMenuVerb = AppName;

    private static string MenuLabel => LocalizationService.Text("Text.Integration.OpenWithKiriha");
    private const int ShcneAssocChanged = 0x08000000;
    private const uint ShcnfIdList = 0x0000;

    // HKCU 配下のキーパスはすべて AppStoragePaths で解決する（テストが実ユーザーのスタートアップ登録・
    // エクスプローラー関連付けを壊さず、退避先のキー配下だけで検証できるようにするため）。
    private static string RunKeyPath => AppStoragePaths.RegistryPath(@"Software\Microsoft\Windows\CurrentVersion\Run");
    private static string AssociationBackupPath => AppStoragePaths.RegistryPath(@"Software\Kiriha\ExplorerAssociationBackup");

    // フォルダー本体の右クリックと、フォルダー内の空白（背景）の右クリックの両方に登録する。
    private static string[] ShellRoots =>
    [
        AppStoragePaths.RegistryPath(@"Software\Classes\Directory\shell"),
        AppStoragePaths.RegistryPath(@"Software\Classes\Directory\Background\shell"),
    ];

    /// <summary>シェルクラス（Directory / Drive）の shell キーパス。</summary>
    private static string ShellClassPath(string className)
        => AppStoragePaths.RegistryPath($@"Software\Classes\{className}\shell");

    // 実ファイルシステムのフォルダーとドライブだけを対象にする。
    // Folder クラスはコントロールパネル等の仮想シェル項目にも使われるため変更しない。
    private static readonly string[] DefaultOpenClasses = ["Directory", "Drive"];

    /// <summary>現在の実行ファイルのフルパス（Velopack 配置でも current 配下で安定）。</summary>
    private static string? ExePath => Environment.ProcessPath;

    // ===== スタートアップ登録 =====

    /// <summary>Windows のスタートアップ（HKCU Run キー）に登録済みかどうか。</summary>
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

    /// <summary>スタートアップ登録の ON/OFF を切り替える。</summary>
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
            // グループポリシー / セキュリティソフト等で HKCU 書き込みが拒否されると設定が反映されない。
            // 致命的ではないがログには残す（SetDefaultFolderAppEnabled と方針を揃える）。
            Logger.LogException($"スタートアップ登録の変更に失敗しました (enabled={enabled})", ex);
        }
    }

    // ===== エクスプローラー右クリックメニュー登録 =====

    /// <summary>エクスプローラーの右クリックメニューに「Kiriha で開く」を登録済みかどうか。</summary>
    public static bool IsExplorerMenuEnabled()
    {
        try
        {
            return ShellRoots.All(root =>
            {
                using var key = Registry.CurrentUser.OpenSubKey($@"{root}\{AppName}");
                return key is not null;
            });
        }
        catch
        {
            return false;
        }
    }

    /// <summary>エクスプローラー右クリックメニュー登録の ON/OFF を切り替える。</summary>
    public static bool SetExplorerMenuEnabled(bool enabled)
    {
        var previous = IsExplorerMenuEnabled();
        try
        {
            ApplyExplorerMenuEnabled(enabled);
            if (IsExplorerMenuEnabled() != enabled)
            {
                throw new IOException("右クリックメニュー登録の検証結果が要求状態と一致しません");
            }

            return true;
        }
        catch (Exception ex)
        {
            // シェル拡張の登録は EDR / セキュリティソフトにブロックされることがある。ログには残す。
            Logger.LogException($"右クリックメニュー登録の変更に失敗しました (enabled={enabled})", ex);
            TryRollbackExplorerMenu(previous);
            return false;
        }
    }

    private static void ApplyExplorerMenuEnabled(bool enabled)
    {
        var exe = enabled
            ? ExePath ?? throw new InvalidOperationException("実行ファイルのパスを取得できません")
            : null;
        foreach (var root in ShellRoots)
        {
            var keyPath = $@"{root}\{AppName}";
            if (!enabled)
            {
                Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
                continue;
            }

            using var verbKey = Registry.CurrentUser.CreateSubKey(keyPath)
                ?? throw new IOException($"レジストリキーを作成できません: {keyPath}");
            verbKey.SetValue(null, MenuLabel);
            verbKey.SetValue("Icon", $"\"{exe}\"");
            using var cmd = verbKey.CreateSubKey("command")
                ?? throw new IOException($"command キーを作成できません: {keyPath}");
            cmd.SetValue(null, $"\"{exe}\" \"%V\"");
        }
    }

    private static void TryRollbackExplorerMenu(bool enabled)
    {
        try
        {
            ApplyExplorerMenuEnabled(enabled);
        }
        catch (Exception ex)
        {
            Logger.LogException("右クリックメニュー登録を変更前の状態へ戻せませんでした", ex);
        }
    }

    // ===== エクスプローラーの既定フォルダーアプリ =====

    /// <summary>フォルダーとドライブの既定の open 動作が Kiriha になっているか。</summary>
    public static bool IsDefaultFolderAppEnabled()
    {
        try
        {
            using var currentUser = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            return DefaultOpenClasses.All(className =>
            {
                using var shell = currentUser.OpenSubKey(ShellClassPath(className));
                return string.Equals(shell?.GetValue(null) as string, AppName, StringComparison.OrdinalIgnoreCase);
            });
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// フォルダーとドライブの既定 open verb をユーザー単位で Kiriha に切り替える。
    /// 解除時は、有効化前に HKCU に存在した既定値を復元する。
    /// </summary>
    public static bool SetDefaultFolderAppEnabled(bool enabled)
    {
        var previous = IsDefaultFolderAppEnabled();
        try
        {
            ApplyDefaultFolderAppEnabled(enabled);
            if (IsDefaultFolderAppEnabled() != enabled)
            {
                throw new IOException("既定フォルダーアプリの検証結果が要求状態と一致しません");
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException("既定のフォルダーアプリ設定を変更できませんでした", ex);
            TryRollbackDefaultFolderApp(previous);
            return false;
        }
    }

    private static void ApplyDefaultFolderAppEnabled(bool enabled)
    {
        using var currentUser = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        var exe = enabled
            ? ExePath ?? throw new InvalidOperationException("実行ファイルのパスを取得できません")
            : null;

        foreach (var className in DefaultOpenClasses)
        {
            var shellPath = ShellClassPath(className);
            using var shell = currentUser.CreateSubKey(shellPath)
                ?? throw new IOException($"レジストリキーを作成できません: {shellPath}");

            if (enabled)
            {
                SaveOriginalDefaultOnce(currentUser, className, shell);
                using var verb = shell.CreateSubKey(AppName)
                    ?? throw new IOException($"open verb を作成できません: {className}");
                verb.SetValue(null, MenuLabel);
                verb.SetValue("Icon", $"\"{exe}\"");
                using var command = verb.CreateSubKey("command")
                    ?? throw new IOException($"command キーを作成できません: {className}");
                command.SetValue(null, $"\"{exe}\" \"%1\"");
                shell.SetValue(null, AppName);
            }
            else
            {
                // ユーザーが別のアプリへ変更した後は、その選択を上書きしない。
                if (string.Equals(shell.GetValue(null) as string, AppName, StringComparison.OrdinalIgnoreCase))
                {
                    RestoreOriginalDefault(currentUser, className, shell);
                }

                shell.DeleteSubKeyTree(AppName, throwOnMissingSubKey: false);
            }
        }

        if (!enabled)
        {
            currentUser.DeleteSubKeyTree(AssociationBackupPath, throwOnMissingSubKey: false);
        }

        SHChangeNotify(ShcneAssocChanged, ShcnfIdList, 0, 0);
    }

    private static void TryRollbackDefaultFolderApp(bool enabled)
    {
        try
        {
            ApplyDefaultFolderAppEnabled(enabled);
        }
        catch (Exception ex)
        {
            Logger.LogException("既定フォルダーアプリを変更前の状態へ戻せませんでした", ex);
        }
    }

    private static void SaveOriginalDefaultOnce(RegistryKey currentUser, string className, RegistryKey shell)
    {
        using var backup = currentUser.CreateSubKey($@"{AssociationBackupPath}\{className}");
        if (backup is null || backup.GetValue("Captured") is not null)
        {
            return;
        }

        var original = shell.GetValue(null) as string;
        backup.SetValue("Captured", 1, RegistryValueKind.DWord);
        backup.SetValue("HadUserDefault", original is null ? 0 : 1, RegistryValueKind.DWord);
        if (original is not null)
        {
            backup.SetValue("OriginalDefault", original, RegistryValueKind.String);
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
