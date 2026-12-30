using Avalonia.Input;

namespace Kiriha.Controls;

/// <summary>ウィンドウのショートカットの修飾キー判定。</summary>
/// <remarks>
/// AltGr は Ctrl+Alt として届くので、Ctrl+Alt を Ctrl や Alt のショートカットとして扱うと文字が打てなくなる。
/// 「押されていないこと」を条件にする側は、ここを通さず生の修飾キーを見る（通すと条件が広がるため）。
/// </remarks>
internal static class ShortcutKeys
{
    private const KeyModifiers ControlAlt = KeyModifiers.Control | KeyModifiers.Alt;

    public static bool IsControl(KeyModifiers modifiers) => (modifiers & ControlAlt) == KeyModifiers.Control;

    public static bool IsAlt(KeyModifiers modifiers) => (modifiers & ControlAlt) == KeyModifiers.Alt;

    /// <summary>右クリックメニューを出すキー（アプリケーションキー / Shift+F10）。</summary>
    public static bool IsContextMenu(Key key, KeyModifiers modifiers)
        => key == Key.Apps
           || (key == Key.F10 && modifiers.HasFlag(KeyModifiers.Shift) && (modifiers & ControlAlt) == 0);
}
