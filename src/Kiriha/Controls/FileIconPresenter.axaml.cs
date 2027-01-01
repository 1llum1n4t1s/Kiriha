using Avalonia;
using Avalonia.Controls;
using Kiriha.Models;
using Kiriha.ViewModels;

namespace Kiriha.Controls;

public partial class FileIconPresenter : UserControl
{
    public static readonly StyledProperty<FileSystemEntry?> EntryProperty =
        AvaloniaProperty.Register<FileIconPresenter, FileSystemEntry?>(nameof(Entry));

    public static readonly StyledProperty<TabViewModel?> OwnerProperty =
        AvaloniaProperty.Register<FileIconPresenter, TabViewModel?>(nameof(Owner));

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<FileIconPresenter, double>(nameof(IconSize), 16d);

    public static readonly StyledProperty<double> EmojiFontSizeProperty =
        AvaloniaProperty.Register<FileIconPresenter, double>(nameof(EmojiFontSize), 14d);

    public static readonly StyledProperty<bool> ScaleEmojiProperty =
        AvaloniaProperty.Register<FileIconPresenter, bool>(nameof(ScaleEmoji));

    public FileIconPresenter()
    {
        InitializeComponent();
    }

    public FileSystemEntry? Entry
    {
        get => GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    public TabViewModel? Owner
    {
        get => GetValue(OwnerProperty);
        set => SetValue(OwnerProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public double EmojiFontSize
    {
        get => GetValue(EmojiFontSizeProperty);
        set => SetValue(EmojiFontSizeProperty, value);
    }

    public bool ScaleEmoji
    {
        get => GetValue(ScaleEmojiProperty);
        set => SetValue(ScaleEmojiProperty, value);
    }
}
