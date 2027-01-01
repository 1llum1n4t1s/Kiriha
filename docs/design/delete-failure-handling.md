# 削除の失敗の扱い

[file-operations.md](file-operations.md) から分離した節です。

通常削除・完全削除とも、使用中エラーを独自の再試行経路へ返すためShellのエラーUIを抑止し、権限昇格の確認はWindowsへ委ねます。アクセス拒否は理由付きの失敗として扱い、ロック解除の再試行には含めません。失敗で止まった削除は、残った対象だけをShell標準のエラー・権限確認UI付きで続行します（全入口が `DeleteWorkflow.ContinueDeleteWithShellUiAsync` を共有）。

使用中（共有違反）は、まずRestart Managerでロック元を検出して終了を確認します。Restart Managerはフォルダーのパスでは使用元を返さないため、配下のファイル（リンクとその先を除き最大2000件。リンクの判定は `DirectoryLink`）とIFileOperationが報告した失敗元で問い合わせます。利用者が拒否したら取消です。ロック元が見つからない・終了を提案できない・終了後も解放されない場合は、Shell標準の「使用中」ダイアログで続行します。

## 失敗の表示

最終結果が失敗で、取消でなく、Shellがエラーを表示していない（`FileOperationResult.ShellShowedErrorUi` が false）場合は、ステータスバーに加えてOKだけのダイアログ（`Text.Op.DeleteFailed*`）で、失敗したパスから作った対象名（複数なら先頭と残り件数）とエラーの説明を出します。ステータスバーは選択中のタブにしか出ないため、ダイアログはウィンドウ単位で `DeleteWorkflow.DeleteFailureReported` から出します。履歴のやり直し経由の削除は独自の表示があるため対象外です。

エラー番号は `ToErrorCode` で `0x8007xxxx` をWin32番号に直し（`0x80070001` は「エラー 1」）、16進で出すのはShell Copy Engine固有のコードだけです。

## 診断ログ

Shellで失敗した削除では、`FileOperationDiagnostics` が読み取りだけで1回のWARNログを残します（先頭10件のSFGAO・ファイル属性・再解析タグ・ドライブとボリューム、ごみ箱の設定とポリシー、フラグ、所要時間、全件数）。成功時と削除以外では出さず、例外を外へ出しません。
