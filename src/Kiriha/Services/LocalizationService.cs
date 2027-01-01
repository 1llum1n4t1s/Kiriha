using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Kiriha.Models;

namespace Kiriha.Services;

public static class LocalizationService
{
    public const string FallbackLocale = Locale.Fallback;

    private static readonly string s_detectedLocale = DetectDefaultLocale();

    private static ResourceDictionary? s_activeLocale;

    public static string CurrentLocale { get; private set; } = s_detectedLocale;

    public static event EventHandler? Changed;

    public static string Resolve(string? configured)
        => Locale.IsSupported(configured) ? configured! : s_detectedLocale;

    public static void SetLocale(string? configured)
    {
        var localeKey = Resolve(configured);
        if (Application.Current is not { } app)
        {
            CurrentLocale = localeKey;
            return;
        }

        if (!app.Resources.TryGetResource(localeKey, null, out var resource) ||
            resource is not ResourceDictionary target)
        {
            return;
        }

        if (ReferenceEquals(target, s_activeLocale))
        {
            CurrentLocale = localeKey;
            return;
        }

        if (s_activeLocale is not null)
        {
            app.Resources.MergedDictionaries.Remove(s_activeLocale);
        }

        app.Resources.MergedDictionaries.Add(target);
        s_activeLocale = target;
        CurrentLocale = localeKey;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    internal static Func<string, string?>? ResolverOverride { get; set; }

    public static string Text(string key)
    {
        if (ResolverOverride?.Invoke(key) is { } overridden)
        {
            return overridden;
        }

        if (Application.Current is { } app &&
            app.TryFindResource(key, out var value) &&
            value is string text)
        {
            return text;
        }

        return key;
    }

    public static string Text(string key, params object?[] args)
    {
        var format = Text(key);
        try
        {
            return string.Format(CultureInfo.CurrentCulture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }

    internal static string DetectDefaultLocale()
    {
        try
        {
            return MatchLocale(CultureInfo.CurrentUICulture);
        }
        catch (CultureNotFoundException)
        {
            return FallbackLocale;
        }
    }

    internal static string MatchLocale(CultureInfo culture) => Locale.Match(culture);
}
