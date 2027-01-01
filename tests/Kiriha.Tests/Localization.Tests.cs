using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Kiriha.Models;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

internal static class LocaleTestBootstrap
{
    [ModuleInitializer]
    internal static void UseJapaneseResources()
    {
        var path = LocaleResourceFiles.Find("ja_JP");
        if (path is null)
        {
            return;
        }

        var table = LocaleResourceFiles.ReadEntries(path);
        LocalizationService.ResolverOverride = key => table.TryGetValue(key, out var value) ? value : null;
    }
}

internal static partial class LocaleResourceFiles
{
    [GeneratedRegex("x:Key=\"([^\"]+)\"[^>]*>(.*?)</x:String>", RegexOptions.Singleline)]
    internal static partial Regex EntryPattern();

    [GeneratedRegex("x:Key=\"([^\"]+)\"")]
    internal static partial Regex KeyPattern();

    [GeneratedRegex(@"\{(\d+)\}")]
    internal static partial Regex PlaceholderPattern();

    public static string? Directory([CallerFilePath] string sourceFile = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(sourceFile)!);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Kiriha", "Assets", "Locales");
            if (System.IO.Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    public static string? Find(string localeKey)
    {
        var directory = Directory();
        if (directory is null)
        {
            return null;
        }

        var path = Path.Combine(directory, localeKey + ".axaml");
        return File.Exists(path) ? path : null;
    }

    public static Dictionary<string, string> ReadEntries(string path)
        => EntryPattern().Matches(File.ReadAllText(path)).ToDictionary(
            m => m.Groups[1].Value,
            m => m.Groups[2].Value
                .Replace("&#10;", "\n", StringComparison.Ordinal)
                .Replace("&lt;", "<", StringComparison.Ordinal)
                .Replace("&gt;", ">", StringComparison.Ordinal)
                .Replace("&quot;", "\"", StringComparison.Ordinal)
                .Replace("&amp;", "&", StringComparison.Ordinal),
            StringComparer.Ordinal);
}

public sealed class LocaleDetectionTests
{
    [Theory]
    [InlineData("ja-JP", "ja_JP")]
    public void 完全一致するカルチャはそのまま対応する(string culture, string expected)
    {
        Assert.Equal(expected, LocalizationService.MatchLocale(new CultureInfo(culture)));
    }

    [Theory]
    [InlineData("ja", "ja_JP")]
    [InlineData("en-GB", "en_US")]
    public void 地域違いは同一言語のキーへ寄せる(string culture, string expected)
    {
        Assert.Equal(expected, LocalizationService.MatchLocale(new CultureInfo(culture)));
    }

    [Theory]
    [InlineData("zh-Hans", "zh_CN")]
    [InlineData("zh-HK", "zh_TW")]
    [InlineData("zh-MO", "zh_TW")]
    [InlineData("zh-Hant", "zh_TW")]
    public void 中国語は簡体と繁体を判別する(string culture, string expected)
    {
        Assert.Equal(expected, LocalizationService.MatchLocale(new CultureInfo(culture)));
    }

    [Theory]
    [InlineData("fil")]
    public void フィリピン語はfilPHへ対応する(string culture)
    {
        Assert.Equal("fil_PH", LocalizationService.MatchLocale(new CultureInfo(culture)));
    }

    [Theory]
    [InlineData("sa", "sa")]
    [InlineData("sa-IN", "sa")]
    public void 二文字キーの言語も判別できる(string culture, string expected)
    {
        Assert.Equal(expected, LocalizationService.MatchLocale(new CultureInfo(culture)));
    }

    [Theory]
    [InlineData("sv-SE")]
    public void 未対応の言語は英語へフォールバックする(string culture)
    {
        Assert.Equal(LocalizationService.FallbackLocale, LocalizationService.MatchLocale(new CultureInfo(culture)));
    }
}

public sealed class LocaleResourceTests
{
    private static string? FindLocalesDirectory() => LocaleResourceFiles.Directory();

