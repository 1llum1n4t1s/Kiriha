# 管理者としての起動とお気に入りの選択

[DESIGN.md](../../DESIGN.md) から分離した節です。

## 管理者としての起動

exeなどの管理者実行はShellの `runas` を保持してWindowsへ委譲します。単一の実在する `.ps1` には、共通ビルダーが独自の管理者実行項目を追加し、その場合だけShellの同じverbを置き換えます。Modern／Shell／Systemの3方式で判定と起動処理を共有し、挙動差と重複を防ぎます。

`PowerShellScriptLauncher` がホスト選択と起動結果の処理、`TrustedProcessLauncher` が信頼できる実行ファイルの解決と引数リストによる起動を担当します。閲覧先やPATHの同名実行ファイルを昇格させず、実行ポリシーも変更しません。昇格するのは起動先だけで、Kirihaは通常権限のままです。UAC取消は再試行せず終了し、それ以外の起動失敗はステータスへ表示します。ホストの探索順とメニューAPIは [references/architecture.md](../../references/architecture.md) の統合メニュー節を参照してください。

## お気に入りの選択と起動

お気に入りの起動は `BookmarkTree_SelectionChanged` が追加された単一リンクを処理し、右クリックによる選択は起動から除外します。`BookmarkTree_PointerReleased` は修飾キーなしの左クリックで単独選択されたリンクを解除し、同じリンクを再度クリックしたときも選択変更から起動できるようにします。修飾キーによる複数選択とグループの開閉に使う選択は保持します。
