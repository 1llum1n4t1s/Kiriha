# Kiriha システム設計

この文書は、現在の実装から確認できるKirihaの目的、主要な責務と境界、データフロー、重要な設計判断をまとめた設計の正本です。エージェント向けの作業規約と必須コマンドは [AGENTS.md](AGENTS.md)、実装領域ごとの詳細と既知の罠は [references/architecture.md](references/architecture.md) を参照してください。

## 目的

Kirihaは、Windows Explorer互換のファイル操作と、Chrome型の垂直タブ・設定・ブックマークを一つのWindowsデスクトップUIに統合するファイルマネージャーです。ファイルやShellの挙動はExplorer、タブやブラウザ型UIはChromeを基準にし、Windows 10 1809以降のx64／ARM64でNative AOT動作します。

## システム境界

| 領域 | 主な実装 | 責務と境界 |
| --- | --- | --- |
| 起動・プロセス | `Program.cs`, `App.axaml.cs` | Velopack初期化、単一プロセス化、Avalonia起動、未処理例外記録。既存プロセスへの起動引数転送はユーザーSIDで保護したNamed Pipeを使う |
| UI・状態調停 | `MainWindow.axaml*`, `MainWindowViewModel`, `TabViewModel` | 選択タブ、ナビゲーション、表示モード、入力、DnD、ギャラリーを調停する。動的Shellメニューや座標依存操作はViewのコードビハインドが担当する |
| ファイル・Shell | `FileSystemService`, `DirectoryObservationService`, `FileOperationService`, `FileUndoService`, `Shell*Service`, `ClipboardFileService` | 列挙、監視、コピー・移動・削除、Undo/Redo履歴、Shellメニュー、ショートカット、クリップボードをWindows APIへ接続する。Shellメニューの表示はUIスレッドのSTA、ファイル操作やQuick Access取得は専用STA、Shell画像取得はワーカースレッドでCOMを初期化して実行する |
| 永続化・診断ログ | `SettingsService`, `FolderViewSettingsService`, `Logger`, `AppStoragePaths` | アプリ全体設定、フォルダー別の表示・並べ替え・列幅、診断ログの保存先を `AppStoragePaths` に集約する。通常は `%LocalAppData%\Kiriha` 配下を使い、テスト時は上書き先へ隔離する |
| 表示資産・メディア | `ImageDecodeService`, `ThumbnailService`, `MediaFoundationFrameServer`, `MaterialIconService` | 画像・PDF・動画・Shellアイコンを遅延取得し、UIスレッドを塞がずに表示可能な形式へ変換する |
| ローカライズ | `LocalizationService`, `Assets/Locales/*.axaml` | 17言語の同一キー集合を実行時に切り替え、Avalonia組み込みUIを含む利用者向け文言を解決する |
| 問い合わせ | `SupportDialog`, `Kagayoi.Support.Client` | Kiriha側はUIとローカライズを持ち、認証・検証・送信契約は共有クライアントを正本とする |
| 更新・配信 | `UpdateService`, `scripts/release-local.ps1`, `../vps-web/lp/kiriha/` | Velopack更新の確認・適用、署名済みx64／ARM64成果物のR2配信、landing Workerからの更新ファイル提供を担う |
| 検証 | `tests/Kiriha.Tests` | 純粋ロジック、永続化、並行性、パス、ローカライズをxUnit 4で検証する。画面レイアウトと操作は実行中Debugビルドで補完する |

依存性注入コンテナーは使わず、`MainWindowViewModel` が共有サービスを直接構築し、各 `TabViewModel` へ渡します。Windows固有処理はServices層とViewのプラットフォーム境界へ閉じ込め、ViewModelは表示状態と操作の調停を担当します。

## 主要データフロー

### 起動とタブ復元

1. `Program` がVelopackフックを処理し、通常起動へ戻った後に起動引数を呼び出し元のカレントディレクトリで絶対化します。その後、プロセスのカレントディレクトリをインストール先の外へ移してから、単一プロセスMutexを取得します。これにより、相対パスの意味を保ちつつ、Kirihaから起動した外部アプリがVelopackの `current` ディレクトリを保持して更新を妨げるのを防ぎます。
2. 二重起動時は引数を既存プロセスへ送り、新しいUIは作りません。
3. `App` がテーマ・ロケール・Shellオプションを初期化し、`MainWindowViewModel` が設定、固定タブ、前回タブを復元します。
4. `MainWindow` は選択タブを一つのContentTemplateへ投影し、タブ切替時に一覧幅やギャラリービューポートを新しい `TabViewModel` へ同期します。

