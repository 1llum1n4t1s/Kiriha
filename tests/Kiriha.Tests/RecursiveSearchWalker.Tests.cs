using Kiriha.Models;
using Kiriha.Services;
using Xunit;
using SysEntry = System.IO.Enumeration.FileSystemEntry;

namespace Kiriha.Tests;

public sealed class RecursiveSearchWalkerTests
{
    private static FileSystemEntry Make(ref SysEntry e) => new()
    {
        Name = e.FileName.ToString(),
        DisplayName = e.FileName.ToString(),
        FullPath = e.ToFullPath(),
        IsDirectory = e.IsDirectory,
        Location = e.Directory.ToString(),
    };

    private static async Task<(List<string> Paths, bool Truncated)> RunAsync(
        string root, string query, bool showHidden = false, int workers = 4, CancellationToken token = default)
    {
        var run = RecursiveSearchWalker.Start(root, query, showHidden, Make, workers, token);
        var paths = new List<string>();
        await foreach (var entry in run.Results.ReadAllAsync(token))
        {
            paths.Add(entry.FullPath);
        }

        return (paths, await run.Completion);
    }

    [Fact]
    public async Task 深い階層と多数のフォルダーの一致をすべて重複なく返す()
    {
        using var temp = new TempDirectory("walker-all");
        var expected = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var dir = temp.CreateSubDirectory(Path.Combine($"d{i}", "inner", "deep"));
            var file = Path.Combine(dir, $"Needle{i}.txt");
            File.WriteAllText(file, "x");
            File.WriteAllText(Path.Combine(dir, $"other{i}.txt"), "x");
            expected.Add(file);
        }

        var (paths, truncated) = await RunAsync(temp.Root, "needle");

