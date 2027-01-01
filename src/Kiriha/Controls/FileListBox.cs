using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;

namespace Kiriha.Controls;

public sealed class FileListBox : ListBox
{
    static FileListBox()
    {
        ItemsPanelProperty.OverrideDefaultValue<FileListBox>(
            new FuncTemplate<Panel?>(() => new FileListStackPanel()));
    }

    protected override Type StyleKeyOverride => typeof(ListBox);

    protected override bool ShouldTriggerSelection(Visual selectable, KeyEventArgs eventArgs)
        => eventArgs.Key != Key.Enter && base.ShouldTriggerSelection(selectable, eventArgs);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            && e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home)
        {
            return;
        }

        base.OnKeyDown(e);
    }
}
