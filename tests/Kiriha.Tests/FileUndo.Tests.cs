using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

[CollectionDefinition(FileHistoryCollection.Name, DisableParallelization = true)]
public sealed class FileHistoryCollectionDefinition;

internal static class FileHistoryCollection
{
    public const string Name = "FileOperationHistory";
}

/// <summary>
/// Ctrl+Z / Ctrl+Y の履歴状態。実際の Shell 操作は別層なので、ここでは
/// 完了済み項目だけが正しいスタックへ遷移することを固定する。
/// </summary>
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
        // 取り出した後に履歴が空のまま版だけ進む（積まれた新操作の数が履歴の件数を超える）。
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
        // 上限ちょうどの履歴へ未処理分を戻すと、最も古い p0 が押し出される。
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
}