### ライセンスの期限監視

通常のアプリ実行中は `Program` が `LicenseService` のローカル期限監視を所有し、終了時に停止します。試用残日数とオフライン猶予は期限境界および最長1分で再評価し、状態が変わった場合だけUIへ通知します。起動し続けたままでも期限を反映するための監視であり、ネットワーク照会は増やしません。停止後のタイマーコールバックは監視世代で排除し、再開した監視の状態を変更しません。

### Windows連携とSteamからのフォルダー表示

通常のフォルダー起動は `WindowsIntegrationService` がユーザー単位の `Directory` / `Drive` の既定verbを登録し、起動引数を `MainWindowViewModel.OpenShellPaths` へ渡す経路を使います。Steamのスクリーンショット操作はこの登録を経由しないため、`App` が補完用の `SteamScreenshotExplorerBridge` のライフタイムを管理します。

1. `App` は起動時と `OptDefaultFolderApp` の変更時に設定を読み、有効な間だけ監視します。トレイ格納中も監視を続け、設定を無効にすると監視を破棄し、アプリ終了要求時には購読も解除します。
2. Bridgeは専用STAスレッドでWindowsイベントとShellの表示先を照合します。対象の限定条件と既存Explorerウィンドウを保護する判定は [references/architecture.md](references/architecture.md) のSteam連携の説明を参照してください。
3. 対象パスを受け取った `App` がUIスレッドへ処理を送り、`OpenShellPaths` でタブを開いて `RestoreFromTray` でウィンドウを表示します。Shell照会とUI操作のスレッドを分離し、通常のタブ起動経路を共有します。

既定アプリの登録を広げず、実行中のKirihaによる限定的な補完とする設計です。ShellWindowsの照会は生COMポインターと明示的な解放を使い、Native AOTで利用できない動的COM呼び出しを避けます。

### フォルダーの表示

1. ナビゲーション要求を `TabViewModel.NavigateToAsync` が正規化し、フォルダー別設定を適用します。
2. `FileSystemService` がワーカースレッドで列挙し、結果を並べ替え・絞り込みして `Entries` へ反映します。
3. Details／List／Icons／Tilesの各ListBoxが同じ `Entries` を表示し、必要な行だけを仮想化します。
4. サムネイルとShellアイコンは表示領域へ入った行からバックグラウンドで取得し、Background優先度でUIへ戻します。
5. `DirectoryObservationService` の変更通知はバッチへ集約し、変更パスを再取得して該当行だけを更新します。通知欠落などで `NeedsFullReload` になった場合は再列挙し、変化のない行と画像を再利用します。

読み込みの成功だけでなく失敗処理もナビゲーション世代とタブの生存状態を確認し、古い要求が新しい一覧を変更しません。再帰検索の行と画像は専用の索引で所有し、通常一覧の監視用索引を保持します。検索結果の置換・通常一覧への復帰・タブ破棄で専用画像を解放します。検索とフォルダー集計は列挙の採用・再帰判定でも取消を確認し、一致項目やファイルがないツリーでも停止します。

ステータスは翻訳キーと引数を保持し、言語切替時に再解決します。ファイル操作エラーはネイティブコードを保持して説明も再翻訳し、Viewからの操作結果も同じ入口を使います。

監視は同じパスのタブ間で共有します。監視エラー後は再試行間隔を2秒から最大30秒まで延ばし、対象フォルダーが存在しない間は監視を生成せず復帰を待ちます。同じ種類・HRESULTの再開失敗を連続記録せず、復旧時は全購読先へ再列挙を要求して停止中の変更を補います。存在確認と監視の生成・破棄は共有ロックの外で行い、無関係なフォルダーの通知を止めません。最後の購読解除で再試行と通知を停止します。

手動の `RefreshCommand` は `NavigateToAsync(..., forceRefresh: true)` を通り、列挙成功後に表示キャッシュを無効化して行とパンくずを再構築します。画像取得の旧世代を取り消すことで、更新前の非同期結果が再表示されるのを防ぎます。選択はパスで復元し、Viewは開始・完了イベントを受けてスクロール位置を復元します。操作後の再読込と監視通知は差分更新を維持し、通常時のちらつき抑制と、手動で古い表示を解消する操作を両立します。キャッシュごとの扱いは [references/architecture.md](references/architecture.md) の「ファイルリスト描画」を参照してください。

