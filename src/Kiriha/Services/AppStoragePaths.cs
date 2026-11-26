namespace Kiriha.Services;

/// <summary>
/// アプリの永続データ置き場（ファイル / HKCU レジストリ）の唯一の正本。
///
/// 既定は実ユーザーの %LocalAppData%\Kiriha\UserData と HKCU 直下で、製品コードからは差し替えない。
/// 自動テストが実ユーザーの設定・ライセンス状態・スタートアップ登録を壊さずに検証できるよう、
/// テストからだけ置き場を退避先へ差し替えられるようにしてある。
/// </summary>
internal static class AppStoragePaths
{
    private static string? _directoryOverride;
    private static string _registryPrefix = "";
    private static string? _defaultDirectory;
    internal static bool IsOverriddenForTests => _directoryOverride is not null;

    /// <summary>
    /// 設定・ライセンス等の永続ファイルを置くディレクトリ。
    /// 既定の保存先の構成を変える処理はアプリ停止中の Setup だけなので、
    /// 一度解決した結果はプロセス内で固定する（解決に失敗した例外は保持せず、次の参照で解決し直す）。
    /// </summary>
    public static string Directory
        => _directoryOverride ?? (_defaultDirectory ??= UserDataMigration.GetDataDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    /// <summary>設定やログを開く前に旧インストール先からデータを保全する。</summary>
    internal static void Initialize()
    {
        // テストの隔離先を使っている間は実ユーザーの旧・新データを一切読まない。
        if (_directoryOverride is not null) return;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        SetupUserDataBackup.Initialize(localAppData);
    }

    /// <summary>アプリの診断ログを置くディレクトリ。</summary>
    public static string LogsDirectory => Path.Combine(Directory, "logs");

    /// <summary>HKCU 配下のキーパスを接頭辞付きで解決する。</summary>
    public static string RegistryPath(string relativePath)
        => _registryPrefix.Length == 0 ? relativePath : _registryPrefix + relativePath;

    /// <summary>テスト専用: 置き場を差し替える。null / 空文字を渡すと既定へ戻る。</summary>
    internal static void OverrideForTests(string? directory, string? registryPrefix)
    {
        _directoryOverride = string.IsNullOrEmpty(directory) ? null : directory;
        _registryPrefix = string.IsNullOrEmpty(registryPrefix)
            ? ""
            : registryPrefix.EndsWith('\\') ? registryPrefix : registryPrefix + '\\';
    }
}
