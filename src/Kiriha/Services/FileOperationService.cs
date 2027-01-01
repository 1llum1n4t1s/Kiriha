using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Kiriha.Services;

internal enum FileOperationOutcome
{
    Success,
    Cancelled,
    Failed,
}

internal readonly record struct FileOperationResult(
    FileOperationOutcome Outcome,
    int NativeErrorCode,
    string? FailedPath = null,
    bool ShellShowedErrorUi = false,
    string? FailureDetail = null,
    IReadOnlyList<string>? ItemFailurePaths = null)
{
    public bool IsSuccess => Outcome == FileOperationOutcome.Success;
    public bool IsCancelled => Outcome == FileOperationOutcome.Cancelled;
}

internal static partial class FileOperationService
{
    private static nint _ownerWindow;
    private static long _operationSequence;

    public static void SetOwnerWindow(nint owner)
        => Interlocked.Exchange(ref _ownerWindow, owner);

    internal static RunningOperations Operations { get; } = new();

    private static readonly TimeSpan ConfirmationGrace = TimeSpan.FromMilliseconds(500);

    internal static bool IsRunning => Operations.HasOlderThan(ConfirmationGrace, Stopwatch.GetTimestamp());

    internal static bool HasPending => Operations.HasPending;

    internal static long OperationSequence => Interlocked.Read(ref _operationSequence);
    private const uint FofAllowUndo = 0x0040;
    private const uint FofRenameOnCollision = 0x0008;
    private const uint FofxRecycleOnDelete = 0x00080000;
    private const uint FofxEarlyFailure = 0x00100000;
    private const uint FofNoErrorUi = 0x0400;
    private const uint FofxShowElevationPrompt = 0x00040000;

    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IidIFileOperation = new("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8");
    private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    private const int CoprocErrorCancelled = unchecked((int)0x80270000);
    private const int Win32ErrorCancelled = unchecked((int)0x800704C7);
    private const int CopyEngineSharingViolationSource = unchecked((int)0x80270027);
    private const int CopyEngineSharingViolationDestination = unchecked((int)0x80270028);

    public static FileOperationResult CopyOrMove(
        IReadOnlyList<string> sources,
        string destDir,
        bool move,
        bool renameOnCollision = false,
        List<FileOperationTransfer>? completed = null)
    {
        sources = [.. sources.Select(Path.TrimEndingDirectorySeparator)];
        if ((CheckDestinationAuthentication(destDir) ?? CheckShareAuthentication(sources)) is { } denied)
        {
            return denied;
        }

        var sink = new FileOperationTrackingSink();
        List<string> sameNameFolders = move
            ? [.. sources.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .SelectMany(group => group)
                .Where(Directory.Exists)]
            : [];

        var skipped = new List<string>();
        var missing = new List<string>();
        var result = Execute(
            FofAllowUndo | (renameOnCollision ? FofRenameOnCollision : 0),
            move ? "移動" : "コピー",
            (operation, destination) =>
            {
                var missingHResult = 0;
                foreach (var source in sources)
                {
                    IShellItem? item;
                    try
                    {
                        item = ResolveOrSkip(source, CreateShellItem, skipped);
                    }
                    catch (Exception ex) when (ex.HResult is FileNotFoundHResult or PathNotFoundHResult)
                    {
                        Logger.Log($"元の項目が見つからないため飛ばします: {source}", LogLevel.Warning);
                        missing.Add(source);
                        missingHResult = missingHResult == 0 ? ex.HResult : missingHResult;
                        continue;
                    }

                    if (item is null)
                    {
                        continue;
                    }

                    sink.Track(item);
                    var hr = move
                        ? operation.MoveItem(item, destination!, null, 0)
                        : operation.CopyItem(item, destination!, null, 0);
                    if (hr < 0)
                    {
                        return hr;
                    }
                }

                return missing.Count > 0 && missing.Count + skipped.Count == sources.Count
                    ? missingHResult
                    : QueueResult(skipped, sources.Count);
            },
            destDir,
            sink,
            sources.Count,
            sources.FirstOrDefault());
        if (missing.Count < sources.Count)
        {
            result = ReportSkipped(result, skipped, sources.Count, missing);
        }

        if (completed is not null)
        {
            var transfers = move ? sink.Moved : sink.Copied;
            var created = MarkCreated(
                [.. transfers.Where(transfer => sink.TrackedSources.Contains(transfer.SourcePath))], sink.Targets, destDir);
            completed.AddRange(move
                ? MarkCollidedMoves(created, [.. sameNameFolders.Except(skipped).Except(missing)], destDir, Directory.Exists)
                : created);
        }

        return result;
    }

