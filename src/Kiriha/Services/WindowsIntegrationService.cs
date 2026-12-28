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

    /// <summary>フォルダー内の空白（背景）の右クリックを表すシェルクラス。</summary>
    private const string BackgroundClassName = @"Directory\Background";

    // フォルダー本体の右クリックと、フォルダー内の空白（背景）の右クリックの両方に登録する。
    // 先頭の Directory\shell は既定フォルダーアプリと共有する（下の「エクスプローラー統合」の節を参照）。
    private static string[] ShellRoots => [ShellClassPath("Directory"), ShellClassPath(BackgroundClassName)];

    /// <summary>シェルクラス（Directory / Directory\Background / Drive）の shell キーパス。</summary>
    private static string ShellClassPath(string className)
        => AppStoragePaths.RegistryPath($@"Software\Classes\{className}\shell");

    // 実ファイルシステムのフォルダーとドライブだけを対象にする。
    // Folder クラスはコントロールパネル等の仮想シェル項目にも使われるため変更しない。
    private static readonly string[] DefaultOpenClasses = ["Directory", "Drive"];

    /// <summary>
    /// verb の command に使うパスの展開子。
    ///
    /// <c>%V</c> はフォルダー本体・フォルダー背景・ドライブのどれでも対象のパスへ展開される
    /// （実測: Windows 11。ドライブ直下では <c>%1</c> と同じく <c>C:\</c> が渡る）。
    /// フォルダー背景の右クリックだけは <c>%1</c> が使えないため、全ルートを <c>%V</c> で揃える。
    /// ここを 1 つに固定しておかないと、共有キーの内容が「どちらの設定を後に切り替えたか」で変わる。
    /// </summary>
    private const string PathExpansion = "%V";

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

    // ===== エクスプローラー統合（右クリックメニュー / 既定フォルダーアプリ）=====
    //
    // この 2 つの設定は Directory\shell\Kiriha という同じ verb キーを共有する。
    //   Directory\Background\shell\Kiriha       … 右クリックメニュー専用（フォルダー内の空白の右クリック）
    //   Directory\shell\Kiriha                  … 両方が使う（共有）
    //   Drive\shell\Kiriha                      … 既定フォルダーアプリ専用
    //   Directory\shell と Drive\shell の既定値 … 既定フォルダーアプリ専用
    //
    // 以前は片方の設定を切り替えるときに共有キーを無条件で作り直す / 消していたため、こう壊れた。
    //   ・既定アプリ ON のまま右クリックメニューを OFF → 既定値は Kiriha を指したまま command が消え、
    //     どのアプリから「フォルダーを開く」を実行しても無反応になる
    //   ・右クリックメニュー ON のまま既定アプリを OFF → 右クリックメニューの項目まで消える
    //   ・command の展開子が後から書いた側（%V / %1）で上書きされ、切り替え順で中身が変わる
    // verb キーの生死と内容は必ず両方の状態から一度に決める。レジストリへの書き込み口は
    // ApplyShellRegistration ただ 1 つに保つこと。

    /// <summary>エクスプローラーの右クリックメニューに「Kiriha で開く」を登録済みかどうか。</summary>
    /// <remarks>
    /// <c>Directory\shell\Kiriha</c> は既定フォルダーアプリと共有するため「キーがある＝メニュー ON」ではない。
    /// この機能専用の背景ルートを含めた全ルートで、実際に起動できる command まで揃っているかを見る
    /// （＝共有キーだけが既定アプリの都合で残っている状態は OFF と判定される）。
    /// </remarks>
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

    /// <summary>エクスプローラー右クリックメニュー登録の ON/OFF を切り替える。</summary>
    public static bool SetExplorerMenuEnabled(bool enabled)
        => ApplyShellRegistrationSafely(
            contextMenu: enabled,
            defaultApp: IsDefaultFolderAppEnabled(),
            failureMessage: $"右クリックメニュー登録の変更に失敗しました (enabled={enabled})");

    /// <summary>フォルダーとドライブの既定の open 動作が Kiriha になっているか。</summary>
    /// <remarks>既定値が Kiriha を指していても verb 側の command が無ければ何も開けないため、両方を見る。</remarks>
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

    /// <summary>
    /// フォルダーとドライブの既定 open verb をユーザー単位で Kiriha に切り替える。
    /// 解除時は、有効化前に HKCU に存在した既定値を復元する。
    /// </summary>
    public static bool SetDefaultFolderAppEnabled(bool enabled)
        => ApplyShellRegistrationSafely(
            contextMenu: IsExplorerMenuEnabled(),
            defaultApp: enabled,
            failureMessage: $"既定のフォルダーアプリ設定を変更できませんでした (enabled={enabled})");

    /// <summary>
    /// アンインストール時に、エクスプローラー統合をまとめて解除する。
    /// 2 つの設定を個別に OFF にすると、先に呼んだ側が「もう片方はまだ ON」と判断して
    /// 共有 verb キーを一度書き直してしまう（削除済み EXE を指す無駄な書き込みになる）。
    /// </summary>
    public static bool DisableShellIntegration()
        => ApplyShellRegistrationSafely(
            contextMenu: false,
            defaultApp: false,
            failureMessage: "エクスプローラー統合を解除できませんでした");

    /// <summary>
    /// 起動時の点検。指されているのに中身が無い verb キーだけを作り直す。
    ///
    /// v1.0.79 以前は片方の設定を OFF にするともう片方が必要とする verb キーまで消えたため、
    /// 「既定値は Kiriha を指しているのに command が無い」＝どのアプリから「フォルダーを開く」を
    /// 実行しても無反応、という環境がそのまま更新されてくる。利用者は原因に気づけないので自動で直す。
    ///
    /// 直すのは欠けている verb キーの再作成だけで、shell の既定値には触らない。
    /// 既定値を書き換えると、利用者が「別のアプリを既定にした」選択まで横取りしてしまうため。
    /// 欠けが無ければレジストリを読むだけで何も書かない。
    /// </summary>
    public static void RepairShellRegistration()
    {
        try
        {
            using var currentUser = OpenCurrentUser();
            var missing = new List<string>();

            // 既定 open verb が Kiriha を指しているのに、その verb が実行できない。
            foreach (var className in DefaultOpenClasses)
            {
                var shellPath = ShellClassPath(className);
                if (IsDefaultVerb(currentUser, className) && !HasVerbCommand(currentUser, shellPath))
                {
                    missing.Add(shellPath);
                }
            }

            // 背景の verb は残っているのに共有キーだけ消えている＝右クリックメニューの片側が失われた状態。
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

    /// <summary>表示言語に合わせて、登録済み（command まで揃っている）の Kiriha verb の表示名だけを書き直す。
    /// shell の既定値と未登録のキーには触れない。</summary>
    internal static Task RefreshMenuLabelAsync()
    {
        // 表示名と書き込み先は呼び出した時点で決める（背景では言語の辞書を読めない）。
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

    /// <summary>要求状態を書き込み、書けたことを検証する。失敗したら変更前の状態へ戻す。</summary>
    private static bool ApplyShellRegistrationSafely(bool contextMenu, bool defaultApp, string failureMessage)
    {
        var previousMenu = IsExplorerMenuEnabled();
        var previousDefault = IsDefaultFolderAppEnabled();
        try
        {
            ApplyShellRegistration(contextMenu, defaultApp);

            // 片方の変更がもう片方を壊していないことまで確かめる（相互破壊の再発をここで捕まえる）。
            if (IsExplorerMenuEnabled() != contextMenu || IsDefaultFolderAppEnabled() != defaultApp)
            {
                throw new IOException("エクスプローラー統合の検証結果が要求状態と一致しません");
            }

            return true;
        }
        catch (Exception ex)
        {
            // シェル拡張の登録は EDR / セキュリティソフトにブロックされることがある。ログには残す。
            Logger.LogException(failureMessage, ex);
            TryRollbackShellRegistration(previousMenu, previousDefault);
            return false;
        }
    }

    /// <summary>2 つの設定から、レジストリのあるべき姿を一度に作る。</summary>
    private static void ApplyShellRegistration(bool contextMenu, bool defaultApp)
    {
        var exe = contextMenu || defaultApp
            ? ExePath ?? throw new InvalidOperationException("実行ファイルのパスを取得できません")
            : null;

        using var currentUser = OpenCurrentUser();

        // Directory\shell\Kiriha は共有なので、どちらかが ON の間は残す。
        WriteVerb(currentUser, ShellClassPath("Directory"), contextMenu || defaultApp, exe);
        WriteVerb(currentUser, ShellClassPath(BackgroundClassName), contextMenu, exe);
        WriteVerb(currentUser, ShellClassPath("Drive"), defaultApp, exe);

        // 既定値は verb を作った後に向ける（存在しない verb を指す瞬間を作らない）。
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

    /// <summary>1 つの shell キー配下の Kiriha verb を、要求状態どおりに作るか消す。</summary>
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

    /// <summary>シェルクラスの既定 verb を Kiriha にする / 有効化前の値へ戻す。</summary>
    private static void WriteDefaultVerb(RegistryKey currentUser, string className, bool enabled)
    {
        var shellPath = ShellClassPath(className);
        if (!enabled)
        {
            // 無効化のためだけに shell キーを作らない（未登録の環境に空キーを残さない）。
            using var existing = currentUser.OpenSubKey(shellPath, writable: true);
            if (existing is not null
                && string.Equals(existing.GetValue(null) as string, AppName, StringComparison.OrdinalIgnoreCase))
            {
                // ユーザーが別のアプリへ変更した後は、その選択を上書きしない。
                RestoreOriginalDefault(currentUser, className, existing);
            }

            return;
        }

        using var shell = currentUser.CreateSubKey(shellPath)
            ?? throw new IOException($"レジストリキーを作成できません: {shellPath}");
        SaveOriginalDefault(currentUser, className, shell);
        shell.SetValue(null, AppName);
    }

    /// <summary>そのシェルクラスの既定 open verb が Kiriha を指しているか。</summary>
    private static bool IsDefaultVerb(RegistryKey currentUser, string className)
    {
        using var shell = currentUser.OpenSubKey(ShellClassPath(className));
        return string.Equals(shell?.GetValue(null) as string, AppName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>その shell キー配下に、実際に起動できる Kiriha verb があるか。</summary>
    private static bool HasVerbCommand(RegistryKey currentUser, string shellPath)
    {
        using var command = currentUser.OpenSubKey($@"{shellPath}\{AppName}\command");
        return command?.GetValue(null) is string value && value.Length > 0;
    }

    private static RegistryKey OpenCurrentUser()
        => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);

    /// <summary>無効化で戻す値を控える。既定が Kiriha 以外なら利用者が選び直したものなので控え直す。</summary>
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
