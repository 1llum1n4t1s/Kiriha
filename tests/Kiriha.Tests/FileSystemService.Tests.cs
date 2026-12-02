using Kiriha.Models;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// フォルダー列挙（<see cref="FileSystemService.GetEntries"/>）。実際に一時ディレクトリを作って検証する
/// （実ユーザーのデータには触れない）。属性付きファイルの列挙は Explorer パリティを確かめる。
/// </summary>
public class FileSystemServiceTests
{
    [Fact]
    public void 通常のフォルダーを列挙するとフォルダーがファイルより先に並ぶこと()
    {
        using var temp = new TempDirectory("enumerate");
        temp.CreateSubDirectory("sub1");
        temp.CreateSubDirectory("sub2");
        temp.CreateFile("memo.txt", size: 10);

        var entries = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowExtensions = true });

        Assert.Equal(3, entries.Count);
        Assert.Equal(new[] { true, true, false }, entries.Select(x => x.IsDirectory));
        Assert.Equal("memo.txt", entries[2].Name);
        Assert.Equal(10L, entries[2].Size);
        Assert.Equal(temp.Combine("memo.txt"), entries[2].FullPath);
        Assert.Null(entries[0].Size);
    }

    [Fact]
    public void ShowHiddenがONのときだけ隠し項目を含めること()
    {
        using var temp = new TempDirectory("hidden");
        temp.CreateFile("visible.txt");
        temp.CreateFile("secret.txt", hidden: true);
        temp.CreateSubDirectory("hiddenDir", hidden: true);

        var without = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowHidden = false, ShowExtensions = true });
        var with = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowHidden = true, ShowExtensions = true });

        Assert.Equal(new[] { "visible.txt" }, without.Select(x => x.Name));
        Assert.Equal(
            new[] { "hiddenDir", "secret.txt", "visible.txt" },
            with.Select(x => x.Name).Order(StringComparer.OrdinalIgnoreCase));
        Assert.True(with.Single(x => x.Name == "secret.txt").IsHidden);
    }

    [Fact]
    public void ShowExtensionsがOFFのとき表示名だけ拡張子なしになること()
    {
        using var temp = new TempDirectory("extension");
        temp.CreateFile("report.final.txt");

        var hiddenExt = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowExtensions = false }).Single();
        var shownExt = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowExtensions = true }).Single();

        Assert.Equal("report.final.txt", hiddenExt.Name);
        Assert.Equal("report.final", hiddenExt.DisplayName);
        Assert.Equal("report.final.txt", shownExt.DisplayName);
    }

    [Fact]
    public void ComputerPathを渡すとドライブ一覧を返すこと()
        => CultureScope.With("", () =>
        {
            var entries = FileSystemService.GetEntries(FileSystemService.ComputerPath, new ShellOptions());

            Assert.NotEmpty(entries);
            Assert.All(entries, x =>
            {
                Assert.True(x.IsDrive);
                Assert.True(x.IsDirectory);
                // 「空き領域 180 GB/475 GB」形式。単位付きの数値は Windows の
                // StrFormatByteSize が作るのでここでは書式だけ確かめる。
                Assert.StartsWith("空き領域 ", x.SizeText);
                Assert.Contains("/", x.SizeText);
                Assert.InRange(x.DriveUsedPercent, 0.0, 100.0);
            });
            Assert.Contains(
                entries,
                x => string.Equals(x.FullPath, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase));
        });

    /// @severity=high
    [Fact]
    public void 隠し属性とシステム属性の両方が付いたファイルは表示設定でも列挙されないこと()
    {
        using var temp = new TempDirectory("hidden-system-file");
        temp.CreateFile("ふつう.txt");
        var protectedFile = temp.CreateFile("desktop.ini");
        File.SetAttributes(protectedFile, File.GetAttributes(protectedFile) | FileAttributes.Hidden | FileAttributes.System);

        var entries = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowHidden = true, ShowExtensions = true });

        Assert.Equal(new[] { "ふつう.txt" }, entries.Select(e => e.Name));
    }

    /// @severity=high
    [Fact]
    public void 隠し属性とシステム属性の両方が付いたフォルダーは表示設定でも列挙されないこと()
    {
        using var temp = new TempDirectory("hidden-system-dir");
        temp.CreateSubDirectory("ふつうフォルダー");
        var protectedDir = temp.CreateSubDirectory("My Music");
        new DirectoryInfo(protectedDir).Attributes |= FileAttributes.Hidden | FileAttributes.System;

        var entries = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowHidden = true });

        Assert.Equal(new[] { "ふつうフォルダー" }, entries.Select(e => e.Name));
    }

    /// @severity=med
    [Fact]
    public void 拡張子非表示でもドットで始まるファイル名は空にならないこと()
    {
        using var temp = new TempDirectory("dotfile");
        temp.CreateFile(".gitignore");

        var entries = FileSystemService.GetEntries(temp.Root, new ShellOptions { ShowExtensions = false });

        Assert.Equal(".gitignore", Assert.Single(entries).DisplayName);
    }

    /// @severity=med
    /// @description 「例外を投げない」契約ではなく、TabViewModel が捕捉して案内を出す分担を固定する
    [Fact]
    public void 存在しないフォルダーではDirectoryNotFoundExceptionを投げること()
    {
        using var temp = new TempDirectory("missing");

        Assert.Throws<DirectoryNotFoundException>(
            () => FileSystemService.GetEntries(temp.Combine("消えたフォルダー"), new ShellOptions()));
    }

    [Fact]
    public void アイコンセットがMaterialのときだけアイコンキーを解決すること()
    {
        using var temp = new TempDirectory("icon-set");
        temp.CreateSubDirectory("src");
        temp.CreateFile("memo.txt");
        var preferLight = MaterialIconService.IsLightTheme();

        var original = FileSystemService.GetEntries(temp.Root, new ShellOptions { IconSet = FileIconSet.Original });
        var material = FileSystemService.GetEntries(temp.Root, new ShellOptions { IconSet = FileIconSet.Material });

        Assert.Equal(new[] { "", "" }, original.Select(x => x.MaterialIconKey));
        Assert.Equal(
            new[]
            {
                MaterialIconService.ResolveIconKey("src", isDirectory: true, preferLight),
                MaterialIconService.ResolveIconKey("memo.txt", isDirectory: false, preferLight),
            },
            material.Select(x => x.MaterialIconKey));
    }

    [Fact]
    public void ディレクトリを作成した呼び出しだけがtrueを返すこと()
    {
        using var temp = new TempDirectory("create-dir");
        var path = temp.Combine("新規");

        var first = FileSystemService.TryCreateDirectory(path);

        Assert.True(first);
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public void 既に同名のディレクトリがあればfalseを返し中身に触れないこと()
    {
        using var temp = new TempDirectory("create-dir-twice");
        var path = temp.CreateSubDirectory("既存");
        var marker = temp.CreateFile(Path.Combine("既存", "keep.txt"), size: 3);

        var second = FileSystemService.TryCreateDirectory(path);

        Assert.False(second);
        Assert.Equal(3L, new FileInfo(marker).Length);
    }

    [Fact]
    public void 同名のファイルがあるときは作成の競合としてWin32Exceptionを投げること()
    {
        using var temp = new TempDirectory("create-dir-conflict");
        var path = temp.CreateFile("同名");

        var error = Assert.Throws<System.ComponentModel.Win32Exception>(() => FileSystemService.TryCreateDirectory(path));

        Assert.True(FileSystemService.IsAlreadyExistsError(error));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void 親が無いパスのディレクトリは作らずWin32Exceptionを投げること()
    {
        using var temp = new TempDirectory("create-dir-no-parent");
        var path = temp.Combine(Path.Combine("無い親", "子"));

        var error = Assert.Throws<System.ComponentModel.Win32Exception>(() => FileSystemService.TryCreateDirectory(path));

        Assert.False(FileSystemService.IsAlreadyExistsError(error));
        Assert.False(Directory.Exists(temp.Combine("無い親")));
    }
}
