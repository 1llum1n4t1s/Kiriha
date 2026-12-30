using System.ComponentModel;
using System.Globalization;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>起動・Setup のエラー画面に出す詳細（<see cref="StartupErrorReporter"/>）。</summary>
public sealed class StartupErrorReporterTests
{
    private static readonly string[] DetailKeys =
    [
        "Internal", "Busy", "LinkedPath", "NotFolder", "NotFile", "DuplicateData", "SourceChanged",
        "RegistrationUnverified", "AppNotExited", "UpdaterRunning", "LegacyInstall", "InstallerExit", "RestartFailed", "InvalidArguments", "InstallOverlap",
    ];

    private static T WithUICulture<T>(string culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try { return action(); }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("en-US")]
    [InlineData("es-ES")]
    [InlineData("fil-PH")]
    [InlineData("fr-FR")]
    [InlineData("id-ID")]
    [InlineData("it-IT")]
    [InlineData("ja-JP")]
    [InlineData("ko-KR")]
    [InlineData("la")]
    [InlineData("pt-BR")]
    [InlineData("ru-RU")]
    [InlineData("sa")]
    [InlineData("ta-IN")]
    [InlineData("uk-UA")]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    public void 詳細の翻訳キーは全ロケールで引数を埋められること(string culture)
    {
        var details = WithUICulture(culture, () => DetailKeys
            .Select(key => StartupErrorReporter.Detail(StartupErrorReporter.Tag(new IOException(), "Text.Startup.Detail." + key, "引数")))
            .ToArray());

        Assert.All(details, detail => Assert.DoesNotContain("{0}", detail));
    }

    [Fact]
    public void 対処できる自前の例外は選択言語の説明とパスを出すこと()
    {
        using var temp = new TempDirectory();
        var staging = StorageLayout.Staging(temp.Root);
        File.WriteAllText(staging, "x");
        var error = Assert.Throws<IOException>(() => StorageLayout.RelocateInstall(temp.Root));

        var (detail, expected) = WithUICulture("en-US", () => (StartupErrorReporter.Detail(error),
            string.Format(StartupErrorReporter.ReadText("Text.Startup.Detail.NotFolder"), staging)));

        Assert.Equal(expected, detail);
    }

    [Fact]
    public void Setupの引数と重なる保存先の誤りも選択言語で出すこと()
    {
        using var temp = new TempDirectory();
        var argument = Assert.Throws<ArgumentException>(() => InstallArguments.ParseInstallRoot(["--unknown"], temp.Root));
        var overlap = Assert.Throws<IOException>(() => InstallArguments.ParseInstallRoot(["-t", temp.Root], temp.Root));

        var (details, expected) = WithUICulture("en-US", () => (
            new[] { StartupErrorReporter.Detail(argument), StartupErrorReporter.Detail(overlap) },
            new[]
            {
                string.Format(StartupErrorReporter.ReadText("Text.Startup.Detail.InvalidArguments"), "--unknown"),
                string.Format(StartupErrorReporter.ReadText("Text.Startup.Detail.InstallOverlap"), temp.Root),
            }));

        Assert.Equal(expected, details);
    }

    [Fact]
    public void キーの無い自前の例外は本文を画面に出さないこと()
    {
        var error = Assert.Throws<IOException>(() => StorageLayout.EnsureSafePath(@"relative\path"));

        var detail = WithUICulture("en-US", () => StartupErrorReporter.Detail(error));

        Assert.Equal("An internal check failed.", detail);
    }

    [Fact]
    public void OS由来の文は残しWin32Exceptionの自前の説明は置き換えること()
    {
        Assert.Equal("OS の文: C:\\x", StartupErrorReporter.Detail(new IOException("OS の文: C:\\x")));
        Assert.Equal(new Win32Exception(5).Message, StartupErrorReporter.Detail(new Win32Exception(5, "自前の説明")));
    }
}
