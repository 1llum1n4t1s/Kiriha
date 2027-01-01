using System.Security;
using System.Text;
using Kiriha.Models;
using Microsoft.Win32;

namespace Kiriha.Services;

internal sealed record ShellNewEntry(string Extension, string DisplayName, NewFileContent Content);

internal sealed record ShellNewEnvironment(
    Func<string, string?> LoadIndirectString,
    Func<string, string?> GetTypeName,
    IReadOnlyList<string> TemplateDirectories,
    Func<string, bool> FileExists,
    Func<string, string> Expand)
{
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

internal static class ShellNewScanner
{
    private const int MaxDataBytes = 1024 * 1024;

    private static readonly HashSet<string> NonProgIdSubKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "OpenWithProgids",
        "OpenWithList",
        "PersistentHandler",
        "ShellEx",
        "ShellNew",
    };

    internal static IReadOnlyList<ShellNewEntry> Scan(CancellationToken cancellationToken)
        => Scan(Registry.ClassesRoot, ShellNewEnvironment.CreateDefault(), cancellationToken);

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
            return null;
        }
    }

    private static NewFileContent? ReadContent(RegistryKey shellNew, ShellNewEnvironment environment)
    {
        var values = new HashSet<string>(shellNew.GetValueNames(), StringComparer.OrdinalIgnoreCase);
        var subKeys = new HashSet<string>(shellNew.GetSubKeyNames(), StringComparer.OrdinalIgnoreCase);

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
