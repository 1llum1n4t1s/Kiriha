using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Kiriha.Services;

namespace Kiriha.Views;

internal sealed class ConfirmDialogParts(ThemedDialogWindow dialog)
{
    public ThemedDialogWindow Dialog { get; } = dialog;

    public bool Confirmed { get; set; }

    public bool AlternativeChosen { get; set; }
}

internal static class ConfirmDialog
{
    internal static ConfirmDialogParts Build(
        string title,
        string message,
        bool useAcrylic,
        string? confirmText = null,
        bool cancelByDefault = false,
        bool showCancel = true,
        string? alternativeText = null)
    {
        var ok = new Button
        {
            Content = confirmText ?? "OK",
            IsDefault = !cancelByDefault || !showCancel,
            IsCancel = !showCancel,
            MinWidth = 100,
        };
        var cancel = new Button
        {
            Content = LocalizationService.Text("Text.Common.Cancel"),
            IsCancel = true,
            IsDefault = cancelByDefault,
            MinWidth = 100,
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { ok },
        };
        var alternative = alternativeText is null ? null : new Button { Content = alternativeText, MinWidth = 100 };
        if (alternative is not null)
        {
            buttons.Children.Add(alternative);
        }

        if (showCancel)
        {
            buttons.Children.Add(cancel);
        }

        var dialog = new ThemedDialogWindow(useAcrylic)
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            DialogContent = new TextBlock { Text = message, FontSize = 14, TextWrapping = TextWrapping.Wrap },
            DialogActions = buttons,
        };
        var parts = new ConfirmDialogParts(dialog);
        ok.Click += (_, _) => { parts.Confirmed = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        if (alternative is not null)
        {
            alternative.Click += (_, _) => { parts.AlternativeChosen = true; dialog.Close(); };
        }

        if (cancelByDefault && showCancel)
        {
            dialog.Opened += (_, _) => cancel.Focus();
        }

        return parts;
    }
}
