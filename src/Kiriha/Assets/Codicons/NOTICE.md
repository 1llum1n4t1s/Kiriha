# Codicons（VS Code アイコン）

サイドバーツリーのヘッダー操作ボタン（新しいファイル / 新しいフォルダー / 最新の情報に更新 /
すべて折りたたむ / アクティブ ドキュメントとの同期）のパスデータは
[vscode-codicons](https://github.com/microsoft/vscode-codicons) の
`new-file` / `new-folder` / `refresh` / `collapse-all` / `go-to-file`（`src/icons/*.svg`）を
そのまま埋め込んだもの（npm パッケージ `@vscode/codicons` v0.0.46-24、
upstream commit `abd28d775fc5c40b437b8303807c17a6e63f6d6a`）。

- 取得元: https://registry.npmjs.org/@vscode/codicons/-/codicons-0.0.46-24.tgz
- 元アーカイブの SHA256: d77bf2ed152e82c4b81288c5271a3481c61559d1a5416593756e3b0fe8a02bf1
- ライセンス: Creative Commons Attribution 4.0 International (CC BY 4.0)
- © Microsoft Corporation
- 埋め込み先: `src/Kiriha/Views/MainWindow.axaml`（`Path.Data` として直書き）
