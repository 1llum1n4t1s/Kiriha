using System.Runtime.InteropServices;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// Shell で消せない項目（名前が NUL のディレクトリ・ファイル、260 文字超のパスなど）を <c>\\?\</c> で完全削除する処理。
/// 実ユーザーデータには触れず、テスト用の一時フォルダーの中だけで作って消す。
/// </summary>
public sealed partial class ExtendedPathDeleterTests
{
    private static string Ext(string path) => @"\\?\" + path;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string newName, string existingName, nint securityAttributes);

    [Fact]
    public void 名前がNULのディレクトリを中身ごと消せる()
    {
        using var temp = new TempDirectory("ext-nul-dir");
        var target = temp.CreateSubDirectory("target");
        var nul = Path.Combine(target, "NUL");
        Directory.CreateDirectory(Ext(nul));
        File.WriteAllText(Ext(Path.Combine(nul, "inner.txt")), "x");
        File.WriteAllText(Path.Combine(target, "ordinary.txt"), "x");

        var result = ExtendedPathDeleter.DeleteAll([target]);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(ExtendedPathDeleter.Exists(target));
    }

    [Fact]
    public void 名前がNULのディレクトリそのものを対象にできる()
    {
        using var temp = new TempDirectory("ext-nul-dir-self");
        var nul = Path.Combine(temp.Root, "nul");
        Directory.CreateDirectory(Ext(nul));

        Assert.True(ExtendedPathDeleter.Exists(nul));
        var result = ExtendedPathDeleter.DeleteAll([nul]);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(ExtendedPathDeleter.Exists(nul));
    }

    [Fact]
    public void 名前がNULのファイルを消せる()
    {
        using var temp = new TempDirectory("ext-nul-file");
        var nul = Path.Combine(temp.Root, "NUL");
        File.WriteAllText(Ext(nul), "x");

        var result = ExtendedPathDeleter.DeleteAll([nul]);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(ExtendedPathDeleter.Exists(nul));
    }

    [Fact]
    public void 自己参照のJunctionへ入らずリンクだけを消す()
    {
        using var temp = new TempDirectory("ext-self-junction");
        var target = temp.CreateSubDirectory("target");
        File.WriteAllText(Path.Combine(target, "a.txt"), "x");
        TestJunction.Create(Path.Combine(target, "loop"), target);

        var result = ExtendedPathDeleter.DeleteAll([target]);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(ExtendedPathDeleter.Exists(target));
    }

    [Fact]
    public void 外を指すJunctionの中身は消さずリンクだけを消す()
    {
        using var temp = new TempDirectory("ext-tree");
        using var outside = new TempDirectory("ext-outside");
        var keep = outside.CreateFile("keep.txt", 3);
        var keepDirectory = outside.CreateSubDirectory("keepdir");
        File.WriteAllText(Path.Combine(keepDirectory, "deep.txt"), "x");
        var target = temp.CreateSubDirectory("target");
        TestJunction.Create(Path.Combine(target, "link"), outside.Root);

        var result = ExtendedPathDeleter.DeleteAll([target]);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(ExtendedPathDeleter.Exists(target));
        Assert.True(File.Exists(keep));
        Assert.True(File.Exists(Path.Combine(keepDirectory, "deep.txt")));
    }

    [Fact]
    public void Junction自体を対象にしてもリンク先は残る()
    {
        using var temp = new TempDirectory("ext-link-self");
        using var outside = new TempDirectory("ext-link-outside");
        var keep = outside.CreateFile("keep.txt", 3);
        var link = temp.Combine("link");
        TestJunction.Create(link, outside.Root);

        var result = ExtendedPathDeleter.DeleteAll([link]);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(ExtendedPathDeleter.Exists(link));
        Assert.True(File.Exists(keep));
    }

