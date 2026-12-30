using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml;

namespace Kiriha.Services;

/// <summary>設定・Avalonia を初期化できない段階のエラーを OS の言語で表示する。</summary>
internal static partial class StartupErrorReporter
{
    private const string ResourcePrefix = "Kiriha.Startup.Locales.";

    private const string DetailData = "Kiriha.StartupDetail";

    internal static void Show(string key, Exception exception)
        => MessageBoxW(0, ReadText(key) + "\n\n" + Detail(exception), "Kiriha", 0x10);

    /// <summary>
    /// 自前の例外に画面用の翻訳キーと引数を付ける。キーを省くと画面には本文を出さない。
    /// 呼び出し元の catch が型を見るので、例外の型は変えずに <see cref="Exception.Data"/> へ持たせる。
    /// </summary>
    internal static T Tag<T>(T exception, string? key = null, params string[] args) where T : Exception
    {
        exception.Data[DetailData] = (string[])[key ?? "Text.Startup.Detail.Internal", .. args];
        return exception;
    }

    internal static string Detail(Exception exception)
    {
        if (exception.Data[DetailData] is string[] detail)
            return string.Format(CultureInfo.CurrentCulture, ReadText(detail[0]), (object[])detail[1..]);
        return exception is Win32Exception native ? new Win32Exception(native.NativeErrorCode).Message : exception.Message;
    }

    internal static string ReadText(string key)
    {
        var assembly = typeof(StartupErrorReporter).Assembly;
        var selected = ResourcePrefix + Models.Locale.Match(CultureInfo.CurrentUICulture) + ".axaml";
        using var stream = assembly.GetManifestResourceStream(selected)
            ?? assembly.GetManifestResourceStream(ResourcePrefix + Models.Locale.Fallback + ".axaml")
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
