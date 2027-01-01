# リポジトリ規約

## 書き方

- ログメッセージとコミットメッセージは日本語で書く。
- 利用者に見える文字列はリテラルにしない。`Text.*` キーを全ロケールファイルへ足して参照する（[references/architecture.md](../../references/architecture.md) の「ローカライズ（17言語）」節を読む）。
- DI コンテナーは使わない。`MainWindowViewModel` から、コンストラクター引数と共有インスタンスで直接配線する。

## 入力欄

利用者の入力は、確定するとき（欄を離れる・Enter・送信・保存）に前後の空白を全角も含めて取り除く。入力中に書き換えるとカーソルがずれるため。名前の変更では、未編集の確定を改名にしない（前後に空白を持つ実在の名前が変わるため）。

## プロセス起動

アプリが用意する補助コマンド（ターミナル、PowerShell、cmd、Explorer、エディター）は、コマンドラインを文字列連結せず、`TrustedProcessLauncher` と引数リストで起動する。利用者が選んだファイルそのものを登録済みのシェルハンドラーで開くときだけ、`UseShellExecute` を直接使ってよい。

## プロセス間の排他

起動・Setup・データ移行のように、通常権限と管理者の両方のプロセスが同じ名前の Mutex を使う排他は、`SharedMutex` を通す。管理者側が作った Mutex は通常権限から開けず、`new Mutex` だと例外で終了するため。`SharedMutex` は開けない間を「保持中」として扱う。

## ウィンドウ装飾

[docs/design/window-decorations.md](../design/window-decorations.md) の状態分岐を維持する。

- `ApplyWindowDecorations` は `Opened` からも再適用する（プラットフォームウィンドウの生成前の設定だけでは反映されない）。
- 最大化での起動、復元後のリサイズ、タスクバー領域の保持を実画面で確認する（[画面を占有しない確認](testing.md#画面を占有しない確認)に従い、事前に了承を得る）。
- ギャラリーの余白を変えるときは `ContentIslandMargin` / `ContentIslandCornerRadius` / `IsContentIslandOutlineVisible` / `GalleryImageMargin` を併せて確認する。
- `IsWindowMaximized` は `WindowState` の変更時と状態復元後に View から同期する。
- クリップ用の `RectangleGeometry` は論理ツリーの外にあるので、`$parent[Window]` を使わず、`ElementName=ContentIsland` の `CornerRadius.TopLeft` にバインドする。

## アイコン

`ApplicationIcon`（exe のアイコン）と、`AvaloniaResource` の `icon\app_icon.png`（ウィンドウとタスクバーのアイコン）は別物。アイコンを変えるときは両方を更新する。

## 依存の配置

ML 超解像・問い合わせ API の兄弟リポジトリ依存は [build-run.md](build-run.md) を参照する。
