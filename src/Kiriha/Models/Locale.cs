using System.Globalization;

namespace Kiriha.Models;

public sealed class Locale
{
    internal const string Fallback = "en_US";

    public string Name { get; }

    public string Key { get; }

    public Locale(string name, string key)
    {
        Name = name;
        Key = key;
    }

    public static readonly IReadOnlyList<Locale> Supported =
    [
        new Locale("日本語", "ja_JP"),
        new Locale("English", "en_US"),
        new Locale("Deutsch", "de_DE"),
        new Locale("Español", "es_ES"),
        new Locale("Français", "fr_FR"),
        new Locale("Italiano", "it_IT"),
        new Locale("Português (Brasil)", "pt_BR"),
        new Locale("Bahasa Indonesia", "id_ID"),
        new Locale("Filipino (Tagalog)", "fil_PH"),
        new Locale("Українська", "uk_UA"),
        new Locale("Русский", "ru_RU"),
        new Locale("简体中文", "zh_CN"),
        new Locale("繁體中文", "zh_TW"),
        new Locale("한국어", "ko_KR"),
        new Locale("தமிழ் (Tamil)", "ta_IN"),
        new Locale("संस्कृतम् (Sanskrit)", "sa"),
        new Locale("Latina (Latin)", "la"),
    ];

    public static bool IsSupported(string? key)
        => key is not null && Supported.Any(l => string.Equals(l.Key, key, StringComparison.Ordinal));

    internal static string Match(CultureInfo culture)
    {
        var exact = culture.Name.Replace('-', '_');
        if (IsSupported(exact))
        {
            return exact;
        }

        var lang = culture.TwoLetterISOLanguageName;

        if (lang == "zh")
        {
            var name = culture.Name;
            var traditional = name.Contains("Hant", StringComparison.OrdinalIgnoreCase)
                || name.Contains("TW", StringComparison.OrdinalIgnoreCase)
                || name.Contains("HK", StringComparison.OrdinalIgnoreCase)
                || name.Contains("MO", StringComparison.OrdinalIgnoreCase);
            return traditional ? "zh_TW" : "zh_CN";
        }

        if (lang is "fil" or "tl")
        {
            return "fil_PH";
        }

        if (IsSupported(lang))
        {
            return lang;
        }

        foreach (var locale in Supported)
        {
            if (locale.Key.StartsWith(lang + "_", StringComparison.Ordinal))
            {
                return locale.Key;
            }
        }

        return Fallback;
    }
}
