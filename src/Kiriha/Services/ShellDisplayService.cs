using System.Runtime.InteropServices;

namespace Kiriha.Services;

internal static partial class ShellDisplayService
{
    private const uint ShgfiDisplayName = 0x00000200;

    private static readonly int DisplayNameOffset = nint.Size + 4 + 4;

    private static readonly int FileInfoSize = DisplayNameOffset + (260 * 2) + (80 * 2);

    [LibraryImport("shell32.dll", EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfo(string path, uint fileAttributes, nint fileInfo, uint fileInfoSize, uint flags);

    [LibraryImport("shlwapi.dll", EntryPoint = "StrFormatByteSizeW")]
    private static partial nint StrFormatByteSize(long size, nint buffer, uint bufferChars);

    [LibraryImport("shlwapi.dll", EntryPoint = "SHLoadIndirectString", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHLoadIndirectString(string source, nint outBuffer, uint outBufferChars, nint reserved);

    private const uint ShgfiTypeName = 0x00000400;

    private const uint ShgfiUseFileAttributes = 0x00000010;

    private const uint FileAttributeNormal = 0x00000080;

    private const int IndirectStringBufferChars = 1024;

    internal static string? TryLoadIndirectString(string source)
    {
        if (string.IsNullOrEmpty(source))
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(IndirectStringBufferChars * 2);
        try
        {
            Marshal.WriteInt16(buffer, 0, 0);
            if (SHLoadIndirectString(source, buffer, IndirectStringBufferChars, 0) < 0)
            {
                return null;
            }

            var text = Marshal.PtrToStringUni(buffer);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex)
        {
            Logger.LogException($"間接文字列を解決できませんでした: {source}", ex);
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static string? TryGetTypeName(string extension)
    {
        if (string.IsNullOrEmpty(extension))
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(FileInfoSize);
        try
        {
            Marshal.Copy(new byte[FileInfoSize], 0, buffer, FileInfoSize);
            if (SHGetFileInfo(extension, FileAttributeNormal, buffer, (uint)FileInfoSize, ShgfiTypeName | ShgfiUseFileAttributes) == 0)
            {
                return null;
            }

            var name = Marshal.PtrToStringUni(buffer + DisplayNameOffset + (260 * 2));
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch (Exception ex)
        {
            Logger.LogException($"種類名の取得に失敗しました: {extension}", ex);
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static string? TryGetDisplayName(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(FileInfoSize);
        try
        {
            if (SHGetFileInfo(path, 0, buffer, (uint)FileInfoSize, ShgfiDisplayName) == 0)
            {
                return null;
            }

            var name = Marshal.PtrToStringUni(buffer + DisplayNameOffset);
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch (Exception ex)
        {
            Logger.LogException($"表示名の取得に失敗しました: {path}", ex);
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static string GetFolderDisplayName(
        string path,
        string fallbackName,
        FileAttributes? attributes = null)
    {
        if (string.IsNullOrEmpty(path) || WindowsPathIdentity.IsRoot(path))
        {
            return fallbackName;
        }

        if (attributes is { } value
            && (value & (FileAttributes.ReadOnly | FileAttributes.System)) == 0)
        {
            return fallbackName;
        }

        return TryGetDisplayName(path) ?? fallbackName;
    }

    internal static string FormatByteSize(long size)
    {
        const int BufferChars = 64;
        var buffer = Marshal.AllocHGlobal(BufferChars * 2);
        try
        {
            if (StrFormatByteSize(size, buffer, BufferChars) != 0
                && Marshal.PtrToStringUni(buffer) is { Length: > 0 } text)
            {
                return text;
            }
        }
        catch (Exception ex)
        {
            Logger.LogException($"サイズ表記の整形に失敗しました: {size}", ex);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return Models.FileSystemEntry.FormatSize(size);
    }
}
