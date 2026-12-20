# 領域別の確認

[testing.md](testing.md) から分離した、領域を変えたときにテストに加えて行う確認です。経路と罠は [references/architecture.md](../../references/architecture.md) を参照する。

以下の「Debug exe で見る・確認する」項目は、[画面を占有しない確認](testing.md#画面を占有しない確認)に従う。画面を出さずに確かめられない分は、利用者の了承を得てから行い、了承が無ければ未確認として報告する。

- Windows 標準アイコン: `ShellThumbnailServiceTests` に加え、Debug exe で通常ファイル・フォルダー・実行ファイル・ショートカットの表示を見る。テストホストとアプリでは manifest の適用条件が違うため、テストの成功だけでは検証済みにならない。
- Shell の削除対象の解決: `ShellFileSystemItemTests` で、実パスの一致、存在しない対象の拒否、隔離した対象だけが消え隣のファイルが残ることを確認する。OneDrive の仮想項目へ誤って解決される不具合は、通常の一時フォルダーでの成功だけでは解消済みにしない。
- ギャラリーのキー処理: Debug exe で、倍率・ガンマのスライダーをマウス操作した後も ← / → と Ctrl+← / Ctrl+→ でファイルを送れること、↑ / ↓ でガンマを調整できることを確認する。動画の全画面・最大化時のシーク、通常サイズの窓でも一時停止中の ← / → がコマ送りになり Ctrl+← / Ctrl+→ はファイルを送ること、Shift 付きのシーク、テキスト入力中の矢印と Alt の履歴移動も見る。
- DnD の自動スクロール: 端の判定のテストに加え、実際のドラッグでポインターを端に静止させたときの継続スクロールと、一覧外への移動・ドロップ・キャンセル後の停止を確認する。設計は [ファイル操作](../design/file-operations.md#ファイル操作) を参照する。
- 管理者実行: 右クリックメニュー3方式（Modern / Shell / System）で、exe の Shell 項目と単一 ps1 の専用項目の表示・重複排除、複数選択や背景で ps1 項目が出ないこと、起動先だけの昇格、UAC 取消後に再試行しないことを実操作で確認する。権限境界は [管理者としての起動](../design/elevation-and-bookmarks.md) を参照する。
- アクセス拒否のフォルダーを開く: `FolderAccessNavigationTests` で、続行→付与→再移動、確認の取消、UAC の取消・icacls の失敗・付与後も拒否される場合に確認を繰り返さないこと、明示していない移動（再読み込み・タブ切り替え・復元）で確認しないこと、固定タブから委譲された新しいタブで確認が出ること、再解析ポイント・ドライブ直下・UNC が対象外であること、付与中の読み直しが飛ばされることを確かめる。テストは付与を差し替えており、実際の UAC 昇格・icacls による ACL 変更（`C:\Windows\Prefetch` など実システムフォルダー）は、利用者の了承を得て実画面で確認する。了承が無ければ未確認として報告する。設計は [管理者としての起動](../design/elevation-and-bookmarks.md#アクセス拒否のフォルダーを開く) を参照する。
- Steam 連携: `SteamScreenshotExplorerBridgeTests` に加え、既定フォルダーアプリ設定の ON/OFF、トレイ格納中、既存 Explorer ウィンドウの再利用と新規ウィンドウを確認し、通常の「エクスプローラーで開く」に影響しないことも見る。設計は [windows-steam-integration.md](../design/windows-steam-integration.md) を参照する。
- データ移行・Setup 保全: `UserDataMigrationTests`・`StorageLayoutTests`・`InstallRegistrationMigrationTests` で、新旧保存先の移行、衝突時の保全、中断後の再開、リセット後に旧データを再導入しないこと、リンクと危険な Setup 引数の拒否を確認する。
  - インストール移動中の退避先とセットアップ登録も隔離する。終了コード 0 だけで成功とせず、削除登録先と、既存の自動起動・Shell 登録だけが補正されることを確認する。
  - 自動移行と Setup のプロセス検出を変えたら `AutomaticStorageMigrationTests`・`SetupProcessDiscoveryTests` も実行する。起動確認は隔離した旧インストール・データ・レジストリで、Setup への引継ぎ、引数付き再起動、取得失敗時に旧配置で起動することを見る。設計は [data-model.md](../design/data-model.md) を参照する。
