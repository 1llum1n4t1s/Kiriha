using System.Runtime.InteropServices;

namespace Kiriha.Services;

internal static partial class ClassicMenuThemeService
{
    private const int ForceDark = 2;
    private const int ForceLight = 3;

    private static bool _loadAttempted;
    private static unsafe delegate* unmanaged<int, int> _setPreferredAppMode;
    private static unsafe delegate* unmanaged<void> _flushMenuThemes;

    public static void SetDark(bool dark)
    {
        unsafe
        {
            try
            {
                EnsureLoaded();
                if (_setPreferredAppMode is null || _flushMenuThemes is null)
                {
                    return;
                }

                _setPreferredAppMode(dark ? ForceDark : ForceLight);
                _flushMenuThemes();
            }
            catch (Exception ex)
            {
                Logger.Log($"クラシックメニューのテーマ切替に失敗しました（ライト表示のまま続行）: {ex.Message}", LogLevel.Debug);
            }
        }
    }

    private static unsafe void EnsureLoaded()
    {
        if (_loadAttempted)
        {
            return;
        }

        _loadAttempted = true;
        if (!NativeLibrary.TryLoad("uxtheme.dll", out var module))
        {
            return;
        }

        _setPreferredAppMode = (delegate* unmanaged<int, int>)GetProcAddress(module, 135);
        _flushMenuThemes = (delegate* unmanaged<void>)GetProcAddress(module, 136);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetProcAddress(nint module, nint ordinal);
}
