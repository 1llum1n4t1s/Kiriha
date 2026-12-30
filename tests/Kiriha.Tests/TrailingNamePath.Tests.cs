using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>末尾が「.」や空白の名前は、Shell の解析で隣の別項目になり得るため、操作を始めないことを確かめる。</summary>
public sealed class TrailingNamePathTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("Kiriha.Tests-trailing-").FullName;

    private string PathOf(string name) => Path.Combine(_root, name);

    private static string Extended(string path) => @"\\?\" + path;

    public void Dispose() => Directory.Delete(Extended(_root), recursive: true);

    private string Create(string name)
    {
        var path = PathOf(name);
        Directory.CreateDirectory(Extended(Path.GetDirectoryName(PathOf("dummy"))!));
        File.WriteAllText(Extended(path), name);
        return path;
    }

    private void AssertUntouched(params string[] names)
    {
        foreach (var name in names)
        {
            Assert.Equal(name, File.ReadAllText(Extended(PathOf(name))));
        }
    }

    [Theory]
    [InlineData("x.")]
    [InlineData("x ")]
    public void 末尾が点や空白の項目の削除と改名とコピーと移動は失敗し両方が残ること(string name)
    {
        Create("x");
        var path = Create(name);
        var dest = Directory.CreateDirectory(PathOf("dest")).FullName;

        FileOperationResult[] results =
        [
            FileOperationService.Delete([path], SilentShellFlags.For(permanent: true), "削除", []),
            FileOperationService.Rename(path, PathOf("renamed")),
            FileOperationService.CopyOrMove([path], dest, move: false),
            FileOperationService.CopyOrMove([path], dest, move: true),
            FileOperationService.MoveToPaths([new FileOperationTransfer(path, PathOf("moved"))]),
        ];

        Assert.All(results, result =>
        {
            Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
            Assert.Equal(123, result.NativeErrorCode);
        });
        AssertUntouched("x", name);
        Assert.Empty(Directory.GetFileSystemEntries(dest));
    }

    [Theory]
    [InlineData("x.", "削除")]
    [InlineData("x ", "削除")]
    [InlineData("x.", "コピー")]
    [InlineData("x.", "移動")]
    public void 末尾が点や空白の項目が混ざる複数選択は残りを操作し失敗を知らせること(string name, string operation)
    {
        Create("x");
        var bad = Create(name);
        string[] sources = [Create("a"), bad, Create("b")];
        var dest = Directory.CreateDirectory(PathOf("dest")).FullName;
        var completed = new List<FileOperationTransfer>();

        var result = operation == "削除"
            ? FileOperationService.Delete(sources, SilentShellFlags.For(permanent: true), operation, [])
            : FileOperationService.CopyOrMove(sources, dest, operation == "移動", completed: completed);

        AssertSkipped(result, bad);
        AssertUntouched("x", name);
        Assert.Equal(operation == "コピー", File.Exists(PathOf("a")) && File.Exists(PathOf("b")));
        Assert.Equal(operation == "削除" ? [] : ["a", "b"], Directory.GetFiles(dest).Select(Path.GetFileName).Order());
        Assert.Equal(operation == "削除" ? 0 : 2, completed.Count);
    }

    private static void AssertSkipped(FileOperationResult result, params string[] skipped)
    {
        Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
        Assert.Equal(123, result.NativeErrorCode);
        Assert.Equal(skipped[0], result.FailedPath);
        Assert.Equal(skipped, result.ItemFailurePaths);
    }

    [Fact]
    public async Task 削除の流れの最後の失敗は消えた項目でなく飛ばした項目を指すこと()
    {
        string[] bad = [Create("x."), Create("y ")];
        List<string> targets = [Create("a"), bad[0], bad[1], Create("b")];
        static FileOperationResult Delete(IReadOnlyList<string> paths, bool permanent, List<RecycledItem> recycled)
            => FileOperationService.Delete(paths, SilentShellFlags.For(permanent), "削除", recycled);

        var (result, _) = await DeleteWorkflow.DeleteWithPermanentFallbackAsync(
            targets, permanent: true, [], firstPass: Delete, retryDelete: Delete);

        AssertSkipped(result, bad);
        Assert.False(File.Exists(PathOf("a")) || File.Exists(PathOf("b")));
        AssertUntouched("x.", "y ");
    }

    [Theory]
    [InlineData("d.", false, "削除")]
    [InlineData("d.", true, "削除")]
    [InlineData("d ", true, "削除")]
    [InlineData("d.", false, "コピー")]
    [InlineData("d.", true, "コピー")]
    [InlineData("d ", true, "コピー")]
    [InlineData("d.", null, "削除")]
    [InlineData("d.", null, "コピー")]
    [InlineData("d ", null, "コピー")]
    public void 途中の階層を指せない項目が混ざっても残りを操作すること(string folder, bool? sibling, string operation)
    {
        var bad = PathOf(folder + @"\f");
        Directory.CreateDirectory(Extended(PathOf(folder)));
        File.WriteAllText(Extended(bad), "対象");
        if (sibling is null) Create("d");
        if (sibling is true)
        {
            Directory.CreateDirectory(Extended(PathOf("d")));
            File.WriteAllText(Extended(PathOf(@"d\f")), "隣");
        }

        string[] sources = [Create("a"), bad, Create("b")];
        var dest = Directory.CreateDirectory(PathOf("dest")).FullName;

        var result = operation == "削除"
            ? FileOperationService.Delete(sources, SilentShellFlags.For(permanent: true), operation, [])
            : FileOperationService.CopyOrMove(sources, dest, move: false);

        AssertSkipped(result, bad);
        Assert.Equal("対象", File.ReadAllText(Extended(bad)));
        if (sibling is null) AssertUntouched("d");
        if (sibling is true) Assert.Equal("隣", File.ReadAllText(Extended(PathOf(@"d\f"))));
        Assert.Equal(operation == "コピー", File.Exists(PathOf("a")) && File.Exists(PathOf("b")));
        Assert.Equal(operation == "削除" ? [] : ["a", "b"], Directory.GetFiles(dest).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void 飛ばした同名のフォルダーは移動できたほうの取り消しを妨げないこと()
    {
        foreach (var folder in (string[])["d", "d.", "e"]) Directory.CreateDirectory(Extended(PathOf(folder + @"\sub")));
        var dest = Directory.CreateDirectory(PathOf("dest")).FullName;
        var completed = new List<FileOperationTransfer>();

        var result = FileOperationService.CopyOrMove([PathOf(@"e\sub"), PathOf(@"d.\sub")], dest, move: true, completed: completed);

        AssertSkipped(result, PathOf(@"d.\sub"));
        Assert.True(Assert.Single(completed).Undoable);
        Assert.True(Directory.Exists(PathOf(@"d\sub")));
    }

    [Fact]
    public void 戻し先を指せない項目が混ざってもほかの項目は戻すこと()
    {
        Directory.CreateDirectory(PathOf("d"));
        Directory.CreateDirectory(Extended(PathOf("d ")));
        string[] files = [Create("a"), Create("b"), Create("c"), Create("e")];
        var bad = PathOf(@"d \f");
        var restored = new List<FileOperationTransfer>();
        var completed = new List<FileOperationTransfer>();

        var restore = FileOperationService.RestoreFromRecycleBin(
            [new RecycledItem(bad, files[0]), new RecycledItem(PathOf("restored"), files[1])], restored);
        var history = FileOperationService.MoveToPaths(
            [new FileOperationTransfer(files[2], bad), new FileOperationTransfer(files[3], PathOf("moved"))], completed);

        AssertSkipped(restore, PathOf("d "));
        AssertSkipped(history, PathOf("d "));
        Assert.Equal([new FileOperationTransfer(files[1], PathOf("restored"))], restored);
        Assert.Equal([new FileOperationTransfer(files[3], PathOf("moved"))], completed);
        AssertUntouched("a", "c");
        Assert.Empty(Directory.GetFileSystemEntries(PathOf("d")));
    }

    [Fact]
    public void 飛ばした項目は残りの失敗が未表示なら譲り表示済みなら代わりに知らせること()
    {
        string[] skipped = [@"C:\x."];
        var unseen = new FileOperationResult(FileOperationOutcome.Failed, 32, @"C:\y");
        var cancelled = new FileOperationResult(FileOperationOutcome.Cancelled, 0);

        Assert.Equal(unseen, FileOperationService.ReportSkipped(unseen, skipped, total: 2));
        Assert.Equal(cancelled, FileOperationService.ReportSkipped(cancelled, skipped, total: 2));
        var reported = FileOperationService.ReportSkipped(unseen with { ShellShowedErrorUi = true }, skipped, total: 2);
        AssertSkipped(reported, skipped);
        Assert.False(reported.ShellShowedErrorUi);
    }

    [Theory]
    [InlineData("d.", false)]
    [InlineData("d ", false)]
    [InlineData("d.", true)]
    [InlineData("d ", true)]
    public void 途中の階層が点や空白で終わる項目は隣でなくその項目だけを操作すること(string folder, bool sibling)
    {
        Directory.CreateDirectory(Extended(PathOf(folder)));
        File.WriteAllText(Extended(PathOf(folder + @"\f")), "対象");
        File.WriteAllText(Extended(PathOf(folder + @"\g")), "削除");
        if (sibling)
        {
            Directory.CreateDirectory(Extended(PathOf("d")));
            File.WriteAllText(Extended(PathOf(@"d\f")), "隣");
            File.WriteAllText(Extended(PathOf(@"d\g")), "隣");
        }

        var moved = FileOperationService.MoveToPaths([new FileOperationTransfer(PathOf(folder + @"\f"), PathOf("moved"))]);
        var deleted = FileOperationService.Delete(
            [PathOf(folder + @"\g")], SilentShellFlags.For(permanent: true), "削除", []);

        if (sibling)
        {
            Assert.Equal("隣", File.ReadAllText(Extended(PathOf(@"d\f"))));
            Assert.Equal("隣", File.ReadAllText(Extended(PathOf(@"d\g"))));
            Assert.Equal(moved.IsSuccess, File.Exists(PathOf("moved")));
            Assert.Equal(deleted.IsSuccess, !File.Exists(Extended(PathOf(folder + @"\g"))));
        }
        else if (folder.EndsWith('.'))
        {
            Assert.False(moved.IsSuccess);
            Assert.False(deleted.IsSuccess);
            Assert.Equal("対象", File.ReadAllText(Extended(PathOf(folder + @"\f"))));
            Assert.Equal("削除", File.ReadAllText(Extended(PathOf(folder + @"\g"))));
        }
        else
        {
            Assert.True(moved.IsSuccess, $"移動: {moved.NativeErrorCode}");
            Assert.True(deleted.IsSuccess, $"削除: {deleted.NativeErrorCode}");
            Assert.Equal("対象", File.ReadAllText(PathOf("moved")));
            Assert.False(File.Exists(Extended(PathOf(folder + @"\g"))));
        }
    }

    [Theory]
    [InlineData("x.")]
    [InlineData("x ")]
    public void 末尾が点や空白の項目はShellの解析と起動とショートカットから外し残りは処理すること(string name)
    {
        var plain = Create("x");
        var path = Create(name);
        var dest = Directory.CreateDirectory(PathOf("dest")).FullName;

        var parsed = ShellContextMenuService.ParsePaths([plain, path]);
        foreach (var pidl in parsed.Pidls)
        {
            System.Runtime.InteropServices.Marshal.FreeCoTaskMem(pidl);
        }

        var links = new List<string>();
        var result = ShellLinkService.Create([path, plain], dest, links);

        Assert.Equal([plain], parsed.Parsed);
        Assert.Equal([path], parsed.Skipped);
        Assert.False(ShellContextMenuService.HasShellTarget([path]));
        Assert.Throws<IOException>(() => FileLauncher.CreateStartInfo(path));
        Assert.Equal(123, result.NativeErrorCode);
        Assert.Single(links);
        AssertUntouched("x", name);
    }

    [Theory]
    [InlineData("y.")]
    [InlineData("y ")]
    public void 宛先が点や空白で終わるときは移動しないこと(string name)
    {
        var source = Create("x");
        Directory.CreateDirectory(PathOf("y"));
        Directory.CreateDirectory(Extended(PathOf(name)));

        var copy = FileOperationService.CopyOrMove([source], PathOf(name), move: true);
        var rename = FileOperationService.MoveToPaths([new FileOperationTransfer(source, PathOf(name + "z."))]);

        Assert.Equal(123, copy.NativeErrorCode);
        Assert.Equal(123, rename.NativeErrorCode);
        AssertUntouched("x");
        Assert.Empty(Directory.GetFileSystemEntries(PathOf("y")));
    }

    [Theory]
    [InlineData(@"C:\a\b")]
    [InlineData(@"C:\a\b\")]
    [InlineData("C:/a/b")]
    [InlineData(@"C:\")]
    [InlineData(@"\\server\share\a")]
    [InlineData(@"C:\PROGRA~1\a")]
    [InlineData(@"::{645FF040-5081-101B-9F08-00AA002F954E}\x.")]
    [InlineData("shell:Downloads")]
    public void 区切りの書き方の違いやファイルパスでない解析名は別の名前とみなさないこと(string path)
        => Assert.True(FileOperationService.IsExactPath(path));
}
