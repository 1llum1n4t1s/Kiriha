using Avalonia;
using Kiriha.Controls;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

public partial class MainWindow
{
    private const string GlyphCut = "\uE8C6";
    private const string GlyphCopy = "\uE8C8";
    private const string GlyphRename = "\uE8AC";
    private const string GlyphDelete = "\uE74D";
    private const string GlyphOpen = "\uE8E5";
    private const string GlyphNewTab = "\uE8A7";
    private const string GlyphPin = "\uE718";
    private const string GlyphFolderOpen = "\uE838";
    private const string GlyphFavorite = "\uE734";
    private const string GlyphCopyPath = "\uE71B";
    private const string GlyphProperties = "\uE946";
    private const string GlyphMore = "\uE712";
    private const string GlyphRefresh = "\uE72C";
    private const string GlyphPaste = "\uE77F";
    private const string GlyphSelectAll = "\uE9D5";
    private const string GlyphNewFolder = "\uE8F4";
    private const string GlyphNewFile = "\uE8A5";
    private const string GlyphSort = "\uE8CB";
    private const string GlyphView = "\uE890";
    private const string GlyphTerminal = "\uE756";
    private const string GlyphAdmin = "\uE83D";
    private const string GlyphClose = "\uE8BB";

    private static readonly HashSet<string> WindowsTerminalVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "{9F156763-7844-4DC4-B2B1-901F640F5155}",
        "{02DB545A-3E20-46DE-83A5-1329B1E88B6B}",
    };

    private static readonly HashSet<string> WindowsShellVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "opennewwindow", "opennewprocess", "explore", "find", "print", "printto", "runas",
        "cut", "copy", "paste", "delete", "rename", "link", "properties", "openas", "copyaspath",
        "pintohome", "unpinfromhome", "pintohomefile", "pintostartscreen", "unpintostartscreen",
        "taskbarpin", "taskbarunpin", "PreviousVersions", "Windows.Share", "Windows.ModernShare",
        "restore", "undelete", "eject", "format", "mount", "burn", "sharing", "givetoall",
    };

    private static readonly HashSet<string> KeptWindowsVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "openas", "runas", "pintohome", "pintostartscreen", "pintohomefile",
    };

    private bool TryShowCustomContextMenu(
        TabViewModel tab,
        IReadOnlyList<string> paths,
        ContextMenuStyle style,
        bool extendedVerbs,
        PixelPoint screen,
        Rect? anchor,
        bool isBackground)
    {
        if (TryGetPlatformHandle() is not { } handle)
        {
            return false;
        }

        var session = ShellMenuSession.Create(
            handle.Handle,
            paths,
            extendedVerbs,
            includeSubmenus: style == ContextMenuStyle.Shell,
            isBackground: isBackground);
        if (session is null && ShellContextMenuService.HasShellTarget(paths))
        {
            return false;
        }

        try
        {
            var header = new List<ExplorerMenuEntry>();
            var items = style == ContextMenuStyle.Shell && session is not null
                ? BuildShellStyleMenu(tab, session, paths, screen, isBackground)
                : BuildModernMenu(tab, session, paths, screen, header, extendedVerbs, isBackground);

            if (items.Count == 0)
            {
                session?.Dispose();
                return false;
            }

            ExplorerContextMenu.Show(this, items, header, session, () => RefreshAfterShellOperation(tab), anchor);
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException("コンテキストメニューの組み立てに失敗しました", ex);
            session?.Dispose();
            return false;
        }
    }

    private List<ExplorerMenuEntry> BuildShellStyleMenu(
        TabViewModel tab,
        ShellMenuSession session,
        IReadOnlyList<string> paths,
        PixelPoint screen,
        bool isBackground)
    {
        var kirihaVerbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "open", "paste" };
        var extras = BuildCommonPathEntries(
            CreateFileListTarget(tab, paths, !isBackground && SelectionMatches(tab, paths), screen), kirihaVerbs);
        kirihaVerbs.IntersectWith(WindowsTerminalVerbs.Append("runas"));

        if (isBackground)
        {
            kirihaVerbs.Add(ShellContextMenuService.NewMenuVerb);
            extras.InsertRange(0, [BuildNewFolderEntry(tab), BuildNewFileSubMenu(tab)]);
        }

        var items = ConvertShellItems(
            session,
            session.Items,
            paths,
            kirihaVerbs,
            thirdPartyOnly: false,
            tryHandleShellVerb: verb => TryHandleKirihaFileOperationVerb(paths, verb));
        if (extras.Count > 0)
        {
            items.Add(ExplorerMenuEntry.Separator);
            items.AddRange(extras);
        }

        return items;
    }

    private List<ExplorerMenuEntry> BuildModernMenu(
        TabViewModel tab,
        ShellMenuSession? session,
        IReadOnlyList<string> paths,
        PixelPoint screen,
        List<ExplorerMenuEntry> header,
        bool extendedVerbs,
        bool isBackground)
    {
        var usesSelection = !isBackground && SelectionMatches(tab, paths);
        var excludedVerbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<ExplorerMenuEntry>();
        var target = CreateFileListTarget(tab, paths, usesSelection, screen, extendedVerbs);

        if (!isBackground)
        {
            BuildCommonHeaderRow(target, session, header, excludedVerbs);
        }
        else
        {
            BuildBackgroundHeaderRow(tab, session, paths, header, excludedVerbs);
        }

        if (isBackground)
        {
            items.Add(BuildSortSubMenu(tab));
            items.Add(BuildViewSubMenu(tab));
            items.Add(ExplorerMenuEntry.Separator);

            items.Add(BuildNewFileSubMenu(tab));
            items.Add(ExplorerMenuEntry.Separator);
        }

        items.AddRange(BuildCommonPathEntries(target, excludedVerbs));

        if (session is null)
        {
            return items;
        }

        var shellItems = ConvertShellItems(session, session.Items, paths, excludedVerbs, thirdPartyOnly: true);
        if (shellItems.Count > 0)
        {
            items.Add(ExplorerMenuEntry.Separator);
            items.AddRange(shellItems);
        }

        items.Add(ExplorerMenuEntry.Separator);
        items.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Menu.ShowMoreOptions"),
            Shortcut = "Shift+F10",
            Glyph = GlyphMore,
            Invoke = () => ShowSystemContextMenu(tab, paths, screen, extendedVerbs, isBackground),
        });

        return items;
    }

    private ContextMenuTarget CreateFileListTarget(
        TabViewModel tab,
        IReadOnlyList<string> paths,
        bool usesSelection,
        PixelPoint screen,
        bool extendedVerbs = false)
        => new(ContextMenuSource.FileList, paths, ViewModel!, screen)
        {
            AllDirectories = usesSelection
                ? tab.Selection.All(entry => entry.IsDirectory)
                : paths.Count == 1 && WindowsPathIdentity.Instance.Equals(paths[0], tab.CurrentPath)
                    ? true
                    : null,
            MatchesSelection = usesSelection,
            Entry = usesSelection && tab.Selection.Count == 1 ? tab.Selection[0] : null,
            ExtendedVerbs = extendedVerbs,
        };

    private void BuildBackgroundHeaderRow(
        TabViewModel tab,
        ShellMenuSession? session,
        IReadOnlyList<string> paths,
        List<ExplorerMenuEntry> header,
        HashSet<string> excludedVerbs)
    {
        header.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Command.Paste"),
            Glyph = GlyphPaste,
            IsEnabled = tab.PasteCommand.CanExecute(null),
            Invoke = () => tab.PasteCommand.Execute(null),
        });
        header.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Select.All"),
            Glyph = GlyphSelectAll,
            Invoke = () => FindActiveFileList()?.SelectAll(),
        });
        header.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Command.NewFolder"),
            Glyph = GlyphNewFolder,
            IsEnabled = tab.CanCreateNew,
            Invoke = tab.CreateNewFolder,
        });
        header.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Command.Refresh"),
            Glyph = GlyphRefresh,
            Invoke = () => tab.RefreshCommand.Execute(null),
        });
        if (session is not null)
        {
            header.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Common.Properties"),
                Glyph = GlyphProperties,
                Invoke = () => ShowPropertiesFor(session, paths),
            });
        }

        excludedVerbs.Add("paste");
        excludedVerbs.Add("properties");
    }

    private static ExplorerMenuEntry BuildNewFolderEntry(TabViewModel tab) => new()
    {
        Text = LocalizationService.Text("Text.Command.NewFolder"),
        Glyph = GlyphNewFolder,
        IsEnabled = tab.CanCreateNew,
        Invoke = tab.CreateNewFolder,
    };

    private static ExplorerMenuEntry BuildSortSubMenu(TabViewModel tab)
    {
        ExplorerMenuEntry SortKeyEntry(string textKey, string sortKey, bool isChecked) => new()
        {
            Text = LocalizationService.Text(textKey),
            IsChecked = isChecked,
            Invoke = () => tab.SetSortKeyCommand.Execute(sortKey),
        };

        return new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Command.Sort"),
            Glyph = GlyphSort,
            Children =
            [
                SortKeyEntry("Text.Column.Name", SortKeys.Name, tab.IsSortByName),
                SortKeyEntry("Text.Column.Modified", SortKeys.Modified, tab.IsSortByModified),
                SortKeyEntry("Text.Column.Created", SortKeys.Created, tab.IsSortByCreated),
                SortKeyEntry("Text.Column.Type", SortKeys.Type, tab.IsSortByType),
                SortKeyEntry("Text.Column.Size", SortKeys.Size, tab.IsSortBySize),
                ExplorerMenuEntry.Separator,
                new ExplorerMenuEntry
                {
                    Text = LocalizationService.Text("Text.Sort.Ascending"),
                    IsChecked = tab.IsSortAscending,
                    Invoke = () => tab.SetSortAscendingCommand.Execute("True"),
                },
                new ExplorerMenuEntry
                {
                    Text = LocalizationService.Text("Text.Sort.Descending"),
                    IsChecked = tab.IsSortDescending,
                    Invoke = () => tab.SetSortAscendingCommand.Execute("False"),
                },
            ],
        };
    }

    private static ExplorerMenuEntry BuildViewSubMenu(TabViewModel tab)
    {
        var canChange = tab.CanChangeViewMode;
        ExplorerMenuEntry ViewEntry(string textKey, ViewMode mode, bool isChecked) => new()
        {
            Text = LocalizationService.Text(textKey),
            IsChecked = isChecked,
            IsEnabled = canChange,
            Invoke = () => tab.SetViewModeCommand.Execute(mode.ToString()),
        };

        return new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Command.View"),
            Glyph = GlyphView,
            Children =
            [
                ViewEntry("Text.View.ExtraLarge", ViewMode.ExtraLargeIcons, tab.IsViewExtraLarge),
                ViewEntry("Text.View.Large", ViewMode.LargeIcons, tab.IsViewLarge),
                ViewEntry("Text.View.Medium", ViewMode.MediumIcons, tab.IsViewMedium),
                ViewEntry("Text.View.Small", ViewMode.SmallIcons, tab.IsViewSmall),
                ViewEntry("Text.View.List", ViewMode.List, tab.IsViewList),
                ViewEntry("Text.View.Details", ViewMode.Details, tab.IsViewDetails),
                ViewEntry("Text.View.Tiles", ViewMode.Tiles, tab.IsViewTiles),
                ViewEntry("Text.View.Gallery", ViewMode.Gallery, tab.IsViewGallery),
            ],
        };
    }

    private List<ExplorerMenuEntry> ConvertShellItems(
        ShellMenuSession session,
        IReadOnlyList<ShellMenuItem> source,
        IReadOnlyList<string> paths,
        HashSet<string>? excludedVerbs,
        bool thirdPartyOnly,
        Func<string?, bool>? tryHandleShellVerb = null)
    {
        var list = new List<ExplorerMenuEntry>(source.Count);
        foreach (var item in source)
        {
            if (item.IsSeparator)
            {
                list.Add(ExplorerMenuEntry.Separator);
                continue;
            }

            if (excludedVerbs is not null && item.Verb is { Length: > 0 } verb && excludedVerbs.Contains(verb))
            {
                continue;
            }

            if (thirdPartyOnly && !IsThirdPartyShellItem(item))
            {
                continue;
            }

            var children = item.Children.Count > 0
                ? ConvertShellItems(session, item.Children, paths, excludedVerbs, thirdPartyOnly, tryHandleShellVerb)
                : [];

            if (item.Children.Count > 0 && children.All(c => c.IsSeparator))
            {
                continue;
            }

            list.Add(new ExplorerMenuEntry
            {
                Text = item.Text,
                Shortcut = item.Shortcut,
                Image = session.GetIcon(item),
                IsEnabled = item.IsEnabled,
                IsDefault = item.IsDefault,
                IsChecked = item.IsChecked,
                Children = children,
                Invoke = children.Count > 0 ? null : CreateShellInvoke(session, item, paths, tryHandleShellVerb),
            });
        }

        return list;
    }

    private static bool IsThirdPartyShellItem(ShellMenuItem item)
    {
        if (item.Children.Count > 0 || item.CommandId <= 0)
        {
            return false;
        }

        return item.Verb is not { Length: > 0 } verb
               || !WindowsShellVerbs.Contains(verb)
               || KeptWindowsVerbs.Contains(verb);
    }

    private Action? CreateShellInvoke(
        ShellMenuSession session,
        ShellMenuItem item,
        IReadOnlyList<string> paths,
        Func<string?, bool>? tryHandleShellVerb)
    {
        if (item.CommandId <= 0)
        {
            return null;
        }

        var commandId = item.CommandId;
        var multiProperties = paths.Count > 1
                              && string.Equals(item.Verb, "properties", StringComparison.OrdinalIgnoreCase);
        return () =>
        {
            if (tryHandleShellVerb?.Invoke(item.Verb) == true)
            {
                return;
            }

            if (multiProperties && session.TryShowMultiFileProperties())
            {
                return;
            }

            if (session.Invoke(commandId))
            {
                ReflectQuickAccessShellVerb(item.Verb, paths);
            }
        };
    }

    private static void ShowPropertiesFor(ShellMenuSession session, IReadOnlyList<string> paths)
    {
        if (paths.Count > 1 && session.TryShowMultiFileProperties())
        {
            return;
        }

        if (!session.InvokeVerb("properties") && paths.Count > 0)
        {
            FileOperationService.ShowProperties(paths.FirstOrDefault(FileOperationService.IsExactPath) ?? paths[0]);
        }
    }

    private static bool SelectionMatches(TabViewModel tab, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || tab.Selection.Count != paths.Count)
        {
            return false;
        }

        var selected = new HashSet<string>(
            tab.Selection.Select(s => s.FullPath), WindowsPathIdentity.Instance);
        return paths.All(selected.Contains);
    }
}