ファイルを指定して起動した直後の「上へ」は、初回ナビゲーションがファイルを表示先フォルダーへ解決し終えるまで待ち、そのフォルダーの親へ移動します。一時的なファイルパスを現在のフォルダーとして扱わないためです。

### ファイル操作

1. UI操作を `TabViewModel` または `MainWindow.PathOperations` が対象パスへ解決します。
2. `FileOperationService` がWindows `IFileOperation` を専用STAスレッドで実行します。
3. 使用中エラーはRestart Managerでロック元を確認し、利用者の確認後に対象プロセスの終了を待って残存パスだけ再試行します。
4. 新規ファイルとフォルダーは排他作成し、その呼び出しが実際に作成したパスだけをUndo履歴へ記録します。同名項目を別タブや外部プロセスが先に作成した場合、一覧の新規フォルダーは別名を選び直します。ツリーの中間フォルダーは既存項目を再利用し、明示的に作るファイルは上書きしません。
5. 完了したコピー・移動・名前変更・ごみ箱への削除は、Shellが完了通知で返した実パス（削除はごみ箱のShell item）だけをUndo/Redo履歴へ記録し、完了後に一覧と選択を更新します。

通常削除・完全削除とも、使用中エラーを独自の再試行経路へ返すためShellのエラーUIを抑止しますが、必要な権限昇格の確認はWindowsへ委ねます。アクセス拒否はWin32とShell Copy Engineのどちらのエラーも理由付きの失敗として扱い、ロック解除の再試行対象には含めません。

Shellの昇格前と昇格後には同じ項目の完了通知が複数届くため、失敗は元パスごとに保持し、同じ項目の成功通知で解消します。他の項目の未解消エラーと全体完了の失敗は保持し、スキップや保留の通知だけで成功とは扱いません。

ファイルのDnDは `FileDropPolicy` がドラッグ元の許可・希望と修飾キーから操作を解決し、Viewがその結果をプレビューと実行へ渡します。明示された操作が許可されない場合は拒否し、表示と実行の食い違いを防ぎます。Link操作は `TabViewModel.DropShortcutsAsync` から `ShellLinkService` へ分岐し、既存 `.lnk` は起動引数などを保持するため内容を複製します。作成完了したパスだけをUndo履歴へ記録します。操作の優先順位とイベント処理の詳細は [references/architecture.md](references/architecture.md) の「入力とDnD」を参照してください。

通常のファイルパスがない場合は、`ShellDropData` が `Shell IDList Array` の構造・サイズ・終端を検証し、親子を結合した絶対PIDLをコピーします。この経路はフォルダーへのLinkだけを受け付け、タブやお気に入りへの登録には使いません。Viewはコピー済みデータを `DropShellShortcutsAsync` へ渡し、ドロップ後に `ShellLinkService` が名前解決と `IShellLinkW.SetIDList` による保存を行います。これにより、スタートメニューの仮想アプリ項目を扱いながら、DragOver中のCOM名前解決とOLE終了後のイベントデータ参照を避けます。作成結果は通常のリンクと同じUndo経路へ渡します。

ファイル一覧のドラッグ自動スクロールは `MainWindow.FileDragScroll` が担当します。Viewが一覧のScrollViewerと端からの位置を解決し、タイマーでスクロールを継続するため、OLEドラッグ中にポインターを静止させても表示範囲を移動できます。ギャラリー帯は対象外です。ドロップ不可の行を越えて移動できるよう、操作可否のプレビュー解除とスクロール停止を分離しています。一覧外への移動、ドラッグ終了、ウィンドウ終了では停止します。

### お気に入りの選択と起動

お気に入りの起動は `BookmarkTree_SelectionChanged` が追加された単一リンクを処理し、右クリックによる選択は起動から除外します。`BookmarkTree_PointerReleased` は修飾キーなしの左クリックで単独選択されたリンクを解除し、同じリンクを再度クリックしたときも選択変更から起動できるようにします。修飾キーによる複数選択とグループの開閉に使う選択は保持します。

### ギャラリーとメディア

