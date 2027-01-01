# AGENTS.md

Kiriha は Windows 向けのファイルマネージャー（Avalonia UI、.NET 11、Native AOT）。Chrome 風の縦タブ・ブックマーク・設定と、Explorer 風のナビゲーション・ファイル動作を組み合わせる。既定は「Explorer と同じにする」。タブやブラウザーに固有の機能だけ「Chrome と同じにする」。

## 全作業に共通する規則

- 完了の条件は、警告 0 件のビルド、全テストの成功（全件は `tests/Kiriha.Tests/Run.ps1`）、そして XAML や操作に触れた変更では画面を占有しない確認（Avalonia.Headless）。利用者の画面にウィンドウを出す確認は、事前に了承を得て最後に 1 回だけ短時間で行う（[docs/agents/testing.md](docs/agents/testing.md)）。ビルドとテストが通っても、画面で動く保証にはならない。
- テストと検証は、実ユーザーデータ（`%LocalAppData%` 配下の Kiriha 関連フォルダー、`HKCU\Software\Kiriha`）に触れず、隔離した保存先で行う。
- ログとコミットメッセージは日本語で書く。利用者に見える文字列は `Text.*` キーを全ロケールへ足して参照し、リテラルにしない。
- 補助コマンド（ターミナル、PowerShell、cmd、Explorer、エディター）は、文字列連結せず `TrustedProcessLauncher` と引数リストで起動する。
- 共有パスを繰り返し読む処理は、認証の拒否（`NetworkAuthenticationError`）を「存在しない」や項目単位の失敗として握りつぶさず、最初の拒否で残りを止める。自動の再試行で AD のアカウントがロックされるため。
- DI コンテナーは使わない。`MainWindowViewModel` から直接配線する。
- `packages.lock.json` と `packages.project.lock.json` は手で編集・削除せず、restore で再生成して csproj と一緒にコミットする。
- `IL3053` の抑制と `UseOptimizedPublish=false` は維持する。
- `CHANGELOG.md` は利用者向けのリリースノートなので、削除しない。リリース以外では版を変えない。
- 旧ドメイン `nephilim.jp` は 2026-12-06 に Cloudflare から削除済みで、旧ホストの配信は終了した。現行の配信は `kiriha.kagayoi.com`。

## 変更前に読む文書

次の領域を変更する前に、各文書を読む。

- 概要・CI・R2 転送の確認: [docs/agents/overview.md](docs/agents/overview.md) を読む。
- ビルド・SDK・lock file・publish・兄弟リポジトリ: [docs/agents/build-run.md](docs/agents/build-run.md) を読む。
- テスト・隔離・領域別の実画面確認・UI 自動操作: [docs/agents/testing.md](docs/agents/testing.md) を読む。
- 領域を変えたときの追加の確認: [docs/agents/area-checks.md](docs/agents/area-checks.md) を読む。
- Debug exe の画面の撮影・自動操作: [docs/agents/workflow.md](docs/agents/workflow.md) を読む。
- リリース・配信・CHANGELOG・製品ページ: [docs/agents/release-process.md](docs/agents/release-process.md) を読む。
- タブ・メニュー・ファイル一覧・ギャラリーなど領域別の実装詳細: [docs/agents/architecture.md](docs/agents/architecture.md) を読む。
- コード規約・ウィンドウ装飾・アイコン: [docs/agents/conventions.md](docs/agents/conventions.md) を読む。
- ドメイン移行: 配信先や更新の通信先を変更する前に [docs/agents/2026-07-2027-05-31.md](docs/agents/2026-07-2027-05-31.md) を読む。

システム全体の設計の正本は [DESIGN.md](DESIGN.md)。