    [Fact]
    public void 読み取り専用の項目も属性を外して消す()
    {
        using var temp = new TempDirectory("ext-readonly");
        var target = temp.CreateSubDirectory("target");
        var file = Path.Combine(target, "ro.txt");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        var directory = Path.Combine(target, "rodir");
        Directory.CreateDirectory(directory);
        File.SetAttributes(directory, FileAttributes.ReadOnly | FileAttributes.Directory);

        var result = ExtendedPathDeleter.DeleteAll([target]);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(ExtendedPathDeleter.Exists(target));
    }

    [Fact]
    public void ハードリンクは片方の名前だけを消し他方を残す()
    {
        using var temp = new TempDirectory("ext-hardlink");
        var first = temp.CreateFile("first.txt", 5);
        var second = temp.Combine("second.txt");
        Assert.True(CreateHardLink(second, first, 0));

        var result = ExtendedPathDeleter.DeleteAll([first]);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Equal(5, new FileInfo(second).Length);
    }

    [Fact]
    public void 二百六十文字を超えるパスを消せる()
    {
        using var temp = new TempDirectory("ext-long");
        var target = temp.CreateSubDirectory("target");
        var deep = target;
        while (deep.Length < 330)
        {
            deep = Path.Combine(deep, new string('d', 40));
        }

        Directory.CreateDirectory(Ext(deep));
        File.WriteAllText(Ext(Path.Combine(deep, "leaf.txt")), "x");
        Assert.True(deep.Length > 260);

        var result = ExtendedPathDeleter.DeleteAll([target]);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(ExtendedPathDeleter.Exists(target));
    }

