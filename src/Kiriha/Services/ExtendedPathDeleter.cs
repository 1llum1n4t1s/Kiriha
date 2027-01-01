using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Kiriha.Services;

internal readonly record struct ExtendedDeleteFailure(string Path, int Win32Error);

internal sealed record ExtendedDeleteResult(IReadOnlyList<ExtendedDeleteFailure> Failures)
{
    public bool IsSuccess => Failures.Count == 0;
}

internal sealed record NulScanResult(IReadOnlyList<string> Paths, bool LimitReached);

internal sealed record NulContents(int Directories, int Items, bool LimitReached);

internal static partial class ExtendedPathDeleter
{
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const uint AttributeReadOnly = 0x1;
    private const uint AttributeDirectory = 0x10;
    private const uint AttributeNormal = 0x80;
    private const uint AttributeReparsePoint = 0x400;

    private const int ErrorInvalidFunction = 1;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;

    internal const int ProtectedErrorCode = ErrorAccessDenied;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorInvalidName = 123;
    private const int ErrorNoMoreFiles = 18;
    private const int ErrorDirNotEmpty = 145;

    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const int FindFirstExLargeFetch = 2;

    private const uint FileReadAttributes = 0x80;
    private const uint FileWriteAttributes = 0x100;
    private const uint DeleteAccess = 0x10000;
    private const uint ShareRead = 1;
    private const uint ShareWrite = 2;
    private const uint ShareDelete = 4;
    private const uint OpenExisting = 3;
    private const uint FlagBackupSemantics = 0x02000000;
    private const uint FlagOpenReparsePoint = 0x00200000;

    private const int FileBasicInfoClass = 0;
    private const int FileDispositionInfoClass = 4;
    private const int FileStandardInfoClass = 1;
    private const int FileAttributeTagInfoClass = 9;
    private const int FileDispositionInfoExClass = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionPosixSemantics = 0x2;
    private const uint DispositionIgnoreReadOnly = 0x10;

    private const string ExtendedPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    internal static string? ToExtendedPath(string path)
    {
        var full = NormalizeFullPath(path);
        if (full is null)
        {
            return null;
        }

        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? ExtendedUncPrefix + full[2..]
            : ExtendedPrefix + full;
    }

    internal static string? NormalizeFullPath(string path)
    {
        var text = path.Replace('/', '\\');
        if (text.StartsWith(ExtendedUncPrefix, StringComparison.Ordinal))
        {
            text = @"\\" + text[ExtendedUncPrefix.Length..];
        }
        else if (text.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
        {
            text = text[ExtendedPrefix.Length..];
            if (!IsDriveAbsolute(text))
            {
                return null;
            }
        }
        else if (text.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return null;
        }

        string root;
        string[] segments;
        if (text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = text[2..].Split('\\');
            if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0 || parts[0] is "?" or ".")
            {
                return null;
            }

            root = @"\\" + parts[0] + "\\" + parts[1];
            segments = parts[2..];
        }
        else if (IsDriveAbsolute(text))
        {
            root = text[..2];
            segments = text.Length > 3 ? text[3..].Split('\\') : [];
        }
        else
        {
            return null;
        }

        var resolved = new List<string>();
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (resolved.Count > 0)
                {
                    resolved.RemoveAt(resolved.Count - 1);
                }

                continue;
            }

