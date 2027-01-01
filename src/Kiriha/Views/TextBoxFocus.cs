using Avalonia.Controls;
using Avalonia.Threading;

namespace Kiriha.Views;

internal static class TextBoxFocus
{
    public static void RunWhenLeft(TextBox box, Action left)
    {
        if (box.ContextFlyout is not { IsOpen: true } menu)
        {
            left();
            return;
        }

        menu.Closed += OnClosed;

        void OnClosed(object? sender, EventArgs e)
        {
            menu.Closed -= OnClosed;
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (!box.IsFocused && TopLevel.GetTopLevel(box) is not null)
                    {
                        RunWhenLeft(box, left);
                    }
                },
                DispatcherPriority.Input);
        }
    }
}
