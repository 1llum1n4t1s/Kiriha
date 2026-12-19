using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// Windows 標準メニュー（Win32）へ足す独自項目の組み立てを確かめる。
/// メニューはメモリ上に作るだけで表示しない（画面を占有しない）。
/// </summary>
public sealed partial class ShellContextMenuServiceExtraItemsTests
{
    private const uint MfByPosition = 0x0400;
    private const uint MfGrayed = 0x0001;
    private const uint MfSeparator = 0x0800;

    [Fact]
    public void 子を持つ項目はサブメニューになり子のコマンドIDから処理を引ける()
    {
        var invoked = new List<string>();
        ShellMenuExtraItem Leaf(string name, bool enabled = true)
            => new(name, () => invoked.Add(name), 0) { IsEnabled = enabled };

        var items = new List<ShellMenuExtraItem>
        {
            new("新規ファイル作成", static () => { }, 0)
            {
                Children = [Leaf("テキスト"), ShellMenuExtraItem.Separator, Leaf("Word", enabled: false)],
            },
            Leaf("新しいタブで開く"),
        };

        var hmenu = CreatePopupMenu();
        Assert.NotEqual(0, hmenu);
        var actions = new List<Action>();
        var bitmaps = new List<nint>();
        try
        {
            ShellContextMenuService.AppendExtraItems(hmenu, items, actions, bitmaps);

            Assert.Equal(2, GetMenuItemCount(hmenu));
            var submenu = GetSubMenu(hmenu, 0);
            Assert.NotEqual(0, submenu);
            Assert.Equal("新規ファイル作成", GetText(hmenu, 0));
            Assert.Equal(3, GetMenuItemCount(submenu));
            Assert.Equal("テキスト", GetText(submenu, 0));
            Assert.NotEqual(0u, GetMenuState(submenu, 1, MfByPosition) & MfSeparator);
            Assert.NotEqual(0u, GetMenuState(submenu, 2, MfByPosition) & MfGrayed);

            // 子 2 件と末尾の項目に、出現順で連番が振られる
            Assert.Equal(3, actions.Count);
            Assert.Equal(ShellContextMenuService.ExtraItemCommandId, GetMenuItemID(submenu, 0));
            Assert.Equal(ShellContextMenuService.ExtraItemCommandId + 1, GetMenuItemID(submenu, 2));
            Assert.Equal(ShellContextMenuService.ExtraItemCommandId + 2, GetMenuItemID(hmenu, 1));

            actions[GetMenuItemID(submenu, 0) - ShellContextMenuService.ExtraItemCommandId]();
            actions[GetMenuItemID(hmenu, 1) - ShellContextMenuService.ExtraItemCommandId]();
            Assert.Equal(["テキスト", "新しいタブで開く"], invoked);
        }
        finally
        {
            DestroyMenu(hmenu);
            foreach (var bitmap in bitmaps)
            {
                DeleteObject(bitmap);
            }
        }
    }

    [Fact]
    public void 取り除いた跡の先頭と連続の区切り線を畳み末尾は残す()
    {
        var hmenu = CreatePopupMenu();
        Assert.NotEqual(0, hmenu);
        try
        {
            AppendMenu(hmenu, MfSeparator, 0, null);
            AppendMenu(hmenu, 0, 1, "共有");
            AppendMenu(hmenu, MfSeparator, 0, null);
            AppendMenu(hmenu, MfSeparator, 0, null);
            AppendMenu(hmenu, 0, 2, "プロパティ");
            AppendMenu(hmenu, MfSeparator, 0, null);

            ShellContextMenuService.CollapseSeparators(hmenu);

            Assert.Equal(4, GetMenuItemCount(hmenu));
            Assert.Equal("共有", GetText(hmenu, 0));
            Assert.NotEqual(0u, GetMenuState(hmenu, 1, MfByPosition) & MfSeparator);
            Assert.Equal("プロパティ", GetText(hmenu, 2));
            Assert.NotEqual(0u, GetMenuState(hmenu, 3, MfByPosition) & MfSeparator);
        }
        finally
        {
            DestroyMenu(hmenu);
        }
    }

    private static unsafe string GetText(nint hmenu, int position)
    {
        var buffer = stackalloc char[256];
        var length = GetMenuString(hmenu, (uint)position, buffer, 256, MfByPosition);
        return new string(buffer, 0, length);
    }

    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenu(nint hmenu, uint flags, nuint id, string? text);

    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint hmenu);

    [LibraryImport("user32.dll")]
    private static partial int GetMenuItemCount(nint hmenu);

    [LibraryImport("user32.dll")]
    private static partial int GetMenuItemID(nint hmenu, int position);

    [LibraryImport("user32.dll")]
    private static partial nint GetSubMenu(nint hmenu, int position);

    [LibraryImport("user32.dll")]
    private static partial uint GetMenuState(nint hmenu, uint id, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMenuStringW")]
    private static unsafe partial int GetMenuString(nint hmenu, uint id, char* text, int max, uint flags);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);
}
