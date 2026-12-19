# ファイル操作

[DESIGN.md](../../DESIGN.md) から分離した節です。

## ファイル操作

1. UI操作を `TabViewModel` または `MainWindow.PathOperations` が対象パスへ解決します。
2. `FileOperationService` がWindows `IFileOperation` を専用STAスレッドで実行します。
3. 使用中エラーはRestart Managerでロック元を確認し、利用者の確認後に対象プロセスの終了を待って残存パスだけ再試行します。
4. 新規ファイルとフォルダーは排他作成し、実際に作成したパスだけをUndo履歴へ記録します。同名が先に作られた場合、一覧の新規フォルダーは別名を選び直し、明示的に作るファイルは上書きしません。新規ファイルは選んだ種類に応じて空のファイル、Windowsの登録データのバイト列、またはテンプレートの内容を書き込みます。テンプレートは先に読み取り用に開き、作成後に失敗したときは自分が作ったファイルだけを削除します。名前入力をキャンセルしたとき消すのは長さ0のファイルだけで、内容を持つファイルは残します。
5. 完了したコピー・移動・名前変更・ごみ箱への削除は、Shellが完了通知で返した実パスだけをUndo/Redo履歴へ記録し、一覧と選択を更新します。

Shellの昇格前後には同じ項目の完了通知が複数届くため、失敗は元パスごとに保持し、同じ項目の成功通知でだけ解消します。スキップや保留の通知は成功と扱いません。

削除の失敗・使用中・アクセス拒否の扱いと失敗ダイアログは [delete-failure-handling.md](delete-failure-handling.md)、Shellで消せない名前 `NUL` の確認付き完全削除は [nul-permanent-delete.md](nul-permanent-delete.md)、その削除器の安全規則は [permanent-delete-safety.md](permanent-delete-safety.md)、DnDとドラッグ中の自動スクロールは [file-drag-and-drop.md](file-drag-and-drop.md) にあります。
