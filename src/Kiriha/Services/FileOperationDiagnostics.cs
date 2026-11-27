using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Kiriha.Services;

/// <summary>キューに積んだ項目の Shell 情報。取得に失敗した値は null。</summary>
internal sealed record ShellItemInfo(string? ParsingName, uint? Attributes);

/// <summary>ボリュームのごみ箱の可否に関わる設定（読み取り専用で集める）。値が無い・読めないときは null。</summary>
internal sealed record VolumeRecycleInfo(
    string? VolumeGuid,
    int? NukeOnDelete,
    int? NoRecycleFilesUser,
    int? NoRecycleFilesMachine);

/// <summary>失敗した操作の項目 1 件分の診断情報。</summary>
internal sealed record ItemDiagnostics(
    string Path,
    ShellItemInfo? Shell,
    int? FileAttributes,
    uint? ReparseTag,
    string? DriveType,
    string? FileSystem,
    VolumeRecycleInfo? Recycle);

/// <summary>失敗ログ 1 件分の入力。COM を使わない純関数 <see cref="FileOperationDiagnostics.Format"/> へ渡す。</summary>
internal sealed record FailureDiagnostics(
    uint Flags,
    bool HasOwnerWindow,
    int ItemCount,
    long PerformMilliseconds,
    IReadOnlyList<ItemDiagnostics> Items,
    FileOperationSinkSummary Sink);

/// <summary>
/// IFileOperation の失敗原因を確定するための診断情報の収集と書式化。成功時には使わない（ログを増やさない）。
/// 収集は全て読み取りだけで、失敗しても例外を外へ出さない。
/// 項目ごとの Shell 情報は先頭 <see cref="MaxItems"/> 件だけ控え、全件数は別のカウンターで持つ
/// （大量削除の開始を遅らせないため）。
/// </summary>
internal static partial class FileOperationDiagnostics
{
    /// <summary>項目ごとの診断を出す上限件数。</summary>
    internal const int MaxItems = 10;

    private const int SigdnDesktopAbsoluteParsing = unchecked((int)0x80028000);
    private const uint ReparsePointAttribute = 0x400;

    private const uint SfgaoCanCopy = 0x00000001;
    private const uint SfgaoCanMove = 0x00000002;
    private const uint SfgaoCanRename = 0x00000010;
    private const uint SfgaoCanDelete = 0x00000020;
    private const uint SfgaoLink = 0x00010000;
    private const uint SfgaoReadOnly = 0x00040000;
    private const uint SfgaoStream = 0x00400000;
    private const uint SfgaoStorage = 0x00000008;
    private const uint SfgaoRemovable = 0x02000000;
    private const uint SfgaoFileSystem = 0x40000000;
    private const uint SfgaoFolder = 0x20000000;
    private const uint SfgaoQueryMask = SfgaoCanCopy | SfgaoCanMove | SfgaoCanRename | SfgaoCanDelete | SfgaoLink
        | SfgaoReadOnly | SfgaoStream | SfgaoStorage | SfgaoRemovable | SfgaoFileSystem | SfgaoFolder;

    private static readonly (uint Bit, string Name)[] SfgaoNames =
    [
        (SfgaoFileSystem, "FILESYSTEM"),
        (SfgaoFolder, "FOLDER"),
        (SfgaoStream, "STREAM"),
        (SfgaoStorage, "STORAGE"),
        (SfgaoCanDelete, "CANDELETE"),
        (SfgaoCanMove, "CANMOVE"),
        (SfgaoCanCopy, "CANCOPY"),
        (SfgaoCanRename, "CANRENAME"),
        (SfgaoReadOnly, "READONLY"),
        (SfgaoLink, "LINK"),
        (SfgaoRemovable, "REMOVABLE"),
    ];

    /// <summary>キューに積んだ項目。操作ごとに専用 STA スレッドが立つので、スレッド単位で持つ。</summary>
    [ThreadStatic]
    private static List<(string Path, ShellItemInfo? Shell)>? t_tracked;

    /// <summary>キューに積んだ全件数（<see cref="t_tracked"/> は先頭 <see cref="MaxItems"/> 件しか持たない）。</summary>
    [ThreadStatic]
    private static int t_trackedCount;

    /// <summary>このスレッドの操作で、削除など項目を積む操作として <see cref="Track"/> が呼ばれたか。</summary>
    internal static bool HasTracked => t_trackedCount > 0;

