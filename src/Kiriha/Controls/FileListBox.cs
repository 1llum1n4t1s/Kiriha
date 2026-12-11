using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;

namespace Kiriha.Controls;

/// <summary>
/// ファイル一覧用の ListBox。行にフォーカスがあるときの Enter / Alt+Enter と Alt+方向キー / Alt+Home を、
/// 標準の選択処理に消費させず FileList_KeyDown と Window.OnKeyDown へ届ける（エクスプローラーと同じ）。
/// </summary>
public sealed class FileListBox : ListBox
{
    /// <summary>XAML で ItemsPanel を指定しない一覧（詳細表示）は、幽霊行を防ぐ <see cref="FileListStackPanel"/> を使う。</summary>
    static FileListBox()
    {
        ItemsPanelProperty.OverrideDefaultValue<FileListBox>(
            new FuncTemplate<Panel?>(() => new FileListStackPanel()));
    }

    /// <summary>テーマと ListBox.files などのセレクターは ListBox のものをそのまま使う。</summary>
    protected override Type StyleKeyOverride => typeof(ListBox);

    /// <summary>標準では Enter も行の選択のきっかけになり、イベントを処理済みにして複数選択も 1 件へ縮める。
    /// Space での選択は残す。</summary>
    protected override bool ShouldTriggerSelection(Visual selectable, KeyEventArgs eventArgs)
        => eventArgs.Key != Key.Enter && base.ShouldTriggerSelection(selectable, eventArgs);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // 標準の移動は Alt 付きでも方向キーと Home を消費するので、戻る / 進む / 上へ / ホームは基底へ渡さない。
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)
            && e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home)
        {
            return;
        }

        base.OnKeyDown(e);
    }
}
