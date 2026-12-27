using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>ビューアーでの名前の変更と、元に戻す・やり直すに合わせた並びの更新。</summary>
[Collection(FileHistoryCollection.Name)]
public sealed class MediaViewerViewModelFileOperationsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("Kiriha.Tests-viewer-").FullName;
    private MediaViewerViewModel _viewer = null!;

    public MediaViewerViewModelFileOperationsTests() => FileUndoService.ClearForTests();

    public void Dispose()
    {
        FileUndoService.ClearForTests();
        Directory.Delete(_directory, recursive: true);
    }

    private Task Run(Func<Task> test) => UiThread.Instance.Run(async () =>
    {
        using (_viewer = new MediaViewerViewModel(_ => { }))
        {
            await test();
        }
    });

    private string PathOf(string name) => Path.Combine(_directory, name);

    // Size を渡さないのでデコードには進まず、並びとファイルだけを確かめられる。
    private FileSystemEntry Open(string current, params string[] names)
    {
        var items = names.Select(name =>
        {
            File.WriteAllText(PathOf(name), name);
            return new FileSystemEntry { Name = name, DisplayName = name, FullPath = PathOf(name), IsDirectory = false };
        }).ToList();
        _viewer.Load(items, Array.IndexOf(names, current));
        return _viewer.Current!;
    }

    private string[] Names => [.. _viewer.Thumbs.Select(thumb => thumb.Entry.Name)];

    [Fact]
    public Task 名前を変えて元に戻しやり直すと並びも追従すること() => Run(async () =>
    {
        var entry = Open("b.jpg", "a.jpg", "b.jpg", "c.jpg");

        Assert.Equal(PathOf("x.jpg"), await _viewer.RenameAsync(entry, " x.jpg "));
        Assert.Equal(["a.jpg", "x.jpg", "c.jpg"], Names);
        Assert.Equal("x.jpg", _viewer.Current!.Name);

        await _viewer.ExecuteHistoryAsync(undo: true);
        Assert.Equal(["a.jpg", "b.jpg", "c.jpg"], Names);
        Assert.Equal("b.jpg", File.ReadAllText(PathOf("b.jpg")));

        await _viewer.ExecuteHistoryAsync(undo: false);
        Assert.Equal("x.jpg", _viewer.Current!.Name);
        Assert.True(File.Exists(PathOf("x.jpg")));
        Assert.False(File.Exists(PathOf("b.jpg")));
    });

    [Fact]
    public Task 大文字と小文字だけの変更は通ること() => Run(async () =>
    {
        var entry = Open("a.jpg", "a.jpg");
        Assert.Equal(PathOf("A.jpg"), await _viewer.RenameAsync(entry, "A.jpg"));
        Assert.Equal("A.jpg", _viewer.Current!.Name);
    });

    [Theory]
    [InlineData("a.jpg")]
    [InlineData("  ")]
    [InlineData(" a.jpg ")]
    [InlineData("b.jpg")]
    [InlineData("a|.jpg")]
    public Task 変更が無い名前と使えない名前では何も変えないこと(string name) => Run(async () =>
    {
        var entry = Open("a.jpg", "a.jpg", "b.jpg");
        Assert.Null(await _viewer.RenameAsync(entry, name));
        Assert.Equal(["a.jpg", "b.jpg"], Names);
        Assert.Equal("a.jpg", File.ReadAllText(PathOf("a.jpg")));
        Assert.Equal("b.jpg", File.ReadAllText(PathOf("b.jpg")));
    });

    [Fact]
    public Task 入力中に別の一覧が開かれたら名前を変えないこと() => Run(async () =>
    {
        var entry = Open("a.jpg", "a.jpg");
        Open("b.jpg", "b.jpg");
        Assert.Null(await _viewer.RenameAsync(entry, "x.jpg"));
        Assert.True(File.Exists(PathOf("a.jpg")));
    });

    [Fact]
    public Task 画像でなくなった項目は並びから外すこと() => Run(async () =>
    {
        var entry = Open("a.jpg", "a.jpg", "b.jpg");
        Assert.NotNull(await _viewer.RenameAsync(entry, "a.txt"));
        Assert.Equal(["b.jpg"], Names);
        Assert.Equal("b.jpg", _viewer.Current!.Name);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task 順番を待つ間に閉じられたら開き直されても履歴を実行しないこと(bool reopened) => Run(async () =>
    {
        var entry = Open("a.jpg", "a.jpg");
        await _viewer.RenameAsync(entry, "x.jpg");

        await TabViewModel.FileHistoryGate.WaitAsync();
        Task waiting;
        try
        {
            waiting = _viewer.ExecuteHistoryAsync(undo: true);
            _viewer.RequestClose();
            if (reopened) _viewer.CancelPendingClose();
        }
        finally
        {
            TabViewModel.FileHistoryGate.Release();
        }

        await waiting;
        Assert.True(FileUndoService.CanUndo);
        Assert.True(File.Exists(PathOf("x.jpg")));
        Assert.False(_viewer.IsFileBusy);
    });
}
