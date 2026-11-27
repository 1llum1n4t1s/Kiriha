# ファイルのドラッグアンドドロップ

[file-operations.md](file-operations.md) から分離した節です。

`FileDropPolicy` がドラッグ元の許可・希望と修飾キーから操作を解決し、Viewがその結果をプレビューと実行へ渡します。明示された操作が許可されなければ拒否します。Link操作は `TabViewModel.DropShortcutsAsync` から `ShellLinkService` へ分岐し、既存 `.lnk` は内容を複製し、作成したパスだけをUndo履歴へ記録します。

通常のパスがない場合は、`ShellDropData` が `Shell IDList Array` を検証して絶対PIDLをコピーし、フォルダーへのLinkだけを受け付けます。名前解決と `IShellLinkW.SetIDList` による保存はドロップ後に行い、DragOver中のCOM呼び出しとOLE終了後のデータ参照を避けます。

ファイル一覧のドラッグ中の自動スクロールは `MainWindow.FileDragScroll` がタイマーで続けるため、ポインターを止めても表示範囲が動きます。ギャラリー帯は対象外で、一覧外への移動・ドラッグ終了・ウィンドウ終了で止めます。
