using System.IO.Enumeration;

namespace Kiriha.Services;

/// <summary>
/// 検索語と項目名の照合（大文字小文字を区別しない）。
/// 検索語に「*」か「?」があればワイルドカードとして名前全体と照合し（「*.txt」は .txt で終わる名前、「rep*」は rep で始まる名前）、
/// 無ければ名前の部分一致にする。Windows の名前には「*」「?」が使えないので、両者が衝突することはない。
/// </summary>
internal readonly struct SearchNameMatcher
{
    private readonly string _query;
    private readonly bool _isWildcard;

    public SearchNameMatcher(string query)
    {
        _query = query;
        _isWildcard = query.AsSpan().IndexOfAny('*', '?') >= 0;
    }

    /// <summary>検索語がワイルドカードを含むか。</summary>
    public bool IsWildcard => _isWildcard;

    /// <summary><paramref name="name"/> が検索語に一致するか。</summary>
    public bool IsMatch(ReadOnlySpan<char> name) => _isWildcard
        ? FileSystemName.MatchesSimpleExpression(_query, name, ignoreCase: true)
        : name.Contains(_query, StringComparison.OrdinalIgnoreCase);
}