1. 選択項目に応じて画像・PDF・動画のデコード経路を選びます。
2. 画像はファイル全体をメモリへ読み込んでからネイティブデコーダーへ渡し、ネイティブ境界を越えるI/O例外を防ぎます。
3. Viewが領域サイズとDPIを `TabViewModel` へ渡し、表示サイズ用デコード、回転、ズーム、パンの中心を決定します。
4. 静止画の回転は同じパスにつきプロセス全体で一つに制限し、キャンセル不能な書き込みの完了まで結果判定を待ち、次の回転を受け付けません。警告期限を超えたことだけでは失敗扱いにしません。
5. 動画はMedia Foundationのフレームサーバーから映像・音声・シーク状態を受け取ります。再生セッションはソースを開く前にネイティブ資源を引き受け、初期化途中の失敗でも破棄します。所有権の詳細は [references/architecture.md](references/architecture.md) の「Media Foundation フレームサーバ」を参照してください。

### ウィンドウ装飾とギャラリーの余白

キャプションボタンはアプリが描画するため、通常のウィンドウ装飾は `BorderOnly` です。`MainWindow.ApplyWindowDecorations` は最大化・全画面で `None` に切り替え、Windowsのサイズ変更枠による画面外への張り出しを避けます。

画面内の余白と輪郭は別の責務です。`MainWindowViewModel.IsGalleryEdgeToEdge` がギャラリー全画面、またはギャラリー表示中の最大化を判定し、コンテンツ領域と画像の余白・角丸・輪郭をなくします。それ以外では通常の角丸領域を保ちます。ウィンドウ状態はViewからViewModelへ同期します。

### 更新と配信

1. `UpdateService` が `kiriha.kagayoi.com` のVelopack manifestを確認します。
2. ローカルリリースはx64／ARM64をNative AOT publishし、Velopackで署名・パッケージ化します。
3. 成果物をR2へ置き、固定URLの配信内容をローカル成果物と照合して、不一致を確認できたURLだけキャッシュをパージします。取得不能はパージの根拠にせず、後段の配信確認で失敗として扱います。その後、manifest・サイズ・SHA-256・署名を公開URLから再検証します。
4. `../vps-web/deploy/lp-gateways/kiriha/worker.js` がlanding pageとR2成果物を同一ホストで配信します。

