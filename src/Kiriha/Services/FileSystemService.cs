using System.ComponentModel;
using System.Runtime.InteropServices;
using Kiriha.Models;

namespace Kiriha.Services;

public static partial class FileSystemService
{
    public const string ComputerPath = "";

    internal static bool TryCreateDirectory(string path)
    {
        if (CreateDirectory(ToExtendedLengthPath(path), 0))
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        if (error == ErrorAlreadyExists && Directory.Exists(path))
        {
            return false;
        }

        throw new Win32Exception(error);
    }

    internal static bool IsAlreadyExistsError(Win32Exception exception)
        => exception.NativeErrorCode == ErrorAlreadyExists;

    private static string ToExtendedLengthPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith("\\\\?\\", StringComparison.Ordinal)
            || fullPath.StartsWith("\\\\.\\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith("\\\\", StringComparison.Ordinal)
            ? $"\\\\?\\UNC\\{fullPath[2..]}"
            : $"\\\\?\\{fullPath}";
    }

    private const int ErrorAlreadyExists = 183;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectory(string path, nint securityAttributes);

    public static string GetDriveLabel(DriveInfo drive)
        => ShellDisplayService.TryGetDisplayName(drive.RootDirectory.FullName)
           ?? (string.IsNullOrEmpty(drive.VolumeLabel)
               ? drive.Name.TrimEnd('\\')
               : $"{drive.VolumeLabel} ({drive.Name.TrimEnd('\\')})");

    private static string? TryGetDriveFormat(DriveInfo drive)
    {
        try
        {
            return drive.DriveFormat;
        }
        catch
        {
            return null;
        }
    }

    public static (string SizeText, double UsedPercent) GetDriveSpace(DriveInfo drive)
    {
        try
        {
            var free = drive.AvailableFreeSpace;
            var total = drive.TotalSize;
            return (
                LocalizationService.Text(
                    "Text.Drive.FreeOfTotal",
                    ShellDisplayService.FormatByteSize(free),
                    ShellDisplayService.FormatByteSize(total)),
                total > 0 ? (total - free) * 100.0 / total : 0);
        }
        catch (Exception ex)
        {
            Logger.LogException($"ドライブの容量を取得できませんでした: {drive.Name}", ex);
            return ("", 0);
        }
    }

    internal static bool IsDriveReady(DriveInfo drive)
    {
        NetworkAuthenticationError.ThrowIfDenied(drive.Name, automatic: true, followLinks: false);
        return drive.IsReady;
    }

    public static List<DriveInfo> GetReadyDrives()
    {
        var drives = new List<DriveInfo>();
        DriveInfo[] all;
        try
        {
            all = DriveInfo.GetDrives();
        }
        catch (Exception ex)
        {
            Logger.LogException("ドライブ一覧を取得できませんでした", ex);
            return drives;
        }

        foreach (var drive in all)
        {
            try
            {
                if (IsDriveReady(drive))
                {
                    drives.Add(drive);
                }
            }
            catch (Exception ex)
            {
                Logger.LogException($"ドライブの状態を取得できませんでした: {drive.Name}", ex);
            }
        }

        return drives;
    }

    public static List<FileSystemEntry> GetEntries(string path, ShellOptions options)
    {
        if (path == ComputerPath)
        {
            var drives = new List<FileSystemEntry>();
            foreach (var drive in GetReadyDrives())
            {
                try
                {
                    var label = GetDriveLabel(drive);
                    var (sizeText, usedPercent) = GetDriveSpace(drive);
                    drives.Add(new FileSystemEntry
                    {
                        Name = label,
                        DisplayName = label,
                        FullPath = drive.RootDirectory.FullName,
                        IsDirectory = true,
                        IsDrive = true,
                        MaterialIconKey = "",
                        SizeTextOverride = sizeText,
                        DriveFormat = TryGetDriveFormat(drive),
                        DriveUsedPercent = usedPercent,
                    });
                }
                catch (Exception ex)
                {
                    Logger.LogException($"ドライブを一覧に追加できませんでした: {drive.Name}", ex);
                }
            }

            return drives;
        }

        var useMaterialIcons = options.IconSet == FileIconSet.Material;
        var preferLight = useMaterialIcons && MaterialIconService.IsLightTheme();

        var info = new DirectoryInfo(path);
        var entries = new List<FileSystemEntry>();
        var files = new List<FileSystemEntry>();

        foreach (var item in info.EnumerateFileSystemInfos())
        {
            if (item is DirectoryInfo dir && CreateEntry(dir, options, useMaterialIcons, preferLight) is { } directoryEntry)
            {
                entries.Add(directoryEntry);
            }
            else if (item is FileInfo file && CreateEntry(file, options, useMaterialIcons, preferLight) is { } fileEntry)
                files.Add(fileEntry);
        }

        entries.AddRange(files);
        return entries;
    }

