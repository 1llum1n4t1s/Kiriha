using Microsoft.Win32;

namespace Kiriha.Tests;

/// <summary>
/// 偽の HKEY_CLASSES_ROOT を <c>HKCU\Software\Kiriha.Tests\&lt;guid&gt;\Classes</c> に作るテスト用の土台。
/// ShellNew の走査など、Classes 直下を読む処理へ <see cref="Classes"/> を渡す。実際の HKCR には触れない。
/// Dispose で <c>HKCU\Software\Kiriha.Tests\&lt;guid&gt;</c> ごと消す。
/// </summary>
internal sealed class TempRegistryRoot : IDisposable
{
    private readonly string _rootPath = $@"Software\Kiriha.Tests\{Guid.NewGuid():N}";

    public TempRegistryRoot()
    {
        Classes = Registry.CurrentUser.CreateSubKey($@"{_rootPath}\Classes", writable: true);
    }

    /// <summary>偽の Classes のルート。</summary>
    public RegistryKey Classes { get; }

    /// <summary>
    /// <paramref name="keyPath"/>（Classes からの相対パス）のキーを作り、値を 1 つ書く。
    /// <paramref name="name"/> が null ならそのキーの既定値。
    /// </summary>
    public void Set(string keyPath, string? name, object value, RegistryValueKind kind = RegistryValueKind.String)
    {
        using var key = Classes.CreateSubKey(keyPath, writable: true);
        key.SetValue(name, value, kind);
    }

    /// <summary>値を持たないキーを作る。</summary>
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
            // 後片付けの失敗はテスト結果に影響させない。
        }
    }
}
