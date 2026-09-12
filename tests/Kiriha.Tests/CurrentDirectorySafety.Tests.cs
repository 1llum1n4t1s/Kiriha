using Xunit;

namespace Kiriha.Tests;

[CollectionDefinition(CurrentDirectoryCollection.Name, DisableParallelization = true)]
public sealed class CurrentDirectoryCollectionDefinition;

internal static class CurrentDirectoryCollection
{
    public const string Name = "Process current directory";
}

[Collection(CurrentDirectoryCollection.Name)]
public sealed class CurrentDirectorySafetyTests
{
    [Fact]
    public void 通常起動ではプロセスのカレントディレクトリをインストール先外へ移すこと()
    {
        var original = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = AppContext.BaseDirectory;

            Program.MoveCurrentDirectoryOutsideInstallTree();

            var current = Path.GetFullPath(Environment.CurrentDirectory);
            var appBase = Path.GetFullPath(AppContext.BaseDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Assert.False(current.Equals(appBase, StringComparison.OrdinalIgnoreCase));
            Assert.False(current.StartsWith(appBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.CurrentDirectory = original;
        }
    }

    [Fact]
    public void インストール先外の候補をカレントディレクトリに選ぶこと()
    {
        using var temp = new TempDirectory("current-directory");
        var appBase = Directory.CreateDirectory(
            Path.Combine(temp.CreateSubDirectory("install"), "current")).FullName;
        var userProfile = temp.CreateSubDirectory("profile");

        var selected = Program.SelectSafeCurrentDirectory(
            appBase,
            appBase,
            Path.Combine(appBase, "child"),
            userProfile);

        Assert.Equal(Path.GetFullPath(userProfile), selected);
    }

    [Fact]
    public void ユーザーフォルダーが無ければ一時フォルダーを選ぶこと()
    {
        using var temp = new TempDirectory("current-directory-fallback");
        var appBase = Directory.CreateDirectory(
            Path.Combine(temp.CreateSubDirectory("install"), "current")).FullName;
        var temporaryDirectory = temp.CreateSubDirectory("temporary");

        var selected = Program.SelectSafeCurrentDirectory(
            appBase,
            temp.Combine("missing-profile"),
            temporaryDirectory);

        Assert.Equal(Path.GetFullPath(temporaryDirectory), selected);
    }

    [Fact]
    public void インストール先外の候補が無ければ失敗すること()
    {
        using var temp = new TempDirectory("current-directory-missing");
        var appBase = Directory.CreateDirectory(
            Path.Combine(temp.CreateSubDirectory("install"), "current")).FullName;

        Assert.Throws<DirectoryNotFoundException>(() =>
            Program.SelectSafeCurrentDirectory(
                appBase,
                appBase,
                temp.Combine("missing")));
    }
}
