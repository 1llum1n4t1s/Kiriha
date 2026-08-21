using Avalonia.Controls;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// ファイル一覧の複数選択の土台（Avalonia の選択モデル）に対する回帰テスト。
///
/// 「3 つ選択してドラッグを始めると隣のファイルまで選択される」不具合の原因は、
/// 選択の写しである <c>ListBox.SelectedItems</c> を Selection のバッチ更新の内側で
/// Clear/Add していたこと。ここでは
///   1. その書き方が実際に重複を生むこと（＝二度と戻さないための証拠）
///   2. 正本の <c>Selection</c> をインデックスで操作すれば重複しないこと
/// を Avalonia の実物で確認する。
/// </summary>
public class FileListSelectionTests
{
    /// <summary>項目ソースには変更通知のない配列を使う。ObservableCollection を渡すと
    /// Avalonia が変更通知の購読で Dispatcher.VerifyAccess を呼び、UI スレッドを持たない
    /// テストホストでは実行スレッド次第で落ちるため（選択モデルの挙動には関係しない）。</summary>
    private static ListBox CreateListBox(out string[] items)
    {
        items = ["a", "b", "c", "d", "e"];
        var list = new ListBox { SelectionMode = SelectionMode.Multiple, ItemsSource = items };
        return list;
    }

    private static void SelectByModel(ListBox list, params int[] indexes)
    {
        list.Selection.BeginBatchUpdate();
        try
        {
            list.Selection.Clear();
            foreach (var index in indexes)
            {
                list.Selection.Select(index);
            }
        }
        finally
        {
            list.Selection.EndBatchUpdate();
        }
    }

    [Fact]
    public void SelectedItems_を_バッチ更新の内側で差し替えると重複する()
    {
        var list = CreateListBox(out var items);
        SelectByModel(list, 2); // 既定の押下処理が選択を 1 件へ縮めた直後の状態

        // 旧実装と同じ手順: Selection のバッチ更新の内側で写し（SelectedItems）を差し替える
        var selected = list.SelectedItems!;
        list.Selection.BeginBatchUpdate();
        try
        {
            selected.Clear();
            foreach (var entry in new[] { items[0], items[1], items[2] })
            {
                selected.Add(entry);
            }
        }
        finally
        {
            list.Selection.EndBatchUpdate();
        }

        // モデル（＝画面の見た目）は 3 件だが、写しは 5 件に膨らむ。
        // 増えた 2 件は「このバッチで新たに選ばれた a と b」がもう一度 Add されたもの。
        Assert.Equal(3, list.Selection.SelectedItems.Count);
        Assert.Equal(5, selected.Count);
    }

    [Fact]
    public void 重複した写しは解除しても幽霊が残る()
    {
        var list = CreateListBox(out var items);
        SelectByModel(list, 2);

        var selected = list.SelectedItems!;
        list.Selection.BeginBatchUpdate();
        try
        {
            selected.Clear();
            foreach (var entry in new[] { items[0], items[1], items[2] })
            {
                selected.Add(entry);
            }
        }
        finally
        {
            list.Selection.EndBatchUpdate();
        }

        // 見た目を b・c の 2 件へ縮める（＝ a は選択解除）
        SelectByModel(list, 1, 2);

        // モデルは 2 件。しかし写しからは重複のうち 1 つしか消えないため、
        // 画面では非選択の a が SelectedItems に残る（これがドラッグ開始で復活していた）。
        Assert.Equal(2, list.Selection.SelectedItems.Count);
        Assert.Contains(items[0], selected.Cast<object?>());
    }

    [Fact]
    public void Selection_をインデックスで操作すれば重複も幽霊も出ない()
    {
        var list = CreateListBox(out var items);
        SelectByModel(list, 2);

        // 新実装と同じ手順: 正本だけを操作し、写しはモデルに同期させる
        SelectByModel(list, 0, 1, 2);

        Assert.Equal(3, list.Selection.SelectedItems.Count);
        Assert.Equal(3, list.SelectedItems!.Count);

        SelectByModel(list, 1, 2);

        Assert.Equal(2, list.Selection.SelectedItems.Count);
        Assert.Equal(2, list.SelectedItems!.Count);
        Assert.DoesNotContain(items[0], list.SelectedItems!.Cast<object?>());
    }
}
