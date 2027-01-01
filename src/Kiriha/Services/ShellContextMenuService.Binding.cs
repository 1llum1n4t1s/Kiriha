using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Kiriha.Services;

internal static partial class ShellContextMenuService
{
    internal static unsafe bool TryBindContextMenu(
        nint hwnd,
        IReadOnlyList<nint> pidls,
        bool isBackground,
        [NotNullWhen(true)] out IShellFolder? boundFolder,
        [NotNullWhen(true)] out IContextMenu? boundMenu,
        out nint[] children)
    {
        boundFolder = null;
        boundMenu = null;
        IShellFolder? folder = null;
        IContextMenu? menu = null;
        children = [];
        if (pidls.Count == 0 || (isBackground && pidls.Count != 1))
        {
            return false;
        }

        var success = false;
        try
        {
            if (SHBindToParent(pidls[0], IidIShellFolder, out var folderPtr, out var firstChild) < 0
                || folderPtr == 0)
            {
                return false;
            }

            folder = ComRelease.Wrap<IShellFolder>(folderPtr);
            nint contextPtr;
            if (isBackground)
            {
                if (folder.BindToObject(firstChild, 0, IidIShellFolder, out var backgroundPtr) < 0
                    || backgroundPtr == 0)
                {
                    return false;
                }

                var background = ComRelease.Wrap<IShellFolder>(backgroundPtr);
                ComRelease.Release(folder);
                folder = background;
                if (folder.CreateViewObject(hwnd, IidIContextMenu, out contextPtr) < 0 || contextPtr == 0)
                {
                    return false;
                }
            }
            else
            {
                if (!TryGetChildPidls(pidls, firstChild, out children))
                {
                    return false;
                }

                fixed (nint* pChildren = children)
                {
                    if (folder.GetUIObjectOf(hwnd, (uint)children.Length, (nint)pChildren,
                            IidIContextMenu, 0, out contextPtr) < 0 || contextPtr == 0)
                    {
                        return false;
                    }
                }
            }

            menu = ComRelease.Wrap<IContextMenu>(contextPtr);
            boundFolder = folder;
            boundMenu = menu;
            success = true;
            return true;
        }
        finally
        {
            if (!success)
            {
                ComRelease.Release(menu);
                ComRelease.Release(folder);
            }
        }
    }

    private static bool TryGetChildPidls(IReadOnlyList<nint> pidls, nint firstChild, out nint[] children)
    {
        children = new nint[pidls.Count];
        children[0] = firstChild;
        for (var i = 1; i < pidls.Count; i++)
        {
            if (SHBindToParent(pidls[i], IidIShellFolder, out var parentPtr, out var child) < 0
                || parentPtr == 0)
            {
                return false;
            }

            Marshal.Release(parentPtr);
            children[i] = child;
        }

        return true;
    }
}
