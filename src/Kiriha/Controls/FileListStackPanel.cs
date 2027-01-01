using Avalonia.Controls;

namespace Kiriha.Controls;

public sealed class FileListStackPanel : VirtualizingStackPanel
{
    private int _scrollIntoViewDepth;

    protected override Control? ScrollIntoView(int index)
    {
        if (_scrollIntoViewDepth > 0)
        {
            return null;
        }

        _scrollIntoViewDepth++;
        try
        {
            return base.ScrollIntoView(index);
        }
        finally
        {
            _scrollIntoViewDepth--;
        }
    }
}
