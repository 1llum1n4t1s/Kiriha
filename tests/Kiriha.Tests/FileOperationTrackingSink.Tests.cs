using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// <see cref="FileOperationTrackingSink"/> の項目別の失敗記録。IFileOperation が渡す借用の IShellItem は、
/// 一時ファイルから作った実際の Shell 項目のポインターで代用する（項目名を取れない通知は 0 を渡す）。
/// </summary>
public sealed partial class FileOperationTrackingSinkTests
{
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int RequiresElevation = unchecked((int)0x80270002);
    private const int FolderRecycled = 0x00270008;

    [Fact]
    public void AFailureOfANamedItemRemembersItsPathAndHResult()
    {
        using var temp = new TempDirectory("sink-named");
        using var item = ShellItemPointer.Create(temp.CreateFile("a.txt"));
        var sink = new FileOperationTrackingSink();

        sink.PostDeleteItem(0, item.Pointer, AccessDenied, 0);

        Assert.Equal(item.Path, sink.FirstFailurePath);
        Assert.Equal(AccessDenied, sink.FirstFailureHResult);
        Assert.Equal([new FileOperationItemFailure(item.Path, AccessDenied)], sink.Snapshot().Failures);
    }

    [Fact]
    public void AFailureWithoutAnItemNameIsRecordedWithoutAPath()
    {
        var sink = new FileOperationTrackingSink();

        sink.PostDeleteItem(0, 0, AccessDenied, 0);

        Assert.Null(sink.FirstFailurePath);
        Assert.Equal(AccessDenied, sink.FirstFailureHResult);
        Assert.Equal([new FileOperationItemFailure(null, AccessDenied)], sink.Snapshot().Failures);
    }

    [Fact]
    public void ASecondUnnamedFailureDoesNotOverwriteTheFirst()
    {
        var sink = new FileOperationTrackingSink();

        sink.PostDeleteItem(0, 0, AccessDenied, 0);
        sink.PostDeleteItem(0, 0, SharingViolation, 0);

        Assert.Equal([new FileOperationItemFailure(null, AccessDenied)], sink.Snapshot().Failures);
    }

    [Fact]
    public void ALaterFailureOfTheSameItemReplacesTheEarlierHResult()
    {
        using var temp = new TempDirectory("sink-replaced");
        using var item = ShellItemPointer.Create(temp.CreateFile("a.txt"));
        var sink = new FileOperationTrackingSink();

        sink.PostDeleteItem(0, item.Pointer, RequiresElevation, 0);
        sink.PostDeleteItem(0, item.Pointer, SharingViolation, 0);

        Assert.Equal([new FileOperationItemFailure(item.Path, SharingViolation)], sink.Snapshot().Failures);
    }

    [Fact]
    public void ASuccessOfTheSameItemClearsItsEarlierFailure()
    {
        // 昇格前の REQUIRES_ELEVATION に続いて、同じ項目の成功が通知される。
        using var temp = new TempDirectory("sink-cleared");
        using var item = ShellItemPointer.Create(temp.CreateFile("a.txt"));
        var sink = new FileOperationTrackingSink();
        sink.PostDeleteItem(0, item.Pointer, RequiresElevation, 0);

        sink.PostDeleteItem(0, item.Pointer, 0, 0);

        Assert.Null(sink.FirstFailureHResult);
        Assert.Empty(sink.Snapshot().Failures);
    }

    [Fact]
    public void ANonZeroSuccessWithoutANewItemDoesNotClearTheFailure()
    {
        using var temp = new TempDirectory("sink-pending");
        using var item = ShellItemPointer.Create(temp.CreateFile("a.txt"));
        var sink = new FileOperationTrackingSink();
        sink.PostDeleteItem(0, item.Pointer, RequiresElevation, 0);

        sink.PostDeleteItem(0, item.Pointer, FolderRecycled, 0);

        Assert.Equal([new FileOperationItemFailure(item.Path, RequiresElevation)], sink.Snapshot().Failures);
    }

