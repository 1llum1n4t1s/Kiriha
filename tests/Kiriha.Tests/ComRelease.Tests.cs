using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// ComRelease.Wrap / WrapBorrowed / Release が COM の参照数を実際に元へ戻すことを確かめる。
/// CreateObjectFlags.None の RCW では FinalRelease が何もせず参照が GC まで残る、という欠陥の回帰防止。
/// 対象は一時フォルダーの Shell 項目だけで、実ユーザーデータには触れない。
/// </summary>
public sealed partial class ComReleaseTests
{
    private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    [Fact]
    public void Wrapは生ポインターの所有権を取りReleaseで参照数を元に戻す()
        => RunOnSta("com-wrap", pointer =>
        {
            var baseline = ReadRefCount(pointer);

            // Wrap は渡されたポインターの参照を 1 つ消費するので、その分を先に足しておく。
            Marshal.AddRef(pointer);
            var item = ComRelease.Wrap<IShellItem>(pointer);
            try
            {
                Assert.True(item.GetDisplayName(unchecked((int)0x80058000), out var name) >= 0);
                Marshal.FreeCoTaskMem(name);
            }
            finally
            {
                ComRelease.Release(item);
            }

            Assert.Equal(baseline, ReadRefCount(pointer));
        });

    [Fact]
    public void WrapBorrowedは生ポインターの参照を奪わずReleaseで自分の分だけ落とす()
        => RunOnSta("com-borrowed", pointer =>
        {
            var baseline = ReadRefCount(pointer);
            var item = ComRelease.WrapBorrowed<IShellItem>(pointer);
            try
            {
                // RCW は自分の参照を持つ。借用元の参照は減らしていない。
                Assert.True(ReadRefCount(pointer) > baseline);
            }
            finally
            {
                ComRelease.Release(item);
            }

            Assert.Equal(baseline, ReadRefCount(pointer));
        });

    [Fact]
    public void Wrapは型が合わなければRCWを解放してから例外を投げる()
        => RunOnSta("com-cast", pointer =>
        {
            var baseline = ReadRefCount(pointer);
            Marshal.AddRef(pointer);
            Assert.Throws<InvalidCastException>(() => ComRelease.Wrap<IFileOperation>(pointer));
            Assert.Equal(baseline, ReadRefCount(pointer));
        });

    [Fact]
    public void 進捗シンクは借用したShell項目の参照数を変えずに記録する()
        => RunOnSta("com-sink", pointer =>
        {
            var baseline = ReadRefCount(pointer);
            var sink = new FileOperationTrackingSink();
            sink.PostDeleteItem(flags: 0, item: pointer, deleteResult: unchecked((int)0x80270028), newlyCreated: 0);

            Assert.Equal(baseline, ReadRefCount(pointer));
            Assert.Equal(unchecked((int)0x80270028), sink.FirstFailureHResult);
            Assert.NotNull(sink.FirstFailurePath);
        });

    /// <summary>参照数を読む。AddRef の戻り値は増やした後の値なので 1 引き、すぐ Release して戻す。</summary>
    private static uint ReadRefCount(nint pointer)
    {
        var count = Marshal.AddRef(pointer);
        Marshal.Release(pointer);
        return (uint)(count - 1);
    }

    /// <summary>
    /// 専用 STA スレッドで一時ファイルの IShellItem を取り、テスト本体へ渡す。
    /// SHCreateItemFromParsingName が返した参照はここで最後に解放する。
    /// </summary>
    private static void RunOnSta(string name, Action<nint> body)
    {
        using var temp = new TempDirectory(name);
        var file = temp.CreateFile("item.txt");
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var hr = CoInitializeEx(0, 2);
            nint pointer = 0;
            try
            {
                Marshal.ThrowExceptionForHR(hr);
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(file, 0, IidIShellItem, out pointer));
                Assert.NotEqual(nint.Zero, pointer);
                body(pointer);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                if (pointer != 0)
                {
                    Marshal.Release(pointer);
                }

                if (hr >= 0)
                {
                    CoUninitialize();
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(
        string path, nint bindContext, in Guid interfaceId, out nint item);
}
