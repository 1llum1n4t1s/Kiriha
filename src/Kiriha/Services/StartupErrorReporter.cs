using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml;

namespace Kiriha.Services;

/// <summary>設定・Avalonia を初期化できない段階のエラーを OS の言語で表示する。</summary>
internal static partial class StartupErrorReporter
{
    private const string ResourcePrefix = "Kiriha.Startup.Locales.";

    internal static void Show(string key, Exception exception)
        => MessageBoxW(0, ReadText(key) + "\n\n" + exception.Message, "Kiriha", 0x10);

    internal static string ReadText(string key)
    {
        var assembly = typeof(StartupErrorReporter).Assembly;
        var locale = CultureInfo.CurrentUICulture.Name.Replace('-', '_');
        var names = assembly.GetManifestResourceNames();
        var exact = ResourcePrefix + locale + ".axaml";
        var languagePrefix = ResourcePrefix + CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        var selected = names.FirstOrDefault(name => name.Equals(exact, StringComparison.OrdinalIgnoreCase))
            ?? names.FirstOrDefault(name => name.StartsWith(languagePrefix + "_", StringComparison.OrdinalIgnoreCase)
                || name.Equals(languagePrefix + ".axaml", StringComparison.OrdinalIgnoreCase))
            ?? ResourcePrefix + "en_US.axaml";
        using var stream = assembly.GetManifestResourceStream(selected)
            ?? throw new InvalidOperationException("起動エラーの言語リソースがありません。");
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element
                && reader.GetAttribute("Key", "http://schemas.microsoft.com/winfx/2006/xaml") == key)
                return reader.ReadElementContentAsString();
        }
        throw new InvalidOperationException($"起動エラーの翻訳がありません: {key}");
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint owner, string text, string caption, uint type);
}
