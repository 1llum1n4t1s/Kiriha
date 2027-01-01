using System.Globalization;

namespace Kiriha.Services;

internal sealed class NameSortKey : IComparable<NameSortKey>
{
    private readonly CompareInfo _culture;
    private readonly string _name;
    private readonly SortKey _natural;
    private SortKey? _plain;

    private NameSortKey(string name)
    {
        _culture = CultureInfo.CurrentCulture.CompareInfo;
        _name = name;
        _natural = _culture.GetSortKey(name, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
    }

    public static NameSortKey? Create(string? name) => name is null ? null : new NameSortKey(name);

    public int CompareTo(NameSortKey? other)
    {
        if (other is null) return 1;
        var result = SortKey.Compare(_natural, other._natural);
        return result != 0 ? result : SortKey.Compare(Plain, other.Plain);
    }

    private SortKey Plain => _plain ??= _culture.GetSortKey(_name, CompareOptions.IgnoreCase);
}