            resolved.Add(segment);
        }

        return root + "\\" + string.Join('\\', resolved);
    }

    private static bool IsDriveAbsolute(string text)
        => text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\';

    internal static bool Exists(string path)
    {
        try
        {
            if (ToExtendedPath(path) is not { } extended)
            {
                return true;
            }

            if (GetFileAttributesW(extended) != InvalidFileAttributes)
            {
                return true;
            }

            return Marshal.GetLastPInvokeError() is not (ErrorFileNotFound or ErrorPathNotFound);
        }
        catch (Exception)
        {
            return true;
        }
    }

    internal static bool IsProtected(string path)
    {
        try
        {
            return IsProtected(path, CriticalFolders(), ProtectedTrees());
        }
        catch (Exception)
        {
            return true;
        }
    }

    internal static bool IsProtected(
        string path,
        IReadOnlyList<string> criticalFolders,
        IReadOnlyList<string>? protectedTrees = null)
    {
        if (NormalizeFullPath(path) is not { } full)
        {
            return true;
        }

        if (WindowsPathIdentity.IsRoot(full))
        {
            return true;
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length > 0 && WindowsPathIdentity.IsSelfOrDescendant(windows, full))
        {
            return true;
        }

        foreach (var folder in criticalFolders)
        {
            if (folder.Length > 0 && WindowsPathIdentity.IsSelfOrDescendant(full, folder))
            {
                return true;
            }
        }

        foreach (var tree in protectedTrees ?? [])
        {
            if (tree.Length > 0 && WindowsPathIdentity.IsSelfOrDescendant(tree, full))
            {
                return true;
            }
        }

        return false;
    }

    internal static List<string> ProtectedTrees()
    {
        var folders = new List<string>();
        foreach (var special in new[]
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData,
        })
        {
            var folder = Environment.GetFolderPath(special);
            if (folder.Length > 0)
            {
                folders.Add(Path.TrimEndingDirectorySeparator(folder));
            }
        }

        return folders;
    }

    internal static NulScanResult FindNulLeaves(IReadOnlyList<string> targets, int limit = NulScanLimit)
    {
        var found = new List<string>();
        var remaining = limit;
        var limitReached = false;
        foreach (var target in targets)
        {
            try
            {
                ScanTargetForNul(target, found, ref remaining, ref limitReached);
            }
            catch (Exception)
            {
            }
        }

        return new NulScanResult(found.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), limitReached);
    }

    internal const int NulScanLimit = 10000;

    private static void ScanTargetForNul(string target, List<string> found, ref int remaining, ref bool limitReached)
    {
        if (ToExtendedPath(target) is not { } root)
        {
            return;
        }

        if (PermanentDeleteFlow.IsNulLeaf(target))
        {
            if (Exists(target))
            {
                found.Add(target);
            }

            return;
        }

        var attributes = GetFileAttributesW(root);
        if (attributes == InvalidFileAttributes
            || (attributes & AttributeDirectory) == 0
            || (attributes & AttributeReparsePoint) != 0)
        {
            return;
        }

        var pending = new Stack<string>();
        pending.Push(root);
        var ignored = new List<ExtendedDeleteFailure>();
        while (pending.Count > 0)
        {
            var children = ListChildren(pending.Pop(), ignored, out var truncated, remaining);
            remaining -= children.Count;
            foreach (var child in children)
            {
                if (PermanentDeleteFlow.IsNulLeaf(child.Path))
                {
                    found.Add(DisplayPath(child.Path));
                }
                else if ((child.Hint & AttributeDirectory) != 0 && (child.Hint & AttributeReparsePoint) == 0)
                {
                    pending.Push(child.Path);
                }
            }

            if (truncated)
            {
                limitReached = true;
                return;
            }
        }
    }

    private static bool IsPlainDirectory(string extendedPath)
    {
        var attributes = GetFileAttributesW(extendedPath);
        return attributes != InvalidFileAttributes
            && (attributes & AttributeDirectory) != 0
            && (attributes & AttributeReparsePoint) == 0;
    }

    internal const int ContentsCountLimit = 10000;

    internal static NulContents CountNulContents(IReadOnlyList<string> nulPaths, int limit = ContentsCountLimit)
    {
        var directories = 0;
        var remaining = limit;
        var limitReached = false;
        var ignored = new List<ExtendedDeleteFailure>();
        foreach (var path in nulPaths)
        {
            try
            {
                if (ToExtendedPath(path) is not { } root || !IsPlainDirectory(root))
                {
                    continue;
                }

                directories++;
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0 && !limitReached)
                {
                    var children = ListChildren(pending.Pop(), ignored, out var truncated, remaining);
                    remaining -= children.Count;
                    limitReached |= truncated;
                    foreach (var child in children.Where(c => (c.Hint & AttributeDirectory) != 0 && (c.Hint & AttributeReparsePoint) == 0))
                    {
                        pending.Push(child.Path);
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        return new NulContents(directories, limit - remaining, limitReached);
    }

    internal static List<string> CriticalFolders()
    {
        var folders = ProtectedTrees();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0)
        {
            folders.Add(Path.TrimEndingDirectorySeparator(profile));
        }

        return folders;
    }

    internal static ExtendedDeleteResult DeleteAll(
        IReadOnlyList<string> paths,
        Func<string, bool>? isProtected = null,
        bool forceClassicDisposition = false)
    {
        var context = new DeleteContext(isProtected ?? IsProtected, forceClassicDisposition);
        var failures = new List<ExtendedDeleteFailure>();
        foreach (var path in paths)
        {
            try
            {
                DeleteOne(path, context, failures);
            }
            catch (Exception)
            {
                failures.Add(new ExtendedDeleteFailure(path, ErrorAccessDenied));
            }
        }

        return new ExtendedDeleteResult(failures);
    }

    private sealed record DeleteContext(Func<string, bool> Guard, bool ForceClassicDisposition);

    private static void DeleteOne(string path, DeleteContext context, List<ExtendedDeleteFailure> failures)
    {
        if (ToExtendedPath(path) is not { } extended)
        {
            failures.Add(new ExtendedDeleteFailure(path, ErrorInvalidName));
            return;
        }

        if (context.Guard(path))
        {
            failures.Add(new ExtendedDeleteFailure(path, ErrorAccessDenied));
            return;
        }

        DeleteTree(extended, path, context, failures);
    }

    private static unsafe string? FinalPath(SafeFileHandle handle, out int error)
    {
        var buffer = new char[1024];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            uint length;
            fixed (char* pointer = buffer)
            {
                length = GetFinalPathNameByHandleW(handle, pointer, (uint)buffer.Length, 0);
            }

            if (length == 0)
            {
                error = Marshal.GetLastPInvokeError();
                return null;
            }

            if (length < buffer.Length)
            {
                error = 0;
                return new string(buffer, 0, (int)length);
            }

            buffer = new char[length + 1];
        }

        error = 0;
        return null;
    }

    private sealed class Entry(string path, uint hint, bool isRoot = false)
    {
        public string Path { get; } = path;

        public uint Hint { get; } = hint;

        public bool IsRoot { get; } = isRoot;

        public SafeFileHandle? Handle { get; set; }

        public uint Attributes { get; set; }

        public bool HasDelete { get; set; }

        public bool Expanded { get; set; }
    }

    private static void DeleteTree(string rootExtended, string rootDisplay, DeleteContext context, List<ExtendedDeleteFailure> failures)
    {
        var baseline = failures.Count;
        var rootHint = GetFileAttributesW(rootExtended);
        if (rootHint == InvalidFileAttributes)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is not (ErrorFileNotFound or ErrorPathNotFound))
            {
                failures.Add(new ExtendedDeleteFailure(rootDisplay, error));
            }

            return;
        }

        var stack = new Stack<Entry>();
        try
        {
            stack.Push(new Entry(rootExtended, rootHint, isRoot: true));
            while (stack.Count > 0)
            {
                var entry = stack.Pop();
                if (entry.Expanded)
                {
                    using (entry.Handle)
                    {
                        RemoveOpened(
                            entry.Path, entry.Handle!, isDirectory: true, entry.HasDelete, entry.Attributes, failures, baseline, context);
                    }

                    continue;
                }

                var opened = Open(entry.Path, entry.Hint, out var handle, out var attributes, out var hasDelete, out var openError);
                if (!opened)
                {
                    if (openError is not (ErrorFileNotFound or ErrorPathNotFound))
                    {
                        failures.Add(new ExtendedDeleteFailure(DisplayPath(entry.Path), openError));
                    }

                    continue;
                }

                entry.Handle = handle;
                entry.Attributes = attributes;
                entry.HasDelete = hasDelete;
                if (entry.IsRoot && !IsRootAllowed(handle!, rootDisplay, context, failures))
                {
                    handle!.Dispose();
                    continue;
                }

                var isDirectory = (attributes & AttributeDirectory) != 0;
                if (isDirectory && (attributes & AttributeReparsePoint) == 0)
                {
                    entry.Expanded = true;
                    stack.Push(entry);
                    foreach (var child in ListChildren(entry.Path, failures, out _))
                    {
                        stack.Push(child);
                    }

                    continue;
                }

                using (handle)
                {
                    RemoveOpened(entry.Path, handle!, isDirectory, hasDelete, attributes, failures, baseline, context);
                }
            }
        }
        finally
        {
            foreach (var remaining in stack)
            {
                remaining.Handle?.Dispose();
            }
        }
    }

    private static bool IsRootAllowed(
        SafeFileHandle handle,
        string rootDisplay,
        DeleteContext context,
        List<ExtendedDeleteFailure> failures)
    {
        var real = FinalPath(handle, out var error);
        if (real is null)
        {
            failures.Add(new ExtendedDeleteFailure(rootDisplay, error == 0 ? ErrorAccessDenied : error));
            return false;
        }

        if (context.Guard(real))
        {
            failures.Add(new ExtendedDeleteFailure(rootDisplay, ErrorAccessDenied));
            return false;
        }

        return true;
    }

    private static bool Open(
        string path,
        uint hint,
        out SafeFileHandle? handle,
        out uint attributes,
        out bool hasDelete,
        out int error)
    {
        var holdAsDirectory = (hint & AttributeDirectory) != 0 && (hint & AttributeReparsePoint) == 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var share = ShareRead | ShareWrite | (holdAsDirectory ? 0 : ShareDelete);
            hasDelete = true;
            var candidate = CreateFileW(
                path,
                FileReadAttributes | DeleteAccess,
                share,
                0,
                OpenExisting,
                FlagBackupSemantics | FlagOpenReparsePoint,
                0);
            if (candidate.IsInvalid && Marshal.GetLastPInvokeError() == ErrorAccessDenied)
            {
                hasDelete = false;
                candidate.Dispose();
                candidate = CreateFileW(
                    path,
                    FileReadAttributes | FileWriteAttributes,
                    share,
                    0,
                    OpenExisting,
                    FlagBackupSemantics | FlagOpenReparsePoint,
                    0);
            }

            if (candidate.IsInvalid)
            {
                error = Marshal.GetLastPInvokeError();
                candidate.Dispose();
                handle = null;
                attributes = 0;
                return false;
            }

            if (!GetFileInformationByHandleEx(candidate, FileAttributeTagInfoClass, out var info, (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
            {
                error = Marshal.GetLastPInvokeError();
                candidate.Dispose();
                handle = null;
                attributes = 0;
                return false;
            }

            var isHeldDirectory = (info.FileAttributes & AttributeDirectory) != 0
                && (info.FileAttributes & AttributeReparsePoint) == 0;
            if (isHeldDirectory && !holdAsDirectory)
            {
                candidate.Dispose();
                holdAsDirectory = true;
                continue;
            }

            handle = candidate;
            attributes = info.FileAttributes;
            error = 0;
            return true;
        }

        handle = null;
        attributes = 0;
        hasDelete = false;
        error = ErrorAccessDenied;
        return false;
    }

    private static void RemoveOpened(
        string path,
        SafeFileHandle handle,
        bool isDirectory,
        bool hasDelete,
        uint attributes,
        List<ExtendedDeleteFailure> failures,
        int baseline,
        DeleteContext context)
    {
        int error;
        if (hasDelete)
        {
            if (DeleteByHandle(handle, context.ForceClassicDisposition, out error))
            {
                return;
            }

            if (error == ErrorAccessDenied && (attributes & AttributeReadOnly) != 0 && (attributes & AttributeReparsePoint) == 0)
            {
                error = DeleteAfterClearingReadOnly(handle, attributes);
                if (error == 0)
                {
                    return;
                }
            }
        }
        else
        {
            if (isDirectory || ((attributes & AttributeReadOnly) != 0 && HasOtherLinks(handle)))
            {
                error = ErrorAccessDenied;
            }
            else
            {
                var cleared = attributes & ~AttributeReadOnly;
                SetAttributes(handle, cleared == 0 ? AttributeNormal : cleared);
                if (DeleteFileW(path))
                {
                    return;
                }

                error = Marshal.GetLastPInvokeError();
                SetAttributes(handle, attributes);
            }
        }

        if (error is ErrorFileNotFound or ErrorPathNotFound)
        {
            return;
        }

        if (isDirectory && error == ErrorDirNotEmpty && failures.Count > baseline)
        {
            return;
        }

        failures.Add(new ExtendedDeleteFailure(DisplayPath(path), error));
    }

    private static bool DeleteByHandle(SafeFileHandle handle, bool forceClassic, out int error)
    {
        if (!forceClassic)
        {
            var extended = new FileDispositionInfoEx
            {
                Flags = DispositionDelete | DispositionPosixSemantics | DispositionIgnoreReadOnly,
            };
            if (SetFileInformationByHandleEx(handle, FileDispositionInfoExClass, in extended, (uint)Marshal.SizeOf<FileDispositionInfoEx>()))
            {
                error = 0;
                return true;
            }

            error = Marshal.GetLastPInvokeError();
            if (error is not (ErrorInvalidParameter or ErrorNotSupported or ErrorInvalidFunction))
            {
                return false;
            }
        }

        var classic = new FileDispositionInfo { DeleteFile = 1 };
        if (SetFileInformationByHandleClassic(handle, FileDispositionInfoClass, in classic, (uint)Marshal.SizeOf<FileDispositionInfo>()))
        {
            error = 0;
            return true;
        }

        error = Marshal.GetLastPInvokeError();
        return false;
    }

    private static int DeleteAfterClearingReadOnly(SafeFileHandle handle, uint attributes)
    {
        if (HasOtherLinks(handle))
        {
            return ErrorAccessDenied;
        }

        using var writer = ReOpenFile(
            handle,
            FileReadAttributes | FileWriteAttributes,
            ShareRead | ShareWrite | ShareDelete,
            FlagBackupSemantics | FlagOpenReparsePoint);
        if (writer.IsInvalid)
        {
            return Marshal.GetLastPInvokeError();
        }

        var cleared = attributes & ~AttributeReadOnly;
        SetAttributes(writer, cleared == 0 ? AttributeNormal : cleared);
        var classic = new FileDispositionInfo { DeleteFile = 1 };
        if (SetFileInformationByHandleClassic(handle, FileDispositionInfoClass, in classic, (uint)Marshal.SizeOf<FileDispositionInfo>()))
        {
            return 0;
        }

        var error = Marshal.GetLastPInvokeError();
        SetAttributes(writer, attributes);
        return error;
    }

    private static bool HasOtherLinks(SafeFileHandle handle)
        => !GetStandardInfo(handle, FileStandardInfoClass, out var info, (uint)Marshal.SizeOf<FileStandardInfo>())
            || info.NumberOfLinks >= 2;

    private static void SetAttributes(SafeFileHandle handle, uint attributes)
    {
        var info = new FileBasicInfo { FileAttributes = attributes };
        SetFileInformationByHandleBasic(handle, FileBasicInfoClass, in info, (uint)Marshal.SizeOf<FileBasicInfo>());
    }

    private static string DisplayPath(string extendedPath)
        => extendedPath.StartsWith(ExtendedUncPrefix, StringComparison.Ordinal)
            ? @"\\" + extendedPath[ExtendedUncPrefix.Length..]
            : extendedPath.StartsWith(ExtendedPrefix, StringComparison.Ordinal)
                ? extendedPath[ExtendedPrefix.Length..]
                : extendedPath;

    private static unsafe List<Entry> ListChildren(
        string directory,
        List<ExtendedDeleteFailure> failures,
        out bool truncated,
        int limit = int.MaxValue)
    {
        truncated = false;
        var children = new List<Entry>();
        var handle = FindFirstFileExW(
            directory + @"\*",
            FindExInfoBasic,
            out var data,
            FindExSearchNameMatch,
            0,
            FindFirstExLargeFetch);
        if (handle == -1)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is not (ErrorFileNotFound or ErrorPathNotFound))
            {
                failures.Add(new ExtendedDeleteFailure(DisplayPath(directory), error));
            }

            return children;
        }

        try
        {
            do
            {
                var name = new string(data.FileName);
                if (name is not ("." or ".."))
                {
                    if (children.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }

                    children.Add(new Entry(directory + "\\" + name, data.Attributes));
                }
            }
            while (FindNextFileW(handle, out data));

            var last = Marshal.GetLastPInvokeError();
            if (!truncated && last != ErrorNoMoreFiles)
            {
                failures.Add(new ExtendedDeleteFailure(DisplayPath(directory), last));
            }
        }
        finally
        {
            FindClose(handle);
        }

        return children;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfoEx
    {
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        public byte DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
        public uint Padding;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct Win32FindData
    {
        public uint Attributes;
        public uint CreationLow;
        public uint CreationHigh;
        public uint AccessLow;
        public uint AccessHigh;
        public uint WriteLow;
        public uint WriteHigh;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Reserved0;
        public uint Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint GetFileAttributesW(string fileName);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteFileW(string fileName);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(
        SafeFileHandle handle,
        int informationClass,
        out FileAttributeTagInfo info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetStandardInfo(
        SafeFileHandle handle,
        int informationClass,
        out FileStandardInfo info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle ReOpenFile(
        SafeFileHandle original,
        uint desiredAccess,
        uint shareMode,
        uint flagsAndAttributes);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandleEx(
        SafeFileHandle handle,
        int informationClass,
        in FileDispositionInfoEx info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandleClassic(
        SafeFileHandle handle,
        int informationClass,
        in FileDispositionInfo info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandleBasic(
        SafeFileHandle handle,
        int informationClass,
        in FileBasicInfo info,
        uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(
        SafeFileHandle handle,
        char* filePath,
        uint filePathLength,
        uint flags);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint FindFirstFileExW(
        string fileName,
        int infoLevel,
        out Win32FindData data,
        int searchOp,
        nint searchFilter,
        int additionalFlags);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextFileW(nint handle, out Win32FindData data);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint handle);
}
