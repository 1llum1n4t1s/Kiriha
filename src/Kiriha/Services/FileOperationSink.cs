using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Kiriha.Services;

internal sealed record RecycledItem(string OriginalPath, string RecycledParsingName);

internal sealed record FileOperationTransfer(string SourcePath, string DestinationPath, bool Undoable = true)
{
    public FileOperationTarget? Target { get; init; }
}

internal sealed record FileOperationTarget(string Path, bool IsOccupied, bool IsOccupiedByDirectory, bool SourceIsFolder)
{
    public static FileOperationTarget Inspect(string path, bool sourceIsFolder)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return new FileOperationTarget(
                System.IO.Path.GetFullPath(path), true, attributes.HasFlag(FileAttributes.Directory), sourceIsFolder);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new FileOperationTarget(path, false, false, sourceIsFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new FileOperationTarget(path, true, true, sourceIsFolder);
        }
    }
}

internal sealed record FileOperationItemFailure(string? Path, int HResult);

internal sealed record FileOperationSinkSummary(
    bool Started,
    int PreDeleteCount,
    int PostDeleteSucceeded,
    int PostDeleteFailed,
    IReadOnlyList<FileOperationItemFailure> Failures,
    int? FinishHResult);

[GeneratedComClass]
internal sealed partial class FileOperationTrackingSink : IFileOperationProgressSink
{
    private const int SigdnFilesysPath = unchecked((int)0x80058000);
    private const int SigdnDesktopAbsoluteParsing = unchecked((int)0x80028000);

    public List<RecycledItem> Recycled { get; } = [];

    public List<FileOperationTransfer> Copied { get; } = [];

    public List<FileOperationTransfer> Moved { get; } = [];

    public List<FileOperationTransfer> Renamed { get; } = [];

    private readonly HashSet<string> _trackedSources = new(WindowsPathIdentity.Instance);

    public IReadOnlySet<string> TrackedSources => _trackedSources;

    public void Track(IShellItem item) => _trackedSources.Add(GetName(item, SigdnDesktopAbsoluteParsing));

    public IReadOnlyDictionary<string, FileOperationTarget> Targets => _targets;

    private readonly Dictionary<string, FileOperationTarget> _targets = new(WindowsPathIdentity.Instance);

    private const string UnnamedKey = "\0";

    private readonly Lock _failureGate = new();
    private readonly Dictionary<string, int> _itemFailures = new(WindowsPathIdentity.Instance);
    private int? _finishFailureHResult;
    private bool _started;
    private int _preDeleteCount;
    private int _postDeleteSucceeded;
    private int _postDeleteFailed;

    public string? FirstFailurePath
    {
        get
        {
            lock (_failureGate)
            {
                var path = _itemFailures.Keys.FirstOrDefault();
                return string.IsNullOrEmpty(path) || path == UnnamedKey ? null : path;
            }
        }
    }

    public FileOperationSinkSummary Snapshot()
    {
        lock (_failureGate)
        {
            return new FileOperationSinkSummary(
                _started,
                _preDeleteCount,
                _postDeleteSucceeded,
                _postDeleteFailed,
                [.. _itemFailures.Select(pair => new FileOperationItemFailure(
                    pair.Key == UnnamedKey ? null : pair.Key,
                    pair.Value))],
                _finishFailureHResult);
        }
    }

    public int? FirstFailureHResult
    {
        get
        {
            lock (_failureGate)
            {
                return _itemFailures.Count > 0 ? _itemFailures.First().Value : _finishFailureHResult;
            }
        }
    }

    public int PostDeleteItem(uint flags, nint item, int deleteResult, nint newlyCreated)
    {
        lock (_failureGate)
        {
            if (deleteResult < 0)
            {
                _postDeleteFailed++;
            }
            else
            {
                _postDeleteSucceeded++;
            }
        }

        WithBorrowedItems(item, newlyCreated, (shellItem, created) =>
        {
            RememberItemResult(deleteResult, shellItem, created);

            if (deleteResult >= 0
                && created is not null
                && GetName(shellItem, SigdnFilesysPath) is { Length: > 0 } original
                && GetName(created, SigdnDesktopAbsoluteParsing) is { Length: > 0 } recycled)
            {
                Recycled.Add(new RecycledItem(original, recycled));
            }
        });

        return 0;
    }

