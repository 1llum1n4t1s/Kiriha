using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;

namespace Kiriha.Services;

internal static class NetworkAuthenticationError
{
    internal static Func<string, FileAttributes> ReadAttributes = File.GetAttributes;

    public static bool DirectoryExists(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = ReadAttributes(path);
        }
        catch (Exception exception) when (GetCode(exception) is null)
        {
            return false;
        }

        if ((attributes & FileAttributes.Directory) == 0) return false;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            FollowLinks(path);
            try
            {
                _ = DirectoryChangeSource.ResolveDirectory(path);
                ClearDenial(path);
            }
            catch (Exception exception) when (GetCode(exception) is null)
            {
            }
        }

        return true;
    }

    private static readonly TimeSpan DenialLifetime = TimeSpan.FromSeconds(30);

    private sealed record Denial(int HResult, string Message, long Timestamp);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Lazy<Denial?>> Probes = new(WindowsPathIdentity.Instance);
    private static readonly Dictionary<string, Denial> Denials = new(WindowsPathIdentity.Instance);

    internal static Func<string, bool> IsLocalRoot = root =>
        !root.StartsWith(@"\\", StringComparison.Ordinal)
        && new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram;

    internal static Func<string, string?> ReadLinkTarget = path => new DirectoryInfo(path).LinkTarget;

    public static string? GetShareRoot(string path)
        => Path.GetPathRoot(path) is { Length: > 0 } root && !IsLocalRoot(root) ? root : null;

    public static void ThrowIfDenied(string path, bool automatic, bool followLinks = true)
    {
        var root = GetShareRoot(path);
        string? linkedPath = null;
        if (root is null)
        {
            if (followLinks) FollowLinks(path);
            if (FindLink(path) is not { } link) return;
            root = link.Share;
            linkedPath = link.Target + Path.TrimEndingDirectorySeparator(path)[link.Path.Length..];
        }

        Lazy<Denial?> probe;
        lock (Gate)
        {
            if (automatic && Denials.TryGetValue(root, out var recent)
                && Stopwatch.GetElapsedTime(recent.Timestamp) < DenialLifetime)
            {
                throw Reused(recent);
            }

            if (!Probes.TryGetValue(root, out probe!))
            {
                probe = new Lazy<Denial?>(() => Probe(root, path, linkedPath));
                Probes.Add(root, probe);
            }
        }

        if (probe.Value is { } denial) throw Reused(denial);
    }

    private const string ReusedKey = "Kiriha.ReusedDenial";

    private static IOException Reused(Denial denial)
    {
        var exception = new IOException(denial.Message, denial.HResult);
        exception.Data[ReusedKey] = true;
        return exception;
    }

    public static string? GetAuthenticationRoot(string path)
        => GetShareRoot(path) ?? FindLink(path)?.Share;

    public static string? GetAccessRoot(string path)
        => GetShareRoot(path)
           ?? (Path.GetDirectoryName(path) is { Length: > 0 } parent ? FindLink(parent)?.Share : null);

    public static void ThrowIfAccessDenied(string path, bool automatic)
        => ThrowIfDenied(Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : path,
            automatic, followLinks: false);

    public static bool ItemExists(string path)
    {
        try
        {
            _ = ReadAttributes(path);
            return true;
        }
        catch (Exception exception) when (GetCode(exception) is null)
        {
            return false;
        }
    }

    public static bool IsItemDenied(string path, DeniedShares? denied)
    {
        bool any;
        lock (Gate) any = Denials.Count > 0;
        if (any || denied is { IsEmpty: false }) LearnLink(path);

        if (denied?.Covers(path) == true) return true;
        try
        {
            ThrowIfDenied(path, automatic: true, followLinks: false);
            return false;
        }
        catch (IOException ex) when (GetCode(ex) is not null)
        {
            denied?.Add(path);
            return true;
        }
    }

    public static bool IsItemDeniedAfterFailure(string path, DeniedShares? denied)
    {
        LearnLink(path);
        return IsItemDenied(path, denied);
    }

    private sealed record Link(string Path, string Target, string Share);

    private static readonly ConcurrentDictionary<string, Link> Links = new(WindowsPathIdentity.Instance);

    private static Link? FindLink(string path)
    {
        if (Links.IsEmpty) return null;
        for (var current = Path.TrimEndingDirectorySeparator(path); !string.IsNullOrEmpty(current);
             current = Path.GetDirectoryName(current))
        {
            if (Links.TryGetValue(current, out var link)) return link;
        }

        return null;
    }

    private static void LearnLink(string path)
    {
        if (GetShareRoot(path) is null) FollowLinks(path);
    }

    private static void FollowLinks(string path)
    {
        if (Path.GetPathRoot(path) is not { Length: > 0 } root) return;
        var current = root;
        foreach (var part in path[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (ReadLink(current)) return;
        }
    }

    private static bool ReadLink(string path)
    {
        try
        {
            if (ReadLinkTarget(path) is not { } target)
            {
                if (!Links.IsEmpty) Links.TryRemove(path, out _);
                return false;
            }

            var full = Path.GetFullPath(target, Path.GetDirectoryName(path)!);
            if (ResolveToShare(full) is { } found && GetShareRoot(found) is { } share)
            {
                Links[path] = new Link(path, found, share);
                return true;
            }

            Links.TryRemove(path, out _);
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private const int MaxLinkHops = 32;

    private static string? ResolveToShare(string target)
    {
        for (var hops = 1; GetShareRoot(target) is null; hops++)
        {
            if (hops >= MaxLinkHops || Path.GetPathRoot(target) is not { Length: > 0 } root) return null;
            var parts = target[root.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            string? next = null;
            for (var i = 0; i < parts.Length && next is null; i++)
            {
                current = Path.Combine(current, parts[i]);
                if (ReadLinkTarget(current) is { } linked)
                {
                    next = Path.Combine(
                        [Path.GetFullPath(linked, Path.GetDirectoryName(current)!), .. parts[(i + 1)..]]);
                }
            }

            if (next is null) return null;
            target = next;
        }

        return target;
    }

    public static bool HasRecentDenial(string path) => HasRecentDenial(path, GetAuthenticationRoot);

    public static bool HasRecentAccessDenial(string path) => HasRecentDenial(path, GetAccessRoot);

    private static bool HasRecentDenial(string path, Func<string, string?> rootOf)
    {
        lock (Gate)
        {
            if (Denials.Count == 0) return false;
        }

        if (rootOf(path) is not { } root) return false;
        lock (Gate)
        {
            return Denials.TryGetValue(root, out var recent)
                   && Stopwatch.GetElapsedTime(recent.Timestamp) < DenialLifetime;
        }
    }

    public static bool RecordDenial(string path, Exception exception)
        => RecordDenial(path, exception, GetAuthenticationRoot, path);

    public static bool RecordAccessDenial(string path, Exception exception)
        => RecordDenial(path, exception, GetAccessRoot, Path.GetDirectoryName(path));

    private static bool RecordDenial(string path, Exception exception, Func<string, string?> rootOf, string? linked)
    {
        if (GetCode(exception) is not { } code) return false;
        if (exception.Data.Contains(ReusedKey)) return true;
        if (rootOf(path) is null && linked is not null) FollowLinks(linked);
        if (rootOf(path) is { } root)
        {
            var denial = new Denial(unchecked((int)0x80070000) | code, exception.Message, Stopwatch.GetTimestamp());
            lock (Gate) Denials[root] = denial;
        }

        return true;
    }

    public static void ClearDenial(string path)
    {
        lock (Gate)
        {
            if (Denials.Count == 0) return;
        }

        if (GetAuthenticationRoot(path) is not { } root) return;
        lock (Gate) Denials.Remove(root);
    }

    private static Denial? Probe(string root, string path, string? linkedPath)
    {
        Denial? denial = null;
        try
        {
            if (!DirectoryExists(path) && linkedPath is not null) _ = DirectoryExists(linkedPath);
        }
        catch (Exception exception)
        {
            denial = new Denial(
                unchecked((int)0x80070000) | (GetCode(exception) ?? 0), exception.Message, Stopwatch.GetTimestamp());
        }

        lock (Gate)
        {
            Probes.Remove(root);
            if (denial is null) Denials.Remove(root);
            else Denials[root] = denial;
        }

        return denial;
    }

    public static bool IsDisconnection(Exception exception)
        => FileOperationService.ToErrorCode(exception.HResult) is
            21
            or 51
            or 53
            or 54
            or 55
            or 59
            or 64
            or 67
            or 121
            or 1167
            or 1231
            or 1232
            or 1236;

    public static int? GetCode(Exception exception)
    {
        var code = exception is Win32Exception win32
            ? win32.NativeErrorCode
            : FileOperationService.ToErrorCode(exception.HResult);
        return IsDenialCode(code) ? code : null;
    }

    public static bool IsDenialCode(int code)
        => code is
            86
            or 1244
            or 1326
            or 1327
            or 1328
            or 1329
            or 1330
            or 1331
            or 1385
            or 1793
            or 1907
            or 1909
            or 2202;
}
