using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Kiriha.Models;

public sealed partial class BookmarkNode : ObservableObject
{
    public string Name { get; set; } = "";

    private string? _path;

    public string? Path
    {
        get => _path;
        set
        {
            if (_path == value)
            {
                return;
            }

            _path = value;
            ResolvedDisplayName = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(TooltipText));
        }
    }

    public List<BookmarkNode>? Children { get; set; }

    public bool IsFolder => Children is not null;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string? _resolvedDisplayName;

    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            if (Path is not { Length: > 0 } path)
            {
                return Name;
            }

            if (ResolvedDisplayName is { Length: > 0 } resolved)
            {
                return resolved;
            }

            return System.IO.Path.GetFileName(path.TrimEnd(System.IO.Path.DirectorySeparatorChar))
                is { Length: > 0 } name ? name : path;
        }
    }

    [JsonIgnore]
    public string TooltipText => Path is { Length: > 0 } path ? path : DisplayName;

    [ObservableProperty]
    [property: JsonIgnore]
    private string _icon = "📁";

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(HasIconImage))]
    private Avalonia.Media.IImage? _iconImage;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _ownsIconImage;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isDirectoryTarget = true;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isExpanded;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(IsDropBefore))]
    [NotifyPropertyChangedFor(nameof(IsDropAfter))]
    [NotifyPropertyChangedFor(nameof(IsDropInto))]
    private BookmarkDropMark _dropMark;

    [JsonIgnore]
    public bool IsDropBefore => DropMark == BookmarkDropMark.Before;

    [JsonIgnore]
    public bool IsDropAfter => DropMark == BookmarkDropMark.After;

    [JsonIgnore]
    public bool IsDropInto => DropMark == BookmarkDropMark.Into;

    [JsonIgnore]
    public bool HasIconImage => IconImage is not null;

    public void SetIcon(string icon, Avalonia.Media.IImage? image, bool ownsImage, bool isDirectory)
    {
        IsDirectoryTarget = isDirectory;
        if (OwnsIconImage && IconImage is Avalonia.Media.Imaging.Bitmap bitmap && !ReferenceEquals(bitmap, image))
        {
            bitmap.Dispose();
        }

        Icon = icon;
        IconImage = image;
        OwnsIconImage = ownsImage && image is not null;
    }
}
