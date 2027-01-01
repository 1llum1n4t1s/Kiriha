using Kiriha.Models;

namespace Kiriha.Services;

internal sealed record NewFilePreset(string Id, string MenuKey, string? StemKey, string Extension, string? Label = null)
{
    internal string DisplayName => Label is null
        ? LocalizationService.Text(MenuKey)
        : LocalizationService.Text(MenuKey, Label);
}

internal static class NewFileItemRules
{
    internal const int MaxExtensionLength = 16;

    internal const int MaxDisplayNameLength = 64;

    internal const int MaxStemLength = 120;

    internal static IReadOnlyList<NewFilePreset> Presets { get; } =
    [
        new("Text", "Text.NewFile.Preset.Text", "Text.New.TextDocumentName", ".txt"),
        new("Markdown", "Text.NewFile.Preset.Markdown", "Text.New.MarkdownDocumentName", ".md"),
        new("Csv", FileTypeFormatKey, null, ".csv", "CSV"),
        new("Sql", FileTypeFormatKey, null, ".sql", "SQL"),
        new("Json", FileTypeFormatKey, null, ".json", "JSON"),
        new("Yaml", FileTypeFormatKey, null, ".yaml", "YAML"),
        new("Toml", FileTypeFormatKey, null, ".toml", "TOML"),
    ];

    private const string FileTypeFormatKey = "Text.NewFile.FileTypeFormat";

    internal static NewFilePreset? FindPreset(string? id)
        => string.IsNullOrEmpty(id) ? null : Presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    internal static List<NewFileItemSetting> CreateDefaults()
        => Presets.Select(p => new NewFileItemSetting { Preset = p.Id }).ToList();

    internal static bool TryNormalizeExtension(string? input, out string extension)
    {
        extension = string.Empty;
        if (input is null)
        {
            return false;
        }

        var text = input.Trim();
        if (text.StartsWith("*.", StringComparison.Ordinal))
        {
            text = text[2..];
        }
        else if (text.StartsWith('.'))
        {
            text = text[1..];
        }

        if (text.Length is < 1 or > MaxExtensionLength)
        {
            return false;
        }

        var invalid = Path.GetInvalidFileNameChars();
        foreach (var c in text)
        {
            if (c == '.' || char.IsWhiteSpace(c) || char.IsControl(c) || Array.IndexOf(invalid, c) >= 0)
            {
                return false;
            }
        }

        extension = "." + text;
        return true;
    }

    internal static bool TryNormalizeDisplayName(string? input, out string name)
    {
        name = string.Empty;
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxDisplayNameLength)
        {
            return false;
        }

        var invalid = Path.GetInvalidFileNameChars();
        foreach (var c in text)
        {
            if (char.IsControl(c) || Array.IndexOf(invalid, c) >= 0)
            {
                return false;
            }
        }

        name = text;
        return true;
    }

    internal static List<NewFileItemSetting> Normalize(IEnumerable<NewFileItemSetting?>? items)
    {
        if (items is null)
        {
            return CreateDefaults();
        }

        var result = new List<NewFileItemSetting>();
        var usedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item is null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(item.Preset))
            {
                if (FindPreset(item.Preset) is not { } preset)
                {
                    result.Add(new NewFileItemSetting { Preset = item.Preset });
                    continue;
                }

                if (usedExtensions.Add(preset.Extension))
                {
                    result.Add(new NewFileItemSetting { Preset = preset.Id });
                }

                continue;
            }

            if (!TryNormalizeDisplayName(item.Name, out var name)
                || !TryNormalizeExtension(item.Extension, out var extension)
                || !usedExtensions.Add(extension))
            {
                continue;
            }

            result.Add(new NewFileItemSetting { Name = name, Extension = extension });
        }

        return result;
    }

    internal static bool HasRestorableDefaults(IEnumerable<NewFileItemSetting> items)
        => GetMissingPresets(items).Count > 0;

    internal static List<NewFileItemSetting> RestoreDefaults(IEnumerable<NewFileItemSetting> items)
    {
        var current = items.ToList();
        var restored = GetMissingPresets(current)
            .Select(p => new NewFileItemSetting { Preset = p.Id })
            .ToList();
        restored.AddRange(current);
        return restored;
    }

    private static List<NewFilePreset> GetMissingPresets(IEnumerable<NewFileItemSetting> items)
    {
        var current = items.ToList();
        var presentPresets = current
            .Where(i => !string.IsNullOrEmpty(i.Preset))
            .Select(i => i.Preset!)
            .ToHashSet(StringComparer.Ordinal);
        var userExtensions = current
            .Where(i => string.IsNullOrEmpty(i.Preset) && i.Extension is not null)
            .Select(i => i.Extension!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Presets
            .Where(p => !presentPresets.Contains(p.Id) && !userExtensions.Contains(p.Extension))
            .ToList();
    }

    internal static string BuildStem(NewFileChoice choice)
    {
        var raw = choice.StemKey is { } key
            ? LocalizationService.Text(key)
            : LocalizationService.Text("Text.New.FileNameFormat", choice.DisplayName);
        return SanitizeStem(raw, choice.Extension);
    }

    internal static string SanitizeStem(string raw, string extension)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Select(c => char.IsControl(c) || Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        var text = new string(chars);
        if (text.Length > MaxStemLength)
        {
            text = text[..MaxStemLength];
            if (char.IsHighSurrogate(text[^1]))
            {
                text = text[..^1];
            }
        }

        text = text.TrimEnd('.', ' ');
        return text.Length > 0 ? text : extension.TrimStart('.').ToUpperInvariant();
    }
}
