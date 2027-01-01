using System.Runtime.InteropServices;

namespace Kiriha.Services;

internal static partial class MouseButtonState
{
    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;
    private const int SmSwapButton = 23;

    public static bool IsRightButtonDown
        => (GetAsyncKeyState(SecondaryButtonKey(GetSystemMetrics(SmSwapButton) != 0)) & 0x8000) != 0;

    public static bool IsPrimaryButtonDown
        => (GetAsyncKeyState(SecondaryButtonKey(GetSystemMetrics(SmSwapButton) == 0)) & 0x8000) != 0;

    internal static int SecondaryButtonKey(bool swapped) => swapped ? VkLButton : VkRButton;

    public static string Describe()
        => $"非同期[L={Down(0x01)} R={Down(0x02)} M={Down(0x04)} X1={Down(0x05)} X2={Down(0x06)} Esc={Down(0x1B)}]"
           + $" キュー同期[L={SyncDown(0x01)} R={SyncDown(0x02)} M={SyncDown(0x04)} X1={SyncDown(0x05)} X2={SyncDown(0x06)} Esc={SyncDown(0x1B)}]";

    private static int Down(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0 ? 1 : 0;

    private static int SyncDown(int virtualKey) => (GetKeyState(virtualKey) & 0x8000) != 0 ? 1 : 0;

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int virtualKey);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int virtualKey);
}