    /// <summary>DeleteItem でキューに積む時点（STA スレッド上）の Shell 情報を控える。
    /// 大量削除の開始を遅らせないよう、Shell への問い合わせは先頭 <see cref="MaxItems"/> 件だけで、
    /// 以降は全件数のカウントだけを進める。例外は外へ出さない。</summary>
    internal static void Track(string path, IShellItem item)
    {
        t_trackedCount++;
        if (t_trackedCount <= MaxItems)
        {
            (t_tracked ??= []).Add((path, CaptureShellInfo(item)));
        }
    }

    /// <summary>このスレッドで控えた項目を捨てる。操作の終わりに必ず呼ぶ。</summary>
    internal static void ClearTracked()
    {
        t_tracked?.Clear();
        t_trackedCount = 0;
    }

    /// <summary>失敗ログ用の入力を集める。呼び出しは失敗時だけ。</summary>
    internal static FailureDiagnostics Collect(
        uint flags,
        bool hasOwnerWindow,
        long performMilliseconds,
        FileOperationSinkSummary sink)
    {
        var tracked = t_tracked ?? [];
        var items = new List<ItemDiagnostics>();
        var volumes = new Dictionary<string, VolumeRecycleInfo?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, shell) in tracked)
        {
            items.Add(CollectItem(path, shell, volumes));
        }

        return new FailureDiagnostics(flags, hasOwnerWindow, t_trackedCount, performMilliseconds, items, sink);
    }

    internal static ItemDiagnostics CollectItem(
        string path,
        ShellItemInfo? shell,
        Dictionary<string, VolumeRecycleInfo?> volumes)
    {
        int? fileAttributes = null;
        uint? reparseTag = null;
        string? driveType = null;
        string? fileSystem = null;
        VolumeRecycleInfo? recycle = null;
        try
        {
            fileAttributes = (int)File.GetAttributes(path);
        }
        catch (Exception)
        {
            // 取れない属性は null のまま出す。
        }

        if (fileAttributes is { } attributes && (attributes & ReparsePointAttribute) != 0)
        {
            reparseTag = ReadReparseTag(path);
        }

        try
        {
            if (Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root)
            {
                var drive = new DriveInfo(root);
                driveType = drive.DriveType.ToString();
                fileSystem = drive.DriveFormat;
            }
        }
        catch (Exception)
        {
            // UNC など DriveInfo で扱えない場合は null のまま出す。
        }

        var volumePath = TryGetVolumePath(path);
        if (volumePath is not null)
        {
            if (!volumes.TryGetValue(volumePath, out recycle))
            {
                recycle = ReadVolumeRecycleInfo(volumePath);
                volumes[volumePath] = recycle;
            }
        }

        return new ItemDiagnostics(path, shell, fileAttributes, reparseTag, driveType, fileSystem, recycle);
    }

    private static ShellItemInfo? CaptureShellInfo(IShellItem item)
    {
        try
        {
            string? parsingName = null;
            if (item.GetDisplayName(SigdnDesktopAbsoluteParsing, out var pointer) >= 0 && pointer != 0)
            {
                try
                {
                    parsingName = Marshal.PtrToStringUni(pointer);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pointer);
                }
            }

            // 一部の属性が立っていないと S_FALSE が返るが、値自体は有効。
            uint? attributes = item.GetAttributes(SfgaoQueryMask, out var value) >= 0 ? value : null;
            return new ShellItemInfo(parsingName, attributes);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static uint? ReadReparseTag(string path)
    {
        try
        {
            var handle = FindFirstFileW(path, out var data);
            if (handle == -1 || handle == 0)
            {
                return null;
            }

            FindClose(handle);
            return data.Reserved0;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>項目が載っているボリュームのマウントポイント（例: C:\）。junction 先の別ボリュームも拾える。</summary>
    private static unsafe string? TryGetVolumePath(string path)
    {
        try
        {
            var buffer = stackalloc char[261];
            if (!GetVolumePathNameW(Path.GetFullPath(path), buffer, 261))
            {
                return null;
            }

            return new string(buffer);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static unsafe VolumeRecycleInfo? ReadVolumeRecycleInfo(string volumePath)
    {
        try
        {
            var buffer = stackalloc char[64];
            string? guid = null;
            if (GetVolumeNameForVolumeMountPointW(volumePath, buffer, 64))
            {
                guid = ExtractVolumeGuid(new string(buffer));
            }

            // 読み取り専用で開く。書き込みはしない。
            int? nuke = guid is null
                ? null
                : ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + guid, "NukeOnDelete");
            const string policyKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
            return new VolumeRecycleInfo(
                guid,
                nuke,
                ReadDword(Registry.CurrentUser, policyKey, "NoRecycleFiles"),
                ReadDword(Registry.LocalMachine, policyKey, "NoRecycleFiles"));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static int? ReadDword(RegistryKey root, string subKey, string name)
    {
        try
        {
            using var key = root.OpenSubKey(subKey, writable: false);
            return key?.GetValue(name) is int value ? value : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary><c>\\?\Volume{GUID}\</c> から <c>{GUID}</c> を取り出す。形式が違えば null。</summary>
    internal static string? ExtractVolumeGuid(string volumeName)
    {
        var start = volumeName.IndexOf('{');
        var end = volumeName.IndexOf('}');
        return start >= 0 && end > start ? volumeName[start..(end + 1)] : null;
    }

    /// <summary>診断を 1 回の書き出しにまとめた文字列へ整形する。COM・I/O を使わない純関数。</summary>
    internal static string Format(FailureDiagnostics diagnostics)
    {
        var sink = diagnostics.Sink;
        var builder = new StringBuilder();
        builder.Append("IFileOperation 診断: flags=0x").Append(diagnostics.Flags.ToString("X8"))
            .Append(", owner=").Append(diagnostics.HasOwnerWindow ? "あり" : "なし")
            .Append(", 項目数=").Append(diagnostics.ItemCount > 0 ? diagnostics.ItemCount.ToString() : "不明")
            .Append(", perform=").Append(diagnostics.PerformMilliseconds).Append("ms");
        builder.Append("\n  sink: StartOperations=").Append(sink.Started ? "呼出あり" : "呼出なし")
            .Append(", PreDelete=").Append(sink.PreDeleteCount)
            .Append(", PostDelete成功=").Append(sink.PostDeleteSucceeded)
            .Append(", PostDelete失敗=").Append(sink.PostDeleteFailed)
            .Append(", Finish=").Append(sink.FinishHResult is { } finish ? $"0x{finish:X8}" : "失敗通知なし");
        if (sink.Failures.Count == 0)
        {
            builder.Append("\n  sink失敗: なし");
        }

        foreach (var failure in sink.Failures)
        {
            builder.Append("\n  sink失敗: ")
                .Append(failure.Path is null ? "(名前なし)" : failure.Path)
                .Append(" hr=0x").Append(failure.HResult.ToString("X8"));
        }

        for (var index = 0; index < diagnostics.Items.Count; index++)
        {
            AppendItem(builder, index + 1, diagnostics.Items[index]);
        }

        if (diagnostics.ItemCount > diagnostics.Items.Count)
        {
            builder.Append("\n  （項目 ").Append(diagnostics.Items.Count + 1).Append(" 件目以降は省略）");
        }

        return builder.ToString();
    }

    private static void AppendItem(StringBuilder builder, int number, ItemDiagnostics item)
    {
        builder.Append("\n  項目").Append(number).Append(": ").Append(item.Path);
        builder.Append("\n    attr=").Append(item.FileAttributes is { } attributes ? $"0x{attributes:X}" : "不明")
            .Append(", reparse=").Append(item.ReparseTag is { } tag ? $"0x{tag:X8}" : "なし/不明")
            .Append(", drive=").Append(item.DriveType ?? "不明")
            .Append(", fs=").Append(item.FileSystem ?? "不明");
        if (item.Shell is null)
        {
            builder.Append("\n    shell: 取得できず");
        }
        else
        {
            builder.Append("\n    shell: parsing=").Append(item.Shell.ParsingName ?? "(取得できず)")
                .Append(", sfgao=").Append(FormatShellAttributes(item.Shell.Attributes));
        }

        if (item.Recycle is { } recycle)
        {
            builder.Append("\n    ごみ箱: volume=").Append(recycle.VolumeGuid ?? "不明")
                .Append(", NukeOnDelete=").Append(FormatDword(recycle.NukeOnDelete))
                .Append(", NoRecycleFiles(HKCU)=").Append(FormatDword(recycle.NoRecycleFilesUser))
                .Append(", NoRecycleFiles(HKLM)=").Append(FormatDword(recycle.NoRecycleFilesMachine));
        }
        else
        {
            builder.Append("\n    ごみ箱: ボリューム情報を取得できず");
        }
    }

    private static string FormatDword(int? value) => value is { } v ? v.ToString() : "未設定";

    /// <summary>SFGAO 属性を 16 進と名前の並びにする。</summary>
    internal static string FormatShellAttributes(uint? attributes)
    {
        if (attributes is not { } value)
        {
            return "取得できず";
        }

        var names = SfgaoNames.Where(entry => (value & entry.Bit) != 0).Select(entry => entry.Name);
        return $"0x{value:X8}[{string.Join('|', names)}]";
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

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindFirstFileW(string fileName, out Win32FindData data);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint handle);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumePathNameW(string fileName, char* volumePathName, uint bufferLength);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumeNameForVolumeMountPointW(string volumeMountPoint, char* volumeName, uint bufferLength);
}
