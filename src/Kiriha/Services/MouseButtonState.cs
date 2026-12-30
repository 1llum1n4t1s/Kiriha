using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>
/// 物理的なマウスボタンの押下状態。ドラッグ＆ドロップの受け側で「右ボタンドラッグかどうか」を
/// 判定するために使う。Avalonia の DragEventArgs はキーボード修飾（KeyModifiers）しか公開せず、
/// マウスボタンを取れないため、ここだけ Win32 に降りる。
///
/// GetKeyState ではなく GetAsyncKeyState を使う: 別プロセス（エクスプローラー等）が開始した
/// ドラッグでは、ドラッグ中のマウスメッセージがこちらのスレッドのキューに入らないため、
/// キュー同期型の GetKeyState はボタンが上がったままに見える。
/// </summary>
internal static partial class MouseButtonState
{
    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;
    private const int SmSwapButton = 23;

    /// <summary>副ボタン（通常は右ボタン）が物理的に押されているか。</summary>
    public static bool IsRightButtonDown
        => (GetAsyncKeyState(SecondaryButtonKey(GetSystemMetrics(SmSwapButton) != 0)) & 0x8000) != 0;

    /// <summary>GetAsyncKeyState は物理ボタンを返すので、主ボタンを右にしている場合は左を見る。</summary>
    internal static int SecondaryButtonKey(bool swapped) => swapped ? VkLButton : VkRButton;

    /// <summary>診断ログ用。OS から見た各マウスボタンの押下状態（L・R・M・X1・X2）を文字列にする。</summary>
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
