using Avalonia;
using Avalonia.Controls;
using Kiriha.Controls;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

public enum ContextMenuSource
{
    FileList,
    QuickAccess,
    Tree,
    Bookmarks,
    AddressBar,
    Tab,
}

internal sealed record ContextMenuTarget(
    ContextMenuSource Source,
    IReadOnlyList<string> Paths,
    MainWindowViewModel ViewModel,
    PixelPoint Screen)
{
    public bool? AllDirectories { get; init; }

    public FileSystemEntry? Entry { get; init; }

    public bool MatchesSelection { get; init; }

    public IReadOnlyList<BookmarkNode> BookmarkNodes { get; init; } = [];

    public SidebarLink? SidebarLink { get; init; }

    public bool ExtendedVerbs { get; init; }

    public IReadOnlyCollection<string> ExcludedShellVerbs { get; init; } = [];
}

public partial class MainWindow
{
    private void ShowUnifiedContextMenu(
        Control anchor,
        ContextMenuTarget? target,
        IReadOnlyList<ExplorerMenuEntry> ownEntries,
        PixelPoint screen,
        bool ownEntriesFirst = false)
    {
        var header = new List<ExplorerMenuEntry>();
        var common = new List<ExplorerMenuEntry>();
        ShellMenuSession? session = null;
        var canShowShellMenu = target is { Paths.Count: > 0 }
            && WindowsPathIdentity.HaveSameParentDirectory(target.Paths);

        if (target is { Paths.Count: > 0 })
        {
            if (canShowShellMenu && TryGetPlatformHandle() is { } handle)
            {
                session = ShellMenuSession.Create(
                    handle.Handle,
                    target.Paths,
                    extendedVerbs: target.ExtendedVerbs,
                    includeSubmenus: false);
            }

            canShowShellMenu &= ShellContextMenuService.HasShellTarget(target.Paths);

            var excluded = new HashSet<string>(target.ExcludedShellVerbs, StringComparer.OrdinalIgnoreCase);
            BuildCommonHeaderRow(target, session, header, excluded);
            common.AddRange(BuildCommonPathEntries(target, excluded));

            if (session is not null)
            {
                var shellItems = ConvertShellItems(session, session.Items, target.Paths, excluded, thirdPartyOnly: true);
                if (shellItems.Count > 0)
                {
                    common.Add(ExplorerMenuEntry.Separator);
                    common.AddRange(shellItems);
                }
            }

            if (canShowShellMenu)
            {
                common.Add(ExplorerMenuEntry.Separator);
                common.Add(BuildShowMoreOptionsEntry(target, screen));
            }
        }

        var items = new List<ExplorerMenuEntry>();
        if (ownEntriesFirst)
        {
            items.AddRange(ownEntries);
            if (ownEntries.Count > 0 && common.Count > 0)
            {
                items.Add(ExplorerMenuEntry.Separator);
            }

            items.AddRange(common);
        }
        else
        {
            items.AddRange(common);
            if (ownEntries.Count > 0 && common.Count > 0)
            {
                items.Add(ExplorerMenuEntry.Separator);
            }

            items.AddRange(ownEntries);
        }

        if (items.Count == 0 && header.Count == 0)
        {
            session?.Dispose();
            return;
        }

        var tab = target?.ViewModel.SelectedTab;
        ExplorerContextMenu.Show(
            anchor, items, header, session,
            tab is { IsSettingsTab: false } ? () => RefreshAfterShellOperation(tab) : null);
    }

