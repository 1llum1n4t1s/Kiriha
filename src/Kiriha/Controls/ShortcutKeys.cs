using Avalonia.Input;

namespace Kiriha.Controls;

internal static class ShortcutKeys
{
    private const KeyModifiers ControlAlt = KeyModifiers.Control | KeyModifiers.Alt;

    public static bool IsControl(KeyModifiers modifiers) => (modifiers & ControlAlt) == KeyModifiers.Control;

    public static bool IsAlt(KeyModifiers modifiers) => (modifiers & ControlAlt) == KeyModifiers.Alt;

    public static bool IsContextMenu(Key key, KeyModifiers modifiers)
        => key == Key.Apps
           || (key == Key.F10 && modifiers.HasFlag(KeyModifiers.Shift) && (modifiers & ControlAlt) == 0);
}
