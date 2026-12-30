using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Kiriha.Services;

namespace Kiriha.Views;

/// <summary>名前入力専用ダイアログ。OK は入力値、キャンセル・Esc・×は null を返す。</summary>
internal sealed class TextInputDialog : ThemedDialogWindow
{
    internal TextInputDialog(string title, string initial, int selectionLength, bool useAcrylic) : base(useAcrylic)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var input = new TextBox { Text = initial, CornerRadius = new CornerRadius(10) };
        Avalonia.Automation.AutomationProperties.SetName(input, title);
        var ok = new Button { Content = "OK", MinWidth = 100, IsDefault = true };
        var cancel = new Button
        {
            Content = LocalizationService.Text("Text.Common.Cancel"),
            MinWidth = 100,
            IsCancel = true,
        };
        ok.Click += (_, _) => Close(input.Text ?? string.Empty);
        cancel.Click += (_, _) => Close(null);

        DialogContent = input;
        DialogActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { ok, cancel },
        };

        var length = Math.Clamp(selectionLength, 0, initial.Length);
        Opened += (_, _) =>
        {
            input.Focus();
            input.SelectionStart = 0;
            input.SelectionEnd = length;
        };
    }
}
