using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

[CollectionDefinition(AppStorageCollection.Name)]
public sealed class AppStorageCollection
{
    public const string Name = "アプリ保存先を差し替える直列テスト";
}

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

    public string Directory { get; }

    public string SettingsPath => Path.Combine(Directory, "settings.json");

    public string FolderViewsPath => Path.Combine(Directory, "folder-views.json");

    public void Dispose()
    {
        AppStoragePaths.OverrideForTests(null, null);

        try
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_registryPrefix, throwOnMissingSubKey: false);
        }
        catch (Exception)
        {
        }

        TempFileCleanup.DeleteRecursive(Directory);
    }
}
