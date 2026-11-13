using Kiriha.Services;
using Kiriha.ViewModels;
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
    public void 履歴が空ならUndoもRedoも取り出せない()
    {
        Reset();

        Assert.False(FileUndoService.CanUndo);
        Assert.False(FileUndoService.CanRedo);
        Assert.Null(FileUndoService.TakeUndo());
        Assert.Null(FileUndoService.TakeRedo());
    }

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
        Assert.NotNull(undo);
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
    public void 移動履歴は実際の出力パスをそのまま保持する()
    {
        Reset();
        var actual = new FileOperationTransfer(@"C:\src\report.txt", @"D:\dst\report (2).txt");

        FileUndoService.RecordMoved([actual]);

        var entry = Assert.IsType<FileHistoryTransaction>(FileUndoService.TakeUndo());
        Assert.Equal(FileHistoryOperationKind.Moved, entry.Entry.Kind);
        Assert.Equal(actual, Assert.Single(entry.Entry.Transfers));
    }

    [Fact]
    public void 上限を超えたら古い操作から捨てる()
    {
        Reset();
        for (var i = 0; i < 40; i++)
        {
            FileUndoService.RecordCreated([$@"C:\src\f{i}.txt"]);
        }

        // 直近 32 件だけが残る（f8 〜 f39）
        var seen = new List<string>();
        while (FileUndoService.TakeUndo() is { } entry)
        {
            seen.Add(Assert.Single(entry.Entry.CreatedPaths));
        }

        Assert.Equal(32, seen.Count);
        Assert.Equal(@"C:\src\f39.txt", seen[0]);
        Assert.Equal(@"C:\src\f8.txt", seen[^1]);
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
    public void 置換して復元した項目はRedoで消さない()
    {
        var item = Item("report.txt");
        var transfer = new FileOperationTransfer(item.RecycledParsingName, item.OriginalPath);
        var existing = new HashSet<string>(WindowsPathIdentity.Instance) { item.OriginalPath };

        Assert.False(TabViewModel.IsSafeToRedoRestore(item, transfer, existing));
        Assert.True(TabViewModel.IsSafeToRedoRestore(
            item,
            new FileOperationTransfer(item.RecycledParsingName, @"C:\src\report (2).txt"),
            existing));
    }

    [Fact]
    public void ごみ箱の無いドライブで完全削除された作成項目も取り消し完了として扱う()
    {
        // ごみ箱を使えないボリュームでは Windows が完全削除するため、進捗シンクからごみ箱側の項目が
        // 届かない。削除後に確実に無いと確認できたパスは完了とし、取り消し失敗（エラー 0）と誤報しないこと。
        var created = new[] { @"D:\dest\copied", @"D:\dest\still-there.txt" };
        var remaining = TabViewModel.ResolveUndoneCreationRemaining(
            created,
            [],
            path => !path.EndsWith("still-there.txt", StringComparison.OrdinalIgnoreCase));

        Assert.Equal([@"D:\dest\still-there.txt"], remaining);
    }

    [Fact]
    public void ごみ箱へ入った作成項目は実在確認なしで完了として扱う()
    {
        // ごみ箱へ移した項目はシンクの報告が正本。同名の項目が別に作られていても取り消し済みとする。
        var recycled = new RecycledItem(@"C:\dest\copied", @"::{645FF040-5081-101B-9F08-00AA002F954E}\copied");
        var remaining = TabViewModel.ResolveUndoneCreationRemaining(
            [@"C:\dest\copied", @"C:\dest\cancelled.txt"],
            [recycled],
            _ => false);

        Assert.Equal([@"C:\dest\cancelled.txt"], remaining);
    }

    [Fact]
    public void 存在を確認できない作成項目は取り消し完了にしない()
    {
        // ネットワーク切断やメディア未挿入で到達できない場合、実体が残っている可能性がある。
        // 成功と表示して履歴から消さず、残件として取り消し履歴に戻すこと。
        var remaining = TabViewModel.ResolveUndoneCreationRemaining(
            [@"\\server\share\copied.txt"],
            [],
            _ => false);

        Assert.Equal([@"\\server\share\copied.txt"], remaining);
    }

    [Fact]
    public void 実在の判定は確実に無い場合だけ不在とする()
    {
        using var temp = new TempDirectory("undo-absent");
        var existingFile = temp.CreateFile("exists.txt");
        var existingFolder = temp.CreateSubDirectory("folder");

        Assert.False(TabViewModel.IsConfirmedAbsent(existingFile));
        Assert.False(TabViewModel.IsConfirmedAbsent(existingFolder));
        Assert.True(TabViewModel.IsConfirmedAbsent(temp.Combine("gone.txt")));
        Assert.True(TabViewModel.IsConfirmedAbsent(Path.Combine(temp.Root, "missing-parent", "gone.txt")));

        // ドライブごと無い（外れたメディア等）場合は「確認できない」として不在にしない。
        var unusedDrive = Enumerable.Range('D', 'Z' - 'D' + 1)
            .Select(letter => $"{(char)letter}:\\")
            .FirstOrDefault(root => !Directory.Exists(root));
        if (unusedDrive is not null)
        {
            Assert.False(TabViewModel.IsConfirmedAbsent(Path.Combine(unusedDrive, "copied.txt")));
        }
    }
}