    private void BuildCommonHeaderRow(
        ContextMenuTarget target,
        ShellMenuSession? session,
        List<ExplorerMenuEntry> header,
        HashSet<string> excludedVerbs)
    {
        var vm = target.ViewModel;
        var paths = target.Paths;
        var modifiable = paths.Where(p => !IsDriveRoot(p)).ToList();
        var canModify = modifiable.Count > 0;

        header.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Command.Cut"),
            Glyph = GlyphCut,
            IsEnabled = canModify,
            Invoke = () => SetPathClipboard(vm, modifiable, cut: true),
        });
        header.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Common.Copy"),
            Glyph = GlyphCopy,
            IsEnabled = canModify,
            Invoke = () => SetPathClipboard(vm, modifiable, cut: false),
        });
        header.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Common.CopyPath"),
            Glyph = GlyphCopyPath,
            Invoke = () => _ = CopyPathsTextAsync(vm, paths),
        });
        header.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Command.Rename"),
            Glyph = GlyphRename,
            IsEnabled = modifiable.Count == 1,
            Invoke = () => InvokeRename(target),
        });
        header.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Common.Delete"),
            Glyph = GlyphDelete,
            IsEnabled = canModify,
            Invoke = () => _ = DeletePathsAsync(vm, modifiable),
        });
        if (ShellContextMenuService.HasShellTarget(paths))
        {
            header.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Common.Properties"),
                Glyph = GlyphProperties,
                Invoke = () => ShowPropertiesForPaths(session, paths),
            });
        }

        excludedVerbs.Add("cut");
        excludedVerbs.Add("copy");
        excludedVerbs.Add("copyaspath");
        excludedVerbs.Add("rename");
        excludedVerbs.Add("delete");
        excludedVerbs.Add("properties");

        excludedVerbs.Add("Windows.Share");
        excludedVerbs.Add("Windows.ModernShare");
    }

    private List<ExplorerMenuEntry> BuildCommonPathEntries(ContextMenuTarget target, HashSet<string> excludedVerbs)
    {
        var vm = target.ViewModel;
        var paths = target.Paths.ToList();
        var entries = new List<ExplorerMenuEntry>();

        var allDirectories = target.AllDirectories ?? paths.All(IsExistingDirectory);

        if (paths.Count == 1 && !excludedVerbs.Contains("open"))
        {
            excludedVerbs.Add("open");
            var single = paths[0];
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Common.Open"),
                Shortcut = target.Source == ContextMenuSource.FileList ? "Enter" : null,
                Glyph = GlyphOpen,
                IsDefault = true,
                Invoke = () => OpenTargetPath(target, single, allDirectories),
            });
        }

        if (BuildRunPowerShellAsAdminItem(paths) is { } powerShell)
        {
            excludedVerbs.UnionWith(powerShell.ReplacesShellVerbs);
            entries.Add(new ExplorerMenuEntry
            {
                Text = powerShell.Text,
                Glyph = GlyphAdmin,
                Invoke = powerShell.Invoke,
            });
        }

        if (allDirectories)
        {
            excludedVerbs.Add("pintohomefile");

            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Tab.OpenInTabs", paths.Count),
                Glyph = GlyphNewTab,
                Invoke = () => vm.OpenFolderTabs(paths),
            });
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Tab.PinInTabs", paths.Count),
                Glyph = GlyphPin,
                Invoke = () => vm.PinFolderTabs(paths),
            });
            if (paths.Any(p => vm.FindBookmark(p) is null))
            {
                entries.Add(new ExplorerMenuEntry
                {
                    Text = LocalizationService.Text("Text.Common.AddToBookmarks"),
                    Glyph = GlyphFavorite,
                    Invoke = () => vm.AddBookmarks(paths),
                });
            }

            if (paths.Count == 1 && !excludedVerbs.Contains("paste"))
            {
                excludedVerbs.Add("paste");
                entries.Add(new ExplorerMenuEntry
                {
                    Text = LocalizationService.Text("Text.Command.Paste"),
                    Glyph = GlyphPaste,
                    IsEnabled = ClipboardFileService.HasFiles(),
                    Invoke = () => _ = PasteIntoFolderAsync(vm, paths[0]),
                });
            }

            excludedVerbs.UnionWith(WindowsTerminalVerbs);
            entries.Add(new ExplorerMenuEntry
            {
                Text = vm.SelectedTab is { } terminalTab
                    ? terminalTab.OpenTerminalText
                    : LocalizationService.Text("Text.Common.OpenInTerminal"),
                Glyph = GlyphTerminal,
                Invoke = () =>
                {
                    foreach (var path in paths)
                    {
                        if (vm.SelectedTab is { IsSettingsTab: false } current)
                        {
                            current.OpenTerminalAt(path);
                        }
                        else if (TerminalLauncher.TryOpen(path) is { } error)
                        {
                            ReportPathFailure(vm, "Text.Common.OpenInTerminal", "Text.Launch.TerminalFailed", error);
                        }
                    }
                },
            });
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Common.OpenInExplorer"),
                Glyph = GlyphFolderOpen,
                Invoke = () =>
                {
                    foreach (var path in paths)
                    {
                        if (vm.SelectedTab is { } tab)
                        {
                            OpenInExplorerOrReport(tab, path);
                        }
                    }
                },
            });
        }

        return entries;
    }

    private ShellMenuExtraItem? BuildRunPowerShellAsAdminItem(IReadOnlyList<string> paths)
    {
        if (!PowerShellScriptLauncher.CanRunAsAdmin(paths)) return null;

        var scriptPath = paths[0];
        return new ShellMenuExtraItem(LocalizationService.Text("Text.Menu.RunPowerShellAsAdmin"), () =>
        {
            if (PowerShellScriptLauncher.TryRunAsAdmin(scriptPath) is { } error && ViewModel is { } vm)
            {
                ReportPathFailure(vm, "Text.Menu.RunPowerShellAsAdmin", "Text.Launch.PowerShellFailed", error);
            }
        }, 77)
        {
            ReplacesShellVerbs = ["runas"],
        };
    }

    private ExplorerMenuEntry BuildShowMoreOptionsEntry(ContextMenuTarget target, PixelPoint screen)
        => new()
        {
            Text = LocalizationService.Text("Text.Menu.ShowMoreOptions"),
            Shortcut = target.Source == ContextMenuSource.FileList ? "Shift+F10" : null,
            Glyph = GlyphMore,
            Invoke = () =>
            {
                if (target.ViewModel.SelectedTab is { IsSettingsTab: false } tab)
                {
                    ShowSystemContextMenu(tab, target.Paths, screen, target.ExtendedVerbs);
                }
            },
        };

    private void OpenTargetPath(ContextMenuTarget target, string path, bool isDirectory)
    {
        if (target is { Source: ContextMenuSource.FileList, Entry: { } entry, ViewModel.SelectedTab: { } listTab })
        {
            listTab.Open(entry);
            return;
        }

        if (target is { Source: ContextMenuSource.Bookmarks, BookmarkNodes: [{ } bookmark] })
        {
            _ = ActivateBookmarkAsync(bookmark, path, target.ViewModel);
            return;
        }

        if (isDirectory)
        {
            if (target.ViewModel.SelectedTab is { IsSettingsTab: true }) target.ViewModel.OpenInNewTab(path);
            else target.ViewModel.SelectedTab?.NavigateTo(path);
            return;
        }

        OpenBookmarkFile(path);
    }

    private void InvokeRename(ContextMenuTarget target)
    {
        if (target is { Source: ContextMenuSource.FileList, MatchesSelection: true, ViewModel.SelectedTab: { } tab }
            && tab.RenameCommand.CanExecute(null))
        {
            tab.RenameCommand.Execute(null);
            return;
        }

        if (target.Paths.FirstOrDefault(p => !IsDriveRoot(p)) is { } path)
        {
            _ = RenamePathAsync(target.ViewModel, path);
        }
    }

    private static void ShowPropertiesForPaths(ShellMenuSession? session, IReadOnlyList<string> paths)
    {
        if (session is not null)
        {
            ShowPropertiesFor(session, paths);
            return;
        }

        ShellContextMenuService.ShowProperties(0, paths);
    }
}
