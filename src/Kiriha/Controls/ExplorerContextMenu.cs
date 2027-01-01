using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Kiriha.Models;

namespace Kiriha.Controls;

public sealed partial class ExplorerContextMenu : ContextMenu
{
    private const uint DwmwaWindowCornerPreference = 33;

    private const int DwmwcpRound = 2;

    public static readonly StyledProperty<bool> HasHeaderEntriesProperty =
        AvaloniaProperty.Register<ExplorerContextMenu, bool>(nameof(HasHeaderEntries));

    private IReadOnlyList<ExplorerMenuEntry> _headerEntries = [];
    private IDisposable? _session;
    private Action? _pending;
    private Action? _afterInvoke;

    public bool HasHeaderEntries
    {
        get => GetValue(HasHeaderEntriesProperty);
        set => SetValue(HasHeaderEntriesProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(ExplorerContextMenu);

    private static Rect? s_keyboardAnchor;

    internal static void ShowAnchored(Rect anchor, Action show)
    {
        s_keyboardAnchor = anchor;
        try
        {
            show();
        }
        finally
        {
            s_keyboardAnchor = null;
        }
    }

    public static void Show(
        Control target,
        IReadOnlyList<ExplorerMenuEntry> entries,
        IReadOnlyList<ExplorerMenuEntry> headerEntries,
        IDisposable? session,
        Action? afterInvoke,
        Rect? anchor = null)
    {
        anchor ??= s_keyboardAnchor;
        var menu = new ExplorerContextMenu
        {
            _headerEntries = headerEntries,
            _session = session,
            _afterInvoke = afterInvoke,
            HasHeaderEntries = headerEntries.Count > 0,
            Placement = anchor is null ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft,
        };

        if (anchor is { } rect)
        {
            menu.PlacementRect = rect;
        }

        var itemTheme = FindTheme(target, "ExplorerMenuItemTheme");
        var separatorTheme = FindTheme(target, "ExplorerMenuSeparatorTheme");
        foreach (var control in menu.BuildItems(entries, itemTheme, separatorTheme))
        {
            menu.Items.Add(control);
        }

        menu.Closed += menu.OnMenuClosed;
        menu.Open(target);
    }

    private List<Control> BuildItems(
        IReadOnlyList<ExplorerMenuEntry> entries,
        ControlTheme? itemTheme,
        ControlTheme? separatorTheme)
    {
        var controls = new List<Control>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.IsSeparator)
            {
                if (controls.Count == 0 || controls[^1] is Separator)
                {
                    continue;
                }

                var separator = new Separator();
                if (separatorTheme is not null) separator.Theme = separatorTheme;
                controls.Add(separator);
                continue;
            }

            controls.Add(BuildItem(entry, itemTheme, separatorTheme));
        }

        while (controls.Count > 0 && controls[^1] is Separator)
        {
            controls.RemoveAt(controls.Count - 1);
        }

        return controls;
    }

    private MenuItem BuildItem(
        ExplorerMenuEntry entry,
        ControlTheme? itemTheme,
        ControlTheme? separatorTheme)
    {
        var item = new MenuItem
        {
            Header = entry.Text.Replace("_", "__", StringComparison.Ordinal),
            IsEnabled = entry.IsEnabled,
            Tag = entry.Shortcut,
            Icon = BuildIcon(entry),
        };

        if (itemTheme is not null)
        {
            item.Theme = itemTheme;
        }

        if (entry.IsDefault)
        {
            item.Classes.Add("defaultitem");
        }

        if (entry.Children.Count > 0)
        {
            foreach (var child in BuildItems(entry.Children, itemTheme, separatorTheme))
            {
                item.Items.Add(child);
            }

            item.SubmenuOpened += OnSubmenuOpened;
            return item;
        }

        if (entry.Invoke is { } invoke)
        {
            item.Click += (_, _) => _pending = invoke;
        }

        return item;
    }

    private static Control? BuildIcon(ExplorerMenuEntry entry)
    {
        if (entry.Image is { } image)
        {
            return new Image
            {
                Source = image,
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
            };
        }

        var glyph = entry.Glyph ?? (entry.IsChecked ? "\uE73E" : null);
        if (glyph is null)
        {
            return null;
        }

        return new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons,Segoe MDL2 Assets"),
            FontSize = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        ApplyPopupChrome(TopLevel.GetTopLevel(this));

        if (e.NameScope.Find<Panel>("PART_HeaderPanel") is not { } panel)
        {
            return;
        }

        panel.Children.Clear();
        var buttonTheme = FindTheme(this, "ExplorerMenuIconButtonTheme");
        foreach (var entry in _headerEntries)
        {
            var button = new Button
            {
                Content = new TextBlock
                {
                    Text = entry.Glyph ?? string.Empty,
                    FontFamily = new FontFamily("Segoe Fluent Icons,Segoe MDL2 Assets"),
                    FontSize = 16,
                },
                IsEnabled = entry.IsEnabled,
            };
            if (buttonTheme is not null)
            {
                button.Theme = buttonTheme;
            }

            ToolTip.SetTip(button, entry.Text);
            AutomationProperties.SetName(button, entry.Text);

            var invoke = entry.Invoke;
            button.Click += (_, _) =>
            {
                _pending = invoke;
                Close();
            };
            panel.Children.Add(button);
        }
    }

    private void OnMenuClosed(object? sender, RoutedEventArgs e)
    {
        Closed -= OnMenuClosed;

        var pending = _pending;
        var session = _session;
        var afterInvoke = _afterInvoke;
        _pending = null;
        _session = null;
        _afterInvoke = null;

        Dispatcher.UIThread.Post(
            () =>
            {
                try
                {
                    if (pending is not null)
                    {
                        pending();
                        afterInvoke?.Invoke();
                    }
                }
                catch (Exception ex)
                {
                    Services.Logger.Log($"コンテキストメニュー項目の実行に失敗: {ex.Message}", Services.LogLevel.Warning);
                }
                finally
                {
                    Items.Clear();
                    _headerEntries = [];
                    session?.Dispose();
                }
            },
            DispatcherPriority.Background);
    }

    private static void ApplyPopupChrome(TopLevel? popupRoot)
    {
        if (popupRoot is null)
        {
            return;
        }

        popupRoot.TransparencyLevelHint = Services.ThemeService.IsAcrylicEnabled
            ? [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None]
            : [WindowTransparencyLevel.None];

        if (popupRoot.TryGetPlatformHandle()?.Handle is { } hwnd and not 0)
        {
            var preference = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
        }
    }

    private static void OnSubmenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Items.Count: > 0 } item && item.Items[0] is Control child)
        {
            ApplyPopupChrome(TopLevel.GetTopLevel(child));
        }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, uint attribute, ref int value, uint size);

    private static ControlTheme? FindTheme(StyledElement scope, string key)
        => scope.TryFindResource(key, out var value) && value is ControlTheme theme ? theme : null;
}