    [Fact]
    public void 消せない項目は失敗として集め消せる分は続ける()
    {
        using var temp = new TempDirectory("ext-partial");
        var target = temp.CreateSubDirectory("target");
        var removable = Path.Combine(target, "a-removable.txt");
        File.WriteAllText(removable, "x");
        var locked = Path.Combine(target, "b-locked.txt");
        File.WriteAllText(locked, "x");
        var other = temp.CreateFile("other.txt", 1);

        ExtendedDeleteResult result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = ExtendedPathDeleter.DeleteAll([target, other]);
        }

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Failures, failure => failure.Path.EndsWith("b-locked.txt", StringComparison.OrdinalIgnoreCase) && failure.Win32Error == 32);
        Assert.False(File.Exists(removable));
        Assert.False(File.Exists(other));
        Assert.True(File.Exists(locked));
    }

    [Fact]
    public void 配下で消せなかった項目の親は空でない失敗として重ねて記録しない()
    {
        using var temp = new TempDirectory("ext-nested-failure");
        var target = temp.CreateSubDirectory("target");
        var sub = Path.Combine(target, "sub");
        Directory.CreateDirectory(sub);
        var locked = Path.Combine(sub, "locked.txt");
        File.WriteAllText(locked, "x");

        ExtendedDeleteResult result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = ExtendedPathDeleter.DeleteAll([target]);
        }

        // 共有違反（32）の 1 件だけ。親の sub と target の「空でない」は記録しない。
        Assert.Equal([(locked, 32)], result.Failures.Select(failure => (failure.Path, failure.Win32Error)));
        Assert.True(File.Exists(locked));
    }

    [Fact]
    public void 存在しない対象は失敗にしない()
    {
        using var temp = new TempDirectory("ext-missing");

        var result = ExtendedPathDeleter.DeleteAll([temp.Combine("nothing")]);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public void ドライブのルートは保護の判定で拒否する()
    {
        // 実在のルートは判定だけを確かめ、DeleteAll へは渡さない（退行したときに実際に消してしまうため）。
        var root = Path.GetPathRoot(Path.GetTempPath())!;

        Assert.True(ExtendedPathDeleter.IsProtected(root));
        Assert.True(ExtendedPathDeleter.IsProtected(root.TrimEnd('\\')));
        Assert.True(ExtendedPathDeleter.IsProtected(@"\\?\" + root));
    }

    [Fact]
    public void 保護の判定が当たる対象はDeleteAllが消さずに失敗として返す()
    {
        using var temp = new TempDirectory("ext-guard");
        var target = temp.CreateSubDirectory("target");
        var file = Path.Combine(target, "a.txt");
        File.WriteAllText(file, "x");

        var result = ExtendedPathDeleter.DeleteAll([target], isProtected: path => path.StartsWith(temp.Root, StringComparison.OrdinalIgnoreCase));

        Assert.Single(result.Failures);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void Junction経由の別名でも実パスが保護されていれば拒否する()
    {
        using var temp = new TempDirectory("ext-alias");
        var guarded = temp.CreateSubDirectory("guarded");
        var inner = Path.Combine(guarded, "inner.txt");
        File.WriteAllText(inner, "x");
        var alias = temp.Combine("alias");
        TestJunction.Create(alias, guarded);

        // 文字列では alias の下は保護されていないが、実パスは guarded の下で保護されている。
        var result = ExtendedPathDeleter.DeleteAll(
            [Path.Combine(alias, "inner.txt")],
            isProtected: path => path.Contains("guarded", StringComparison.OrdinalIgnoreCase));

        Assert.Single(result.Failures);
        Assert.True(File.Exists(inner));
    }

    [Fact]
    public void 認識できない形のパスは削除しない()
    {
        // 一時フォルダーの外のパスは DeleteAll へ渡さない。DeleteAll が最初に使う変換（ToExtendedPath）が拒否することと、
        // 保護の判定が拒否することを、純関数で確かめる。
        string[] unrecognized = [@"\\?\Volume{00000000-0000-0000-0000-000000000000}\x", @"\\?\GLOBALROOT\x", @"\\.\NUL", "C:keep.txt", @"relative\keep.txt"];

        Assert.All(unrecognized, path => Assert.Null(ExtendedPathDeleter.ToExtendedPath(path)));
        Assert.All(unrecognized, path => Assert.True(ExtendedPathDeleter.IsProtected(path)));
    }

    [Fact]
    public void ハードリンクの読み取り専用は木の外の名前へ波及しない()
    {
        using var temp = new TempDirectory("ext-hardlink-ro");
        var first = temp.CreateFile("first.txt", 5);
        var second = temp.Combine("second.txt");
        Assert.True(CreateHardLink(second, first, 0));
        File.SetAttributes(first, FileAttributes.ReadOnly);

        var result = ExtendedPathDeleter.DeleteAll([first]);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.True((File.GetAttributes(second) & FileAttributes.ReadOnly) != 0);
        File.SetAttributes(second, FileAttributes.Normal);
    }

    [Fact]
    public void POSIX削除が使えない環境の代わりの処理でも読み取り専用の単独ファイルは消せる()
    {
        using var temp = new TempDirectory("ext-classic-ro");
        var file = temp.CreateFile("ro.txt", 3);
        File.SetAttributes(file, FileAttributes.ReadOnly);

        var result = ExtendedPathDeleter.DeleteAll([file], forceClassicDisposition: true);

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void POSIX削除が使えない環境の代わりの処理はリンク数が2以上なら読み取り専用を外さず失敗にする()
    {
        using var temp = new TempDirectory("ext-classic-links");
        var first = temp.CreateFile("first.txt", 5);
        var second = temp.Combine("second.txt");
        Assert.True(CreateHardLink(second, first, 0));
        File.SetAttributes(first, FileAttributes.ReadOnly);

        var result = ExtendedPathDeleter.DeleteAll([first], forceClassicDisposition: true);

        Assert.Single(result.Failures);
        Assert.Equal(5, result.Failures[0].Win32Error);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.True((File.GetAttributes(first) & FileAttributes.ReadOnly) != 0);
        Assert.True((File.GetAttributes(second) & FileAttributes.ReadOnly) != 0);
        File.SetAttributes(first, FileAttributes.Normal);
    }

    [Fact]
    public void 保護の判定はルートのハンドルから求めた実パスにも当たる()
    {
        using var temp = new TempDirectory("ext-root-real");
        var guarded = temp.CreateSubDirectory("guarded");
        File.WriteAllText(Path.Combine(guarded, "inner.txt"), "x");
        var alias = temp.Combine("alias");
        TestJunction.Create(alias, guarded);
        var seen = new List<string>();

        // alias 自体はリンクなので、実パスは alias の位置を返す（リンクの中へは入らない）。ルートのハンドルから
        // 求めた実パスが判定に渡ること（\\?\ 付きの実パスが 1 回渡る）を確かめる。
        var result = ExtendedPathDeleter.DeleteAll([alias], isProtected: path =>
        {
            seen.Add(path);
            return false;
        });

        Assert.True(result.IsSuccess, string.Join(", ", result.Failures));
        Assert.Equal(2, seen.Count);
        Assert.StartsWith(@"\\?\", seen[1], StringComparison.Ordinal);
        Assert.EndsWith("alias", seen[1], StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(guarded, "inner.txt")));
    }

    [Theory]
    [InlineData(@"C:\x\..\..", @"C:\")]
    [InlineData(@"\\?\C:\a\b\", @"C:\a\b")]
    [InlineData(@"\\?\UNC\srv\sh\a", @"\\srv\sh\a")]
    [InlineData(@"\\srv\sh", @"\\srv\sh\")]
    [InlineData("C:/a//b/./c", @"C:\a\b\c")]
    [InlineData(@"C:\a\NUL", @"C:\a\NUL")]
    [InlineData("C:", null)]
    [InlineData("C:foo", null)]
    [InlineData(@"\\.\NUL", null)]
    [InlineData(@"\\?\Volume{1}\x", null)]
    [InlineData(@"\\?\GLOBALROOT\x", null)]
    [InlineData(@"a\b", null)]
    public void 完全パスの正規化と認識できない形の判定(string input, string? expected)
        => Assert.Equal(expected, ExtendedPathDeleter.NormalizeFullPath(input));

    [Fact]
    public void 保護の判定の境界()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.True(ExtendedPathDeleter.IsProtected(Path.Combine(windows, "..", "Windows", "System32")));
        Assert.True(ExtendedPathDeleter.IsProtected(@"C:\x\..\.."));
        Assert.True(ExtendedPathDeleter.IsProtected(@"\\?\UNC\srv\sh"));
        Assert.True(ExtendedPathDeleter.IsProtected(@"\\srv\sh"));
        Assert.True(ExtendedPathDeleter.IsProtected("C:"));
        Assert.True(ExtendedPathDeleter.IsProtected(@"\\?\Volume{1}\a"));
        Assert.False(ExtendedPathDeleter.IsProtected(@"\\srv\sh\folder"));
        Assert.False(ExtendedPathDeleter.IsProtected(@"\\?\UNC\srv\sh\folder"));
    }

    [Fact]
    public void システムの重要な場所は拒否し一時フォルダーは拒否しない()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.True(ExtendedPathDeleter.IsProtected(windows));
        Assert.True(ExtendedPathDeleter.IsProtected(Path.Combine(windows, "System32")));
        Assert.True(ExtendedPathDeleter.IsProtected(profile));
        Assert.True(ExtendedPathDeleter.IsProtected(Path.GetDirectoryName(profile)!));
        Assert.False(ExtendedPathDeleter.IsProtected(Path.Combine(Path.GetTempPath(), "Kiriha.Tests", "x")));
        Assert.True(ExtendedPathDeleter.IsProtected(@"D:\work\keep", [@"D:\work\keep\sub"]));
    }

    [Fact]
    public void ProgramFilesとProgramDataの配下も拒否しユーザープロファイルの配下は拒否しない()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.True(ExtendedPathDeleter.IsProtected(Path.Combine(programFiles, "App", "bin")));
        Assert.True(ExtendedPathDeleter.IsProtected(Path.Combine(programData, "Vendor", "data")));
        Assert.False(ExtendedPathDeleter.IsProtected(Path.Combine(profile, "Documents", "work")));
        Assert.True(ExtendedPathDeleter.IsProtected(@"D:\trees\sub", [], [@"D:\trees"]));
        Assert.False(ExtendedPathDeleter.IsProtected(@"D:\other\sub", [], [@"D:\trees"]));
    }

    [Fact]
    public void 事前の列挙は葉がNULの項目をすべて集め対象自身がNULならそれも含める()
    {
        using var temp = new TempDirectory("ext-scan");
        var deep = Path.Combine(temp.Root, "a", "b", "c");
        Directory.CreateDirectory(deep);
        var clean = temp.CreateSubDirectory("clean");
        File.WriteAllText(Path.Combine(clean, "NUL.txt"), "x");
        var deepNul = Path.Combine(deep, "nul");
        File.WriteAllText(@"\\?\" + deepNul, "x");
        var topNul = Path.Combine(temp.Root, "a", "NUL");
        Directory.CreateDirectory(@"\\?\" + topNul);
        File.WriteAllText(@"\\?\" + Path.Combine(topNul, "inner.txt"), "x");
        var selfNul = Path.Combine(temp.Root, "NUL");
        File.WriteAllText(@"\\?\" + selfNul, "x");
        var targets = new[] { Path.Combine(temp.Root, "a"), clean, Path.Combine(temp.Root, "missing"), selfNul };

        try
        {
            var scan = ExtendedPathDeleter.FindNulLeaves(targets);

            // NUL ディレクトリの中へは入らない。NUL.txt は NUL ではない。無い対象は飛ばす。
            Assert.Equal(
                new[] { topNul, deepNul, selfNul }.Order(StringComparer.OrdinalIgnoreCase),
                scan.Paths.Order(StringComparer.OrdinalIgnoreCase));
            Assert.False(scan.LimitReached);
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([Path.Combine(temp.Root, "a"), selfNul]);
        }
    }

    [Fact]
    public void 事前の列挙の上限は全対象で共有し直下の大量の項目も上限で打ち切る()
    {
        using var temp = new TempDirectory("ext-scan-limit");
        var first = temp.CreateSubDirectory("first");
        for (var i = 1; i <= 3; i++)
        {
            File.WriteAllText(Path.Combine(first, $"x{i}.txt"), "x");
        }

        var second = temp.CreateSubDirectory("second");
        // 名前順で NUL より前（a1.txt）に並ぶ項目を 1 つ置く。
        File.WriteAllText(Path.Combine(second, "a1.txt"), "x");
        File.WriteAllText(@"\\?\" + Path.Combine(second, "NUL"), "x");
        // 直下に大量の項目があり、NUL は名前順で最後（f01〜f30 の後）にある。
        var wide = temp.CreateSubDirectory("wide");
        for (var i = 1; i <= 30; i++)
        {
            File.WriteAllText(Path.Combine(wide, $"f{i:00}.txt"), "x");
        }

        File.WriteAllText(@"\\?\" + Path.Combine(wide, "NUL"), "x");

        // このテストは、NTFS がディレクトリを名前順（a1.txt < NUL、f01〜f30 < NUL の順）で列挙することに頼っている。
        // 「上限の先にある NUL は見つからない」という期待は、その列挙順が前提。別の列挙順の
        // ファイルシステムでは成り立たないため、順序を変える変更や別のボリュームでの実行では見直す。
        try
        {
            var plenty = ExtendedPathDeleter.FindNulLeaves([first, second, wide]);
            Assert.Equal(2, plenty.Paths.Count);
            Assert.False(plenty.LimitReached);

            // first が 3 件を使い、残り 1 件では second の a1.txt だけで打ち切られ、その先の NUL は見つからない。
            var shared = ExtendedPathDeleter.FindNulLeaves([first, second], limit: 4);
            Assert.Empty(shared.Paths);
            Assert.True(shared.LimitReached);

            // 直下に大量の項目があっても、上限で読むのをやめる（上限の先にある NUL は見つからない）。
            var cutOff = ExtendedPathDeleter.FindNulLeaves([wide], limit: 5);
            Assert.Empty(cutOff.Paths);
            Assert.True(cutOff.LimitReached);

            // 上限に十分な余裕があれば、上限以降の対象の NUL も見つかる。
            var enough = ExtendedPathDeleter.FindNulLeaves([first, second], limit: 100);
            Assert.Single(enough.Paths);
            Assert.EndsWith(@"second\NUL", enough.Paths[0], StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([second, wide]);
        }
    }

    [Fact]
    public void 事前の列挙は上限ちょうどで読み終えたときは打ち切りとしない()
    {
        using var temp = new TempDirectory("ext-scan-exact");
        var exact = temp.CreateSubDirectory("exact");
        for (var i = 1; i <= 3; i++)
        {
            File.WriteAllText(Path.Combine(exact, $"x{i}.txt"), "x");
        }

        File.WriteAllText(@"\\?\" + Path.Combine(exact, "NUL"), "x");
        var empty = temp.CreateSubDirectory("empty");

        try
        {
            // exact の直下は NUL を含めてちょうど 4 件。残り 0 件のあとに空のフォルダーを調べても、打ち切りではない。
            var scan = ExtendedPathDeleter.FindNulLeaves([exact, empty], limit: 4);
            Assert.Single(scan.Paths);
            Assert.False(scan.LimitReached);

            // 1 件足りないと、読み残しがあるので打ち切り。
            var shortOfOne = ExtendedPathDeleter.FindNulLeaves([exact], limit: 3);
            Assert.True(shortOfOne.LimitReached);
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([exact]);
        }
    }

    [Fact]
    public void NULのディレクトリの中身は件数を数え上限を超えたら以上として扱う()
    {
        using var temp = new TempDirectory("ext-count");
        using var outside = new TempDirectory("ext-count-outside");
        File.WriteAllText(Path.Combine(outside.Root, "far.txt"), "x");
        var nulDir = Path.Combine(temp.Root, "NUL");
        Directory.CreateDirectory(@"\\?\" + Path.Combine(nulDir, "sub"));
        File.WriteAllText(@"\\?\" + Path.Combine(nulDir, "a.txt"), "x");
        File.WriteAllText(@"\\?\" + Path.Combine(nulDir, "sub", "b.txt"), "x");
        TestJunction.Create(Path.Combine(nulDir, "link"), outside.Root);
        var nulFile = Path.Combine(temp.Root, "sibling", "NUL");
        Directory.CreateDirectory(Path.GetDirectoryName(nulFile)!);
        File.WriteAllText(@"\\?\" + nulFile, "x");

        try
        {
            // a.txt・sub・sub\b.txt・link の 4 件（リンクの中へは入らない）。NUL のファイルはフォルダーに数えない。
            var all = ExtendedPathDeleter.CountNulContents([nulDir, nulFile]);
            Assert.Equal(new NulContents(1, 4, false), all);

            var exact = ExtendedPathDeleter.CountNulContents([nulDir], limit: 4);
            Assert.False(exact.LimitReached);

            var cutOff = ExtendedPathDeleter.CountNulContents([nulDir], limit: 3);
            Assert.True(cutOff.LimitReached);
            Assert.Equal(3, cutOff.Items);
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([nulDir, nulFile]);
        }
    }

    [Fact]
    public void NULの列挙は再解析点の中へ入らない()
    {
        using var temp = new TempDirectory("ext-scan-link");
        using var outside = new TempDirectory("ext-scan-outside");
        File.WriteAllText(@"\\?\" + Path.Combine(outside.Root, "NUL"), "x");
        var holder = temp.CreateSubDirectory("holder");
        TestJunction.Create(Path.Combine(holder, "link"), outside.Root);

        try
        {
            Assert.Empty(ExtendedPathDeleter.FindNulLeaves([holder]).Paths);
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([Path.Combine(outside.Root, "NUL")]);
        }
    }
}
