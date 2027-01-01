using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Kiriha.Services;

public static class ThemeService
{
    public static readonly ThemeVariant OneDark = new("OneDark", ThemeVariant.Dark);

    public static readonly ThemeVariant Dim = new("Dim", ThemeVariant.Dark);

    private static bool _acrylicEnabled;
    private static Color? _lastAppliedAccent;
    private static ThemeVariant? _lastAppliedVariant;
    private static bool? _lastAppliedAcrylic;
    private static int _applyScheduled;

    public static void Initialize(Application app, bool acrylicEnabled)
    {
        _acrylicEnabled = acrylicEnabled;
        Apply(app);

        var platformSettings = app.PlatformSettings;
        if (platformSettings is not null)
        {
            platformSettings.ColorValuesChanged += (_, _) => ScheduleApply(app);
        }

        ApplyClassicMenuTheme(app);
        app.ActualThemeVariantChanged += (_, _) => ApplyClassicMenuTheme(app);
    }

    private static void ApplyClassicMenuTheme(Application app)
    {
        var variant = app.ActualThemeVariant;
        ClassicMenuThemeService.SetDark(variant == ThemeVariant.Dark || variant == OneDark || variant == Dim);
    }

    public static void SetAcrylicEnabled(Application app, bool enabled)
    {
        _acrylicEnabled = enabled;
        Apply(app);
    }

    public static bool IsAcrylicEnabled => _acrylicEnabled;

