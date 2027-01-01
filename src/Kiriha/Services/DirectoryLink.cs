using System.IO.Enumeration;

namespace Kiriha.Services;

internal static class DirectoryLink
{
    private const uint NameSurrogate = 0x20000000;

    public static bool IsLink(ref FileSystemEntry entry)
        => (entry.Attributes & FileAttributes.ReparsePoint) != 0 && IsLinkTag(FileOperationDiagnostics.ReadReparseTag(entry.ToFullPath(), throwWhenDenied: true));

    public static bool IsLink(DirectoryInfo directory)
        => (directory.Attributes & FileAttributes.ReparsePoint) != 0 && IsLinkTag(FileOperationDiagnostics.ReadReparseTag(directory.FullName, throwWhenDenied: true));

    internal static bool IsLinkTag(uint? tag) => tag is not { } value || value == 0 || (value & NameSurrogate) != 0;
}