    private static Dictionary<string, string[]> LoadAllKeys(string directory)
        => Directory.GetFiles(directory, "*.axaml")
            .ToDictionary(
                path => Path.GetFileNameWithoutExtension(path)!,
                path => LocaleResourceFiles.KeyPattern().Matches(File.ReadAllText(path))
                    .Select(m => m.Groups[1].Value)
                    .ToArray(),
                StringComparer.Ordinal);

    [Fact]
    public void 対応言語ごとにリソースファイルが存在する()
    {
        var directory = FindLocalesDirectory();
        Assert.NotNull(directory);

        var files = LoadAllKeys(directory!);
        Assert.Equal(
            Locale.Supported.Select(l => l.Key).Order(StringComparer.Ordinal),
            files.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void 全言語のキー集合が一致し重複もない()
    {
        var directory = FindLocalesDirectory();
        Assert.NotNull(directory);

        var files = LoadAllKeys(directory!);
        var baseline = files["ja_JP"];
        Assert.NotEmpty(baseline);

        foreach (var (name, keys) in files)
        {
            Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
            var missing = baseline.Except(keys, StringComparer.Ordinal).ToArray();
            var extra = keys.Except(baseline, StringComparer.Ordinal).ToArray();
            Assert.True(missing.Length == 0, $"{name}: 不足キー {string.Join(", ", missing)}");
            Assert.True(extra.Length == 0, $"{name}: 余分なキー {string.Join(", ", extra)}");
        }
    }

    [Fact]
    public void 全言語で左ペイン切り替えの3つの名前が互いに異なる()
    {
        var directory = FindLocalesDirectory();
        Assert.NotNull(directory);
        string[] paneKeys = ["Text.Sidebar.QuickAccess", "Text.Sidebar.TreeView", "Text.Sidebar.Bookmarks"];

        var duplicated = Directory.GetFiles(directory!, "*.axaml")
            .Where(path =>
            {
                var entries = LocaleResourceFiles.ReadEntries(path);
                return paneKeys.Select(key => entries[key].Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paneKeys.Length;
            })
            .Select(path => Path.GetFileNameWithoutExtension(path));

        Assert.Empty(duplicated);
    }

    [Fact]
    public void 書式プレースホルダーの集合が全言語で揃っている()
    {
        var directory = FindLocalesDirectory();
        Assert.NotNull(directory);

        Dictionary<string, string> Load(string localeKey)
            => LocaleResourceFiles.EntryPattern().Matches(File.ReadAllText(Path.Combine(directory!, localeKey + ".axaml")))
                .ToDictionary(
                    m => m.Groups[1].Value,
                    m => string.Join(",", LocaleResourceFiles.PlaceholderPattern().Matches(m.Groups[2].Value)
                        .Select(p => int.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture))
                        .Distinct()
                        .Order()),
                    StringComparer.Ordinal);

        var baseline = Load("ja_JP");
        foreach (var locale in Locale.Supported.Where(l => l.Key != "ja_JP"))
        {
            var actual = Load(locale.Key);
            foreach (var (key, placeholders) in baseline)
            {
                Assert.True(actual[key] == placeholders,
                    $"{locale.Key} の {key}: プレースホルダーが {{{placeholders}}} ではなく {{{actual[key]}}}");
            }
        }
    }

    [Fact]
    public void Avalonia標準テキストメニューのキーを全言語が上書きしている()
    {
        var directory = FindLocalesDirectory();
        Assert.NotNull(directory);

        string[] required =
        [
            "StringTextFlyoutCutText", "StringTextFlyoutCopyText", "StringTextFlyoutPasteText",
            "StringScrollBarScrollHere", "StringScrollBarTop", "StringScrollBarBottom",
            "StringScrollBarPageUp", "StringScrollBarPageDown", "StringScrollBarScrollUp", "StringScrollBarScrollDown",
            "StringScrollBarLeftEdge", "StringScrollBarRightEdge", "StringScrollBarPageLeft", "StringScrollBarPageRight",
            "StringScrollBarScrollLeft", "StringScrollBarScrollRight",
        ];

        foreach (var (name, keys) in LoadAllKeys(directory!))
        {
            foreach (var key in required)
            {
                Assert.True(keys.Contains(key, StringComparer.Ordinal), $"{name}: {key} がありません");
            }
        }
    }
}