    private static void ScheduleApply(Application app)
    {
        if (Interlocked.Exchange(ref _applyScheduled, 1) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _applyScheduled, 0);
            Apply(app);
        });
    }

    private static void Apply(Application app)
    {
        Color accent;
        try
        {
            if (app.PlatformSettings?.GetColorValues() is not { } colors)
            {
                return;
            }

            accent = colors.AccentColor1;
        }
        catch
        {
            return;
        }

        var variant = app.ActualThemeVariant;
        if (_lastAppliedAccent == accent
            && _lastAppliedVariant == variant
            && _lastAppliedAcrylic == _acrylicEnabled)
        {
            return;
        }

        _lastAppliedAccent = accent;
        _lastAppliedVariant = variant;
        _lastAppliedAcrylic = _acrylicEnabled;

        app.Resources["SystemAccentColor"] = accent;
        app.Resources["SystemAccentColorDark1"] = Shade(accent, 0.82);
        app.Resources["SystemAccentColorDark2"] = Shade(accent, 0.66);
        app.Resources["SystemAccentColorDark3"] = Shade(accent, 0.50);
        app.Resources["SystemAccentColorLight1"] = Tint(accent, 0.18);
        app.Resources["SystemAccentColorLight2"] = Tint(accent, 0.36);
        app.Resources["SystemAccentColorLight3"] = Tint(accent, 0.54);

        app.Resources["AccentBrush"] = new SolidColorBrush(accent);
        app.Resources["AccentSelectionBrush"] = new SolidColorBrush(Color.FromArgb(0x38, accent.R, accent.G, accent.B));
        app.Resources["AccentHoverBrush"] = new SolidColorBrush(Color.FromArgb(0x20, accent.R, accent.G, accent.B));

        ApplyAcrylicBackgrounds(app);
    }

    private static Color Shade(Color c, double factor)
        => Color.FromRgb((byte)(c.R * factor), (byte)(c.G * factor), (byte)(c.B * factor));

    private static Color Tint(Color c, double amount)
        => Color.FromRgb(
            (byte)(c.R + (255 - c.R) * amount),
            (byte)(c.G + (255 - c.G) * amount),
            (byte)(c.B + (255 - c.B) * amount));

    private static readonly Color LightTabStripBg = Color.Parse("#DEE1E6");
    private static readonly Color LightContentBg = Color.Parse("#FFFFFF");
    private static readonly Color LightSidebarBg = Color.Parse("#F8F9FA");
    private static readonly Color LightOmniboxBg = Color.Parse("#E6E9EC");
    private static readonly Color LightStatusBg = Color.Parse("#F8F9FA");
    private static readonly Color LightTabActiveBg = Color.Parse("#FFFFFF");

    private static readonly Color DarkTabStripBg = Color.Parse("#202124");
    private static readonly Color DarkContentBg = Color.Parse("#2B2C2F");
    private static readonly Color DarkSidebarBg = Color.Parse("#2B2C2F");
    private static readonly Color DarkOmniboxBg = Color.Parse("#44454B");
    private static readonly Color DarkStatusBg = Color.Parse("#2B2C2F");
    private static readonly Color DarkTabActiveBg = Color.Parse("#202124");

    private static readonly Color OneDarkTabStripBg = Color.Parse("#21252B");
    private static readonly Color OneDarkContentBg = Color.Parse("#282C34");
    private static readonly Color OneDarkSidebarBg = Color.Parse("#282C34");
    private static readonly Color OneDarkOmniboxBg = Color.Parse("#454952");
    private static readonly Color OneDarkStatusBg = Color.Parse("#282C34");
    private static readonly Color OneDarkTabActiveBg = Color.Parse("#21252B");

    private static readonly Color LightAcrylicBase = Color.Parse("#E4EEFC");

    private static readonly Color LightSettingsPageBg = Color.Parse("#F3F6FA");
    private static readonly Color DarkSettingsPageBg = Color.Parse("#202124");
    private static readonly Color OneDarkSettingsPageBg = Color.Parse("#21252B");
    private static readonly Color DimSettingsPageBg = Color.Parse("#15202B");

    private static readonly Color DimTabStripBg = Color.Parse("#15202B");
    private static readonly Color DimContentBg = Color.Parse("#1E2732");
    private static readonly Color DimSidebarBg = Color.Parse("#1E2732");
    private static readonly Color DimOmniboxBg = Color.Parse("#394452");
    private static readonly Color DimStatusBg = Color.Parse("#1E2732");
    private static readonly Color DimTabActiveBg = Color.Parse("#15202B");

    private const byte ContentAlpha = 0x99;

    private const byte ChromeAlpha = 0x99;

    private const byte ScrimAlpha = 0x80;

    private const byte MenuAlpha = 0x99;

    private static void ApplyAcrylicBackgrounds(Application app)
    {
        foreach (var (key, value) in BuildAcrylicResources(app.ActualThemeVariant, _acrylicEnabled))
        {
            app.Resources[key] = value;
        }
    }

    internal static Dictionary<string, object> BuildAcrylicResources(ThemeVariant variant, bool acrylicEnabled)
    {
        var resources = new Dictionary<string, object>();
        var (tabStrip, content, sidebar, omnibox, status, tabActive) = variant == OneDark
            ? (OneDarkTabStripBg, OneDarkContentBg, OneDarkSidebarBg, OneDarkOmniboxBg, OneDarkStatusBg, OneDarkTabActiveBg)
            : variant == Dim
                ? (DimTabStripBg, DimContentBg, DimSidebarBg, DimOmniboxBg, DimStatusBg, DimTabActiveBg)
                : variant == ThemeVariant.Dark
                    ? (DarkTabStripBg, DarkContentBg, DarkSidebarBg, DarkOmniboxBg, DarkStatusBg, DarkTabActiveBg)
                    : (LightTabStripBg, LightContentBg, LightSidebarBg, LightOmniboxBg, LightStatusBg, LightTabActiveBg);

        var isDark = variant == ThemeVariant.Dark || variant == OneDark || variant == Dim;
        var acrylicBase = acrylicEnabled && !isDark ? LightAcrylicBase : tabStrip;

        resources["AcrylicTintColor"] = acrylicBase;

        resources["TabStripBg"] = new SolidColorBrush(acrylicEnabled ? Colors.Transparent : tabStrip);

        resources["AcrylicScrimBrush"] = new SolidColorBrush(
            acrylicEnabled ? WithAlpha(acrylicBase, ScrimAlpha) : Colors.Transparent);
        resources["VerticalTabsSurfaceBg"] = new SolidColorBrush(Colors.Transparent);
        resources["ContentBg"] = new SolidColorBrush(WithAlpha(content, acrylicEnabled ? ContentAlpha : (byte)0xFF));
        resources["ToastBg"] = new SolidColorBrush(content);
        var settingsPage = variant == OneDark
            ? OneDarkSettingsPageBg
            : variant == Dim
                ? DimSettingsPageBg
                : variant == ThemeVariant.Dark
                    ? DarkSettingsPageBg
                    : LightSettingsPageBg;
        resources["SettingsPageBg"] = new SolidColorBrush(
            WithAlpha(settingsPage, acrylicEnabled ? ContentAlpha : (byte)0xFF));
        resources["MenuBg"] = new SolidColorBrush(WithAlpha(content, acrylicEnabled ? MenuAlpha : (byte)0xFF));
        resources["MenuAcrylicVisible"] = acrylicEnabled;
        resources["TabActiveBg"] = new SolidColorBrush(WithAlpha(tabActive, acrylicEnabled ? ChromeAlpha : (byte)0xFF));
        resources["SidebarBg"] = new SolidColorBrush(WithAlpha(sidebar, acrylicEnabled ? ChromeAlpha : (byte)0xFF));
        resources["OmniboxBg"] = new SolidColorBrush(WithAlpha(omnibox, acrylicEnabled ? ChromeAlpha : (byte)0xFF));
        resources["StatusBg"] = new SolidColorBrush(WithAlpha(status, acrylicEnabled ? ChromeAlpha : (byte)0xFF));
        return resources;
    }

    private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
}
