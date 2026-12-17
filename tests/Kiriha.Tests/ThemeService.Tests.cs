using Avalonia.Media;
using Avalonia.Styling;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>Application を作らず、リソースの組み立てだけを検証する。</summary>
public sealed class ThemeServiceBuildAcrylicResourcesTests
{
    private static Color BrushColor(Dictionary<string, object> resources, string key)
        => ((SolidColorBrush)resources[key]).Color;

    public static TheoryData<string, string, string> テーマごとの地色 => new()
    {
        { "Light", "#DEE1E6", "#FFFFFF" },
        { "Dark", "#202124", "#2B2C2F" },
        { "OneDark", "#21252B", "#282C34" },
        { "Dim", "#15202B", "#1E2732" },
    };

    private static ThemeVariant Variant(string name) => name switch
    {
        "Light" => ThemeVariant.Light,
        "Dark" => ThemeVariant.Dark,
        "OneDark" => ThemeService.OneDark,
        "Dim" => ThemeService.Dim,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(テーマごとの地色))]
    public void アクリル無効ならテーマの不透明な地色を使う(string variant, string tabStripHex, string contentHex)
    {
        var (tabStrip, content) = (Color.Parse(tabStripHex), Color.Parse(contentHex));
        var resources = ThemeService.BuildAcrylicResources(Variant(variant), false);

        Assert.Equal(
            (tabStrip, Color.FromArgb(0xFF, content.R, content.G, content.B), Colors.Transparent, false),
            (BrushColor(resources, "TabStripBg"), BrushColor(resources, "ContentBg"),
                BrushColor(resources, "AcrylicScrimBrush"), (bool)resources["MenuAcrylicVisible"]));
    }

    [Theory]
    [InlineData("Light", "#FFFFFF")]
    [InlineData("Dark", "#2B2C2F")]
    [InlineData("OneDark", "#282C34")]
    [InlineData("Dim", "#1E2732")]
    public void アクリル有効なら本文の面を半透明にして地色を透明にする(string variant, string contentHex)
    {
        var content = Color.Parse(contentHex);
        var resources = ThemeService.BuildAcrylicResources(Variant(variant), true);

        Assert.Equal(
            (Colors.Transparent, Color.FromArgb(0x99, content.R, content.G, content.B), true),
            (BrushColor(resources, "TabStripBg"), BrushColor(resources, "ContentBg"),
                (bool)resources["MenuAcrylicVisible"]));
    }

    [Fact]
    public void ライトのアクリルだけ淡い青白の地色にする()
    {
        var resources = ThemeService.BuildAcrylicResources(ThemeVariant.Light, true);

        Assert.Equal(
            (Color.Parse("#E4EEFC"), Color.FromArgb(0x80, 0xE4, 0xEE, 0xFC)),
            ((Color)resources["AcrylicTintColor"], BrushColor(resources, "AcrylicScrimBrush")));
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("OneDark")]
    [InlineData("Dim")]
    public void 暗い系のアクリルはテーマの地色を保つ(string variant)
    {
        var resources = ThemeService.BuildAcrylicResources(Variant(variant), true);

        Assert.Equal(
            BrushColor(ThemeService.BuildAcrylicResources(Variant(variant), false), "TabStripBg"),
            (Color)resources["AcrylicTintColor"]);
    }

    [Fact]
    public void アクリル無効のライトは通常の地色をアクリルの基準色にする()
    {
        var resources = ThemeService.BuildAcrylicResources(ThemeVariant.Light, false);

        Assert.Equal(Color.Parse("#DEE1E6"), (Color)resources["AcrylicTintColor"]);
    }

    [Theory]
    [InlineData("Light", "#F3F6FA")]
    [InlineData("Dark", "#202124")]
    [InlineData("OneDark", "#21252B")]
    [InlineData("Dim", "#15202B")]
    public void 設定タブの地色はテーマごとに選び本文と同じ濃さにする(string variant, string expected)
    {
        var color = Color.Parse(expected);

        var resources = ThemeService.BuildAcrylicResources(Variant(variant), true);

        Assert.Equal(Color.FromArgb(0x99, color.R, color.G, color.B), BrushColor(resources, "SettingsPageBg"));
    }

    [Fact]
    public void トーストの地色はアクリル有効でも透かさない()
    {
        var resources = ThemeService.BuildAcrylicResources(ThemeVariant.Dark, true);

        Assert.Equal(Color.Parse("#2B2C2F"), BrushColor(resources, "ToastBg"));
    }

    [Fact]
    public void 垂直タブの面は常に透明にする()
    {
        var resources = ThemeService.BuildAcrylicResources(ThemeVariant.Dark, false);

        Assert.Equal(Colors.Transparent, BrushColor(resources, "VerticalTabsSurfaceBg"));
    }

    [Fact]
    public void クロムの面はアクリル有効で半透明になる()
    {
        var resources = ThemeService.BuildAcrylicResources(ThemeVariant.Dark, true);

        Assert.Equal(
            (Color.Parse("#99202124"), Color.Parse("#992B2C2F"), Color.Parse("#9944454B"), Color.Parse("#992B2C2F"),
                Color.Parse("#992B2C2F")),
            (BrushColor(resources, "TabActiveBg"), BrushColor(resources, "SidebarBg"),
                BrushColor(resources, "OmniboxBg"), BrushColor(resources, "StatusBg"),
                BrushColor(resources, "MenuBg")));
    }
}
