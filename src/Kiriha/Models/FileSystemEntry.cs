using CommunityToolkit.Mvvm.ComponentModel;
using Kiriha.Services;

namespace Kiriha.Models;

public partial class FileSystemEntry : ObservableObject
{
    public required string Name { get; init; }

    public required string DisplayName { get; init; }

    public required string FullPath { get => _fullPath; init => _fullPath = value; }

    private string _fullPath = "";

    public required bool IsDirectory { get; init; }

    public bool IsDrive { get; init; }

    public string Location { get => _location; init => _location = value; }

    private string _location = "";

    public void AlignFolderCase(string folder)
    {
        var length = folder.TrimEnd(Path.DirectorySeparatorChar).Length;
        if (Align(ref _location, orSelf: true) | Align(ref _fullPath, orSelf: false))
        {
            OnPropertyChanged(nameof(FullPath));
            OnPropertyChanged(nameof(Location));
            OnPropertyChanged(nameof(RowTooltip));
        }

        bool Align(ref string path, bool orSelf)
        {
            if (length == 0 || !path.AsSpan().StartsWith(folder.AsSpan(0, length), StringComparison.OrdinalIgnoreCase)
                || (path.Length == length ? !orSelf : path[length] != Path.DirectorySeparatorChar)
                || path.AsSpan(0, length).SequenceEqual(folder.AsSpan(0, length)))
            {
                return false;
            }

            path = string.Concat(folder.AsSpan(0, length), path.AsSpan(length));
            return true;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText), nameof(HasSizeText), nameof(RowTooltip))]
    private long? _size;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModifiedText), nameof(RowTooltip))]
    private DateTime? _modified;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CreatedText))]
    private DateTime? _created;

    [ObservableProperty]
    private double _driveUsedPercent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowOpacity))]
    private bool _isHidden;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowOpacity))]
    private bool _isCut;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail), nameof(HasNoThumbnail))]
    private Avalonia.Media.Imaging.Bitmap? _thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    public bool HasNoThumbnail => Thumbnail is null;

    public bool IsThumbnailFinal { get; private set; }

    public void SetThumbnail(Avalonia.Media.Imaging.Bitmap bitmap, bool isFinal)
    {
        var previous = Thumbnail;
        Thumbnail = bitmap;
        IsThumbnailFinal = isFinal;
        if (!ReferenceEquals(previous, bitmap))
        {
            previous?.Dispose();
        }
    }

    public void MarkThumbnailFinal() => IsThumbnailFinal = true;

    public void DisposeThumbnail()
    {
        Thumbnail?.Dispose();
        Thumbnail = null;
        IsThumbnailFinal = false;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaterialIcon))]
    private string _materialIconKey = "";

    public Avalonia.Media.IImage? MaterialIcon
        => IsDrive || MaterialIconKey.Length == 0 ? null : Services.MaterialIconService.GetImage(MaterialIconKey);

    [ObservableProperty]
    private Avalonia.Media.Imaging.Bitmap? _windowsIcon;

    private bool _windowsIconIsShared;

    public void SetWindowsIcon(Avalonia.Media.Imaging.Bitmap bitmap, bool isShared)
    {
        _windowsIconIsShared = isShared;
        WindowsIcon = bitmap;
    }

    public void DisposeWindowsIcon()
    {
        if (!_windowsIconIsShared)
        {
            WindowsIcon?.Dispose();
        }

        WindowsIcon = null;
        _windowsIconIsShared = false;
    }

    public bool IsSameRowAs(FileSystemEntry other)
        => IsDirectory == other.IsDirectory
           && IsDrive == other.IsDrive
           && Name == other.Name
           && DisplayName == other.DisplayName;

    public bool UpdateFrom(FileSystemEntry fresh)
    {
        var contentChanged = Size != fresh.Size || Modified != fresh.Modified;
        Size = fresh.Size;
        Modified = fresh.Modified;
        Created = fresh.Created;
        IsHidden = fresh.IsHidden;
        IsCut = fresh.IsCut;
        DriveUsedPercent = fresh.DriveUsedPercent;
        SizeTextOverride = fresh.SizeTextOverride;
        DriveFormat = fresh.DriveFormat;
        MaterialIconKey = fresh.MaterialIconKey;
        return contentChanged;
    }

    public void InvalidateThumbnail()
    {
        ThumbnailVersion++;
        IsThumbnailFinal = false;
    }

    public int ThumbnailVersion { get; private set; }

    public void UpdateMaterialIconKey(bool enabled, bool preferLight)
        => MaterialIconKey = enabled && !IsDrive
            ? Services.MaterialIconService.ResolveIconKey(Name, IsDirectory, preferLight)
            : "";

    public double RowOpacity => IsCut ? 0.45 : IsHidden ? 0.6 : 1.0;

    public string Icon => _icon ??= ResolveEmojiIcon(Name, IsDirectory, IsDrive);

    private string? _icon;

    public static string ResolveEmojiIcon(string name, bool isDirectory, bool isDrive = false)
    {
        {
            if (isDrive) return "💾";
            if (isDirectory) return "📁";

            var extension = Path.GetExtension(name.AsSpan());
            if (extension.Length > 16) return "📄";
            Span<char> lower = stackalloc char[16];
            var length = extension.ToLowerInvariant(lower);
            return (ReadOnlySpan<char>)lower[..length] switch
            {
                ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".ico" or ".svg" => "🖼",
                ".3fr" or ".ari" or ".arw" or ".bay" or ".cap" or ".cr2" or ".cr3" or ".crw"
                    or ".dcr" or ".dcs" or ".dng" or ".drf" or ".eip" or ".erf" or ".fff" or ".gpr"
                    or ".iiq" or ".k25" or ".kdc" or ".mef" or ".mos" or ".mrw" or ".nef" or ".nrw"
                    or ".orf" or ".pef" or ".ptx" or ".pxn" or ".raf" or ".raw" or ".rw2" or ".rwl"
                    or ".rwz" or ".sr2" or ".srf" or ".srw" or ".x3f" => "📷",
                ".mp3" or ".wav" or ".flac" or ".m4a" or ".ogg" or ".aac" or ".wma" => "🎵",
                ".mp4" or ".m4v" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm"
                    or ".mpg" or ".mpeg" or ".mts" or ".m2ts" => "🎬",
                ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".xz" or ".cab" => "🗜",
                ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" => "⚙",
                ".pdf" => "📕",
                ".doc" or ".docx" => "📘",
                ".xls" or ".xlsx" or ".csv" => "📗",
                ".ppt" or ".pptx" => "📙",
                ".txt" or ".md" or ".log" or ".ini" or ".json" or ".xml" or ".yaml" or ".yml" => "📄",
                ".cs" or ".js" or ".ts" or ".py" or ".rs" or ".cpp" or ".c" or ".h" or ".java" or ".html" or ".css" => "📜",
                ".lnk" => "🔗",
                ".ttf" or ".otf" or ".woff" or ".woff2" => "🔤",
                _ => "📄",
            };
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText), nameof(HasSizeText), nameof(RowTooltip))]
    private string? _sizeTextOverride;

    public string SizeText => SizeTextOverride ?? (Size is not { } size ? "" : FormatSize(size));

    public bool HasSizeText => SizeTextOverride is { } text ? text.Length > 0 : Size.HasValue;

    public string SortName => IsDrive ? FullPath : Name;

    internal NameSortKey? NameSortKey => _nameSortKey ??= Services.NameSortKey.Create(SortName);

    private NameSortKey? _nameSortKey;

    public string ModifiedText => Modified?.ToString("g", System.Globalization.CultureInfo.CurrentCulture) ?? "";

    public string CreatedText => Created?.ToString("g", System.Globalization.CultureInfo.CurrentCulture) ?? "";

    public string RowTooltip
        => $"{Name}\n" + LocalizationService.Text("Text.Tooltip.Type", TypeText)
           + (Size is { } s ? "\n" + LocalizationService.Text("Text.Tooltip.Size", FormatSize(s)) : "")
           + (Modified is { } m
               ? "\n" + LocalizationService.Text(
                   "Text.Tooltip.Modified", m.ToString("G", System.Globalization.CultureInfo.CurrentCulture))
               : "")
           + (Location.Length > 0 ? "\n" + LocalizationService.Text("Text.Tooltip.Location", FullPath) : "");

    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(TypeText));
        OnPropertyChanged(nameof(RowTooltip));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TypeText), nameof(RowTooltip))]
    private string? _driveFormat;

    public string TypeText
    {
        get
        {
            if (IsDrive)
            {
                return DriveFormat is { Length: > 0 } fmt
                    ? LocalizationService.Text("Text.Type.LocalDiskFormat", fmt)
                    : LocalizationService.Text("Text.Type.LocalDisk");
            }

            if (IsDirectory) return LocalizationService.Text("Text.Type.FileFolder");
            var ext = Path.GetExtension(Name);
            return string.IsNullOrEmpty(ext)
                ? LocalizationService.Text("Text.Type.File")
                : LocalizationService.Text("Text.Type.ExtFile", ext.TrimStart('.').ToUpperInvariant());
        }
    }

    public static string FormatSize(long size)
    {
        return size switch
        {
            < 1024 => $"{size:#,##0} B",
            < 1024 * 1024 => $"{TruncateTo(size / 1024.0, 1):#,##0.#} KB",
            < 1024L * 1024 * 1024 => $"{TruncateTo(size / (1024.0 * 1024), 1):#,##0.#} MB",
            _ => $"{TruncateTo(size / (1024.0 * 1024 * 1024), 2):#,##0.##} GB",
        };
    }

    private static double TruncateTo(double value, int decimals)
    {
        var scale = Math.Pow(10, decimals);
        return Math.Truncate(value * scale) / scale;
    }
}