    internal static List<FileOperationTransfer> MarkCreated(
        IReadOnlyList<FileOperationTransfer> completed,
        IReadOnlyDictionary<string, FileOperationTarget> targets,
        string destDir,
        Func<string, bool>? isAbsent = null)
    {
        var parent = Path.GetFullPath(destDir);
        var created = new HashSet<string>(WindowsPathIdentity.Instance);
        var marked = completed.Select(transfer =>
        {
            var destination = transfer.DestinationPath;
            var undoable = transfer.Target is { } target
                && WindowsPathIdentity.Instance.Equals(Path.GetDirectoryName(destination), parent)
                && (WindowsPathIdentity.Instance.Equals(destination, target.Path)
                    ? !target.IsOccupied || created.Contains(destination)
                    : target.IsOccupied);
            if (undoable)
            {
                created.Add(destination);
            }

            return transfer with { Undoable = undoable, Target = null };
        }).ToList();
        marked.AddRange(FindUnfinishedFolders(completed, targets, isAbsent ?? FileHistoryExecutor.IsConfirmedAbsent)
            .Select(transfer => transfer with { Target = null }));
        return marked;
    }

    internal static IEnumerable<FileOperationTransfer> FindUnfinishedFolders(
        IEnumerable<FileOperationTransfer> completed,
        IReadOnlyDictionary<string, FileOperationTarget> targets,
        Func<string, bool> isAbsent)
    {
        var finished = completed.Select(transfer => transfer.SourcePath).ToHashSet(WindowsPathIdentity.Instance);
        return targets
            .Where(pair => pair.Value.SourceIsFolder
                && !finished.Contains(pair.Key)
                && !WindowsPathIdentity.Instance.Equals(pair.Key, pair.Value.Path)
                && (pair.Value.IsOccupied || !isAbsent(pair.Value.Path)))
            .Select(pair => new FileOperationTransfer(pair.Key, pair.Value.Path, Undoable: false) { Target = pair.Value });
    }

    internal static List<FileOperationTransfer> MarkCollidedMoves(
        IReadOnlyList<FileOperationTransfer> completed,
        IReadOnlyList<string> sourceFolders,
        string destDir,
        Func<string, bool> isDirectory)
    {
        var mergedFolders = sourceFolders
            .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => Path.Combine(destDir, group.Key!))
            .ToHashSet(WindowsPathIdentity.Instance);
        var last = new Dictionary<string, int>(WindowsPathIdentity.Instance);
        var counts = new Dictionary<string, int>(WindowsPathIdentity.Instance);
        for (var i = 0; i < completed.Count; i++)
        {
            var destination = completed[i].DestinationPath;
            last[destination] = i;
            counts[destination] = counts.GetValueOrDefault(destination) + 1;
        }

