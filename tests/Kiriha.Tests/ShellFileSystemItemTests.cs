using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices.Marshalling;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed partial class ShellFileSystemItemTests
{
    [Fact]
    public void 解決した実フォルダーをShell操作で削除し隣接ファイルを残す()
    {
        using var temp = new TempDirectory("shell-delete");
        var target = temp.CreateSubDirectory("OneDrive");
        File.WriteAllText(Path.Combine(target, "child.txt"), "test");
        var sibling = temp.CreateFile("sibling.txt");
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var hr = CoInitializeEx(0, 2);
            IFileOperation? operation = null;
            IShellItem? item = null;
            try
            {
                Marshal.ThrowExceptionForHR(hr);
                var clsid = new Guid("3ad05575-8857-4850-9277-11b85bdb8e09");
                var iid = new Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8");
                var createResult = CoCreateInstance(clsid, 0, 1, iid, out var pointer);
                try
                {
                    Marshal.ThrowExceptionForHR(createResult);
                    Assert.NotEqual(nint.Zero, pointer);
                    operation = (IFileOperation)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(
                        pointer, CreateObjectFlags.UniqueInstance);
                }
                finally
                {
                    if (pointer != 0)
                    {
                        Marshal.Release(pointer);
                    }
                }

                // テスト専用データのため、確認と進捗 UI を表示しない。
                const uint noConfirmation = 0x10;
                const uint silent = 0x04;
                Marshal.ThrowExceptionForHR(operation.SetOperationFlags(
                    FileOperationService.GetDeleteOperationFlags(permanent: true) | noConfirmation | silent));
                item = FileOperationService.ResolvePhysicalShellItem(target);
                Marshal.ThrowExceptionForHR(operation.DeleteItem(item, 0));
                Marshal.ThrowExceptionForHR(operation.PerformOperations());
                Marshal.ThrowExceptionForHR(operation.GetAnyOperationsAborted(out var aborted));
                Assert.False(aborted);
                Assert.False(Directory.Exists(target));
                Assert.True(File.Exists(sibling));
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                ComRelease.Release(item);
                ComRelease.Release(operation);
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

    [Fact]
    public void 実パスに一致するShell項目を返し存在しない対象を拒否する()
    {
        using var temp = new TempDirectory("shell-physical");
        var folder = temp.CreateSubDirectory("通常のフォルダー");
        var file = temp.CreateFile("日本語のファイル.txt");
        var hr = CoInitializeEx(0, 0);
        Assert.True(hr >= 0 || hr == unchecked((int)0x80010106));
        try
        {
            AssertMatches(temp.Root);
            AssertMatches(folder + Path.DirectorySeparatorChar);
            AssertMatches(file);
            Assert.ThrowsAny<IOException>(() => FileOperationService.ResolvePhysicalShellItem(temp.Combine("存在しない")));
        }
        finally
        {
            if (hr >= 0)
            {
                CoUninitialize();
            }
        }
    }

    private static void AssertMatches(string path)
    {
        var item = FileOperationService.ResolvePhysicalShellItem(path);
        try
        {
            var hr = item.GetDisplayName(unchecked((int)0x80058000), out var name);
            try
            {
                Assert.True(hr >= 0);
                Assert.NotEqual(nint.Zero, name);
                Assert.True(WindowsPathIdentity.Instance.Equals(Path.GetFullPath(path), Marshal.PtrToStringUni(name)));
            }
            finally
            {
                Marshal.FreeCoTaskMem(name);
            }
        }
        finally
        {
            ComRelease.Release(item);
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid classId, nint outer, uint context, in Guid interfaceId, out nint instance);
}