        Assert.False(truncated);
        Assert.Equal(expected.Order(StringComparer.Ordinal), paths.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ワイルドカードを含む語は名前全体と照合しサブフォルダーも探す()
    {
        using var temp = new TempDirectory("walker-wildcard");
        var dir = temp.CreateSubDirectory(Path.Combine("a", "b"));
        var top = temp.Combine("report.txt");
        var deep = Path.Combine(dir, "MEMO.TXT");
        File.WriteAllText(top, "x");
        File.WriteAllText(deep, "x");
        File.WriteAllText(temp.Combine("report.txt.bak"), "x");
        File.WriteAllText(Path.Combine(dir, "notes.md"), "x");

        var (paths, _) = await RunAsync(temp.Root, "*.txt");

        Assert.Equal(new[] { top, deep }.Order(StringComparer.Ordinal), paths.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task フォルダー自身の名前にも一致し中も走査する()
    {
        using var temp = new TempDirectory("walker-dir");
        var dir = temp.CreateSubDirectory("needle-dir");
        var inner = Path.Combine(dir, "needle.txt");
        File.WriteAllText(inner, "x");

        var (paths, _) = await RunAsync(temp.Root, "needle");

        Assert.Equal(new[] { dir, inner }.Order(StringComparer.Ordinal), paths.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task 隠し属性は表示設定のときだけ含みシステム属性は常に除く()
    {
        using var temp = new TempDirectory("walker-attrs");
        var normal = temp.CreateFile("needle-normal.txt");
        var hidden = temp.CreateFile("needle-hidden.txt");
        var system = temp.CreateFile("needle-system.txt");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        File.SetAttributes(system, FileAttributes.System);
        var hiddenDir = temp.CreateSubDirectory("needle-hiddendir");
        File.WriteAllText(Path.Combine(hiddenDir, "needle-inside.txt"), "x");
        File.SetAttributes(hiddenDir, FileAttributes.Hidden | FileAttributes.Directory);

        try
        {
            var (without, _) = await RunAsync(temp.Root, "needle", showHidden: false);
            var (with, _) = await RunAsync(temp.Root, "needle", showHidden: true);

            Assert.Equal([normal], without);
            Assert.Equal(
                new[] { normal, hidden, hiddenDir, Path.Combine(hiddenDir, "needle-inside.txt") }.Order(StringComparer.Ordinal),
                with.Order(StringComparer.Ordinal));
        }
        finally
        {
            File.SetAttributes(hidden, FileAttributes.Normal);
            File.SetAttributes(system, FileAttributes.Normal);
            File.SetAttributes(hiddenDir, FileAttributes.Directory);
        }
    }

    [Fact]
    public async Task ジャンクションの先へは潜らない()
    {
        using var temp = new TempDirectory("walker-junction");
        using var outside = new TempDirectory("walker-junction-target");
        File.WriteAllText(Path.Combine(outside.Root, "needle-outside.txt"), "x");
        var local = temp.CreateFile("needle-local.txt");
        var link = Path.Combine(temp.Root, "link");
        TestJunction.Create(link, outside.Root);
        try
        {
            var (paths, _) = await RunAsync(temp.Root, "needle");

            Assert.Equal([local], paths);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task 上限ちょうどは打ち切りにせず超えたら打ち切る()
    {
        using var temp = new TempDirectory("walker-limit");
        var spread = new[] { temp.Root, temp.CreateSubDirectory("a"), temp.CreateSubDirectory("b") };
        for (var i = 0; i < RecursiveSearchWalker.MaxResults; i++)
        {
            File.WriteAllText(Path.Combine(spread[i % spread.Length], $"hit{i}.txt"), "");
        }

        var (exact, exactTruncated) = await RunAsync(temp.Root, "hit");
        File.WriteAllText(Path.Combine(temp.Root, "hit-extra.txt"), "");
        var (over, overTruncated) = await RunAsync(temp.Root, "hit");

        Assert.Equal((RecursiveSearchWalker.MaxResults, false), (exact.Count, exactTruncated));
        Assert.Equal((RecursiveSearchWalker.MaxResults, true), (over.Count, overTruncated));
    }

    [Fact]
    public async Task ルートが無いときは失敗として伝える()
    {
        using var temp = new TempDirectory("walker-missing");
        var missing = Path.Combine(temp.Root, "nothing");

        var run = RecursiveSearchWalker.Start(missing, "x", false, Make, 2, CancellationToken.None);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () => await run.Completion);
        await Assert.ThrowsAnyAsync<Exception>(async () => await run.Results.ReadAllAsync().ToListAsync());
    }

    [Fact]
    public async Task 取り消すと完了せずに止まる()
    {
        using var temp = new TempDirectory("walker-cancel");
        for (var i = 0; i < 50; i++)
        {
            temp.CreateSubDirectory($"d{i}");
        }

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var run = RecursiveSearchWalker.Start(temp.Root, "x", false, Make, 2, cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run.Completion);
    }

    [Fact]
    public async Task ワーカー数が1でも全件を返す()
    {
        using var temp = new TempDirectory("walker-single");
        var sub = temp.CreateSubDirectory(Path.Combine("a", "b"));
        var hit = Path.Combine(sub, "needle.txt");
        File.WriteAllText(hit, "x");

        var (paths, truncated) = await RunAsync(temp.Root, "needle", workers: 1);

        Assert.Equal((hit, false), (Assert.Single(paths), truncated));
    }

    [Theory]
    [InlineData(0x9000001Au, false)]
    [InlineData(0x80000013u, false)]
    [InlineData(0xA0000003u, true)]
    [InlineData(0xA000000Cu, true)]
    [InlineData(0u, true)]
    [InlineData(null, true)]
    public void 別の場所を指す再解析ポイントだけをリンクとみなす(uint? tag, bool expected)
        => Assert.Equal(expected, DirectoryLink.IsLinkTag(tag));

    [Fact]
    public void 長いパスでも再解析ポイントの種類を読める()
    {
        using var temp = new TempDirectory("long-reparse");
        var target = temp.CreateSubDirectory("target");
        var shortParent = temp.CreateSubDirectory("p");
        TestJunction.Create(Path.Combine(shortParent, "link"), target);
        var longParent = Path.Combine(temp.Root, new string('a', 120), new string('b', 120));
        Directory.CreateDirectory(longParent);
        Directory.Move(shortParent, Path.Combine(longParent, "p"));
        var link = Path.Combine(longParent, "p", "link");

        try
        {
            Assert.Equal(0xA0000003u, FileOperationDiagnostics.ReadReparseTag(link));
        }
        finally
        {
            Directory.Delete(link);
        }
    }
}