    public int PostRenameItem(uint flags, nint item, string newName, int renameResult, nint newlyCreated)
    {
        WithBorrowedItems(item, newlyCreated, (shellItem, created) => RecordTransfer(Renamed, shellItem, renameResult, created));
        return 0;
    }

    public int PostMoveItem(uint flags, nint item, nint destinationFolder, string? newName, int moveResult, nint newlyCreated)
    {
        WithBorrowedItems(item, newlyCreated, (shellItem, created) => RecordTransfer(Moved, shellItem, moveResult, created));
        return 0;
    }

    public int PostCopyItem(uint flags, nint item, nint destinationFolder, string? newName, int copyResult, nint newlyCreated)
    {
        WithBorrowedItems(item, newlyCreated, (shellItem, created) => RecordTransfer(Copied, shellItem, copyResult, created));
        return 0;
    }

    private static void WithBorrowedItems(nint item, nint newlyCreated, Action<IShellItem?, IShellItem?> body)
    {
        IShellItem? shellItem = null;
        IShellItem? created = null;
        try
        {
            shellItem = item == 0 ? null : ComRelease.WrapBorrowed<IShellItem>(item);
            created = newlyCreated == 0 ? null : ComRelease.WrapBorrowed<IShellItem>(newlyCreated);
            body(shellItem, created);
        }
        finally
        {
            ComRelease.Release(created);
            ComRelease.Release(shellItem);
        }
    }

    private void RecordTransfer(List<FileOperationTransfer> target, IShellItem? item, int result, IShellItem? newlyCreated)
    {
        RememberItemResult(result, item, newlyCreated);
        var source = GetName(item, SigdnDesktopAbsoluteParsing);
        if (source.Length == 0)
        {
            source = GetName(item, SigdnFilesysPath);
        }

        if (result < 0
            || newlyCreated is null
            || source.Length == 0
            || GetName(newlyCreated, SigdnFilesysPath) is not { Length: > 0 } destination)
        {
            return;
        }

        target.Add(new FileOperationTransfer(source, destination) { Target = _targets.GetValueOrDefault(source) });
    }

    private void RememberItemResult(int result, IShellItem? item, IShellItem? newlyCreated)
    {
        var path = GetName(item, SigdnDesktopAbsoluteParsing);
        lock (_failureGate)
        {
            if (result < 0)
            {
                if (path.Length == 0)
                {
                    _itemFailures.TryAdd(UnnamedKey, result);
                }
                else
                {
                    _itemFailures[path] = result;
                }
            }
            else if (path.Length > 0 && (result == 0 || newlyCreated is not null))
            {
                _itemFailures.Remove(path);
            }
        }
    }

