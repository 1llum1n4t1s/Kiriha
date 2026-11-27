using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Kiriha.Services;

namespace Kiriha.Views;

/// <summary>確認ダイアログの部品。<see cref="Confirmed"/> は OK を押したときだけ true になる。</summary>
internal sealed class ConfirmDialogParts(ThemedDialogWindow dialog, Button ok, Button cancel)
{
    public ThemedDialogWindow Dialog { get; } = dialog;

    public Button Ok { get; } = ok;

    public Button Cancel { get; } = cancel;

    public bool Confirmed { get; set; }
}

/// <summary>
/// OK / キャンセルの確認ダイアログを組み立てる（表示は呼び出し側）。
/// 画面を出さずに Avalonia.Headless で組み立てと既定・フォーカスを確かめられるよう、<c>MainWindow</c> から切り出している。
/// </summary>
internal static class ConfirmDialog
{
    /// <summary>
    /// <paramref name="showCancel"/> が false なら OK だけの通知ダイアログになり（Esc でも閉じる）、
    /// <paramref name="cancelByDefault"/> が true ならキャンセルを既定（Enter）にし、開いた時点の初期フォーカスもキャンセルへ移す。
    /// </summary>
    internal static ConfirmDialogParts Build(
        string title,
        string message,
        bool useAcrylic,
        string? confirmText = null,
        bool cancelByDefault = false,
        bool showCancel = true)
    {
        var ok = new Button
        {
            Content = confirmText ?? "OK",
            IsDefault = !cancelByDefault || !showCancel,
            IsCancel = !showCancel,
            MinWidth = 100,
            Padding = new Thickness(16, 8),
            CornerRadius = new CornerRadius(10),
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        var cancel = new Button
        {
            Content = LocalizationService.Text("Text.Common.Cancel"),
            IsCancel = true,
            IsDefault = cancelByDefault,
            MinWidth = 100,
            Padding = new Thickness(16, 8),
            CornerRadius = new CornerRadius(10),
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
            Children = { ok },
        };
        if (showCancel)
        {
            buttons.Children.Add(cancel);
        }

        var dialog = new ThemedDialogWindow(useAcrylic)
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            DialogContent = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 16,
                MaxWidth = 420,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    buttons,
                },
            },
        };
        var parts = new ConfirmDialogParts(dialog, ok, cancel);
        ok.Click += (_, _) => { parts.Confirmed = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        if (cancelByDefault && showCancel)
        {
            // IsDefault は Enter の既定だけで、初期フォーカスは先頭の OK に付く。Space で破壊的な操作が
            // 押されないよう、開いた時点でキャンセルへフォーカスを移す。
            dialog.Opened += (_, _) => cancel.Focus();
        }

        return parts;
    }
}
