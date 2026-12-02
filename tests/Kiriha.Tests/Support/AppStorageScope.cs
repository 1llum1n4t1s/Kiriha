using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// 保存先を差し替える静的状態（<see cref="AppStoragePaths"/>）と
/// <see cref="DirectoryObservationService"/> の静的辞書を触るテストは、このコレクションに属させて
/// xUnit に直列実行させる（同一コレクション内は非並列）。並列に走ると差し替えが競合し、
/// 最悪の場合ゆろちの実データ（%LocalAppData%\Kiriha / HKCU\Software\Kiriha）を読み書きしてしまう。
/// </summary>
[CollectionDefinition(AppStorageCollection.Name)]
public sealed class AppStorageCollection
{
    public const string Name = "アプリ保存先を差し替える直列テスト";
}

/// <summary>
/// <see cref="AppStoragePaths"/> の保存先を一意な一時ディレクトリと一時レジストリ接頭辞へ差し替えるスコープ。
/// 実ユーザーのデータに触れないための土台なので、保存系サービスを触るテストは必ず using で囲む。
/// </summary>
public sealed class AppStorageScope : IDisposable
{
    private readonly string _registryPrefix;

    public AppStorageScope()
    {
        Directory = Path.Combine(Path.GetTempPath(), "Kiriha.Tests", $"storage-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(Directory);
        _registryPrefix = $@"Software\Kiriha.Tests\{Guid.NewGuid():N}";
        AppStoragePaths.OverrideForTests(Directory, _registryPrefix);
    }

    /// <summary>差し替え先の永続データディレクトリ。</summary>
    public string Directory { get; }

    public string SettingsPath => Path.Combine(Directory, "settings.json");

    public string FolderViewsPath => Path.Combine(Directory, "folder-views.json");

    public void Dispose()
    {
        // 戻し忘れると以降のテストが実ユーザーの設定を読み書きするため、必ず既定へ戻す。
        AppStoragePaths.OverrideForTests(null, null);

        try
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_registryPrefix, throwOnMissingSubKey: false);
        }
        catch (Exception)
        {
            // 後片付けの失敗はテスト結果に影響させない。
        }

        TempFileCleanup.DeleteRecursive(Directory);
    }
}