        return [.. completed.Select((transfer, i) =>
        {
            var destination = transfer.DestinationPath;
            var collided = mergedFolders.Contains(destination)
                || (counts[destination] > 1 && (i != last[destination] || isDirectory(destination)));
            return collided ? transfer with { Undoable = false } : transfer;
        })];
    }

    internal static FileOperationResult? CheckDestinationAuthentication(string destDir)
    {
        try
        {
            _ = NetworkAuthenticationError.DirectoryExists(destDir);
            return null;
        }
        catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is { } code)
        {
            NetworkAuthenticationError.RecordDenial(destDir, ex);
            Interlocked.Increment(ref _operationSequence);
            Logger.Log($"宛先への認証が拒否されたため、ファイル操作を始めませんでした: code={code}, to={destDir}", LogLevel.Warning);
            return new FileOperationResult(FileOperationOutcome.Failed, code);
        }
    }

    internal static FileOperationResult? CheckShareAuthentication(IEnumerable<string> paths)
    {
        var roots = new HashSet<string>(WindowsPathIdentity.Instance);
        foreach (var path in paths)
        {
            if (NetworkAuthenticationError.GetAccessRoot(path) is not { } root || !roots.Add(root))
            {
                continue;
            }

            try
            {
                NetworkAuthenticationError.ThrowIfAccessDenied(path, automatic: false);
            }
            catch (IOException ex) when (NetworkAuthenticationError.GetCode(ex) is { } code)
            {
                Interlocked.Increment(ref _operationSequence);
                Logger.Log($"共有への認証が拒否されたため、ファイル操作を始めませんでした: code={code}, path={path}", LogLevel.Warning);
                return new FileOperationResult(FileOperationOutcome.Failed, code, path);
            }
        }

        return null;
    }

    internal static bool IsShellItemMissing(string parsingName)
    {
        var hr = ComApartment.SHCreateItemFromParsingName(parsingName, 0, IidIShellItem, out var pointer);
        if (pointer != 0)
        {
            Marshal.Release(pointer);
        }

        return hr is unchecked((int)0x80070002) or unchecked((int)0x80070003);
    }

    public static FileOperationResult DeleteToRecycleBin(
        IReadOnlyList<string> sources,
        bool permanent = false,
        List<RecycledItem>? recycled = null,
        bool showErrorUi = false)
        => Delete(
            sources,
            showErrorUi ? GetInteractiveDeleteOperationFlags(permanent) : GetDeleteOperationFlags(permanent),
            showErrorUi ? "削除（標準UIで続行）" : "削除",
            recycled);

    internal static FileOperationResult Delete(
        IReadOnlyList<string> sources,
        uint flags,
        string operationName,
        List<RecycledItem>? recycled)
    {
        var sink = new FileOperationTrackingSink();
        var skipped = new List<string>();
        var result = Execute(
            flags,
            operationName,
            (operation, _) =>
            {
                foreach (var source in sources)
                {
                    if (ResolveOrSkip(source, ResolvePhysicalShellItem, skipped) is not { } item)
                    {
                        continue;
                    }

                    (t_shellItems ??= []).Add(item);
                    FileOperationDiagnostics.Track(source, item);
                    var hr = operation.DeleteItem(item, 0);
                    if (hr < 0)
                    {
                        return hr;
                    }
                }

                return QueueResult(skipped, sources.Count);
            },
            destination: null,
            sink,
            sources.Count,
            sources.FirstOrDefault());
        result = ReportSkipped(result, skipped, sources.Count);

        if (recycled is not null)
        {
            recycled.AddRange(sink.Recycled);
        }

        return result;
    }

    public static FileOperationResult RestoreFromRecycleBin(
        IReadOnlyList<RecycledItem> items,
        List<FileOperationTransfer>? restored = null)
    {
        var sink = new FileOperationTrackingSink();
        var skipped = new List<string>();
        var result = Execute(
            FofAllowUndo,
            "元に戻す",
            (operation, _) =>
            {
                var folders = new Dictionary<string, IShellItem?>(StringComparer.Ordinal);
                foreach (var item in items)
                {
                    if (Path.GetDirectoryName(item.OriginalPath) is not { Length: > 0 } destinationDir)
                    {
                        continue;
                    }

                    if (ResolveFolderOnce(destinationDir, folders, skipped) is not { } destination)
                    {
                        continue;
                    }

                    var hr = operation.MoveItem(
                        CreateShellItem(item.RecycledParsingName),
                        destination,
                        Path.GetFileName(item.OriginalPath),
                        0);
                    if (hr < 0)
                    {
                        return hr;
                    }
                }

                return QueueResult(skipped, items.Count);
            },
            destination: null,
            sink,
            items.Count,
            items.Count > 0 ? items[0].OriginalPath : null);
        result = ReportSkipped(result, skipped, items.Count);

        restored?.AddRange(sink.Moved);
        return result;
    }

    public static void EmptyRecycleBin(nint hwnd)
    {
        var hr = SHEmptyRecycleBinW(hwnd, 0, 0);
        Logger.Log($"ごみ箱を空にする操作が終わりました: hr=0x{hr:X8}");
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHEmptyRecycleBinW(nint hwnd, nint pszRootPath, uint flags);

    public static FileOperationResult Rename(
        string source,
        string newPath,
        List<FileOperationTransfer>? renamed = null)
    {
        if (CheckShareAuthentication([source]) is { } denied)
        {
            return denied;
        }

        var sink = new FileOperationTrackingSink();
        var result = Execute(
            FofAllowUndo,
            "名前の変更",
            (operation, _) =>
            {
                IShellItem item;
                try
                {
                    item = CreateShellItem(source);
                }
                catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(source, ex))
                {
                    throw;
                }

                return operation.RenameItem(item, Path.GetFileName(newPath), 0);
            },
            destination: null,
            sink,
            itemCount: 1,
            $"{source} -> {Path.GetFileName(newPath)}");

        renamed?.AddRange(sink.Renamed);
        return result;
    }

    internal static uint GetDeleteOperationFlags(bool permanent)
        => (permanent ? 0 : FofAllowUndo | FofxRecycleOnDelete)
            | FofxEarlyFailure | FofNoErrorUi | FofxShowElevationPrompt;

    internal static uint GetInteractiveDeleteOperationFlags(bool permanent)
        => (permanent ? 0 : FofAllowUndo | FofxRecycleOnDelete) | FofxShowElevationPrompt;

    internal static bool ShouldContinueDeleteWithShellUi(FileOperationResult result)
        => result.Outcome == FileOperationOutcome.Failed;

    public static FileOperationResult MoveToPaths(
        IReadOnlyList<FileOperationTransfer> transfers,
        List<FileOperationTransfer>? completed = null,
        List<FileOperationTransfer>? unfinished = null)
    {
        var sink = new FileOperationTrackingSink();
        var skipped = new List<string>();
        var result = Execute(
            FofAllowUndo,
            "履歴移動",
            (operation, _) =>
            {
                var folders = new Dictionary<string, IShellItem?>(StringComparer.Ordinal);
                foreach (var transfer in transfers)
                {
                    var destinationDirectory = Path.GetDirectoryName(transfer.DestinationPath);
                    if (destinationDirectory is not { Length: > 0 })
                    {
                        return unchecked((int)0x80070057);
                    }

                    ThrowIfPathWouldChange(transfer.DestinationPath);
                    var sameParent = WindowsPathIdentity.Instance.Equals(
                        Path.GetDirectoryName(transfer.SourcePath), destinationDirectory);
                    var name = Path.GetFileName(transfer.DestinationPath);
                    if (ResolveOrSkip(transfer.SourcePath, CreateShellItem, skipped) is not { } source)
                    {
                        continue;
                    }

                    sink.Track(source);
                    int hr;
                    if (sameParent)
                    {
                        hr = operation.RenameItem(source, name, 0);
                    }
                    else if (ResolveFolderOnce(destinationDirectory, folders, skipped) is { } destination)
                    {
                        hr = operation.MoveItem(source, destination, name, 0);
                    }
                    else
                    {
                        continue;
                    }

                    if (hr < 0)
                    {
                        return hr;
                    }
                }

                return QueueResult(skipped, transfers.Count);
            },
            destination: null,
            sink,
            transfers.Count,
            transfers.Count > 0 ? $"{transfers[0].SourcePath} -> {transfers[0].DestinationPath}" : null);
        result = ReportSkipped(result, skipped, transfers.Count);

        if (completed is not null)
        {
            completed.AddRange(sink.Moved.Select(MarkMerged));
            completed.AddRange(sink.Renamed.Select(MarkMerged));
        }

        unfinished?.AddRange(FindUnfinishedFolders(
            sink.Moved.Concat(sink.Renamed), sink.Targets, FileHistoryExecutor.IsConfirmedAbsent));

        return result;
    }

    internal static FileOperationTransfer MarkMerged(FileOperationTransfer transfer)
        => transfer.Target is { IsOccupied: true } target
           && WindowsPathIdentity.Instance.Equals(target.Path, transfer.DestinationPath)
            ? transfer with { Undoable = false, Target = null }
            : transfer with { Target = null };

    public static void ShowProperties(string path)
    {
        if (NetworkAuthenticationError.HasRecentAccessDenial(path) || !ShellContextMenuService.IsExactTarget(path))
        {
            ShellContextMenuService.ReportUnavailable(path);
            return;
        }

        var info = new ShellExecuteInfo
        {
            Size = (uint)Marshal.SizeOf<ShellExecuteInfo>(),
            Mask = 0x0000000C,
            Verb = Marshal.StringToHGlobalUni("properties"),
            File = Marshal.StringToHGlobalUni(path),
            Show = 1,
        };
        try
        {
            ShellExecuteExW(ref info);
        }
        finally
        {
            Marshal.FreeHGlobal(info.Verb);
            Marshal.FreeHGlobal(info.File);
        }
    }

    internal static bool IsSharingViolation(int code)
        => code is 32 or 33
            || code is CopyEngineSharingViolationSource or CopyEngineSharingViolationDestination;

    public static string DescribeError(int code)
    {
        if (IsSharingViolation(code))
        {
            return LocalizationService.Text("Text.Error.SharingViolation");
        }

        return code switch
        {
            740 or unchecked((int)0x80270002)
                => LocalizationService.Text("Text.Error.ElevationRequired"),
            1 or unchecked((int)0x80070001)
                => LocalizationService.Text("Text.Error.InvalidFunction"),
            2 or 3 => LocalizationService.Text("Text.Error.PathNotFound"),
            5 or unchecked((int)0x80270021) or unchecked((int)0x80270022)
                => LocalizationService.Text("Text.Error.AccessDenied"),
            19 => LocalizationService.Text("Text.Error.WriteProtected"),
            80 => LocalizationService.Text("Text.Error.FileExists"),
            112 => LocalizationService.Text("Text.Error.DiskFull"),
            123 => LocalizationService.Text("Text.Error.InvalidName"),
            206 => LocalizationService.Text("Text.Error.PathTooLong"),
            _ => string.Empty,
        };
    }

    private static FileOperationResult Execute(
        uint flags,
        string operationName,
        Func<IFileOperation, IShellItem?, int> queue,
        string? destination,
        IFileOperationProgressSink? sink,
        int itemCount,
        string? firstItem)
    {
        Interlocked.Increment(ref _operationSequence);
        using var running = Operations.Begin(Stopwatch.GetTimestamp());
        var timer = Stopwatch.StartNew();
        var result = new FileOperationResult(FileOperationOutcome.Failed, 0);
        Exception? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                result = ExecuteCore(
                    flags,
                    operationName,
                    queue,
                    destination,
                    sink,
                    Interlocked.CompareExchange(ref _ownerWindow, 0, 0));
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
            Name = $"Kiriha-FileOperation-{operationName}",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error is not null)
        {
            Logger.LogException($"ファイル操作を実行できませんでした: {operationName}", error);
            return new FileOperationResult(FileOperationOutcome.Failed, ToErrorCode(Marshal.GetHRForException(error)));
        }

        Logger.Log(
            $"ファイル操作が終わりました: 操作={operationName}, 結果={result.Outcome}, 件数={itemCount}, 所要={timer.ElapsedMilliseconds}ms, 先頭={firstItem}, to={destination}");
        return result;
    }

    private static FileOperationResult ExecuteCore(
        uint flags,
        string operationName,
        Func<IFileOperation, IShellItem?, int> queue,
        string? destination,
        IFileOperationProgressSink? sink,
        nint ownerWindow)
    {
        var initializeResult = ComApartment.Initialize(ComApartment.ApartmentThreaded, out var shouldUninitialize);
        if (ComApartment.IsFailure(initializeResult))
        {
            return Fail(operationName, initializeResult, destination);
        }

        IFileOperation? operation = null;
        uint? adviseCookie = null;
        try
        {
            var hr = ComApartment.CoCreateInstance(
                ClsidFileOperation,
                0,
                ClsctxInprocServer,
                IidIFileOperation,
                out var operationPointer);
            if (hr < 0 || operationPointer == 0)
            {
                return Fail(operationName, hr, destination);
            }

            operation = ComRelease.Wrap<IFileOperation>(operationPointer);

            hr = operation.SetOperationFlags(flags);
            if (hr < 0)
            {
                return Fail(operationName, hr, destination);
            }

            if (ownerWindow != 0)
            {
                hr = operation.SetOwnerWindow(ownerWindow);
                if (hr < 0)
                {
                    return Fail(operationName, hr, destination);
                }
            }

            if (sink is not null)
            {
                hr = operation.Advise(sink, out var sinkCookie);
                if (hr < 0)
                {
                    return Fail(operationName, hr, destination);
                }

                adviseCookie = sinkCookie;
            }

            var destinationItem = destination is null ? null : CreateShellItem(destination);

            hr = queue(operation, destinationItem);
            if (hr < 0)
            {
                return Fail(operationName, hr, destination);
            }

            var performTimer = Stopwatch.StartNew();
            hr = operation.PerformOperations();
            performTimer.Stop();
            var getAbortedResult = operation.GetAnyOperationsAborted(out var aborted);
            var completion = ClassifyCompletion(
                hr,
                getAbortedResult,
                aborted,
                (sink as FileOperationTrackingSink)?.FirstFailureHResult);
            if (completion.Outcome == FileOperationOutcome.Failed)
            {
                var trackingSink = sink as FileOperationTrackingSink;
                var summary = trackingSink?.Snapshot();
                completion = completion with
                {
                    FailedPath = trackingSink?.FirstFailurePath,
                    ShellShowedErrorUi = ShellShowedErrorUiFor(flags, summary?.Failures.Count ?? 0),
                    ItemFailurePaths = summary?.Failures.Select(failure => failure.Path ?? string.Empty).ToList(),
                };
                Logger.Log(
                    $"IFileOperation 失敗: 操作={operationName}, code={completion.NativeErrorCode}（{DescribeError(completion.NativeErrorCode)}）, perform=0x{hr:X8}, aborted={aborted}, from={trackingSink?.FirstFailurePath}, to={destination}",
                    LogLevel.Warning);
                if (summary is not null && FileOperationDiagnostics.HasTracked)
                {
                    LogDiagnostics(flags, ownerWindow, performTimer.ElapsedMilliseconds, summary);
                }
            }

            return completion;
        }
        finally
        {
            if (adviseCookie is { } cookie && operation is not null)
            {
                operation.Unadvise(cookie);
            }

            ReleaseShellItems();
            FileOperationDiagnostics.ClearTracked();
            ComRelease.Release(operation);
            if (shouldUninitialize)
            {
                ComApartment.CoUninitialize();
            }
        }
    }

    private static void LogDiagnostics(uint flags, nint ownerWindow, long performMilliseconds, FileOperationSinkSummary summary)
    {
        try
        {
            var diagnostics = FileOperationDiagnostics.Collect(flags, ownerWindow != 0, performMilliseconds, summary);
            Logger.Log(FileOperationDiagnostics.Format(diagnostics), LogLevel.Warning);
        }
        catch (Exception ex)
        {
            Logger.LogException("IFileOperation 診断を収集できませんでした", ex);
        }
    }

    internal static bool ShellShowedErrorUiFor(uint flags, int itemFailureCount)
        => (flags & FofNoErrorUi) == 0 && itemFailureCount > 0;

    internal static string FormatHResult(int code)
        => code < 0 ? $"0x{code:X8}" : code.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static FileOperationResult Fail(string operationName, int hr, string? destination)
    {
        var code = ToErrorCode(hr);
        Logger.Log(
            $"IFileOperation 失敗: 操作={operationName}, hr=0x{hr:X8}, code={code}（{DescribeError(code)}）, to={destination}",
            LogLevel.Warning);
        return new FileOperationResult(FileOperationOutcome.Failed, code);
    }

    internal static FileOperationResult ClassifyCompletion(
        int performOperationsResult,
        int getAnyOperationsAbortedResult,
        bool aborted,
        int? itemFailureHResult)
    {
        if (itemFailureHResult is { } itemFailure)
        {
            return itemFailure is CoprocErrorCancelled or Win32ErrorCancelled
                ? new FileOperationResult(FileOperationOutcome.Cancelled, 0)
                : new FileOperationResult(FileOperationOutcome.Failed, ToErrorCode(itemFailure));
        }

        if (performOperationsResult is CoprocErrorCancelled or Win32ErrorCancelled)
        {
            return new FileOperationResult(FileOperationOutcome.Cancelled, 0);
        }

        if (performOperationsResult < 0)
        {
            return new FileOperationResult(FileOperationOutcome.Failed, ToErrorCode(performOperationsResult));
        }

        if (getAnyOperationsAbortedResult < 0)
        {
            return new FileOperationResult(FileOperationOutcome.Failed, ToErrorCode(getAnyOperationsAbortedResult));
        }

        return aborted
            ? new FileOperationResult(FileOperationOutcome.Cancelled, 0)
            : new FileOperationResult(FileOperationOutcome.Success, 0);
    }

    internal static int ToErrorCode(int hr)
        => (hr & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) ? hr & 0xFFFF : hr;

    [ThreadStatic]
    private static List<IShellItem>? t_shellItems;

    internal static bool IsExactPath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            return true;
        }

        var written = AsWritten(path);
        if (IsTrimmable(written[(written.LastIndexOf('\\') + 1)..]))
        {
            return false;
        }

        if (HasTrimmableFolder(written))
        {
            return true;
        }

        return written.Contains('~')
               || string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), written, StringComparison.OrdinalIgnoreCase);
    }

    private static string AsWritten(string path)
        => Path.TrimEndingDirectorySeparator(path.Replace('/', '\\'));

    private static bool IsTrimmable(string name)
        => name.EndsWith('.') || name.EndsWith(' ');

    internal static bool HasTrimmableFolder(string path)
        => Path.IsPathFullyQualified(path)
           && AsWritten(path).Split('\\')[..^1].Any(name => name is not ("." or "..") && IsTrimmable(name));

    private static void ThrowPathWouldChange(string path)
        => throw new IOException($"名前が別の項目として解釈されるため操作しません: {path}", InvalidNameHResult);

    private const int InvalidNameHResult = unchecked((int)0x8007007B);
    private const int FileNotFoundHResult = unchecked((int)0x80070002);
    private const int PathNotFoundHResult = unchecked((int)0x80070003);

    internal static IShellItem? ResolveOrSkip(string path, Func<string, IShellItem> resolve, List<string> skipped)
    {
        try
        {
            return resolve(path);
        }
        catch (Exception ex) when (NetworkAuthenticationError.RecordAccessDenial(path, ex))
        {
            throw;
        }
        catch (Exception ex) when (ex.HResult == InvalidNameHResult || HasTrimmableFolder(path))
        {
            Logger.Log(ex.Message, LogLevel.Warning);
            skipped.Add(path);
            return null;
        }
    }

    private static IShellItem? ResolveFolderOnce(
        string folder, Dictionary<string, IShellItem?> resolved, List<string> skipped)
    {
        if (!resolved.TryGetValue(folder, out var item))
        {
            item = ResolveOrSkip(folder, CreateShellItem, skipped);
            resolved.Add(folder, item);
        }
        else if (item is null)
        {
            skipped.Add(folder);
        }

        return item;
    }

    private static int QueueResult(List<string> skipped, int total)
        => skipped.Count > 0 && skipped.Count == total ? InvalidNameHResult : 0;

    internal static FileOperationResult ReportSkipped(
        FileOperationResult result, IReadOnlyList<string> skipped, int total, IReadOnlyList<string>? missing = null)
    {
        IReadOnlyList<string> dropped = missing is { Count: > 0 } ? [.. skipped, .. missing] : skipped;
        return dropped.Count == 0
               || result.IsCancelled
               || (!result.IsSuccess && !result.ShellShowedErrorUi && dropped.Count < total)
            ? result
            : new FileOperationResult(
                FileOperationOutcome.Failed,
                ToErrorCode(skipped.Count > 0 ? InvalidNameHResult : FileNotFoundHResult),
                dropped[0],
                ItemFailurePaths: dropped);
    }

    private static void ThrowIfPathWouldChange(string path)
    {
        if (!IsExactPath(path))
        {
            ThrowPathWouldChange(path);
        }
    }

    private static IShellItem CreateShellItem(string path)
    {
        ThrowIfPathWouldChange(path);
        var hr = ComApartment.SHCreateItemFromParsingName(path, 0, IidIShellItem, out var pointer);
        var item = WrapShellItem(hr, pointer);
        (t_shellItems ??= []).Add(item);
        if (HasTrimmableFolder(path) && !ShellItemMatchesPath(item, AsWritten(path)))
        {
            ThrowPathWouldChange(path);
        }

        return item;
    }

    private static IShellItem WrapShellItem(int hr, nint pointer)
    {
        if (hr < 0 || pointer == 0)
        {
            if (pointer != 0)
            {
                Marshal.Release(pointer);
            }

            Marshal.ThrowExceptionForHR(hr < 0 ? hr : unchecked((int)0x80004005));
        }

        return ComRelease.Wrap<IShellItem>(pointer);
    }

    internal static unsafe IShellItem ResolvePhysicalShellItem(string path)
    {
        ThrowIfPathWouldChange(path);
        var fullPath = HasTrimmableFolder(path) ? AsWritten(path) : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var children = new Stack<(string Name, string Path)>();
        var candidate = fullPath;
        IShellItem? current = null;
        try
        {
            while (true)
            {
                var hr = ComApartment.SHCreateItemFromParsingName(candidate, 0, IidIShellItem, out var pointer);
                if (hr >= 0 && pointer != 0)
                {
                    current = WrapShellItem(hr, pointer);
                    if (ShellItemMatchesPath(current, candidate))
                    {
                        break;
                    }

                    ComRelease.Release(current);
                    current = null;
                }
                else if (pointer != 0)
                {
                    Marshal.Release(pointer);
                }

                if (hr < 0
                    && Marshal.GetExceptionForHR(hr) is { } failure
                    && NetworkAuthenticationError.GetCode(failure) is not null)
                {
                    throw failure;
                }

                var parent = Path.GetDirectoryName(candidate);
                if (string.IsNullOrEmpty(parent) || WindowsPathIdentity.Instance.Equals(parent, candidate))
                {
                    throw new IOException($"削除対象の実パスを解決できません: {fullPath}");
                }

                children.Push((Path.GetFileName(candidate), candidate));
                candidate = parent;
            }

            while (children.TryPop(out var child))
            {
                var parentPointer = ComInterfaceMarshaller<IShellItem>.ConvertToUnmanaged(current!);
                IShellItem next;
                try
                {
                    var hr = SHCreateItemFromRelativeName((nint)parentPointer, child.Name, 0, IidIShellItem, out var pointer);
                    next = WrapShellItem(hr, pointer);
                }
                finally
                {
                    ComInterfaceMarshaller<IShellItem>.Free(parentPointer);
                }

                ComRelease.Release(current);
                current = next;
                if (!ShellItemMatchesPath(current, child.Path))
                {
                    throw new IOException($"削除対象の実パスを解決できません: {fullPath}");
                }
            }

            var result = current;
            current = null;
            return result!;
        }
        finally
        {
            ComRelease.Release(current);
        }
    }

    private static bool ShellItemMatchesPath(IShellItem item, string expected)
    {
        const int sigdnFileSystemPath = unchecked((int)0x80058000);
        var hr = item.GetDisplayName(sigdnFileSystemPath, out var name);
        try
        {
            if (hr < 0 || name == 0)
            {
                return false;
            }

            var actual = Marshal.PtrToStringUni(name);
            return actual is not null && WindowsPathIdentity.Instance.Equals(
                HasTrimmableFolder(expected) ? actual : Path.GetFullPath(actual), expected);
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    private static void ReleaseShellItems()
    {
        if (t_shellItems is not { } items)
        {
            return;
        }

        foreach (var item in items)
        {
            ComRelease.Release(item);
        }

        items.Clear();
    }

    private const uint ClsctxInprocServer = 0x1;

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromRelativeName(
        nint parent,
        string name,
        nint bindContext,
        in Guid interfaceId,
        out nint shellItem);

    [StructLayout(LayoutKind.Sequential)]
    private struct ShellExecuteInfo
    {
        public uint Size;
        public uint Mask;
        public nint Hwnd;
        public nint Verb;
        public nint File;
        public nint Parameters;
        public nint Directory;
        public int Show;
        public nint InstApp;
        public nint IdList;
        public nint Class;
        public nint KeyClass;
        public uint HotKey;
        public nint IconOrMonitor;
        public nint Process;
    }

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShellExecuteExW(ref ShellExecuteInfo info);
}

internal sealed class RunningOperations
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Token, long> _started = new();

    public bool HasPending => !_started.IsEmpty;

    public bool HasOlderThan(TimeSpan age, long now)
        => _started.Values.Any(started => Stopwatch.GetElapsedTime(started, now) >= age);

    public IDisposable Begin(long timestamp)
    {
        var token = new Token(this);
        _started[token] = timestamp;
        return token;
    }

    private sealed class Token(RunningOperations owner) : IDisposable
    {
        public void Dispose() => owner._started.TryRemove(this, out _);
    }
}

