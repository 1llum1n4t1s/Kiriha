# 名前が NUL の項目の完全削除

[file-operations.md](file-operations.md) から分離した節です。

Shellで削除に失敗するのは、葉の名前がちょうど `NUL`（大文字小文字を問わず、ファイルでもディレクトリでも）の項目だけです（実測。AUX・CON・NUL.txt などは消えます）。失敗の形（`0x80070001`、`PostDeleteItem` の `0x80270002`、昇格確認など）はShellに依存するため、戻り値から事後に判定しません。

`DeleteWorkflow.DeleteWithPermanentFallbackAsync`（`DeleteCoreAsync` と `MainWindow.PathOperations.DeletePathsAsync` が共有）の流れは次のとおりです。

1. Shellへ渡す前に、全対象で合計1万項目までの `\?\` 列挙（`ExtendedPathDeleter.FindNulLeaves`）で葉が `NUL` のパスを集めます。再解析点とNULディレクトリの中へは入らず、上限で打ち切ったらWARNを残します。
2. 見つからなければ従来の流れ（`DeleteConventionallyAsync`）を通し、結果を `PermanentDeleteFlow.Classify` で取消・成功・ロック解除・標準UIでの続行・失敗ダイアログへ分けます。上限の先のNULはShellの失敗として扱います。
3. 見つかったら、Kirihaの確認ダイアログ（`Text.Op.PermanentDelete*`）で件数とパスを示し、元に戻せないことを伝えます。NULがディレクトリなら中身ごと消えるため、`ExtendedPathDeleter.CountNulContents` で数えた中身の件数を含む本文に切り替えます。既定と初期フォーカスはキャンセルです。保護された場所のNULは一覧に出さず失敗とします。拒否・確認の失敗では何も消さず、Shellにも渡しません。承認なら `ExtendedPathDeleter.DeleteAll` でNULだけを消し、残った対象を従来の流れへ渡します（`PermanentDeleteFlow.TargetsForShell`）。消せなかったNULを含む対象はShellへ渡しません。
4. 結果は `PermanentDeleteFlow.Combine` でまとめ、NULの失敗を最優先し、次に取消、Shellの失敗の順です。完全削除が1件以上あればステータスに件数を出し、失敗時は件数とエラーを1つのエラー文（`Text.Op.PermanentDeletedPartial`）にします。Undo履歴へは積みません。

どの経路でも、Kirihaの確認かShellの確認に答える前に、ごみ箱を通らない削除は起きません。
