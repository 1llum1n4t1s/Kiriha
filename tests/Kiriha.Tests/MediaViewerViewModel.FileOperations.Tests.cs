using System.Reflection;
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
        TempFileCleanup.DeleteRecursive(_directory);
    }

    private Task Run(Func<Task> test) => UiThread.Instance.Run(async () =>
    {
        using (_viewer = new MediaViewerViewModel(_ => { }))
        {
            await test();
        }
    });

    private string PathOf(string name) => Path.Combine(_directory, name);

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
    public Task 言語を切り替えると表示中の画像情報を作り直すこと() => Run(async () =>
    {
        var resolver = LocalizationService.ResolverOverride;
        try
        {
            LocalizationService.ResolverOverride = key => "old " + key;
            Open("a.bmp", "a.bmp");
            File.WriteAllBytes(PathOf("a.bmp"), Convert.FromHexString(
                "424D3A0000000000000036000000280000000100000001000000010018000000000004000000000000000000000000000000000000000000FF00"));
            _viewer.IsInfoVisible = true;
            await TestWait.WaitUntilAsync(() => _viewer.Metadata.Count > 0, "画像情報の取得");
            Assert.All(_viewer.Metadata, item => Assert.StartsWith("old ", item.Label));

            LocalizationService.ResolverOverride = key => "new " + key;
            typeof(MediaViewerViewModel).GetMethod("OnLocalizationChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(_viewer, [null, EventArgs.Empty]);

            await TestWait.WaitUntilAsync(() => _viewer.Metadata.Count > 0, "画像情報の作り直し");
            Assert.All(_viewer.Metadata, item => Assert.StartsWith("new ", item.Label));
        }
        finally { LocalizationService.ResolverOverride = resolver; }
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
    public Task 届かない場所の項目は並びから外さないこと() => Run(async () =>
    {
        var path = $@"\\kiriha-{Guid.NewGuid():N}.invalid\share\a.jpg";
        var entry = new FileSystemEntry { Name = "a.jpg", DisplayName = "a.jpg", FullPath = path, IsDirectory = false };
        _viewer.Load([entry], 0);

        await _viewer.RemoveIfMissingAsync(entry);

        Assert.Equal(["a.jpg"], Names);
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

    [Theory]
    [InlineData("foo.", "foo", null)]
    [InlineData("foo. .", "foo", null)]
    [InlineData("FOO.", "foo", "FOO")]
    [InlineData("...", "foo", null)]
    [InlineData(" bar.txt. ", "foo", "bar.txt")]
    [InlineData(".gitignore", "foo", ".gitignore")]
    [InlineData("a..b", "foo", "a..b")]
    [InlineData("foo.", "foo.", null)]
    [InlineData(" foo.", "foo.", null)]
    [InlineData("", "foo", null)]
    public void 新しい名前は実際に付く形にして変わらなければ何もしないこと(string input, string current, string? expected)
        => Assert.Equal(expected, RenameWorkflow.NormalizeNewName(input, current));

    [Fact]
    public Task 名前を変えた後に認証を拒否されても新しい名前で並べ表示できないと知らせること() => Run(async () =>
    {
        var entry = Open("a.jpg", "a.jpg", "b.jpg");
        _viewer.CreateItem = _ => throw new IOException("認証の拒否", unchecked((int)0x8007052E));

        Assert.Equal(PathOf("x.jpg"), await _viewer.RenameAsync(entry, "x.jpg"));

        Assert.Equal(["x.jpg", "b.jpg"], Names);
        Assert.Equal(PathOf("x.jpg"), _viewer.Current!.FullPath);
        Assert.True(_viewer.IsCannotDisplay);
        Assert.Equal("認証の拒否", _viewer.Notice);
    });

    [Fact]
    public Task まとめて元に戻した後に認証を拒否されたら残りを試さず全部を新しい名前で並べること() => Run(async () =>
    {
        Open("x.jpg", "x.jpg", "y.jpg", "z.jpg");
        FileUndoService.RecordMoved([
            new(PathOf("a.jpg"), PathOf("x.jpg")), new(PathOf("b.jpg"), PathOf("y.jpg")), new(PathOf("c.jpg"), PathOf("z.jpg"))]);
        var attempts = 0;
        _viewer.CreateItem = _ =>
        {
            attempts++;
            throw new IOException("認証の拒否", unchecked((int)0x8007052E));
        };

        await _viewer.ExecuteHistoryAsync(undo: true);

        Assert.Equal(1, attempts);
        Assert.Equal(["a.jpg", "b.jpg", "c.jpg"], Names);
        Assert.True(_viewer.IsCannotDisplay);
        Assert.Equal("認証の拒否", _viewer.Notice);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task シェルの機能で中身が変わったときだけ読み直すこと(bool changed) => Run(async () =>
    {
        _viewer.ShellWriteGrace = TimeSpan.Zero;
        var entry = Open("a.jpg", "a.jpg");
        var shown = typeof(MediaViewerViewModel).GetField("_shown", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await TestWait.WaitUntilAsync(() => shown.GetValue(_viewer) is not null, "最初の読み込み");
        var reloaded = 0;
        _viewer.Navigated += (_, _) => reloaded++;
        if (changed) File.WriteAllText(PathOf("a.jpg"), "rotated");

        await _viewer.ReloadIfChangedAsync(entry);

        Assert.Equal(changed, reloaded > 0);
    });
}
