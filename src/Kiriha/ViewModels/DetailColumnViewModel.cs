using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Kiriha.Services;

namespace Kiriha.ViewModels;

public partial class DetailColumnViewModel : ObservableObject
{
    public DetailColumnViewModel(TabViewModel owner, string key, string titleKey)
    {
        Owner = owner;
        Key = key;
        TitleKey = titleKey;
        owner.PropertyChanged += Owner_PropertyChanged;
        LocalizationService.Changed += Localization_Changed;
    }

    public TabViewModel Owner { get; }
    public string Key { get; }

    public string TitleKey { get; }

    public string Title => LocalizationService.Text(TitleKey);

    [ObservableProperty] private bool _isDragging;
    [ObservableProperty] private bool _isDropTarget;

    public bool IsName => Key == SortKeys.Name;

    public double MinimumWidth => IsName ? 50 : 60;

    internal const double MaximumWidth = 2000;

    public double Width
    {
        get => Key switch
        {
            SortKeys.Name => Owner.ColNameWidth,
            SortKeys.Modified => Owner.ColModifiedWidth,
            SortKeys.Created => Owner.ColCreatedWidth,
            SortKeys.Type => Owner.ColTypeWidth,
            SortKeys.Size => Owner.ColSizeWidth,
            SortKeys.Location => Owner.ColLocationWidth,
            _ => 100,
        };
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            value = Math.Clamp(value, MinimumWidth, MaximumWidth);
            switch (Key)
            {
                case SortKeys.Name: Owner.ColNameWidth = value; break;
                case SortKeys.Modified: Owner.ColModifiedWidth = value; break;
                case SortKeys.Created: Owner.ColCreatedWidth = value; break;
                case SortKeys.Type: Owner.ColTypeWidth = value; break;
                case SortKeys.Size: Owner.ColSizeWidth = value; break;
                case SortKeys.Location: Owner.ColLocationWidth = value; break;
            }
        }
    }

    public double DisplayWidth
    {
        get
        {
            if (!IsName)
            {
                return Width;
            }

            var otherVisibleWidths = Owner.DetailColumns
                .Where(column => !column.IsName && column.IsVisible)
                .Sum(column => column.Width);
            return CalculateDisplayWidth(true, Width, MinimumWidth, Owner.DetailLayoutWidth, otherVisibleWidths);
        }
    }

    internal static double CalculateDisplayWidth(
        bool isFlexibleColumn,
        double preferredWidth,
        double minimumWidth,
        double availableWidth,
        double otherVisibleWidths)
        => isFlexibleColumn && double.IsFinite(availableWidth) && availableWidth > 0
            ? Math.Max(minimumWidth, availableWidth - otherVisibleWidths)
            : preferredWidth;

    public bool IsVisible => Key switch
    {
        SortKeys.Name => true,
        SortKeys.Modified => Owner.ShowColModified,
        SortKeys.Created => Owner.ShowColCreated,
        SortKeys.Type => Owner.ShowColType,
        SortKeys.Size => Owner.ShowColSize,
        SortKeys.Location => Owner.IsSearchResults,
        _ => false,
    };

    public string SortGlyph => Key switch
    {
        SortKeys.Name => Owner.NameSortGlyph,
        SortKeys.Modified => Owner.ModifiedSortGlyph,
        SortKeys.Created => Owner.CreatedSortGlyph,
        SortKeys.Type => Owner.TypeSortGlyph,
        SortKeys.Size => Owner.SizeSortGlyph,
        SortKeys.Location => Owner.LocationSortGlyph,
        _ => "",
    };

    private void Owner_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabViewModel.ColNameWidth) or nameof(TabViewModel.ColModifiedWidth)
            or nameof(TabViewModel.ColCreatedWidth) or nameof(TabViewModel.ColTypeWidth) or nameof(TabViewModel.ColSizeWidth)
            or nameof(TabViewModel.ColLocationWidth))
        {
            OnPropertyChanged(nameof(Width));
            OnPropertyChanged(nameof(DisplayWidth));
        }

        if (e.PropertyName is nameof(TabViewModel.ShowColModified) or nameof(TabViewModel.ShowColCreated)
            or nameof(TabViewModel.ShowColType) or nameof(TabViewModel.ShowColSize) or nameof(TabViewModel.IsSearchResults))
        {
            OnPropertyChanged(nameof(IsVisible));
            OnPropertyChanged(nameof(DisplayWidth));
        }

        if (e.PropertyName is nameof(TabViewModel.DetailContentWidth) or nameof(TabViewModel.DetailLayoutWidth))
            OnPropertyChanged(nameof(DisplayWidth));

        if (e.PropertyName is nameof(TabViewModel.SortKey) or nameof(TabViewModel.SortAscendingFlag))
            OnPropertyChanged(nameof(SortGlyph));
    }

    private void Localization_Changed(object? sender, EventArgs e) => OnPropertyChanged(nameof(Title));

    public void Detach()
    {
        Owner.PropertyChanged -= Owner_PropertyChanged;
        LocalizationService.Changed -= Localization_Changed;
    }
}