    private static string GetName(IShellItem? item, int kind)
    {
        if (item is null || item.GetDisplayName(kind, out var pointer) < 0 || pointer == 0)
        {
            return "";
        }

        try
        {
            return Marshal.PtrToStringUni(pointer) ?? "";
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    public int StartOperations()
    {
        lock (_failureGate)
        {
            _started = true;
        }
        return 0;
    }

    public int FinishOperations(int result)
    {
        lock (_failureGate)
        {
            _finishFailureHResult = result < 0 ? result : null;
        }
        return 0;
    }

    public int PreRenameItem(uint flags, nint item, string newName)
    {
        if (TrackedSources.Count == 0)
        {
            return 0;
        }

        WithBorrowedItems(item, 0, (shellItem, _) =>
        {
            var source = GetName(shellItem, SigdnDesktopAbsoluteParsing);
            if (TrackedSources.Contains(source) && Path.GetDirectoryName(source) is { Length: > 0 } parent)
            {
                var target = Path.Combine(parent, newName);
                _targets[source] = WindowsPathIdentity.Instance.Equals(source, target)
                    ? new FileOperationTarget(target, false, false, false)
                    : FileOperationTarget.Inspect(target, IsFolder(shellItem));
            }
        });
        return 0;
    }

    public int PreMoveItem(uint flags, nint item, nint destinationFolder, string? newName)
    {
        RememberTarget(item, destinationFolder, newName);
        return 0;
    }

    public int PreCopyItem(uint flags, nint item, nint destinationFolder, string? newName)
    {
        RememberTarget(item, destinationFolder, newName);
        return 0;
    }

    private void RememberTarget(nint item, nint destinationFolder, string? newName)
    {
        if (TrackedSources.Count == 0)
        {
            return;
        }

        WithBorrowedItems(item, destinationFolder, (shellItem, folder) =>
        {
            var source = GetName(shellItem, SigdnDesktopAbsoluteParsing);
            if (!TrackedSources.Contains(source))
            {
                return;
            }

            var name = string.IsNullOrEmpty(newName) ? Path.GetFileName(source) : newName;
            var parent = GetName(folder, SigdnFilesysPath);
            if (name.Length == 0 || parent.Length == 0)
            {
                _targets.Remove(source);
                return;
            }

            _targets[source] = FileOperationTarget.Inspect(Path.Combine(parent, name), IsFolder(shellItem));
        });
    }

    private static bool IsFolder(IShellItem? item)
    {
        const uint folder = 0x20000000;
        const uint stream = 0x00400000;
        return item is not null
            && item.GetAttributes(folder | stream, out var attributes) >= 0
            && (attributes & (folder | stream)) == folder;
    }

    public int PreDeleteItem(uint flags, nint item)
    {
        lock (_failureGate)
        {
            _preDeleteCount++;
        }
        return 0;
    }

    public int PreNewItem(uint flags, nint destinationFolder, string? newName) => 0;

    public int PostNewItem(uint flags, nint destinationFolder, string? newName, string? templateName, uint fileAttributes, int newResult, nint newItem) => 0;

    public int UpdateProgress(uint workTotal, uint workSoFar) => 0;

    public int ResetTimer() => 0;

    public int PauseTimer() => 0;

    public int ResumeTimer() => 0;
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
internal partial interface IFileOperationProgressSink
{
    [PreserveSig]
    int StartOperations();

    [PreserveSig]
    int FinishOperations(int result);

    [PreserveSig]
    int PreRenameItem(uint flags, nint item, string newName);

    [PreserveSig]
    int PostRenameItem(uint flags, nint item, string newName, int renameResult, nint newlyCreated);

    [PreserveSig]
    int PreMoveItem(uint flags, nint item, nint destinationFolder, string? newName);

    [PreserveSig]
    int PostMoveItem(uint flags, nint item, nint destinationFolder, string? newName, int moveResult, nint newlyCreated);

    [PreserveSig]
    int PreCopyItem(uint flags, nint item, nint destinationFolder, string? newName);

    [PreserveSig]
    int PostCopyItem(uint flags, nint item, nint destinationFolder, string? newName, int copyResult, nint newlyCreated);

    [PreserveSig]
    int PreDeleteItem(uint flags, nint item);

    [PreserveSig]
    int PostDeleteItem(uint flags, nint item, int deleteResult, nint newlyCreated);

    [PreserveSig]
    int PreNewItem(uint flags, nint destinationFolder, string? newName);

    [PreserveSig]
    int PostNewItem(uint flags, nint destinationFolder, string? newName, string? templateName, uint fileAttributes, int newResult, nint newItem);

    [PreserveSig]
    int UpdateProgress(uint workTotal, uint workSoFar);

    [PreserveSig]
    int ResetTimer();

    [PreserveSig]
    int PauseTimer();

    [PreserveSig]
    int ResumeTimer();
}
