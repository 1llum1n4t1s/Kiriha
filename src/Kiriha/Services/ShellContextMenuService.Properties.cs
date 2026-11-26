using System.Runtime.InteropServices;

namespace Kiriha.Services;

internal static partial class ShellContextMenuService
{
    private static readonly Guid FolderIdDesktop = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");

    /// <summary>複数項目をまとめた 1 枚のプロパティ画面を出すための経路。</summary>
    internal enum PropertiesRoute
    {
        /// <summary>ドライブだけの選択。「PC」の子として properties verb を実行する。</summary>
        DriveRoots,

        /// <summary>同じ親フォルダーの項目。親の IShellFolder から IDataObject を作る。</summary>
        SameParent,

        /// <summary>親が異なる項目・UNC ルート・仮想項目・混在。デスクトップ基準の IDataObject を作る。</summary>
        DesktopDataObject,
    }

    /// <summary>2 件以上のパスをどの経路で表示するかを、ファイルシステムへ問い合わせずに決める。</summary>
    internal static PropertiesRoute ChoosePropertiesRoute(IReadOnlyList<string> paths)
    {
        if (paths.All(IsDriveLetterRoot))
        {
            return PropertiesRoute.DriveRoots;
        }

        // 仮想項目（::{GUID} 等）は絶対パスでなく、親を文字列から判定できないので除く。
        return paths.All(Path.IsPathFullyQualified) && WindowsPathIdentity.HaveSameParentDirectory(paths)
            ? PropertiesRoute.SameParent
            : PropertiesRoute.DesktopDataObject;
    }

    private static bool IsDriveLetterRoot(string path)
        => WindowsPathIdentity.IsRoot(path) && path[1] == ':';

    /// <summary>
    /// 選択全体のプロパティ画面を表示する。複数件はエクスプローラーと同じく 1 枚にまとめ、
    /// まとめて表示できない場合は先頭 1 件の画面を出す。UI の STA スレッドから呼ぶ。
    /// 対象が無ければ false。
    /// </summary>
    internal static bool ShowProperties(nint hwnd, IReadOnlyList<string> paths)
    {
        var targets = paths.Where(path => path != FileSystemService.ComputerPath).ToList();
        if (targets.Count == 0)
        {
            return false;
        }

        if (targets.Count > 1)
        {
            if (TryShowCombinedProperties(hwnd == 0 ? GetActiveWindow() : hwnd, targets))
            {
                return true;
            }

            Logger.Log(
                $"複数選択のプロパティをまとめて表示できないため先頭の 1 件を表示します: {targets.Count} 件, path={targets[0]}",
                LogLevel.Warning);
        }

        FileOperationService.ShowProperties(targets[0]);
        return true;
    }

    private static bool TryShowCombinedProperties(nint hwnd, IReadOnlyList<string> paths)
    {
        var parsed = new List<string>(paths.Count);
        var pidls = new List<nint>(paths.Count);
        try
        {
            foreach (var path in paths)
            {
                var result = SHParseDisplayName(path, 0, out var pidl, 0, out _);
                if (result >= 0 && pidl != 0)
                {
                    parsed.Add(path);
                    pidls.Add(pidl);
                }
                else
                {
                    Logger.Log(
                        $"プロパティの対象から除外: SHParseDisplayName, HRESULT=0x{result:X8}, path={path}",
                        LogLevel.Warning);
                }
            }

            if (pidls.Count == 0)
            {
                return false;
            }

            if (pidls.Count == 1)
            {
                FileOperationService.ShowProperties(parsed[0]);
                return true;
            }

            return ChoosePropertiesRoute(parsed) switch
            {
                PropertiesRoute.DriveRoots => InvokeVerbForPidls(hwnd, pidls, "properties", parsed[0]),
                PropertiesRoute.SameParent => TryShowSiblingProperties(hwnd, pidls),
                _ => TryShowDesktopProperties(pidls),
            };
        }
        catch (Exception ex)
        {
            Logger.LogException("複数選択のプロパティ表示に失敗しました", ex);
            return false;
        }
        finally
        {
            foreach (var pidl in pidls)
            {
                Marshal.FreeCoTaskMem(pidl);
            }
        }
    }

    private static unsafe bool TryShowSiblingProperties(nint hwnd, IReadOnlyList<nint> pidls)
    {
        var result = SHBindToParent(pidls[0], IidIShellFolder, out var folderPtr, out var firstChild);
        if (result < 0 || folderPtr == 0)
        {
            return LogPropertiesFailure("SHBindToParent", result);
        }

        var folder = ComRelease.Wrap<IShellFolder>(folderPtr);
        try
        {
            if (!TryGetChildPidls(pidls, firstChild, out var children))
            {
                return LogPropertiesFailure("SHBindToParent（2 件目以降）", 0);
            }

            fixed (nint* pChildren = children)
            {
                result = folder.GetUIObjectOf(
                    hwnd, (uint)children.Length, (nint)pChildren, IidIDataObject, 0, out var dataObject);
                return result >= 0 && dataObject != 0
                    ? ShowDataObjectProperties(dataObject)
                    : LogPropertiesFailure("GetUIObjectOf(IDataObject)", result);
            }
        }
        finally
        {
            ComRelease.Release(folder);
        }
    }

    private static unsafe bool TryShowDesktopProperties(IReadOnlyList<nint> pidls)
    {
        var result = SHGetKnownFolderIDList(FolderIdDesktop, 0, 0, out var desktop);
        try
        {
            if (result < 0 || desktop == 0)
            {
                return LogPropertiesFailure("SHGetKnownFolderIDList", result);
            }

            // デスクトップは名前空間の起点なので、絶対 PIDL をそのまま子として渡せる。
            var items = pidls.ToArray();
            fixed (nint* pItems = items)
            {
                result = SHCreateDataObject(
                    desktop, (uint)items.Length, (nint)pItems, 0, IidIDataObject, out var dataObject);
                return result >= 0 && dataObject != 0
                    ? ShowDataObjectProperties(dataObject)
                    : LogPropertiesFailure("SHCreateDataObject", result);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(desktop);
        }
    }

    /// <summary>IDataObject のプロパティ画面を表示し、受け取った参照を解放する。</summary>
    private static bool ShowDataObjectProperties(nint dataObject)
    {
        try
        {
            var result = SHMultiFileProperties(dataObject, 0);
            return result >= 0 || LogPropertiesFailure("SHMultiFileProperties", result);
        }
        finally
        {
            Marshal.Release(dataObject);
        }
    }

    private static bool LogPropertiesFailure(string step, int result)
    {
        Logger.Log($"複数選択のプロパティ表示に失敗: {step}, HRESULT=0x{result:X8}", LogLevel.Warning);
        return false;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderIDList(in Guid rfid, uint flags, nint token, out nint ppidl);

    [LibraryImport("shell32.dll")]
    private static partial int SHCreateDataObject(
        nint pidlFolder, uint cidl, nint apidl, nint dataInner, in Guid riid, out nint ppv);
}
