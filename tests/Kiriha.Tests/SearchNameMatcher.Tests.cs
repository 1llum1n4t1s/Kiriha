using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>検索語と名前の照合（<see cref="SearchNameMatcher"/>）。</summary>
public sealed class SearchNameMatcherTests
{
    [Theory]
    [InlineData("port", "Report.txt", true)]
    [InlineData("PORT", "report.txt", true)]
    [InlineData("xyz", "Report.txt", false)]
    public void ワイルドカードの無い語は大文字小文字を区別せず部分一致する(string query, string name, bool expected)
    {
        Assert.Equal(expected, new SearchNameMatcher(query).IsMatch(name));
    }

    [Theory]
    [InlineData("*.txt", "memo.TXT", true)]
    [InlineData("*.txt", "memo.txt.bak", false)]
    [InlineData("rep*", "Report.docx", true)]
    [InlineData("rep*", "old report.docx", false)]
    [InlineData("*port*", "old report.docx", true)]
    [InlineData("file?.log", "file1.log", true)]
    [InlineData("file?.log", "file10.log", false)]
    [InlineData("*", "anything", true)]
    public void ワイルドカードを含む語は名前全体と照合する(string query, string name, bool expected)
    {
        Assert.Equal(expected, new SearchNameMatcher(query).IsMatch(name));
    }
}
