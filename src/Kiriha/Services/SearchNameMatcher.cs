using System.IO.Enumeration;

namespace Kiriha.Services;

internal readonly struct SearchNameMatcher
{
    private readonly string _query;
    private readonly bool _isWildcard;

    public SearchNameMatcher(string query)
    {
        _query = query;
        _isWildcard = query.AsSpan().IndexOfAny('*', '?') >= 0;
    }

    public bool IsMatch(ReadOnlySpan<char> name) => _isWildcard
        ? FileSystemName.MatchesSimpleExpression(_query, name, ignoreCase: true)
        : name.Contains(_query, StringComparison.OrdinalIgnoreCase);
}
