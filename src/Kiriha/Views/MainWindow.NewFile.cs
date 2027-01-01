using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

public partial class MainWindow
{
    private static readonly TimeSpan NewFileFirstScanWait = TimeSpan.FromMilliseconds(500);

    private async Task ShowNewFileMenuAsync(Button button, TabViewModel tab)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        var catalog = viewModel.NewFileCatalog;
        catalog.RefreshIfStale();
        if (!catalog.HasScanned)
        {
            await catalog.WaitForFirstScanAsync(NewFileFirstScanWait);

            if (!ReferenceEquals(button.DataContext, tab) || !tab.CanCreateNew)
            {
                return;
            }
        }

        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        var choices = catalog.GetChoices();
        if (choices.Count == 0)
        {
            flyout.Items.Add(new MenuItem { Header = LocalizationService.Text("Text.NewFile.Empty"), IsEnabled = false });
        }

        var separated = false;
        foreach (var choice in choices)
        {
            if (choice.IsFromWindows && !separated && flyout.Items.Count > 0)
            {
                flyout.Items.Add(new Separator());
            }

            separated |= choice.IsFromWindows;
            var captured = choice;
            var item = new MenuItem { Header = EscapeAccessKey(choice.DisplayName), Icon = CreateNewFileMenuIcon(choice) };
            item.Click += (_, _) => tab.CreateNewFile(captured);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(button);
    }

    private static string EscapeAccessKey(string text) => text.Replace("_", "__", StringComparison.Ordinal);

    private static Control CreateNewFileMenuIcon(NewFileChoice choice)
    {
        if (choice.Icon is { } icon)
        {
            return new Image { Source = icon, Width = 16, Height = 16 };
        }

        var glyph = new TextBlock
        {
            Text = GlyphNewFile,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        glyph.Classes.Add("fico");
        return glyph;
    }

    private ExplorerMenuEntry BuildNewFileSubMenu(TabViewModel tab)
    {
        var catalog = ViewModel?.NewFileCatalog;
        catalog?.RefreshIfStale();
        var choices = catalog?.GetChoices() ?? [];

        var children = new List<ExplorerMenuEntry>();
        var separated = false;
        foreach (var choice in choices)
        {
            if (choice.IsFromWindows && !separated && children.Count > 0)
            {
                children.Add(ExplorerMenuEntry.Separator);
            }

            separated |= choice.IsFromWindows;
            var captured = choice;
            children.Add(new ExplorerMenuEntry
            {
                Text = choice.DisplayName,
                Image = choice.Icon,
                Glyph = choice.Icon is null ? GlyphNewFile : null,
                Invoke = () => tab.CreateNewFile(captured),
            });
        }

        return new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Command.NewFile"),
            Glyph = GlyphNewFile,
            IsEnabled = tab.CanCreateNew && children.Count > 0,
            Children = children,
        };
    }

    private ShellMenuExtraItem BuildNewFileShellItem(TabViewModel tab)
    {
        var catalog = ViewModel?.NewFileCatalog;
        catalog?.RefreshIfStale();
        var choices = catalog?.GetChoices() ?? [];
        var canCreate = tab.CanCreateNew;

        var children = new List<ShellMenuExtraItem>();
        var separated = false;
        foreach (var choice in choices)
        {
            if (choice.IsFromWindows && !separated && children.Count > 0)
            {
                children.Add(ShellMenuExtraItem.Separator);
            }

            separated |= choice.IsFromWindows;
            var captured = choice;
            children.Add(new ShellMenuExtraItem(
                EscapeWin32AccessKey(choice.DisplayName), () => tab.CreateNewFile(captured), StockIconDocument)
            {
                IconExtension = choice.Extension,
                IsEnabled = canCreate,
            });
        }

        return new ShellMenuExtraItem(LocalizationService.Text("Text.Command.NewFile"), static () => { }, StockIconDocument)
        {
            Glyph = GlyphNewFile,
            GlyphColor = GetAccentRgb(),
            Children = children,
            IsEnabled = canCreate && children.Count > 0,
            ReplacesShellVerbs = [ShellContextMenuService.NewMenuVerb],
        };
    }

    private static ShellMenuExtraItem BuildNewFolderShellItem(TabViewModel tab)
        => new(LocalizationService.Text("Text.Command.NewFolder"), tab.CreateNewFolder, ShellContextMenuService.StockIconFolder)
        {
            IsEnabled = tab.CanCreateNew,
        };

    private static uint GetAccentRgb()
        => Application.Current?.Resources.TryGetValue("SystemAccentColor", out var value) == true && value is Color color
            ? (uint)(color.R << 16 | color.G << 8 | color.B)
            : 0x0078D4;

    private const uint StockIconDocument = 0;

    private static string EscapeWin32AccessKey(string text) => text.Replace("&", "&&", StringComparison.Ordinal);
}
