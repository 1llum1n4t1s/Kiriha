using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

[CollectionDefinition(FileHistoryCollection.Name, DisableParallelization = true)]
public sealed class FileHistoryCollectionDefinition;

internal static class FileHistoryCollection
{
    public const string Name = "FileOperationHistory";
}

[Collection(FileHistoryCollection.Name)]
public class FileUndoTests
{
    private static RecycledItem Item(string name)
        => new($@"C:\src\{name}", $@"::{{645FF040-5081-101B-9F08-00AA002F954E}}\{name}");

    private static void Reset() => FileUndoService.ClearForTests();

    [Fact]
    public void 削除をUndoしてRedoすると新しいごみ箱項目へ戻せる()
    {
        Reset();
        var deleted = new[] { Item("a.txt"), Item("b.txt") };

        FileUndoService.RecordDeleted(deleted);

        Assert.True(FileUndoService.CanUndo);
        var undo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal(FileHistoryOperationKind.Deleted, undo.Entry.Kind);
        Assert.Equal(deleted, undo.Entry.RecycledItems);

        FileUndoService.CompleteUndo(
            undo,
            remainingUndo: null,
            redo: FileHistoryEntry.Created(deleted.Select(item => item.OriginalPath).ToArray()));

        Assert.False(FileUndoService.CanUndo);
        Assert.True(FileUndoService.CanRedo);

        var redo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeRedo());
        Assert.Equal(FileHistoryOperationKind.Created, redo.Entry.Kind);
        Assert.Equal(deleted.Select(item => item.OriginalPath), redo.Entry.CreatedPaths);

        var redeleted = new[] { Item("a-redone.txt"), Item("b-redone.txt") };
        FileUndoService.CompleteRedo(redo, remainingRedo: null, undo: FileHistoryEntry.Deleted(redeleted));

