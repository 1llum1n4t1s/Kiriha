using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>同じ宛先へ重なった移動を、元に戻す履歴から外す判定。</summary>
public sealed class CollidedMovesTests
{
    private static List<bool> Undoable(string[] destinations, string[] sourceFolders, bool isDirectory)
        => [.. FileOperationService.MarkCollidedMoves(
                [.. destinations.Select((name, i) => new FileOperationTransfer($@"C:\{i}\x", @"C:\d\" + name))],
                sourceFolders,
                @"C:\d",
                _ => isDirectory)
            .Select(transfer => transfer.Undoable)];

    [Fact]
    public void 置き換えたファイルは最後の1件だけを残すこと()
        => Assert.Equal([false, true, true], Undoable(["a", "a", "b"], [], isDirectory: false));

    [Fact]
    public void 混ざったフォルダーは全件を外すこと()
        => Assert.Equal([false, false], Undoable(["a", "a"], [], isDirectory: true));

    [Fact]
    public void 同名フォルダーが複数ある宛先は1件だけでも外し別名で残したものは残すこと()
        => Assert.Equal([false, true], Undoable(["a", "a (2)"], [@"C:\0\a", @"C:\1\a"], isDirectory: true));
}
