using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>Win32 メニューを追跡している間だけ、所有ウィンドウの通知をシェル拡張へ転送する。</summary>
internal sealed partial class ShellMenuMessageHook : IDisposable
{
    private const uint WmDrawItem = 0x002B;
    private const uint WmMeasureItem = 0x002C;
    private const uint WmInitMenuPopup = 0x0117;
    private const uint WmMenuChar = 0x0120;
    private const uint WmNcDestroy = 0x0082;

    // コールバック自体は静的に維持する。解除後は参照を消し、万一解除に失敗しても
    // 解放済み COM オブジェクトや GCHandle を参照せず、元のウィンドウ処理へ戻せるようにする。
    private static readonly ConcurrentDictionary<nuint, IContextMenu> Menus = new();
    private static long _nextId;
    private readonly nint _hwnd;
    private readonly nuint _id;
    private bool _disposed;

    private ShellMenuMessageHook(nint hwnd, nuint id)
    {
        _hwnd = hwnd;
        _id = id;
    }

    public static unsafe ShellMenuMessageHook? Attach(nint hwnd, IContextMenu menu)
    {
        if (menu is not IContextMenu2)
        {
            return null;
        }

        // SetWindowSubclass は同じスレッドの HWND にだけ使用できる。
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out _) != GetCurrentThreadId())
        {
            Logger.Log("シェルメニューの通知転送先が現在のスレッドのウィンドウではありません", LogLevel.Warning);
            return null;
        }

        var id = (nuint)Interlocked.Increment(ref _nextId);
        Menus[id] = menu;
        if (!SetWindowSubclass(hwnd, &WindowProc, id, 0))
        {
            Menus.TryRemove(id, out _);
            Logger.Log("シェルメニューの通知転送を登録できませんでした", LogLevel.Warning);
            return null;
        }

        return new ShellMenuMessageHook(hwnd, id);
    }

    /// <summary>シェルへ渡すメニュー通知を限定し、IContextMenu3 の LRESULT を保持する。</summary>
    internal static bool TryHandleMessage(IContextMenu menu, uint message, nint wParam, nint lParam, out nint result)
    {
        result = 0;
        if (message is not (WmInitMenuPopup or WmDrawItem or WmMeasureItem or WmMenuChar)
            || (message is WmDrawItem or WmMeasureItem && wParam != 0))
        {
            // wParam が 0 以外なら、メニューではなく子コントロールの描画通知。
            return false;
        }

        try
        {
            if (menu is IContextMenu3 menu3)
            {
                return menu3.HandleMenuMsg2(message, wParam, lParam, out result) == 0;
            }

            // IContextMenu2 は WM_MENUCHAR 用の LRESULT を返せないため、標準処理へ任せる。
            if (message != WmMenuChar && menu is IContextMenu2 menu2
                && menu2.HandleMenuMsg(message, wParam, lParam) == 0)
            {
                result = message is WmDrawItem or WmMeasureItem ? 1 : 0;
                return true;
            }
        }
        catch (Exception ex)
        {
            // サードパーティの例外をアンマネージドのウィンドウプロシージャへ漏らさない。
            Logger.Log($"シェルメニューの通知処理に失敗: {ex.Message}", LogLevel.Warning);
        }

        return false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == WmNcDestroy)
        {
            Menus.TryRemove(id, out _);
            RemoveWindowSubclass(hwnd, &WindowProc, id);
        }
        else if (Menus.TryGetValue(id, out var menu)
                 && TryHandleMessage(menu, message, wParam, lParam, out var result))
        {
            return result;
        }

        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    public unsafe void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Menus.TryRemove(_id, out _);
        RemoveWindowSubclass(_hwnd, &WindowProc, _id);
    }

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetWindowSubclass(nint hwnd,
        delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> callback, nuint id, nuint data);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool RemoveWindowSubclass(nint hwnd,
        delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> callback, nuint id);

    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();
}