ローカル成果物は `local-release/<version>/artifacts/` に版ごとに保持し、既存成果物がある場合は再生成を拒否します。publish時はCPUごとにVisual Studioの開発環境を読み込み、Native AOTリンカーへ環境のツールを使用させます。配信前にmanifestの版、パッケージのサイズ・SHA-256、インストーラーの存在と署名を検証し、全成果物のファイル一覧・サイズ・ハッシュと対象RIDを `verified-artifacts.json` へ記録します。配信だけの再開時にも同じ検証を行い、記録との一致を要求します。署名済み成果物の再生成や差し替えを避け、確認済みの同じファイルで配信を再開するための設計です。実行手順は [AGENTS.md](AGENTS.md#build--run) を参照してください。

## 重要な不変条件

- ファイル・Shellの利用者向け挙動はExplorer、タブ型UIはChromeを基準にします。
- P/InvokeとJSONシリアライズはsource-generated方式、Shell COMはsource-generated方式または所有権を明示した生ポインター操作を使い、Native AOTで動作する境界を保ちます。
- Shellメニューは項目と背景の区別を表示方式の切替やフォールバックでも保持し、共通の取得境界で対象を解決します。Win32メニューの追加フォルダー操作は、表示ごとに一度だけ存在確認してコピーした対象を共有し、ネットワーク先などへの同期I/Oを重複させません。通知転送は表示中だけ有効にし、コマンド実行前に解除します。取得APIと通知の詳細は [references/architecture.md](references/architecture.md) の統合メニュー節を参照してください。
- ファイル列挙や画像取得のワーカースレッドからAvaloniaプロパティを読み書きしません。
- パス比較とルート判定は `WindowsPathIdentity` に集約し、区切り文字や大文字小文字の表記差を局所実装へ持ち込みません。
- フォルダー別設定の適用中は保存を抑止し、未記録フォルダーへ直前の状態を持ち越しません。
- 詳細表示の名前列は実ビューポートの余剰を埋め、タブ切替でも表示領域を再同期します。
- 利用者向け文字列は全ロケールに同じ `Text.*` キーと同じプレースホルダー数を持たせます。
- テストは実際の `%LocalAppData%\Kiriha` と `HKCU\Software\Kiriha` を読み書きしません。
- Undo/Redo はShellの完了通知で確認できた項目だけを対象にし、操作前から存在した出力先・他プロセスによる競合生成物・復元時に置換された既存項目を後続の削除対象に含めません。新しいファイル操作は古いRedo履歴を無効化します。
- ファイル書き換えは `AtomicFile` の置換手順を使い、失敗時に元ファイルを保持します。
- 出荷済みアプリを支える旧 `nephilim.jp` の更新・ライセンス経路は移行期限まで維持します。

## 採用済みの設計判断

- **四つのListBoxを使う:** 表示モードごとにテンプレートと仮想化要件が異なるため、単一の万能グリッドより状態共有が明示的になります。代わりに表示モード間の選択・フォーカス復元をコードで同期します。
- **詳細ヘッダーをScrollViewer外に置く:** 行の縦仮想化を保つためです。横オフセットはTransformで同期する必要があります。
- **動的操作をコードビハインドに置く:** Shellメニュー、DnD、複合キー、Win32ハンドルは宣言的XAMLだけでは表現できません。状態と業務契約はViewModel／Serviceへ残します。
- **直接構築を使う:** 小規模デスクトップアプリで依存関係を追いやすくし、AOT時の反射依存を避けます。共有インスタンスの配線責務は `MainWindowViewModel` に集中します。
- **Shell APIを正本にし、コンテキストメニューを二段構えにする:** Explorerとの相互運用性を保つため、管理フォルダーの表示名・アイコン、クリップボード、メニュー、ファイル操作、ショートカットは公開Windows APIを利用します。表示名とアイコンはファイル一覧・タブ・お気に入りで同じShell情報を正本とし、COM apartmentとライフタイム管理の複雑さを受け入れます。Kiriha独自のModernメニューは直接実行できる項目だけを取り込み、サブメニューを含む完全なメニューは「その他のオプションを確認」からWin32メニューへ委ねます。Shiftを押した右クリックは両経路で拡張verbを要求し、複数項目のShell照会は同一親フォルダーに限定して、異なる親の選択にShell項目を混ぜません。
- **クイックアクセスの所属と表示順を分離する:** ピン留めの所属とShell属性は専用STAスレッドで実際のQuick Access名前空間から取得し、KirihaはShellに位置指定APIがないため表示順だけをアプリ設定へ保存します。ピン留め／解除はShell verbへ委譲し、操作後は期待状態になるまで再取得することで、Explorerとの共有と任意の並び順を両立します。
- **表示資産を遅延処理する:** 大きいフォルダーでも入力を優先するため、サムネイル・Shellアイコン・プレビューを可視範囲から非同期取得します。画像が届く前はプレースホルダーを表示します。
- **Windows標準アイコンは項目固有の表示を優先する:** 通常の項目はシステムイメージ一覧から取得し、実パスの照会が失敗した場合や汎用ファイルアイコンを返した場合は拡張子の関連付けで補います。フォルダーや項目固有のアイコンは保持します。実行ファイル・ショートカット・アイコン形式などは、小さい元画像が大きなキャンバス中央へ縮んで表示されるのを避けるためImageFactoryを先に使います。両経路を相互のフォールバックにし、システム一覧の所有権はWindowsに残して取得した画像だけをアプリが管理します。APIとCommon Controls v6のmanifest依存は [references/architecture.md](references/architecture.md) を参照してください。
- **フォルダー別表示を独立保存する:** Explorer同様に場所ごとの表示を再現できます。全体既定とフォルダー記録の二層を保ち、リセット操作で明示的に統合します。`FolderViewSettingsService` はJSONの読込失敗や `Folders: null` に加え、現行スキーマ以降の配列にnull項目や空白のパスがある場合も、辞書へ取り込む前にバックアップを試します。両方を読めなければ空の記録から開始し、旧スキーマの記録は破棄します。`TabViewModel` は未定義の表示モードを適用せず、現在の有効な表示を維持して一覧が消えるのを防ぎます。
- **ローカル署名リリースを使う:** クラウド署名の対話承認が必要なためCIでは完結できません。`vava.config.json` と `scripts/release-local.ps1` が直列publish、署名、R2公開、配信確認を一つの経路にまとめます。

詳細な実装上の注意、実測結果、変更時に維持すべき局所契約は [references/architecture.md](references/architecture.md) にあります。

## 製品ページの配信先

製品ページの配信HTMLは `../vps-web/lp/kiriha/`（編集元は `../vps-web/tools/lp/templates/`）、公開実体はVPSの `/srv/www/lp/kiriha/`。
Cloudflare側の中継設定は `../vps-web/deploy/lp-gateways/kiriha/` に置く。
製品ページの配信経路は `../vps-web/deploy/deploy-lp.ps1` です。公開URLと既存のR2・ライセンス通信を維持したまま、VPS側のHTMLを更新します。
