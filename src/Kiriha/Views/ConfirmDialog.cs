using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Kiriha.Services;

namespace Kiriha.Views;

/// <summary>確認ダイアログの部品。<see cref="Confirmed"/> は OK を押したときだけ true になる。</summary>
internal sealed class ConfirmDialogParts(ThemedDialogWindow dialog, Button ok, Button cancel, Button? alternative)
{
    public ThemedDialogWindow Dialog { get; } = dialog;

    public Button Ok { get; } = ok;

    public Button Cancel { get; } = cancel;

    /// <summary>OK の隣に出す、もう 1 つの選択肢。</summary>
    public Button? Alternative { get; } = alternative;

    public bool Confirmed { get; set; }

    /// <summary><see cref="Alternative"/> を押したか。</summary>
    public bool AlternativeChosen { get; set; }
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
    /// <paramref name="alternativeText"/> を渡すと、OK とキャンセルの間にもう 1 つの選択肢を出す。
    /// </summary>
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
        var parts = new ConfirmDialogParts(dialog, ok, cancel, alternative);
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
