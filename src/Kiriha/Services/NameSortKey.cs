using System.Globalization;

namespace Kiriha.Services;

/// <summary>
/// エクスプローラーに近い名前順（数字の並びは数値として比べ、大小を区別しない）の並べ替えキー。
/// 文字列どうしの比較は丸数字などで順序が循環し得るので、項目ごとに 1 回作ったキーを比べる。
/// </summary>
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
        // 先頭の 0 だけが違う名前などは、元の順に依存しないよう文字として比べる。
        return result != 0 ? result : SortKey.Compare(Plain, other.Plain);
    }

    /// <summary>同値のときだけ要るので、そのときに作る。</summary>
    private SortKey Plain => _plain ??= _culture.GetSortKey(_name, CompareOptions.IgnoreCase);
}