    [Fact]
    public void ANonZeroSuccessWithANewItemClearsTheFailureAndRemembersTheRecycledItem()
    {
        using var temp = new TempDirectory("sink-recycled");
        using var item = ShellItemPointer.Create(temp.CreateFile("a.txt"));
        using var recycled = ShellItemPointer.Create(temp.CreateFile("recycled.txt"));
        var sink = new FileOperationTrackingSink();
        sink.PostDeleteItem(0, item.Pointer, RequiresElevation, 0);

        sink.PostDeleteItem(0, item.Pointer, FolderRecycled, recycled.Pointer);

        Assert.Empty(sink.Snapshot().Failures);
        Assert.Equal([new RecycledItem(item.Path, recycled.Path)], sink.Recycled);
    }

    [Fact]
    public void AFailureOfAnotherItemKeepsTheFirstFailedPathFirst()
    {
        using var temp = new TempDirectory("sink-order");
        using var first = ShellItemPointer.Create(temp.CreateFile("first.txt"));
        using var second = ShellItemPointer.Create(temp.CreateFile("second.txt"));
        var sink = new FileOperationTrackingSink();

        sink.PostDeleteItem(0, first.Pointer, AccessDenied, 0);
        sink.PostDeleteItem(0, second.Pointer, SharingViolation, 0);

        Assert.Equal(first.Path, sink.FirstFailurePath);
        Assert.Equal(AccessDenied, sink.FirstFailureHResult);
    }

    [Fact]
    public void AFailedFinishIsReportedWhenNoItemFailed()
    {
        var sink = new FileOperationTrackingSink();

        sink.FinishOperations(AccessDenied);

        Assert.Equal(AccessDenied, sink.FirstFailureHResult);
        Assert.Equal(AccessDenied, sink.Snapshot().FinishHResult);
    }

    [Fact]
    public void ASuccessfulFinishLeavesNoFailure()
    {
        var sink = new FileOperationTrackingSink();
        sink.FinishOperations(AccessDenied);

        sink.FinishOperations(0);

        Assert.Null(sink.FirstFailureHResult);
    }

    [Fact]
    public void AnItemFailureIsReportedBeforeAFailedFinish()
    {
        var sink = new FileOperationTrackingSink();
        sink.FinishOperations(SharingViolation);

        sink.PostDeleteItem(0, 0, AccessDenied, 0);

        Assert.Equal(AccessDenied, sink.FirstFailureHResult);
    }

    [Fact]
    public void ARenameRecordsTheOldAndNewPaths()
    {
        using var temp = new TempDirectory("sink-rename");
        using var item = ShellItemPointer.Create(temp.CreateFile("before.txt"));
        using var created = ShellItemPointer.Create(temp.CreateFile("after.txt"));
        var sink = new FileOperationTrackingSink();

        sink.PostRenameItem(0, item.Pointer, "after.txt", 0, created.Pointer);

        Assert.Equal([new FileOperationTransfer(item.Path, created.Path)], sink.Renamed);
    }

    [Fact]
    public void AFailedTransferIsNotRecordedInTheHistory()
    {
        using var temp = new TempDirectory("sink-failed-move");
        using var item = ShellItemPointer.Create(temp.CreateFile("a.txt"));
        var sink = new FileOperationTrackingSink();

        sink.PostMoveItem(0, item.Pointer, 0, null, AccessDenied, 0);

        Assert.Empty(sink.Moved);
        Assert.Equal([new FileOperationItemFailure(item.Path, AccessDenied)], sink.Snapshot().Failures);
    }

    /// <summary>実ファイルから作った Shell 項目のポインター。COM をこのスレッドで初期化し、Dispose で戻す。</summary>
    private sealed class ShellItemPointer : IDisposable
    {
        private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
        private readonly bool _uninitialize;

        private ShellItemPointer(string path, nint pointer, bool uninitialize)
        {
            Path = path;
            Pointer = pointer;
            _uninitialize = uninitialize;
        }

        public string Path { get; }

        public nint Pointer { get; }

        public static ShellItemPointer Create(string path)
        {
            var init = CoInitializeEx(0, 0);
            Assert.True(init >= 0 || init == unchecked((int)0x80010106));
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, 0, IidIShellItem, out var pointer));
            return new ShellItemPointer(path, pointer, init >= 0);
        }

        public void Dispose()
        {
            Marshal.Release(Pointer);
            if (_uninitialize)
            {
                CoUninitialize();
            }
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(string path, nint bindContext, in Guid interfaceId, out nint shellItem);
}
