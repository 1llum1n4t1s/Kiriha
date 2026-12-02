using Kiriha.Models;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>アセットを読まず、テスト用のマニフェストを渡して解決順だけを検証する。</summary>
public sealed class MaterialIconServiceResolveIconKeyTests
{
    private static MaterialIconManifest Manifest() => new()
    {
        DefaultFile = "default-file",
        DefaultFolder = "default-folder",
        FileExtensions = { ["txt"] = "ext-txt", ["md"] = "ext-md" },
        FileNames = { ["Makefile"] = "name-Makefile", ["readme.md"] = "name-readme" },
        FolderNames = { ["src"] = "folder-src" },
        LightFileExtensions = { ["txt"] = "light-ext-txt" },
        LightFileNames = { ["Makefile"] = "light-name-Makefile", ["license"] = "light-name-license" },
        LightFolderNames = { ["src"] = "light-folder-src" },
    };

    [Fact]
    public void 名前に一致しないフォルダーは既定のフォルダーになる()
    {
        Assert.Equal("default-folder", MaterialIconService.ResolveIconKey(Manifest(), "other", true, false));
    }

    [Fact]
    public void フォルダー名は大文字小文字を区別せず一致する()
    {
        Assert.Equal("folder-src", MaterialIconService.ResolveIconKey(Manifest(), "SRC", true, false));
    }

    [Fact]
    public void ライト優先ならライト専用のフォルダーを選ぶ()
    {
        Assert.Equal("light-folder-src", MaterialIconService.ResolveIconKey(Manifest(), "src", true, true));
    }

    [Fact]
    public void ライト優先でもライト専用が無いフォルダーは通常のものを選ぶ()
    {
        var manifest = Manifest();
        manifest.FolderNames["docs"] = "folder-docs";

        Assert.Equal("folder-docs", MaterialIconService.ResolveIconKey(manifest, "docs", true, true));
    }

    [Fact]
    public void ファイル名の完全一致を拡張子より優先する()
    {
        Assert.Equal("name-readme", MaterialIconService.ResolveIconKey(Manifest(), "readme.md", false, false));
    }

    [Fact]
    public void ファイル名は小文字へ直した名前でも一致する()
    {
        Assert.Equal("name-readme", MaterialIconService.ResolveIconKey(Manifest(), "README.MD", false, false));
    }

    [Fact]
    public void ライト優先ならライト専用のファイル名を通常のファイル名より優先する()
    {
        Assert.Equal("light-name-Makefile", MaterialIconService.ResolveIconKey(Manifest(), "Makefile", false, true));
    }

    [Fact]
    public void ライト専用のファイル名も小文字へ直した名前で一致する()
    {
        Assert.Equal("light-name-license", MaterialIconService.ResolveIconKey(Manifest(), "LICENSE", false, true));
    }

    [Fact]
    public void ライト専用のファイル名はライト優先でなければ使わない()
    {
        Assert.Equal("name-Makefile", MaterialIconService.ResolveIconKey(Manifest(), "Makefile", false, false));
    }

    [Fact]
    public void 拡張子は大文字でも一致する()
    {
        Assert.Equal("ext-txt", MaterialIconService.ResolveIconKey(Manifest(), "notes.TXT", false, false));
    }

    [Fact]
    public void ライト優先ならライト専用の拡張子を選ぶ()
    {
        Assert.Equal("light-ext-txt", MaterialIconService.ResolveIconKey(Manifest(), "notes.txt", false, true));
    }

    [Fact]
    public void ライト優先でもライト専用が無い拡張子は通常のものを選ぶ()
    {
        Assert.Equal("ext-md", MaterialIconService.ResolveIconKey(Manifest(), "notes.md", false, true));
    }

    [Fact]
    public void どれにも一致しないファイルは既定のファイルになる()
    {
        Assert.Equal("default-file", MaterialIconService.ResolveIconKey(Manifest(), "data.unknown", false, false));
    }

    [Fact]
    public void 拡張子の無いファイルは既定のファイルになる()
    {
        Assert.Equal("default-file", MaterialIconService.ResolveIconKey(Manifest(), "noextension", false, false));
    }

    [Fact]
    public void 拡張子だけの隠しファイル名は拡張子として扱う()
    {
        var manifest = Manifest();
        manifest.FileExtensions["gitignore"] = "ext-gitignore";

        Assert.Equal("ext-gitignore", MaterialIconService.ResolveIconKey(manifest, ".gitignore", false, false));
    }
}
