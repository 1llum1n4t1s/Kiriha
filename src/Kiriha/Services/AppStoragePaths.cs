namespace Kiriha.Services;

internal static class AppStoragePaths
{
    private static string? _directoryOverride;
    private static string _registryPrefix = "";
    private static string? _defaultDirectory;
    internal static bool IsOverriddenForTests => _directoryOverride is not null;

    public static string Directory
        => _directoryOverride ?? (_defaultDirectory ??= UserDataMigration.GetDataDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    internal static void Initialize()
    {
        if (_directoryOverride is not null) return;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        SetupUserDataBackup.Initialize(localAppData);
    }

    public static string LogsDirectory => Path.Combine(Directory, "logs");

    public static string RegistryPath(string relativePath)
        => _registryPrefix.Length == 0 ? relativePath : _registryPrefix + relativePath;

    internal static void OverrideForTests(string? directory, string? registryPrefix)
    {
        _directoryOverride = string.IsNullOrEmpty(directory) ? null : directory;
        _registryPrefix = string.IsNullOrEmpty(registryPrefix)
            ? ""
            : registryPrefix.EndsWith('\\') ? registryPrefix : registryPrefix + '\\';
    }
}
