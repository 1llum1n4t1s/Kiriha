using System.Runtime.InteropServices;

namespace Kiriha.Services;

internal static partial class ClipboardFileService
{
    private const uint CfHdrop = 15;
    private const uint GmemMoveable = 0x0002;

    private const uint DropEffectCopy = 1;
    private const uint DropEffectMove = 2;
    private const int OpenClipboardAttempts = 6;
    private const int OpenClipboardRetryDelayMs = 10;

    private const string FileGroupDescriptorW = "FileGroupDescriptorW";

    private static HashSet<string> _cutPaths = new(StringComparer.OrdinalIgnoreCase);

    public static event EventHandler? CutStateChanged;

    public static bool IsCutPath(string path) => _cutPaths.Contains(path);

    public static void SyncFromClipboard()
    {
        HashSet<string> current;
        try
        {
            if (!TryGetFiles(out var files, out var isCut))
            {
                return;
            }

            current = isCut
                ? new HashSet<string>(files, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return;
        }

        if (!current.SetEquals(_cutPaths))
        {
            _cutPaths = current;
            CutStateChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    public static bool HasFiles() => IsClipboardFormatAvailable(CfHdrop) || HasVirtualFiles();

    public static bool HasVirtualFiles()
    {
        var format = RegisterClipboardFormatW(FileGroupDescriptorW);
        return format != 0 && IsClipboardFormatAvailable(format);
    }

    public static bool SetFiles(IReadOnlyList<string> paths, bool cut)
    {
        if (paths.Count == 0 || !TryOpenClipboard())
        {
            return false;
        }

        try
        {
            var hDrop = CreateHDrop(paths);
            if (hDrop == 0)
            {
                return false;
            }

            var effectFormat = RegisterClipboardFormatW("Preferred DropEffect");
            var hEffect = effectFormat == 0 ? 0 : CreateDword(cut ? DropEffectMove : DropEffectCopy);
            if (hEffect == 0 && cut)
            {
                _ = GlobalFree(hDrop);
                return false;
            }

            EmptyClipboard();
            if (SetClipboardData(CfHdrop, hDrop) == 0)
            {
                _ = GlobalFree(hDrop);
                if (hEffect != 0)
                {
                    _ = GlobalFree(hEffect);
                }

                return false;
            }

            if (hEffect != 0 && SetClipboardData(effectFormat, hEffect) == 0)
            {
                _ = GlobalFree(hEffect);
                if (cut)
                {
                    EmptyClipboard();
                    return false;
                }

                Logger.Log("クリップボードへ Preferred DropEffect を設定できませんでした（コピーとして続行）", LogLevel.Warning);
            }

            _cutPaths = cut
                ? new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CutStateChanged?.Invoke(null, EventArgs.Empty);
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool TryGetFiles(out List<string> files, out bool isCut)
        => TryGetFiles(out files, out isCut, out _);

    public static bool TryGetFiles(out List<string> files, out bool isCut, out uint sequence)
    {
        files = [];
        isCut = false;
        sequence = 0;

        if (!IsClipboardFormatAvailable(CfHdrop))
        {
            return true;
        }

        if (!TryOpenClipboard())
        {
            return false;
        }

        try
        {
            var hDrop = GetClipboardData(CfHdrop);
            if (hDrop == 0)
            {
                return false;
            }

            var count = DragQueryFileW(hDrop, 0xFFFFFFFF, 0, 0);
            for (uint i = 0; i < count; i++)
            {
                var needed = DragQueryFileW(hDrop, i, 0, 0);
                if (needed == 0)
                {
                    continue;
                }

                var buffer = new char[needed + 1];
                uint len;
                unsafe
                {
                    fixed (char* p = buffer)
                    {
                        len = DragQueryFileW(hDrop, i, (nint)p, (uint)buffer.Length);
                    }
                }

                if (len > 0)
                {
                    files.Add(Path.TrimEndingDirectorySeparator(new string(buffer, 0, (int)Math.Min(len, needed))));
                }
            }

            var effectFormat = RegisterClipboardFormatW("Preferred DropEffect");
            var hEffect = GetClipboardData(effectFormat);
            if (hEffect != 0)
            {
                var ptr = GlobalLock(hEffect);
                if (ptr != 0)
                {
                    isCut = (Marshal.ReadInt32(ptr) & DropEffectMove) != 0;
                    GlobalUnlock(hEffect);
                }
            }

            sequence = GetClipboardSequenceNumber();
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static bool ClearIfUnchanged(uint sequence)
    {
        if (sequence == 0 || !TryOpenClipboard())
        {
            return false;
        }

        var cleared = false;
        try
        {
            cleared = GetClipboardSequenceNumber() == sequence && EmptyClipboard();
        }
        finally
        {
            CloseClipboard();
        }

        SyncFromClipboard();
        return cleared;
    }

    private static nint CreateHDrop(IReadOnlyList<string> paths)
    {
        var joined = string.Join('\0', paths) + "\0\0";
        var bytes = 20 + joined.Length * 2;
        var handle = GlobalAlloc(GmemMoveable, (nuint)bytes);
        if (handle == 0)
        {
            return 0;
        }

        var ptr = GlobalLock(handle);
        if (ptr == 0)
        {
            _ = GlobalFree(handle);
            return 0;
        }

        Marshal.WriteInt32(ptr, 0, 20);
        Marshal.WriteInt32(ptr, 4, 0);
        Marshal.WriteInt32(ptr, 8, 0);
        Marshal.WriteInt32(ptr, 12, 0);
        Marshal.WriteInt32(ptr, 16, 1);
        unsafe
        {
            fixed (char* src = joined)
            {
                Buffer.MemoryCopy(src, (void*)(ptr + 20), joined.Length * 2, joined.Length * 2);
            }
        }

        GlobalUnlock(handle);
        return handle;
    }

    private static nint CreateDword(uint value)
    {
        var handle = GlobalAlloc(GmemMoveable, 4);
        if (handle == 0)
        {
            return 0;
        }

        var ptr = GlobalLock(handle);
        if (ptr == 0)
        {
            _ = GlobalFree(handle);
            return 0;
        }

        Marshal.WriteInt32(ptr, (int)value);
        GlobalUnlock(handle);
        return handle;
    }

    private static bool TryOpenClipboard()
        => OpenClipboardWithRetry(static () => OpenClipboard(0), Thread.Sleep);

    internal static bool OpenClipboardWithRetry(Func<bool> tryOpen, Action<int> wait)
    {
        for (var attempt = 0; attempt < OpenClipboardAttempts; attempt++)
        {
            if (tryOpen())
            {
                return true;
            }

            if (attempt + 1 < OpenClipboardAttempts)
            {
                wait(OpenClipboardRetryDelayMs);
            }
        }

        return false;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint format, nint handle);

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string name);

    [LibraryImport("shell32.dll")]
    private static partial uint DragQueryFileW(nint hDrop, uint index, nint buffer, uint cch);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint handle);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint handle);
}
