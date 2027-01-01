namespace Kiriha.Services;

internal sealed class WindowsPathIdentity : IEqualityComparer<string>
{
    public static WindowsPathIdentity Instance { get; } = new();

    public bool Equals(string? x, string? y)
        => string.Equals(Normalize(x), Normalize(y), StringComparison.OrdinalIgnoreCase);

    public int GetHashCode(string value)
        => StringComparer.OrdinalIgnoreCase.GetHashCode(Normalize(value));

    internal static string Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "";
        }

        var unified = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return Path.TrimEndingDirectorySeparator(CollapseSeparators(unified));
    }

    internal static string ExpandDriveRelative(string path)
        => path.Length == 2 && path[1] == ':' && char.IsAsciiLetter(path[0])
            ? path + Path.DirectorySeparatorChar
            : path;

    internal static bool TryNormalizeShellPath(string? path, out string normalized)
    {
        normalized = "";
        if (path is null)
        {
            return false;
        }

        var trimmed = TrimShellQuotes(path);
        if (trimmed.Length == 0 || trimmed[0] == '-')
        {
            return false;
        }

        try
        {
            normalized = Normalize(Path.GetFullPath(ExpandDriveRelative(trimmed)));
            return normalized.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    internal static bool HaveSameParentDirectory(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return false;
        }

        if (paths.Count == 1)
        {
            return true;
        }

        string? parent = null;
        foreach (var path in paths)
        {
            if (!TryNormalizeShellPath(path, out var normalized))
            {
                return false;
            }

            string? currentParent;
            try
            {
                currentParent = Path.GetDirectoryName(normalized);
            }
            catch
            {
                return false;
            }

            if (string.IsNullOrEmpty(currentParent))
            {
                return false;
            }

            if (parent is null)
            {
                parent = currentParent;
            }
            else if (!Instance.Equals(parent, currentParent))
            {
                return false;
            }
        }

        return true;
    }

    internal static string TrimShellQuotes(string path)
        => path.Trim().Trim('"').Trim();

    private static string CollapseSeparators(string path)
    {
        var leading = 0;
        while (leading < path.Length && path[leading] == Path.DirectorySeparatorChar)
        {
            leading++;
        }

        if (leading <= 2 && path.AsSpan(leading).IndexOf(@"\\") < 0)
        {
            return path;
        }

        var prefix = leading >= 2 ? @"\\" : path[..leading];
        var builder = new System.Text.StringBuilder(path.Length);
        builder.Append(prefix);

        var previousWasSeparator = false;
        for (var i = leading; i < path.Length; i++)
        {
            var c = path[i];
            if (c == Path.DirectorySeparatorChar)
            {
                if (!previousWasSeparator)
                {
                    builder.Append(c);
                }

                previousWasSeparator = true;
                continue;
            }

            builder.Append(c);
            previousWasSeparator = false;
        }

        return builder.ToString();
    }

    internal static bool IsRoot(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) && Instance.Equals(root, path);
    }

    internal static bool IsSelfOrDescendant(string? candidate, string? target)
    {
        var parent = Normalize(candidate);
        var child = Normalize(target);
        if (parent.Length == 0 || child.Length == 0)
        {
            return false;
        }

        if (Instance.Equals(parent, child))
        {
            return true;
        }

        var prefix = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
