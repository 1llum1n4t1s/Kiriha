using Microsoft.Win32;

namespace Kiriha.Tests;

internal sealed class TempRegistryRoot : IDisposable
{
    private readonly string _rootPath = $@"Software\Kiriha.Tests\{Guid.NewGuid():N}";

    public TempRegistryRoot()
    {
        Classes = Registry.CurrentUser.CreateSubKey($@"{_rootPath}\Classes", writable: true);
    }

    public RegistryKey Classes { get; }

    public void Set(string keyPath, string? name, object value, RegistryValueKind kind = RegistryValueKind.String)
    {
        using var key = Classes.CreateSubKey(keyPath, writable: true);
        key.SetValue(name, value, kind);
    }

    public void Create(string keyPath)
    {
        using var key = Classes.CreateSubKey(keyPath, writable: true);
    }

    public void Dispose()
    {
        Classes.Dispose();
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(_rootPath, throwOnMissingSubKey: false);
        }
        catch (Exception)
        {
        }
    }
}
