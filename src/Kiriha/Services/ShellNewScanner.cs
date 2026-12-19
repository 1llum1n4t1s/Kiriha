using System.Security;
using System.Text;
using Kiriha.Models;
using Microsoft.Win32;

namespace Kiriha.Services;

/// <summary>この PC の ShellNew 登録から読み取った、新規作成できるファイルの種類 1 件。</summary>
/// <param name="Extension">先頭ドット付きの拡張子。</param>
/// <param name="DisplayName">メニューに出す名前（Windows の表示言語のまま）。</param>
/// <param name="Content">作るファイルの中身。</param>
internal sealed record ShellNewEntry(string Extension, string DisplayName, NewFileContent Content);

/// <summary>ShellNew の走査が OS から受け取る機能。テストでは差し替える。</summary>
/// <param name="LoadIndirectString">"@dll,-id" 形式の間接文字列を解決する（解決できなければ null）。</param>
/// <param name="GetTypeName">拡張子から Windows の種類名を引く（取れなければ null）。</param>
/// <param name="TemplateDirectories">名前だけの FileName を探すフォルダーを優先順に並べたもの。</param>
/// <param name="FileExists">テンプレートの実在確認。</param>
/// <param name="Expand">環境変数の展開。</param>
internal sealed record ShellNewEnvironment(
    Func<string, string?> LoadIndirectString,
    Func<string, string?> GetTypeName,
    IReadOnlyList<string> TemplateDirectories,
    Func<string, bool> FileExists,
    Func<string, string> Expand)
{
    /// <summary>本番の環境。名前だけの FileName は、ユーザーの Templates → 共通 Templates → %WINDIR%\ShellNew の順に探す。</summary>
    public static ShellNewEnvironment CreateDefault()
    {
        var directories = new List<string>();
        void Add(string path)
        {
            if (!string.IsNullOrEmpty(path))
            {
                directories.Add(path);
            }
        }

        Add(Environment.GetFolderPath(Environment.SpecialFolder.Templates));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonTemplates));
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(windows))
        {
            Add(Path.Combine(windows, "ShellNew"));
        }

        return new ShellNewEnvironment(
            ShellDisplayService.TryLoadIndirectString,
            ShellDisplayService.TryGetTypeName,
            directories,
            File.Exists,
            Environment.ExpandEnvironmentVariables);
    }
}

/// <summary>
/// HKEY_CLASSES_ROOT の ShellNew 登録を読み、Kiriha の「新規ファイル作成」へ出せるものだけを取り出す。
/// NullFile（空ファイル）・Data（固定バイト列）・FileName（テンプレートのコピー）で作れるものが対象で、
/// Command・Handler など外部のコードを呼ぶ型は出さない（作成先のパスが分からず、名前入力にも乗らないため）。
/// </summary>
/// <remarks>
/// ShellNew キーの探し方は Explorer と少し違う。この PC では HKCU が .docx などの既定値を実在しない ProgID へ
/// 上書きしていて、実体は <c>.docx\Word.Document.12\ShellNew</c> にある。そのため既定値が指す ProgID で見つからなければ
/// 拡張子キー直下の他のサブキーも名前順に探す。
/// </remarks>
internal static class ShellNewScanner
{
    /// <summary>Data として受け付ける最大バイト数。</summary>
    private const int MaxDataBytes = 1024 * 1024;

