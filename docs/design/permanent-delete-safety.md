# 完全削除の安全規則

[nul-permanent-delete.md](nul-permanent-delete.md) の `ExtendedPathDeleter` が守る規則です。

- 再解析点（Junction・シンボリックリンク・マウントポイント）の中へ入らず、リンク自体だけを消します。判定は `FILE_FLAG_OPEN_REPARSE_POINT` で開いたハンドルの属性で行い、展開中のディレクトリは `FILE_SHARE_DELETE` なしで開いたままにして差し替えを防ぎます。再帰ではなく明示的なスタックで後順に消します。
- 削除はハンドル基準（`FileDispositionInfoEx` の POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE）で、ReadOnly属性を触りません。POSIX削除が使えないときだけReadOnlyを外して消し、失敗したら戻します。リンク数が2以上なら外さずアクセス拒否にします。
- ドライブのルート、Windows・System・Program Files・ProgramDataとその配下、ユーザープロファイルとその親を拒否します。判定は渡されたパスと、最初に開いたハンドルの実パス（`GetFinalPathNameByHandleW`）の両方で行い、同じハンドルで削除します。実パスを求められない形や認識できないパス形式も拒否します。
- 失敗項目を集めて可能な範囲を続け、例外を外へ出さず、開始・結果・失敗をINFO/WARNで残します。
- OneDriveのクラウドファイル（再解析点）の配下は中身を消せず、失敗として報告します。
- 実際の `IFileOperation` を呼ぶテストは、昇格確認を外したテスト専用の `SilentShellFlags` を使い、パスは隔離した一時フォルダーの中に限ります。標準UIでの続行は実際のShellでは呼びません。