[GeneratedComInterface]
[Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
internal partial interface IFileOperation
{
    [PreserveSig]
    int Advise(IFileOperationProgressSink sink, out uint cookie);

    [PreserveSig]
    int Unadvise(uint cookie);

    [PreserveSig]
    int SetOperationFlags(uint flags);

    [PreserveSig]
    int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);

    [PreserveSig]
    int SetProgressDialog(nint popupDialog);

    [PreserveSig]
    int SetProperties(nint propertiesArray);

    [PreserveSig]
    int SetOwnerWindow(nint owner);

    [PreserveSig]
    int ApplyPropertiesToItem(IShellItem item);

    [PreserveSig]
    int ApplyPropertiesToItems(nint items);

    [PreserveSig]
    int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName, nint sink);

    [PreserveSig]
    int RenameItems(nint items, [MarshalAs(UnmanagedType.LPWStr)] string newName);

    [PreserveSig]
    int MoveItem(IShellItem item, IShellItem destinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, nint sink);

    [PreserveSig]
    int MoveItems(nint items, IShellItem destinationFolder);

    [PreserveSig]
    int CopyItem(IShellItem item, IShellItem destinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? copyName, nint sink);

    [PreserveSig]
    int CopyItems(nint items, IShellItem destinationFolder);

    [PreserveSig]
    int DeleteItem(IShellItem item, nint sink);

    [PreserveSig]
    int DeleteItems(nint items);

    [PreserveSig]
    int NewItem(
        IShellItem destinationFolder,
        uint fileAttributes,
        [MarshalAs(UnmanagedType.LPWStr)] string name,
        [MarshalAs(UnmanagedType.LPWStr)] string? templateName,
        nint sink);

    [PreserveSig]
    int PerformOperations();

    [PreserveSig]
    int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
}
