using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// アドレスバーに打ち込まれた文字列の解決（<see cref="TabViewModel.ResolveTypedPath"/>）。
///
/// 「C: はドライブ直下」はエクスプローラーの挙動であり、.NET の既定とは違う。
/// <c>new DirectoryInfo("C:")</c> はドライブ直下ではなくカレントディレクトリを指すため、
/// ここを素通しすると実行ファイルの場所が開いてしまう（実測で確認済み）。
/// </summary>
public class TypedPathResolutionTests
{
    [Theory]
    [InlineData("C:")]
    [InlineData("c:")]
    [InlineData("D:")]
    public void ドライブ相対表記はドライブ直下になる(string input)
    {
        var resolved = TabViewModel.ResolveTypedPath(input, @"C:\Users\IMT\dev");

        Assert.Equal(input + @"\", resolved);
    }

    /// <summary>
    /// エクスプローラーの「パスのコピー」も Kiriha の「フォルダーのパスをコピー」も、引用符付きで
    /// クリップボードへ入れる。素通しすると <c>Path.GetFullPath</c> は例外にならず
    /// 「表示中フォルダー配下の引用符付き相対パス」を作るため（実測: Windows 11 / .NET 10）、
    /// 存在しないパスとして開けないまま終わる。
    /// </summary>
    [Theory]
    [InlineData(@"""C:\Users\IMT\dev""", @"C:\Users\IMT\dev")]
    [InlineData(@"""C:\Users\IMT\dev\""", @"C:\Users\IMT\dev")]
    [InlineData(@"C:\Users\IMT\dev""", @"C:\Users\IMT\dev")]
    [InlineData(@"""C:""", @"C:\")]
    public void 引用符付きのパスを貼り付けても解決できる(string input, string expected)
        => Assert.Equal(expected, TabViewModel.ResolveTypedPath(input, @"C:\Users"));

    /// <summary>引用符を落としても相対パスの基準は表示中のフォルダーのまま
    /// （プロセスのカレントディレクトリ＝インストール先へ倒れない）。</summary>
    [Fact]
    public void 引用符付きの相対パスも表示中のフォルダーを基準に解決する()
        => Assert.Equal(
            @"C:\Users\IMT\dev\docs",
            TabViewModel.ResolveTypedPath(@"""docs""", @"C:\Users\IMT\dev"));

    [Fact]
    public void 相対パスは表示中のフォルダーを基準に解決する()
    {
        var resolved = TabViewModel.ResolveTypedPath("docs", @"C:\Users\IMT\dev");

        Assert.Equal(@"C:\Users\IMT\dev\docs", resolved);
    }

    [Fact]
    public void 親への相対指定も表示中のフォルダーを基準にする()
    {
        var resolved = TabViewModel.ResolveTypedPath(@"..\Kiriha", @"C:\Users\IMT\dev\Rinkaku");

        Assert.Equal(@"C:\Users\IMT\dev\Kiriha", resolved);
    }

    [Fact]
    public void 絶対パスは正規化されるが指す先は変わらない()
    {
        var resolved = TabViewModel.ResolveTypedPath(@"C:\Users\IMT\dev\Rinkaku\..\Kiriha", @"C:\Users\IMT");

        Assert.Equal(@"C:\Users\IMT\dev\Kiriha", resolved);
    }

    [Fact]
    public void 末尾の区切りは落とすがドライブ直下は保つ()
    {
        Assert.Equal(@"C:\Users\IMT", TabViewModel.ResolveTypedPath(@"C:\Users\IMT\", @"C:\"));
        Assert.Equal(@"C:\", TabViewModel.ResolveTypedPath(@"C:\", @"C:\Users"));
    }

    [Fact]
    public void ドライブ相対表記はドライブ直下へ直す()
    {
        // アドレスバー・起動引数・二重起動の受け渡しが共有する変換。素の GetFullPath だと
        // プロセスのカレントディレクトリ（インストール先）になってしまう経路の予防線。
        Assert.Equal(@"C:\", WindowsPathIdentity.ExpandDriveRelative("C:"));
        Assert.Equal(@"d:\", WindowsPathIdentity.ExpandDriveRelative("d:"));
        // それ以外は素通し
        Assert.Equal(@"C:\Users", WindowsPathIdentity.ExpandDriveRelative(@"C:\Users"));
        Assert.Equal("docs", WindowsPathIdentity.ExpandDriveRelative("docs"));
        Assert.Equal("", WindowsPathIdentity.ExpandDriveRelative(""));
        Assert.Equal("1:", WindowsPathIdentity.ExpandDriveRelative("1:"));
    }

    [Fact]
    public void スラッシュ区切りの入力はバックスラッシュ表記になる()
    {
        Assert.Equal(@"C:\Users\IMT\dev", TabViewModel.ResolveTypedPath("C:/Users/IMT/dev", @"C:\"));
        Assert.Equal(@"C:\Users\IMT\dev", TabViewModel.ResolveTypedPath("IMT/dev", @"C:\Users"));
    }

    [Fact]
    public void PC表示中は相対パスの基準が無くても落ちない()
    {
        var resolved = TabViewModel.ResolveTypedPath("docs", "");

        Assert.True(Path.IsPathFullyQualified(resolved));
    }

    [Fact]
    public void 解決できない文字列はそのまま返す()
    {
        var input = "a\0b";

        Assert.Equal(input, TabViewModel.ResolveTypedPath(input, @"C:\Users\IMT"));
    }
}
