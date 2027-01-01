# システム境界とデータフロー

[DESIGN.md](../../DESIGN.md) から分離した、責務の境界・起動経路・設計判断です。実装領域ごとの詳細と罠は [references/architecture.md](../../references/architecture.md) を参照してください。

## システム境界

| 領域 | 主な実装 | 責務と境界 |
| --- | --- | --- |
| 起動・プロセス | `Program.cs`, `App.axaml.cs` | Velopack初期化、単一プロセス化、Avalonia起動、未処理例外記録。既存プロセスへの起動引数転送はユーザーSIDで保護したNamed Pipeを使う。`BackgroundMemoryTrimmer` は、アプリのどのウィンドウも前面にないまま一定時間たつとヒープを圧縮して作業セットを返す（動画・スライドショー再生中は行わない） |
| UI・状態調停 | `MainWindow.axaml*`, `MainWindowViewModel`, `TabViewModel` | 選択タブ、ナビゲーション、表示モード、入力、DnD、ギャラリーを調停する。動的Shellメニューや座標依存操作はViewのコードビハインドが担当する |
| ファイル・Shell | `FileSystemService`, `DirectoryObservationService`, `FileOperationService`, `FileUndoService`, `Shell*Service`, `ClipboardFileService`, `NewFileCatalog`, `ShellNewScanner` | 列挙、監視、コピー・移動・削除、Undo/Redo、Shellメニュー、ショートカット、クリップボード、新規ファイルの種類をWindows APIへ接続する。Shellメニューの表示はUIスレッドのSTA、ファイル操作やQuick Access取得は専用STA、Shell画像取得はワーカースレッドでCOMを初期化する |
| 永続化・診断ログ | `SettingsService`, `FolderViewSettingsService`, `Logger`, `AppStoragePaths`, `StorageLayout`, `UserDataMigration`, `SetupUserDataBackup` | 設定、フォルダー別表示、診断ログの保存先を `AppStoragePaths` に集約し、テスト時は上書き先へ隔離する。詳細は [data-model.md](data-model.md#保存先とデータ移行) |
| 表示資産・メディア | `ImageDecodeService`, `ShellThumbnailService`, `PdfThumbnailService`, `VideoPlaybackSession`, `VideoFrameView`, `MaterialIconService` | 画像・PDF・動画・Shellアイコンを遅延取得し、UIスレッドを塞がずに表示可能な形式へ変換する |
| AI処理 | `GalleryMlService`, `RemoteMl*`, `VideoEnhance*` | 画像の超解像と動画の高画質化。別のPCからの受付（TCP / UDP 47623）は設定をONにした間だけで、動画は `ffmpeg` を別プロセスで起動する。どちらも別のPCに任せられる。詳細は [ml-super-resolution.md](ml-super-resolution.md#別の-pc-での演算) |
| ローカライズ | `LocalizationService`, `Assets/Locales/*.axaml` | 17言語の同一キー集合を実行時に切り替える |
| 問い合わせ | `SupportDialog`, `Kagayoi.Support.Client` | Kiriha側はUIとローカライズを持ち、認証・検証・送信契約は共有クライアントを正本とする |
| 更新・配信 | `UpdateService`, `scripts/release-local.ps1`, `../vps-web/lp/kiriha/` | Velopack更新、署名済みx64／ARM64成果物のR2配信。詳細は [release-process.md](release-process.md#更新と配信) |
| 検証 | `tests/Kiriha.Tests` | 純粋ロジック、永続化、並行性、パス、ローカライズをxUnit 4で検証する。画面はAvalonia.Headlessで確かめ、実画面でしか確かめられない項目は利用者の了承を得て最後に1回だけ確認する（[testing.md](../agents/testing.md#画面を占有しない確認)） |

依存性注入コンテナーは使わず、`MainWindowViewModel` が共有サービスを直接構築し、各 `TabViewModel` へ渡します。Windows固有処理はServices層とViewのプラットフォーム境界へ閉じ込めます。

## 起動とタブ復元

1. `Program` がVelopackフックを処理し、通常起動へ戻った後に起動引数を呼び出し元のカレントディレクトリで絶対化します。その後、プロセスのカレントディレクトリをインストール先の外へ移し、実行中のSetupの完了を待ってから、単一プロセスMutexを取得します。外部アプリが `current` を保持して更新を妨げないためです。
2. 二重起動時は引数を既存プロセスへ送り、新しいUIは作りません。受領が返らないまま切断された場合（終了中など）は送り直し、単一起動を引き継げたら自分が起動します。30秒の期限か、Setupの実行中は送り直しをやめます。終了と起動が重なっても、開く要求を失わないためです。管理者として動いているKirihaの排他は通常権限から開けないため、開けないときも「起動中」とみなして引数を送ります。
3. 最初のプロセスが `AppStoragePaths.Initialize` でデータ移行・保全データの救済を完了してから、ログを初期化します。失敗時はエラーを表示して終了します。ログ初期化後、通常画面の前に保存先の自動統合を試み、Setupへの引継ぎに成功したらこのプロセスを終了します（[data-model.md](data-model.md#保存先とデータ移行)）。続行する場合は `App` がテーマ・ロケール・Shellオプションを初期化し、`MainWindowViewModel` が設定、固定タブ、前回タブを復元します。
4. `MainWindow` は選択タブを一つのContentTemplateへ投影し、タブ切替時に一覧幅やギャラリービューポートを新しい `TabViewModel` へ同期します。
5. 選択中の通常タブが同じ場所の固定タブへ統合されるときは、戻る・進むの履歴も統合先へ引き継ぎます。固定タブから履歴をたどる場合は、その場所を維持したまま、移動先と移動後の履歴を新しい通常タブへ渡します。背景タブの統合では、操作中の固定タブの履歴を置き換えません。

戻る・進むと履歴メニューは `TabViewModel.NavigateHistoryAsync` に集約し、読み込み成功の確定後に両側の履歴を更新します。読み込み中の重複した履歴移動は拒否し、ガードは要求ごとの所有者を照合して解除するため、古い要求が新しい移動のガードを外しません。

## 採用済みの設計判断

ListBox の構成、直接構築、Shell API の扱い、遅延取得、CI 署名などの判断と理由は [conventions.md](conventions.md#採用済みの設計判断) を参照してください。
