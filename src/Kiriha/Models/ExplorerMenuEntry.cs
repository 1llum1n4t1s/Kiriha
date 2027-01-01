using Avalonia.Media;

namespace Kiriha.Models;

public sealed class ExplorerMenuEntry
{
    public string Text { get; init; } = string.Empty;

    public string? Shortcut { get; init; }

    public string? Glyph { get; init; }

    public IImage? Image { get; init; }

    public bool IsSeparator { get; init; }

    public bool IsEnabled { get; init; } = true;

    public bool IsDefault { get; init; }

    public bool IsChecked { get; init; }

    public IReadOnlyList<ExplorerMenuEntry> Children { get; init; } = [];

    public Action? Invoke { get; init; }

    public static ExplorerMenuEntry Separator { get; } = new() { IsSeparator = true };
}