    /// <summary>ShellNew を探すときに飛ばす、ProgID ではないサブキー。</summary>
    private static readonly HashSet<string> NonProgIdSubKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "OpenWithProgids",
        "OpenWithList",
        "PersistentHandler",
        "ShellEx",
        "ShellNew",
    };

    /// <summary>本番（HKEY_CLASSES_ROOT）を走査する。</summary>
    internal static IReadOnlyList<ShellNewEntry> Scan(CancellationToken cancellationToken)
        => Scan(Registry.ClassesRoot, ShellNewEnvironment.CreateDefault(), cancellationToken);

    /// <summary>
    /// <paramref name="classesRoot"/> 直下の「.拡張子」キーごとに ShellNew を探し、作成できるものを返す。
    /// 拡張子単位の読み取り失敗はその拡張子だけ飛ばす。
    /// </summary>
    internal static IReadOnlyList<ShellNewEntry> Scan(
        RegistryKey classesRoot,
        ShellNewEnvironment environment,
        CancellationToken cancellationToken)
    {
        var entries = new List<ShellNewEntry>();
        foreach (var name in classesRoot.GetSubKeyNames())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!name.StartsWith('.') || !NewFileItemRules.TryNormalizeExtension(name, out var extension))
            {
                continue;
            }

            try
            {
                if (TryReadExtension(classesRoot, name, extension, environment) is { } entry)
                {
                    entries.Add(entry);
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
            {
                Logger.Log($"ShellNew を読めなかったため {name} を飛ばします: {ex.Message}", LogLevel.Debug);
            }
        }

        return entries;
    }

    private static ShellNewEntry? TryReadExtension(
        RegistryKey classesRoot,
        string keyName,
        string extension,
        ShellNewEnvironment environment)
    {
        using var extensionKey = classesRoot.OpenSubKey(keyName);
        if (extensionKey is null)
        {
            return null;
        }

        // 最初に見つかった ShellNew で決める。除外に当たっても、別の候補へは進まない。
        var (shellNew, progId) = FindShellNewKey(extensionKey);
        if (shellNew is null)
        {
            return null;
        }

        using (shellNew)
        {
            if (ReadContent(shellNew, environment) is not { } content)
            {
                return null;
            }

            return new ShellNewEntry(extension, ResolveDisplayName(classesRoot, shellNew, progId, extension, environment), content);
        }
    }

    /// <summary>
    /// ShellNew キーを探す。(1) 拡張子の既定値が指す ProgID の下、(2) 拡張子キー直下、
    /// (3) その他のサブキーの下（名前順）。見つけた ProgID 名（(2) では null）を一緒に返す。
    /// </summary>
    private static (RegistryKey? ShellNew, string? ProgId) FindShellNewKey(RegistryKey extensionKey)
    {
        if (extensionKey.GetValue(null) is string defaultValue && defaultValue.Length > 0)
        {
            var viaDefault = OpenShellNewUnder(extensionKey, defaultValue);
            if (viaDefault is not null)
            {
                return (viaDefault, defaultValue);
            }
        }

        var direct = extensionKey.OpenSubKey("ShellNew");
        if (direct is not null)
        {
            return (direct, null);
        }

        foreach (var child in extensionKey.GetSubKeyNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (NonProgIdSubKeys.Contains(child))
            {
                continue;
            }

            var viaChild = OpenShellNewUnder(extensionKey, child);
            if (viaChild is not null)
            {
                return (viaChild, child);
            }
        }

        return (null, null);
    }

    private static RegistryKey? OpenShellNewUnder(RegistryKey parent, string childName)
    {
        try
        {
            using var child = parent.OpenSubKey(childName);
            return child?.OpenSubKey("ShellNew");
        }
        catch (ArgumentException)
        {
            // 255 文字を超えるなど、キー名として使えない既定値。
            return null;
        }
    }

    /// <summary>ShellNew の値から作るファイルの中身を決める。Kiriha で作れない型は null。</summary>
    private static NewFileContent? ReadContent(RegistryKey shellNew, ShellNewEnvironment environment)
    {
        var values = new HashSet<string>(shellNew.GetValueNames(), StringComparer.OrdinalIgnoreCase);
        var subKeys = new HashSet<string>(shellNew.GetSubKeyNames(), StringComparer.OrdinalIgnoreCase);

        // Handler は外部のコードが作る。Config の IsFolder / NoExtension は「ファイルではない」項目。
        if (values.Contains("Handler") || subKeys.Contains("Handler"))
        {
            return null;
        }

        if (subKeys.Contains("Config"))
        {
            using var config = shellNew.OpenSubKey("Config");
            var configValues = config?.GetValueNames() ?? [];
            if (configValues.Any(v => v.Equals("IsFolder", StringComparison.OrdinalIgnoreCase)
                                      || v.Equals("NoExtension", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
        }

        // 優先順位は FileName → Command → Data → NullFile。Command は外部のコードを呼ぶので除外する。
        if (values.Contains("FileName"))
        {
            return ReadFileName(shellNew, environment);
        }

        if (values.Contains("Command"))
        {
            return null;
        }

        if (values.Contains("Data"))
        {
            return ReadData(shellNew);
        }

        return values.Contains("NullFile") ? NewFileContent.Empty : null;
    }

    /// <summary>
    /// FileName を実在するテンプレートへ解決する。ドライブ文字つきの絶対パスはそのまま、
    /// 名前だけのものは Templates 系のフォルダーから探す。UNC・デバイスパス・相対指定・".." は除外する。
    /// </summary>
    private static NewFileContent? ReadFileName(RegistryKey shellNew, ShellNewEnvironment environment)
    {
        var kind = shellNew.GetValueKind("FileName");
        if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString)
            || shellNew.GetValue("FileName", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string raw)
        {
            return null;
        }

        var text = environment.Expand(raw).Trim();
        if (text.Length == 0
            || text.StartsWith(@"\\", StringComparison.Ordinal)
            || text.StartsWith("//", StringComparison.Ordinal)
            || text.Split('\\', '/').Contains(".."))
        {
            return null;
        }

        if (text.Length >= 3
            && char.IsAsciiLetter(text[0])
            && text[1] == ':'
            && (text[2] == '\\' || text[2] == '/')
            && Path.IsPathFullyQualified(text))
        {
            return environment.FileExists(text) ? NewFileContent.FromTemplate(text) : null;
        }

        // 名前だけ以外（"\foo"・"C:foo"・"sub\foo"）は、どこを指すか曖昧なので出さない。
        if (text.IndexOfAny(['\\', '/', ':']) >= 0 || text.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return null;
        }

        foreach (var directory in environment.TemplateDirectories)
        {
            var candidate = Path.Combine(directory, text);
            if (environment.FileExists(candidate))
            {
                return NewFileContent.FromTemplate(candidate);
            }
        }

        return null;
    }

    /// <summary>Data を固定のバイト列として読む。REG_BINARY はそのまま、REG_SZ / REG_EXPAND_SZ は ASCII だけ受け付ける。</summary>
    private static NewFileContent? ReadData(RegistryKey shellNew)
    {
        var kind = shellNew.GetValueKind("Data");
        var raw = shellNew.GetValue("Data", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        byte[] data;
        switch (kind)
        {
            case RegistryValueKind.Binary when raw is byte[] binary:
                data = binary;
                break;
            case RegistryValueKind.String or RegistryValueKind.ExpandString when raw is string text:
                if (text.Any(c => c > 0x7F))
                {
                    return null;
                }

                // 終端の NUL は付けない（Explorer が書き出すのは文字列そのもの）。
                data = Encoding.ASCII.GetBytes(text);
                break;
            default:
                return null;
        }

        if (data.Length > MaxDataBytes)
        {
            return null;
        }

        return data.Length == 0 ? NewFileContent.Empty : NewFileContent.FromBytes(data);
    }

    /// <summary>
    /// メニューに出す名前を決める。(1) MenuText (2) ShellNew を持っていた ProgID の FriendlyTypeName、無ければ既定値
    /// (3) Windows の種類名 (4) 拡張子の大文字。ItemName は新規作成後の初期名なので使わない。
    /// </summary>
    private static string ResolveDisplayName(
        RegistryKey classesRoot,
        RegistryKey shellNew,
        string? progId,
        string extension,
        ShellNewEnvironment environment)
    {
        if (shellNew.GetValue("MenuText") is string menuText)
        {
            var resolved = Resolve(menuText, environment);
            var stripped = resolved is null ? string.Empty : ShellMenuSession.StripMnemonic(resolved);
            if (stripped.Length > 0)
            {
                return stripped;
            }
        }

        if (progId is not null)
        {
            using var progIdKey = OpenOrNull(classesRoot, progId);
            if (progIdKey is not null)
            {
                if (progIdKey.GetValue("FriendlyTypeName") is string friendly
                    && Resolve(friendly, environment) is { Length: > 0 } friendlyName)
                {
                    return friendlyName;
                }

                if (progIdKey.GetValue(null) is string defaultName && defaultName.Trim() is { Length: > 0 } trimmed)
                {
                    return trimmed;
                }
            }
        }

        if (environment.GetTypeName(extension) is { } typeName && typeName.Trim() is { Length: > 0 } type)
        {
            return type;
        }

        return extension.TrimStart('.').ToUpperInvariant();
    }

    /// <summary>"@" で始まる値は間接文字列として解決し、そうでなければそのまま返す。空・解決不能は null。</summary>
    private static string? Resolve(string value, ShellNewEnvironment environment)
    {
        var text = value.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        var resolved = text.StartsWith('@') ? environment.LoadIndirectString(text) : text;
        return string.IsNullOrWhiteSpace(resolved) ? null : resolved.Trim();
    }

    private static RegistryKey? OpenOrNull(RegistryKey parent, string name)
    {
        try
        {
            return parent.OpenSubKey(name);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