        var nextUndo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal(redeleted, nextUndo.Entry.RecycledItems);
        Assert.False(FileUndoService.CanRedo);
    }

    [Fact]
    public void 新しい利用者操作はRedo履歴を破棄する()
    {
        Reset();
        FileUndoService.RecordDeleted([Item("old.txt")]);
        var undo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        FileUndoService.CompleteUndo(undo, null, FileHistoryEntry.Created([@"C:\src\old.txt"]));

        Assert.True(FileUndoService.CanRedo);
        FileUndoService.RecordCreated([@"C:\src\new.txt"]);

        Assert.True(FileUndoService.CanUndo);
        Assert.False(FileUndoService.CanRedo);
    }

    [Fact]
    public void 部分成功では未処理分と成功分を別々に保持する()
    {
        Reset();
        FileUndoService.RecordCreated([@"C:\src\a.txt", @"C:\src\b.txt"]);
        var transaction = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());

        FileUndoService.CompleteUndo(
            transaction,
            remainingUndo: FileHistoryEntry.Created([@"C:\src\b.txt"]),
            redo: FileHistoryEntry.Deleted([Item("a.txt")]));

        var remaining = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal([@"C:\src\b.txt"], remaining.Entry.CreatedPaths);
        var redone = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeRedo());
        Assert.Equal([Item("a.txt")], redone.Entry.RecycledItems);
    }

    [Fact]
    public void Undo中に新しい操作が完了したら古いRedoは復活しない()
    {
        Reset();
        FileUndoService.RecordCreated([@"C:\src\before.txt"]);
        var undo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());

        FileUndoService.RecordCreated([@"C:\src\after.txt"]);
        FileUndoService.CompleteUndo(
            undo,
            remainingUndo: null,
            redo: FileHistoryEntry.Deleted([Item("before.txt")]));

        Assert.False(FileUndoService.CanRedo);
        var latestUndo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal(@"C:\src\after.txt", Assert.Single(latestUndo.Entry.CreatedPaths));
    }

    [Fact]
    public void Undo中の新操作後も未処理分は新操作より古く残す()
    {
        Reset();
        FileUndoService.RecordCreated([@"C:\src\before.txt"]);
        var undo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());

        FileUndoService.RecordCreated([@"C:\src\after.txt"]);
        FileUndoService.CompleteUndo(
            undo,
            remainingUndo: FileHistoryEntry.Created([@"C:\src\before.txt"]),
            redo: null);

        var latestUndo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal(@"C:\src\after.txt", Assert.Single(latestUndo.Entry.CreatedPaths));
        var earlierUndo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal(@"C:\src\before.txt", Assert.Single(earlierUndo.Entry.CreatedPaths));
    }

    [Fact]
    public void Redo中に新操作が完了したら未処理分も戻したUndoも復活しない()
    {
        Reset();
        FileUndoService.RecordCreated([@"C:\src\a.txt"]);
        var undo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        FileUndoService.CompleteUndo(undo, remainingUndo: null, redo: FileHistoryEntry.Created([@"C:\src\a.txt"]));
        var redo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeRedo());

        FileUndoService.RecordCreated([@"C:\src\after.txt"]);
        FileUndoService.CompleteRedo(
            redo,
            remainingRedo: FileHistoryEntry.Created([@"C:\src\a.txt"]),
            undo: FileHistoryEntry.Deleted([Item("a.txt")]));

        Assert.False(FileUndoService.CanRedo);
        var onlyUndo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal(@"C:\src\after.txt", Assert.Single(onlyUndo.Entry.CreatedPaths));
        Assert.False(FileUndoService.CanUndo);
    }

    [Fact]
    public void 件数が0の結果は履歴へ積まない()
    {
        Reset();
        FileUndoService.RecordCreated([@"C:\src\a.txt"]);
        var transaction = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());

        FileUndoService.CompleteUndo(
            transaction,
            remainingUndo: FileHistoryEntry.Created([]),
            redo: FileHistoryEntry.Deleted([]));

        Assert.False(FileUndoService.CanUndo);
        Assert.False(FileUndoService.CanRedo);
    }

    [Fact]
    public void 履歴が空になった後でも未処理分はUndoの先頭へ戻る()
    {
        Reset();
        FileUndoService.RecordCreated([@"C:\src\a.txt"]);
        var transaction = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        FileUndoService.ClearForTests();

        FileUndoService.CompleteUndo(
            transaction,
            remainingUndo: FileHistoryEntry.Created([@"C:\src\a.txt"]),
            redo: null);

        var restored = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal([@"C:\src\a.txt"], restored.Entry.CreatedPaths);
        Assert.False(FileUndoService.CanUndo);
    }

    [Fact]
    public void 履歴が上限を超えたら最も古い項目から捨てる()
    {
        Reset();
        for (var i = 0; i < 32; i++)
        {
            FileUndoService.RecordCreated([$@"C:\src\p{i}.txt"]);
        }

        var taken = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        FileUndoService.RecordCreated([@"C:\src\new.txt"]);
        FileUndoService.CompleteUndo(taken, remainingUndo: FileHistoryEntry.Created([@"C:\src\p31.txt"]), redo: null);

        var drained = new List<string>();
        while (FileUndoService.TakeUndo() is { } next)
        {
            drained.Add(Assert.Single(next.Entry.CreatedPaths));
        }

        var expected = new List<string> { @"C:\src\new.txt" };
        expected.AddRange(Enumerable.Range(1, 31).Reverse().Select(i => $@"C:\src\p{i}.txt"));
        Assert.Equal(expected, drained);
    }

    [Fact]
    public void ForgetCreatedPathは該当パスだけを作成履歴から外し他の項目を残す()
    {
        Reset();
        FileUndoService.RecordCreated([@"C:\src\a.txt", @"C:\src\b.txt"]);

        FileUndoService.ForgetCreatedPath(@"C:\src\a.txt");

        var remaining = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal([@"C:\src\b.txt"], remaining.Entry.CreatedPaths);
    }

    [Fact]
    public void ForgetCreatedPathで全パスが無くなった作成履歴は項目ごと消える()
    {
        Reset();
        FileUndoService.RecordCreated([@"C:\src\keep.txt"]);
        FileUndoService.RecordCreated([@"C:\src\gone.txt"]);

        FileUndoService.ForgetCreatedPath(@"c:\SRC\GONE.txt");

        var only = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal([@"C:\src\keep.txt"], only.Entry.CreatedPaths);
        Assert.False(FileUndoService.CanUndo);
    }

    [Fact]
    public void ForgetCreatedPathはRedo側の作成履歴からも外す()
    {
        Reset();
        FileUndoService.RecordDeleted([Item("a.txt")]);
        var undo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        FileUndoService.CompleteUndo(undo, null, FileHistoryEntry.Created([@"C:\src\a.txt", @"C:\src\b.txt"]));

        FileUndoService.ForgetCreatedPath(@"C:\src\a.txt");

        var redo = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeRedo());
        Assert.Equal([@"C:\src\b.txt"], redo.Entry.CreatedPaths);
    }

    [Fact]
    public void ForgetCreatedPathは削除と移動の履歴にも履歴に無いパスにも触れない()
    {
        Reset();
        var deleted = new[] { Item("a.txt") };
        var moved = new[] { new FileOperationTransfer(@"C:\src\a.txt", @"C:\dst\a.txt") };
        FileUndoService.RecordDeleted(deleted);
        FileUndoService.RecordMoved(moved);

        FileUndoService.ForgetCreatedPath(@"C:\src\a.txt");
        FileUndoService.ForgetCreatedPath(@"C:\dst\a.txt");

        var movedEntry = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal(moved, movedEntry.Entry.Transfers);
        var deletedEntry = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal(deleted, deletedEntry.Entry.RecycledItems);
    }

    [Theory]
    [InlineData(@"D:\dest\a", @"D:\dest\a", false, true)]
    [InlineData(@"D:\dest\a", @"D:\dest\a", true, false)]
    [InlineData(@"D:\dest\a - コピー", @"D:\dest\a", true, true)]
    [InlineData(@"D:\dest\b", @"D:\dest\a", false, false)]
    [InlineData(@"D:\dest\a\sub", @"D:\dest\a\sub", false, false)]
    [InlineData(@"D:\dest\a", null, false, false)]
    public void 今回作ったと確かめられる直下の項目だけを元に戻せる(string destination, string? target, bool occupied, bool expected)
    {
        var transfer = new FileOperationTransfer(@"C:\src\a", destination)
        {
            Target = target is null ? null : new FileOperationTarget(target, occupied, occupied, true),
        };

        var marked = FileOperationService.MarkCreated([transfer], new Dictionary<string, FileOperationTarget>(), @"D:\dest\");

        Assert.Equal(expected, Assert.Single(marked).Undoable);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void 終わらなかったフォルダーの転送は宛先が変わったものとして扱う(bool folder, int expected)
    {
        var targets = new Dictionary<string, FileOperationTarget>
        {
            [@"C:\src\a"] = new(@"D:\dest\a", false, false, folder),
        };

        var marked = FileOperationService.MarkCreated([], targets, @"D:\dest", _ => false);

        Assert.Equal(expected, marked.Count);
        Assert.DoesNotContain(marked, transfer => transfer.Undoable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 履歴に積めない転送があれば前の履歴を消し積める分だけを残す(bool move)
    {
        Reset();
        FileUndoService.RecordCreated([@"D:\dest"]);

        FileUndoService.RecordCompletedTransfers(
            [
                new FileOperationTransfer(@"C:\src\a", @"D:\dest\a", Undoable: false),
                new FileOperationTransfer(@"C:\src\b", @"D:\dest\b"),
            ],
            move);

        Assert.Equal(1, FileUndoService.TakeUndo()!.Entry.ItemCount);
        Assert.False(FileUndoService.CanUndo);
        Assert.False(FileUndoService.CanRedo);
    }

    [Fact]
    public void 高画質化の結果を置いたら前の履歴を残さない()
    {
        Reset();
        using var temp = new TempDirectory();
        var source = temp.CreateFile("a.jpg");
        FileUndoService.RecordCreated([temp.Combine("a.ML-x4.png")]);

        GalleryMlService.PublishFile(temp.CreateFile("work.tmp"), source, "ML-x4", ".png", CancellationToken.None);

        Assert.False(FileUndoService.CanUndo);
    }

    [Theory]
    [InlineData(@"D:\a.txt", true, false)]
    [InlineData(@"D:\a.txt", false, true)]
    [InlineData(@"D:\a (2).txt", true, true)]
    public void 履歴の移動で既存のファイルを置き換えたら元に戻せない(string destination, bool occupied, bool expected)
    {
        var transfer = new FileOperationTransfer(@"C:\a.txt", destination)
        {
            Target = new FileOperationTarget(@"D:\a.txt", occupied, false, false),
        };

        Assert.Equal(expected, FileOperationService.MarkMerged(transfer).Undoable);
    }

    [Fact]
    public void 何も変えなかったやり直しに別の操作が割り込んでも履歴を残す()
    {
        Reset();
        FileUndoService.RecordCreated([@"D:\old"]);
        FileUndoService.RecordMoved([new(@"C:\z", @"D:\F\z")]);
        var moved = FileUndoService.TakeUndo()!;
        FileUndoService.CompleteUndo(moved, null, moved.Entry);
        var copy = FileUndoService.MarkStart();
        var redo = FileUndoService.TakeRedo()!;
        FileUndoService.RecordCreated([@"D:\new"]);
        FileUndoService.CompleteRedo(redo, redo.Entry, null);

        FileUndoService.RecordCompletedTransfers([new(@"C:\big", @"D:\big")], move: false, copy);

        Assert.Equal([@"D:\new"], FileUndoService.TakeUndo()!.Entry.CreatedPaths);
        Assert.Equal([@"D:\big"], FileUndoService.TakeUndo()!.Entry.CreatedPaths);
        Assert.Equal([@"D:\old"], FileUndoService.TakeUndo()!.Entry.CreatedPaths);
    }

    [Fact]
    public void やり直しを積めなかったら先に始まったコピーも積まない()
    {
        Reset();
        FileUndoService.RecordMoved([new(@"C:\z", @"D:\F\z")]);
        var moved = FileUndoService.TakeUndo()!;
        FileUndoService.CompleteUndo(moved, null, moved.Entry);
        var copy = FileUndoService.MarkStart();
        var redo = FileUndoService.TakeRedo()!;
        FileUndoService.RecordCreated([@"D:\new"]);
        FileUndoService.CompleteRedo(redo, null, redo.Entry);

        FileUndoService.RecordCompletedTransfers([new(@"C:\F", @"D:\F")], move: false, copy);

        Assert.False(FileUndoService.CanUndo);
    }

    [Fact]
    public void 実行中に履歴が消されたコピーは積まない()
    {
        Reset();
        var started = FileUndoService.MarkStart();
        FileUndoService.RecordCompletedTransfers([new(@"C:\b\DCIM", @"D:\dest\DCIM", Undoable: false)], move: false);

        FileUndoService.RecordCompletedTransfers([new(@"C:\a\DCIM", @"D:\dest\DCIM")], move: false, started);

        Assert.False(FileUndoService.CanUndo);
    }

    [Fact]
    public void 同時に動いた操作は後から始めたものを先に戻す()
    {
        Reset();
        var started = FileUndoService.MarkStart();
        FileUndoService.RecordCreated([@"D:\dest\a\later.txt"]);

        FileUndoService.RecordCompletedTransfers([new(@"C:\a", @"D:\dest\a")], move: false, started);

        Assert.Equal([@"D:\dest\a\later.txt"], FileUndoService.TakeUndo()!.Entry.CreatedPaths);
        Assert.Equal([@"D:\dest\a"], FileUndoService.TakeUndo()!.Entry.CreatedPaths);
    }

    [Fact]
    public void やり直し中に取り消した新規作成は古い履歴を残さない()
    {
        Reset();
        FileUndoService.RecordCreated([@"D:\dest"]);
        FileUndoService.RecordMoved([new(@"C:\src\a", @"D:\dest\a")]);
        var moved = FileUndoService.TakeUndo()!;
        FileUndoService.CompleteUndo(moved, null, moved.Entry);
        var redo = FileUndoService.TakeRedo()!;
        FileUndoService.RecordCreated([@"D:\new"]);
        FileUndoService.ForgetCreatedPath(@"D:\new");

        FileUndoService.CompleteRedo(redo, null, redo.Entry);

        Assert.False(FileUndoService.CanUndo);
    }

    [Fact]
    public void 同じ場所への移動では履歴を変えない()
    {
        Reset();
        FileUndoService.RecordCreated([@"D:\dest"]);

        FileUndoService.RecordCompletedTransfers([new(@"D:\a", @"D:\a", Undoable: false)], move: true);

        Assert.True(FileUndoService.CanUndo);
    }

    [Fact]
    public async Task 戻し先のドライブが無いやり直しでは履歴を変えない()
    {
        Reset();
        using var temp = new TempDirectory();
        var source = temp.CreateFile("a.txt");
        FileUndoService.RecordCreated([temp.Combine("keep")]);
        FileUndoService.RecordMoved([new(source, temp.Combine(@"gone\a.txt"))]);
        var moved = FileUndoService.TakeUndo()!;
        FileUndoService.CompleteUndo(moved, null, moved.Entry);

        await FileHistoryExecutor.RunLatestAsync(undo: false);

        Assert.True(FileUndoService.CanRedo);
        Assert.True(FileUndoService.CanUndo);
    }

    [Theory]
    [InlineData(false, true, 0)]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 1)]
    public void 何もできなかったフォルダーは触れたものに数えない(bool occupied, bool absent, int expected)
    {
        var targets = new Dictionary<string, FileOperationTarget> { [@"C:\src\a"] = new(@"D:\dest\a", occupied, occupied, true) };

        Assert.Equal(expected, FileOperationService.FindUnfinishedFolders([], targets, _ => absent).Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 実行中に履歴が消されたら古い作成の履歴も残さない(bool undo)
    {
        Reset();
        FileUndoService.RecordCreated([@"D:\dest"]);
        FileUndoService.RecordMoved([new FileOperationTransfer(@"C:\src\a", @"D:\dest\a")]);
        var transaction = FileUndoService.TakeUndo()!;
        if (!undo)
        {
            FileUndoService.CompleteUndo(transaction, null, transaction.Entry);
            transaction = FileUndoService.TakeRedo()!;
        }

        FileUndoService.Clear();
        if (undo) FileUndoService.CompleteUndo(transaction, transaction.Entry, null);
        else FileUndoService.CompleteRedo(transaction, null, transaction.Entry);

        Assert.False(FileUndoService.CanUndo);
        Assert.False(FileUndoService.CanRedo);
    }

    [Fact]
    public void やり直し中に別の操作が終わったら古い作成の履歴を残さない()
    {
        Reset();
        FileUndoService.RecordCreated([@"D:\dest"]);
        FileUndoService.RecordMoved([new FileOperationTransfer(@"C:\src\a", @"D:\dest\a")]);
        var moved = FileUndoService.TakeUndo()!;
        FileUndoService.CompleteUndo(moved, null, moved.Entry);
        var redo = FileUndoService.TakeRedo()!;
        FileUndoService.RecordCreated([@"D:\other"]);

        FileUndoService.CompleteRedo(redo, null, redo.Entry);

        Assert.Equal([@"D:\other"], FileUndoService.TakeUndo()!.Entry.CreatedPaths);
        Assert.False(FileUndoService.CanUndo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 元に戻した先で別のフォルダーと混ざったらやり直しに積まない(bool occupied)
    {
        using var temp = new TempDirectory("undo-merge");
        var source = temp.Combine(@"src\A");
        var moved = temp.Combine(@"dest\A");
        Directory.CreateDirectory(temp.Combine("src"));
        Directory.CreateDirectory(moved);
        File.WriteAllText(Path.Combine(moved, "own.txt"), "own");
        if (occupied)
        {
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "precious.txt"), "old");
        }

        Reset();
        FileUndoService.RecordMoved([new FileOperationTransfer(source, moved)]);
        var run = await FileHistoryExecutor.RunLatestAsync(undo: true);

        Assert.Equal(1, run!.Value.Execution.CompletedCount);
        Assert.True(File.Exists(Path.Combine(source, "own.txt")));
        Assert.Equal(!occupied, FileUndoService.CanRedo);
        Reset();
    }

    [Fact]
    public void フォルダーと中の項目を一緒にコピーしても元からあったフォルダーは履歴に入らない()
    {
        using var temp = new TempDirectory("nested-transfer");
        var parent = temp.Combine(@"src\A");
        var child = Path.Combine(parent, "sub");
        var dest = temp.Combine("dest");
        var existing = Path.Combine(dest, "A", "sub");
        Directory.CreateDirectory(child);
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(child, "new.txt"), "new");
        File.WriteAllText(Path.Combine(existing, "precious.txt"), "old");

        var completed = new List<FileOperationTransfer>();
        FileOperationService.CopyOrMove([parent, child], dest, move: false, completed: completed);

        Assert.Equal([Path.Combine(dest, "sub")], completed.Where(transfer => transfer.Undoable).Select(transfer => transfer.DestinationPath));
        Assert.True(File.Exists(Path.Combine(existing, "precious.txt")));
    }
}
