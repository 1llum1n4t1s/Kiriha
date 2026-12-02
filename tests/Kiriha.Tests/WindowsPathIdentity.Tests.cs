using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// パス同一性の正本（<see cref="WindowsPathIdentity"/>）。タブ重複判定・選択復元・フォルダー監視キーが
/// すべてここに依存するため、正規化の極端入力と同一視・別扱いの判定を確かめる。
/// </summary>
public class WindowsPathIdentityTests
{
    /// @severity=high
    /// @description 区切りを \ へ統一 → 連続区切りを畳む → 末尾区切りを除去。ルートの区切りは維持する
    [Theory]
    [InlineData(@"C:\Users\", @"C:\Users")]
    [InlineData(@"C:\Users", @"C:\Users")]
    [InlineData("C:/Users/", @"C:\Users")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData("C:", "C:")]
    [InlineData("C:/", @"C:\")]
    [InlineData(@"C:\Users\\", @"C:\Users")]
    [InlineData(@"C:\a\\\b\", @"C:\a\b")]
    [InlineData("C:/a//b/", @"C:\a\b")]
    [InlineData(@"\\\server\share", @"\\server\share")]
    [InlineData(@"\a\\b", @"\a\b")]
    [InlineData(@"\\?\Volume{x}\a", @"\\?\Volume{x}\a")]
    [InlineData(@"\\", @"\\")]
    public void 区切りを統一して連続区切りを畳み末尾区切りを除去すること(string input, string expected)
        => Assert.Equal(expected, WindowsPathIdentity.Normalize(input));

    /// @severity=med
    [Fact]
    public void UNC共有ルートは末尾区切りが除去されること()
    {
        Assert.Equal(@"\\server\share", WindowsPathIdentity.Normalize(@"\\server\share\"));
        Assert.Equal(@"\\server\share", WindowsPathIdentity.Normalize(@"\\server\share"));
        Assert.True(WindowsPathIdentity.Instance.Equals(@"\\server\share\", @"\\SERVER\Share"));
    }

    /// @severity=med
    [Fact]
    public void nullと空文字とComputerPathは等しいこと()
    {
        var comparer = WindowsPathIdentity.Instance;
        Assert.True(comparer.Equals(null, ""));
        Assert.True(comparer.Equals(null, null));
        Assert.True(comparer.Equals("", FileSystemService.ComputerPath));
        Assert.True(comparer.Equals(null, FileSystemService.ComputerPath));
        Assert.False(comparer.Equals(null, @"C:\"));
    }

    /// @severity=high
    /// @description Path.TrimEndingDirectorySeparator はルートをトリムしないため別扱いになる（現挙動の固定）
    [Fact]
    public void ドライブルートは末尾区切りの有無で別扱いになること()
        => Assert.False(WindowsPathIdentity.Instance.Equals(@"C:\", "C:"));

    [Fact]
    public void 異なるフォルダーのとき別のパスと判定すること()
    {
        Assert.False(WindowsPathIdentity.Instance.Equals(@"C:\Temp\Work", @"C:\Temp\Work2"));
        Assert.False(WindowsPathIdentity.Instance.Equals(@"C:\Temp", @"D:\Temp"));
    }

    /// @severity=high
    [Theory]
    [InlineData(@"C:\Users\Public", @"c:\users\public")]
    [InlineData(@"C:\Users\", @"C:\USERS")]
    public void 大小文字と末尾区切りの差を無視して同一視されること(string left, string right)
    {
        var comparer = WindowsPathIdentity.Instance;
        Assert.True(comparer.Equals(left, right));
        Assert.Equal(comparer.GetHashCode(left), comparer.GetHashCode(right));
    }

    /// @severity=high
    /// @description 同じフォルダーを指す表記揺れ（区切り種類・連続区切り）は同一視され、ハッシュも一致すること。
    /// 同一視されないと同じフォルダーが別タブ・別監視キー・別フォルダー別設定として扱われてしまう
    [Theory]
    [InlineData("C:/Users", @"C:\Users")]
    [InlineData(@"C:\a\\b", "c:/A/B/")]
    public void 区切り種類の差と連続区切りも同一視されること(string left, string right)
    {
        var comparer = WindowsPathIdentity.Instance;
        Assert.True(comparer.Equals(left, right));
        Assert.Equal(comparer.GetHashCode(left), comparer.GetHashCode(right));
    }

    /// @severity=med
    /// @description UNC の先頭 \\ は意味を持つので畳まない
    [Fact]
    public void UNCの先頭の二重区切りは畳まれないこと()
    {
        Assert.Equal(@"\\server\share", WindowsPathIdentity.Normalize(@"\\server\\share\"));
        Assert.Equal(@"\\server\share", WindowsPathIdentity.Normalize("//server/share/"));
    }

    [Fact]
    public void 同一親フォルダーの表記揺れを許可すること()
    {
        var actual = WindowsPathIdentity.HaveSameParentDirectory(
            [@"C:\Work\one.txt", @"c:/work/two.txt"]);

        Assert.True(actual);
    }

    [Theory]
    [InlineData(@"C:\Work\one.txt", @"C:\Other\two.txt")]
    [InlineData(@"C:\", @"D:\")]
    public void 親フォルダーが異なる複数項目はシェルメニューから除外すること(string first, string second)
    {
        var actual = WindowsPathIdentity.HaveSameParentDirectory([first, second]);

        Assert.False(actual);
    }

    [Fact]
    public void 単一のシェル名前空間項目は従来どおり許可すること()
    {
        var actual = WindowsPathIdentity.HaveSameParentDirectory([@"::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"]);

        Assert.True(actual);
    }

    [Fact]
    public void 項目が無いときは同一親とみなさないこと()
        => Assert.False(WindowsPathIdentity.HaveSameParentDirectory([]));

    [Fact]
    public void ドライブ直下の複数項目は同一親として許可すること()
        => Assert.True(WindowsPathIdentity.HaveSameParentDirectory([@"C:\a.txt", @"C:\b.txt"]));

    [Fact]
    public void 引用符付きの項目も同一親として比較すること()
        => Assert.True(WindowsPathIdentity.HaveSameParentDirectory(["\"C:\\Work\\one.txt\"", @"C:\Work\two.txt"]));

    [Fact]
    public void 三つ目の項目だけ親が異なる場合も除外すること()
        => Assert.False(WindowsPathIdentity.HaveSameParentDirectory(
            [@"C:\Work\a.txt", @"C:\Work\b.txt", @"C:\Other\c.txt"]));

    [Theory]
    [InlineData(@"C:\Work\a.txt", "-flag")]
    [InlineData(@"C:\Work\a.txt", "")]
    [InlineData("-flag", @"C:\Work\a.txt")]
    public void 絶対パスへ直せない項目を含むときは除外すること(string first, string second)
        => Assert.False(WindowsPathIdentity.HaveSameParentDirectory([first, second]));

    [Theory]
    [InlineData(@"C:\a.txt", @"C:\")]
    [InlineData(@"C:\", @"C:\a.txt")]
    [InlineData(@"\\server\share", @"\\server\share")]
    public void 親を持たないルートを含むときは除外すること(string first, string second)
        => Assert.False(WindowsPathIdentity.HaveSameParentDirectory([first, second]));
}
