using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

public sealed class GogoAuditRegressionTests
{
    [Fact]
    public async Task 同じフォルダーの排他作成は一方だけが作成成功になること()
    {
        using var temp = new TempDirectory("exclusive-directory");
        var path = temp.Combine("new-folder");
        using var start = new Barrier(2);

        var attempts = Enumerable.Range(0, 2)
            .Select(_ => Task.Run(() =>
            {
                start.SignalAndWait();
                return FileSystemService.TryCreateDirectory(path);
            }))
            .ToArray();

        var results = await Task.WhenAll(attempts);

        Assert.Single(results, created => created);
        Assert.Single(results, created => !created);
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public void 競合した新規フォルダーは別名で作成すること()
    {
        using var temp = new TempDirectory("unique-directory");
        var existing = temp.CreateSubDirectory("新しいフォルダー");
        var marker = Path.Combine(existing, "other-process.txt");
        File.WriteAllText(marker, "keep");

        var created = TabViewModel.CreateUniqueDirectory(temp.Root, "新しいフォルダー");

        Assert.Equal(temp.Combine("新しいフォルダー (2)"), created);
        Assert.True(Directory.Exists(created));
        Assert.Equal("keep", File.ReadAllText(marker));
    }

    [Fact]
    public void 排他作成は260文字を超えるパスも扱えること()
    {
        using var temp = new TempDirectory("long-exclusive-directory");
        var current = temp.Root;

        for (var index = 0; Path.Combine(current, $"segment-{index:D2}-abcdefghijklmnop").Length <= 320; index++)
        {
            current = Path.Combine(current, $"segment-{index:D2}-abcdefghijklmnop");
            Assert.True(FileSystemService.TryCreateDirectory(current));
        }

        Assert.True(current.Length > 260);
        Assert.True(Directory.Exists(current));
    }

    [Fact]
    public void 排他作成はデバイス名前空間のパスを保持すること()
    {
        using var temp = new TempDirectory("device-path-directory");
        var path = $@"\\.\{temp.Combine("created")}";

        Assert.True(FileSystemService.TryCreateDirectory(path));
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public async Task 回転待機は警告期限を過ぎても実処理の結果を待つこと()
    {
        var work = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var warned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var waiting = TabViewModel.WaitForRotationCompletionAsync(
            work.Task,
            TimeSpan.FromMilliseconds(10),
            () => warned.TrySetResult());

        await warned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(waiting.IsCompleted);

        work.SetResult(true);

        Assert.True(await waiting);
    }

    [Fact]
    public async Task 回転が期限内に終われば遅延警告を出さないこと()
    {
        var warned = false;

        var result = await TabViewModel.WaitForRotationCompletionAsync(
            Task.FromResult(false),
            TimeSpan.FromSeconds(1),
            () => warned = true);

        Assert.False(result);
        Assert.False(warned);
    }
}
