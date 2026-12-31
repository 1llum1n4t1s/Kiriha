# Kiriha システム設計

目的・責務の境界・設計判断の入口です。詳細は [docs/design/](docs/design/) に分割しています。作業規約は [AGENTS.md](AGENTS.md)、実装領域ごとの罠は [references/architecture.md](references/architecture.md) を参照してください。

## 目的

Explorer互換のファイル操作と、Chrome型の垂直タブ・設定・ブックマークを一つのWindowsデスクトップUIに統合するファイルマネージャーです。Windows 10 1809以降のx64／ARM64でNative AOT動作します。

## システム境界

起動・UI調停・ファイル/Shell・永続化・表示資産・ローカライズ・更新配信の責務と、採用済みの設計判断（四つのListBox、Shell API正本、CI署名リリースなど）は [architecture.md](docs/design/architecture.md) にあります。

## 重要な不変条件

Explorer/Chrome基準、Native AOT境界、スレッド規則、Undo/Redo、AtomicFileなどは [conventions.md](docs/design/conventions.md) にあります。

## 主要データフロー

### Windows連携とSteamからのフォルダー表示

既定verbの登録とSteam補完Bridgeの責務は [windows-steam-integration.md](docs/design/windows-steam-integration.md#windows連携とsteamからのフォルダー表示) にあります。

### フォルダーの表示

列挙・仮想化・サムネイル・監視の流れは [folder-view.md](docs/design/folder-view.md#フォルダーの表示) にあります。

### ファイル操作

IFileOperation・Undo・ロック解除・DnDは [file-operations.md](docs/design/file-operations.md#ファイル操作) にあります。

- 削除の失敗の通知: [delete-failure-handling.md](docs/design/delete-failure-handling.md)
- 完全削除の安全策: [permanent-delete-safety.md](docs/design/permanent-delete-safety.md)
- 名前が NUL の項目の完全削除: [nul-permanent-delete.md](docs/design/nul-permanent-delete.md)
- ファイルのドラッグ＆ドロップ: [file-drag-and-drop.md](docs/design/file-drag-and-drop.md)

### 管理者としての起動

昇格は起動先だけで、Kirihaは通常権限のままです。詳細は [elevation-and-bookmarks.md](docs/design/elevation-and-bookmarks.md#管理者としての起動) にあります。アクセス拒否のフォルダーは、利用者が明示的に開いたときだけ確認のうえ、昇格した icacls でそのフォルダーと継承する配下に現在の利用者の読み取り権限を足して開きます。再解析ポイント・ネットワークドライブ・UNC・ドライブ直下は対象外です。subst のドライブは昇格側から見えないことがあり、UAC の承認後に付与が失敗して従来の失敗表示になります（Explorer と同じ方式。[詳細](docs/design/elevation-and-bookmarks.md#アクセス拒否のフォルダーを開く)）。

### お気に入りの選択と起動

選択変更からの起動規則は [elevation-and-bookmarks.md](docs/design/elevation-and-bookmarks.md#お気に入りの選択と起動) にあります。

### ギャラリーとメディア

画像・PDF・動画・ML超解像・動画の高画質化（どちらも、登録した別のPCへの演算の委譲を含む）は [gallery-and-media.md](docs/design/gallery-and-media.md#ギャラリーとメディア) にあります。

- 別ウィンドウのビューアー: [media-viewer.md](docs/design/media-viewer.md)
- ML超解像と別の PC での演算: [ml-super-resolution.md](docs/design/ml-super-resolution.md)
- 動画の高画質化: [video-enhancement.md](docs/design/video-enhancement.md)
- 別の PC での動画変換: [video-remote-conversion.md](docs/design/video-remote-conversion.md)

### ウィンドウ装飾とギャラリーの余白

装飾と余白の状態分岐は [window-decorations.md](docs/design/window-decorations.md#ウィンドウ装飾とギャラリーの余白) にあります。

### 更新と配信

Velopack更新・署名・R2配信は [release-process.md](docs/design/release-process.md#更新と配信) にあります。保存先と移行は [data-model.md](docs/design/data-model.md#保存先とデータ移行) にあります。

## 製品ページの配信先

配信HTMLとCloudflare中継の配置は [release-process.md](docs/design/release-process.md#製品ページの配信先) にあります。