    public static List<FileSystemEntry> GetFolders(string path, ShellOptions options)
    {
        if (path == ComputerPath)
        {
            return GetEntries(path, options);
        }

        var useMaterialIcons = options.IconSet == FileIconSet.Material;
        var preferLight = useMaterialIcons && MaterialIconService.IsLightTheme();
        var folders = new List<FileSystemEntry>();

        foreach (var dir in new DirectoryInfo(path).EnumerateDirectories())
        {
            if (CreateEntry(dir, options, useMaterialIcons, preferLight) is { } entry)
            {
                folders.Add(entry);
            }
        }

        return folders;
    }

    public static FileSystemEntry? TryCreateEntry(string fullPath, ShellOptions options)
    {
        try
        {
            _ = NetworkAuthenticationError.ReadAttributes(fullPath);
        }
        catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is null)
        {
            return null;
        }

        var useMaterialIcons = options.IconSet == FileIconSet.Material;
        var preferLight = useMaterialIcons && MaterialIconService.IsLightTheme();
        try
        {
            var directory = new DirectoryInfo(fullPath);
            if (directory.Exists)
            {
                return CreateEntry(directory, options, useMaterialIcons, preferLight);
            }

            var file = new FileInfo(fullPath);
            return file.Exists ? CreateEntry(file, options, useMaterialIcons, preferLight) : null;
        }
        catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is null)
        {
            Logger.Log($"変更のあった項目を取得できませんでした: {fullPath}: {ex.GetType().Name}", LogLevel.Warning);
            return null;
        }
    }

    internal static bool IsListed(FileAttributes attributes, bool showHidden)
        => (attributes & FileAttributes.Hidden) == 0
           || (showHidden && (attributes & FileAttributes.System) == 0);

    private static FileSystemEntry? CreateEntry(DirectoryInfo dir, ShellOptions options, bool useMaterialIcons, bool preferLight)
    {
        var attributes = dir.Attributes;
        if (!IsListed(attributes, options.ShowHidden))
        {
            return null;
        }

        var hidden = (attributes & FileAttributes.Hidden) != 0;

        return new FileSystemEntry
        {
            Name = dir.Name,
            DisplayName = ShellDisplayService.GetFolderDisplayName(dir.FullName, dir.Name, attributes),
            FullPath = dir.FullName,
            IsDirectory = true,
            Modified = dir.LastWriteTime,
            Created = dir.CreationTime,
            IsHidden = hidden,
            IsCut = ClipboardFileService.IsCutPath(dir.FullName),
            MaterialIconKey = useMaterialIcons
                ? MaterialIconService.ResolveIconKey(dir.Name, isDirectory: true, preferLight)
                : "",
        };
    }

    private static FileSystemEntry? CreateEntry(FileInfo file, ShellOptions options, bool useMaterialIcons, bool preferLight)
    {
        var attributes = file.Attributes;
        var hidden = (attributes & FileAttributes.Hidden) != 0;
        if (!IsListed(attributes, options.ShowHidden))
        {
            return null;
        }

        var display = !options.ShowExtensions && Path.GetFileNameWithoutExtension(file.Name) is { Length: > 0 } stem
            ? stem
            : file.Name;

        return new FileSystemEntry
        {
            Name = file.Name,
            DisplayName = display,
            FullPath = file.FullName,
            IsDirectory = false,
            Size = file.Length,
            Modified = file.LastWriteTime,
            Created = file.CreationTime,
            IsHidden = hidden,
            IsCut = ClipboardFileService.IsCutPath(file.FullName),
            MaterialIconKey = useMaterialIcons
                ? MaterialIconService.ResolveIconKey(file.Name, isDirectory: false, preferLight)
                : "",
        };
    }
}
