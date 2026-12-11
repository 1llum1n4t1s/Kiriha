using Avalonia.Controls;

namespace Kiriha.Controls;

/// <summary>
/// 詳細表示のファイル一覧に使う VirtualizingStackPanel。
///
/// Avalonia 12.2.1 では、ScrollIntoView の要求が LayoutManager に保留されたまま
/// 別の行へ ScrollIntoView すると、基底が呼ぶ ExecuteLayoutPass の中で保留分が入れ子で実行され、
/// 外側が作った行コンテナ（_scrollToElement）が回収されずに上書きされる。
/// 取り残されたコンテナはパネルの子のまま古い位置に描かれ続け、選択色の「幽霊行」になる
/// （上の階層へ戻ると以前の行が選択されたまま見え、別フォルダーでは別の行に重なって見える）。
/// 入れ子の要求は外側より古い意図なので、ここで捨てて取り残しを断つ。
/// </summary>
public sealed class FileListStackPanel : VirtualizingStackPanel
{
    private int _scrollIntoViewDepth;

    protected override Control? ScrollIntoView(int index)
    {
        if (_scrollIntoViewDepth > 0)
        {
            return null;
        }

        _scrollIntoViewDepth++;
        try
        {
            return base.ScrollIntoView(index);
        }
        finally
        {
            _scrollIntoViewDepth--;
        }
    }
}
