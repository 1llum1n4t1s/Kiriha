# AGENTS.md

This file provides guidance to Codex (Codex.ai/code) when working with code in this repository.

## What this is

Kiriha is a Windows desktop file manager (Avalonia UI, .NET 11, native AOT) that intentionally combines two UI vocabularies: **Chrome-inspired vertical tabs / bookmarks / settings**, and **Windows Explorer's** navigation and file behavior (plain-text address bar with status-bar breadcrumbs, command bar, shell context menus, quick access, clipboard/DnD semantics). When implementing a feature, the default is "match what Explorer does" unless the feature is inherently tab/browser-shaped (in which case "match what Chrome does").

`Kiriha.slnx` holds three .NET projects: the app (`src/Kiriha/Kiriha.csproj`), its xUnit 4 test project (`tests/Kiriha.Tests/Kiriha.Tests.csproj`), and the Native AOT Setup wrapper (`src/Kiriha.Setup/Kiriha.Setup.csproj`). The wrapper embeds the signed Velopack Setup during release packaging and preserves legacy user data before running it. `.github/workflows/dependency-validation.yml` runs, on Windows for pushes to `main`, every PR, and manual dispatch, the R2 transfer fixture check (`tests/R2Transfer/Run.ps1`), locked solution restore, a Release build of the Setup wrapper, and Release tests (which build the app and test project). The NuGet package cache (`~/.nuget/packages`) is restored on non-tag, non-`release/` runs and saved only from `main`. `tests/R2Transfer/` verifies the shared R2 upload/download helper `scripts/R2Transfer.Core.cs` and its PowerShell entry point (`scripts/R2Distribution.Common.ps1`) used by the release script: `TransferTests.cs` replaces the HttpClient transport with an in-memory fake, so it never reaches the network or real R2. Run it from PowerShell 7.2+ with a new, unused absolute work directory (it refuses an existing path or a linked ancestor), e.g. `pwsh -NoProfile -File tests/R2Transfer/Run.ps1 -WorkRoot $env:TEMP\r2-transfer-check`; the workflow passes `-WorkRoot (Join-Path $env:RUNNER_TEMP 'r2-transfer-check')`. It is not part of `dotnet test`. Other changes require local verification. The repository also contains the local signed-release pipeline in `scripts/release-local.ps1` and the VPS landing page in `../vps-web/lp/kiriha/`.

## Build & run

SDK は `global.json` の `11.0.100` に固定する。公式の Windows x64 SDK ZIP をリポジトリ直下の `.dotnet/`（Git 対象外）へ展開するか、同じ SDK をシステムへインストールする。`.NET 10` 以降の `dotnet` ホストは `sdk.paths` に従ってローカル SDK を選択する。ローカルランタイムで直接起動するときは `.\.dotnet\dotnet.exe run --project src/Kiriha/Kiriha.csproj` を使う。別の SDK へ移す場合は SDK の固定値と lock file を一緒に更新・検証する。

```bash
dotnet build src/Kiriha/Kiriha.csproj      # or: dotnet build Kiriha.slnx
dotnet run --project src/Kiriha/Kiriha.csproj
```

Tests (xUnit 4 + Microsoft Testing Platform; `global.json` selects the runner):

テスト実行環境には PowerShell 7 の `pwsh.exe` をPATH上に用意する。`ProcessLockSafetyTests` がファイルをロックする独立プロセスとして起動するため、Windows PowerShellだけでは不足する。アプリ利用者の必須環境には含めない。

```bash
dotnet test --project tests/Kiriha.Tests/Kiriha.Tests.csproj
dotnet test --project tests/Kiriha.Tests/Kiriha.Tests.csproj --filter "FullyQualifiedName~LocaleDetectionTests"
```

**`dotnet build Kiriha.slnx` and `dotnet build <csproj>` write to two different output trees.** `Kiriha.slnx` pins `Platform=x64`, which lands in `bin/x64/<Config>/…`; building a csproj directly (and `dotnet test`, which resolves the assembly the same way) uses `bin/<Config>/…`. So `dotnet build Kiriha.slnx -c Release` followed by `dotnet test … --no-build` silently runs a **stale** assembly from the other tree and can report an outdated pass count. Prefer `dotnet test --project tests/Kiriha.Tests/Kiriha.Tests.csproj` (let it build); if you use `--no-build`, build the test csproj itself first, not the solution.

Native AOT publish:

```bash
dotnet publish src/Kiriha/Kiriha.csproj -c Release
# output: src/Kiriha/bin/Release/win-x64/publish/Kiriha.exe
```

`Kiriha.csproj` の `UseOptimizedPublish=false` を維持し、リリーススクリプトの `Assert-CompiledAvaloniaResources` による署名前検証を省略しない。理由と検証対象は [DESIGN.md](DESIGN.md#更新と配信) を参照する。SDK・Avalonia・publish設定の変更時は、Debug起動とテストに加え、publish済み実行ファイルをテスト用の保存先へ隔離して起動し、画面表示と操作を署名・アップロード前に確認する。

From Git Bash, AOT's link step needs vswhere on PATH or it fails:
```bash
export PATH="$PATH:/c/Program Files (x86)/Microsoft Visual Studio/Installer"
```

When an explicit release is requested, use the `vava` workflow. Official releases run `scripts/release-local.ps1` in GitHub Actions via `.github/workflows/release.yml`, which starts automatically when `/vava` pushes a lightweight tag `v<version>` on the bumped `main` commit; its `test` job (R2 transfer check, locked restore, Setup build, Release tests) must pass before the signing/distribution job starts (trigger: push of tag `v<x.y.z>`, gated by a `guard` job that requires a lightweight tag on the pushed commit, an ancestor of the default branch, and a match with `Directory.Build.props`; `workflow_dispatch` is only for re-running the same tag; no GitHub Release; Environment `release`: `SIGILUNE_EMAIL` / `SIGILUNE_TOTP_URI` / `CLOUDFLARE_API_TOKEN`; its tag policy allows only `v[0-9]*.[0-9]*.[0-9]*`, so a run on a branch is rejected, and it also checks out LlmChamber into `.ci/LlmChamber`), e.g. `gh workflow run release.yml --repo 1llum1n4t1s/Kiriha --ref v<version> -f skip_upload=false`; local runs use the same script. Signing uses Sigilune (`scripts/Sigilune.Common.ps1`, Certum cloud key via signtool `/dlib`, no SimplySign Desktop): vpk signs the app and Velopack Setup, then the script signs the newly built `Kiriha.Setup.exe` wrapper that embeds the signed Setup. The script publishes and signs the x64/ARM64 Velopack artifacts, uploads them to Cloudflare R2, requests cache purges for fixed URLs, and prunes obsolete packages. Completion uses upload acceptance; cache purge failures retain the existing warning behavior. Do not download published files or wait for CDN propagation. The script has external effects and reads the Cloudflare credential from `CLOUDFLARE_API_TOKEN`, or locally from `D:\Dev\Secret\secrets.json`; do not use it as a normal build or verification command. `../vps-web/deploy/lp-gateways/kiriha/worker.js` serves both the landing page and R2-hosted update files through `kiriha.kagayoi.com`.

ローカルで公開する場合はリポジトリルートで次の事前確認（Sigilune のクラウドログインを含む）を行い、成功した場合だけリリースを実行する。ログインを自動再試行せず、署名を省略して続行しない。

```powershell
pwsh -NoProfile -File scripts/release-local.ps1 -PreflightOnly
if ($LASTEXITCODE -ne 0) { throw 'リリースの事前確認に失敗したよ。sigilune status での登録、ネットワーク、Cloudflare 認証、Wrangler の状態を確認してから /vava を再実行してね' }
pwsh -NoProfile -File scripts/release-local.ps1
```

リリース成果物は `local-release/<version>/artifacts/` に保持します（CI ではジョブ終了で消えるため、`artifacts/` と `verified-artifacts.json` を Actions の成果物として 7 日間残します。CI での配信だけの再開はできないので、失敗時は成果物を同じ配置へ取得してローカルで `-UploadOnly` を使うか、版を確認してリリースし直します）。同じ版の成果物がある場合は再ビルドで上書きせず、配信再開には `pwsh -File scripts/release-local.ps1 -UploadOnly` を使ってください。初回に `-Runtimes` を指定した場合は同じ対象・順序を指定します。`-UploadOnly` と `-SkipUpload` は併用できません。再開時の検証と成果物の保持理由は [DESIGN.md](DESIGN.md#更新と配信) を参照してください。

未完了の成果物だけを再送するときは、送信対象から外す成果物を公開URLから取得して保存済み成果物と照合してから、PowerShell内で `./scripts/release-local.ps1 -UploadOnly -UploadFiles @('Kiriha-win-Setup.exe')` のように保存済みファイル名を指定します。この照合は通信結果が不明な成果物への重複送信を避けるための再開判断です。`-UploadFiles` は `-UploadOnly` 専用で、空配列なら送信せずキャッシュパージへ進みます。指定を省略すると全成果物を再送します。

**`CHANGELOG.md` is the user-facing release notes and every release adds a section to it.** `vava` only updates a changelog that already exists (it deliberately never creates one), so the file's presence is what keeps release notes happening — don't delete it. Entries are Japanese, written for the person using Kiriha: what changed on screen, not which class changed. Work that is finished but not yet in a release goes under `## 未リリース`, which the next release renames to its version heading. `README.md` is user-facing too (install / features / settings / shortcuts / troubleshooting) — developer-facing facts belong here in `AGENTS.md` instead.

`TreatWarningsAsErrors` is on (`Directory.Build.props`). `IL3053` is suppressed in the csproj — it's a known false-positive from Velopack's COM interop that ILC misreads as invalid IL; don't "fix" it, it's already handled.

`RestorePackagesWithLockFile` is on. The app and test projects commit `packages.lock.json` for the NuGet package graph and `packages.project.lock.json` for the local sibling-project graph. `Directory.Build.props` selects the latter when `KagayoiSupportClientProject` is set; the Setup wrapper always uses its own `packages.lock.json`. Verify both paths with `dotnet restore Kiriha.slnx --locked-mode` and `dotnet restore Kiriha.slnx --locked-mode -p:KagayoiSupportClientUsePackage=true`. When changing a `PackageReference`, run a normal restore for both paths to regenerate the affected lock files and commit them with the project edit; do not delete or hand-edit them.

Verification is: build clean (0 warnings), `dotnet test` green, and — for anything touching XAML or interaction — run the Debug exe and screenshot/exercise the actual UI. Tests cover pure logic, path/format handling, settings serialization, locale resources, and Windows integration with isolated temporary data (including directory watcher recovery and Shell icon queries); they must not touch real user data or a live UI. A green build and green tests still do not mean a feature works on screen.

Windows 標準アイコンを変更するときは `ShellThumbnailServiceTests` に加え、Debug exe で通常ファイル・フォルダー・実行ファイル・ショートカットの表示を確認する。テストホストとアプリでは manifest の適用条件が異なるため、テストの成功だけでアプリのシステムアイコン一覧を検証済みとしない。`ApplicationManifest` と実行権限の制約は [references/architecture.md](references/architecture.md) を参照する。

Shellの削除対象解決を変更するときは `ShellFileSystemItemTests` で実パスの一致、存在しない対象の拒否、隔離した対象だけが削除され隣接ファイルが残ることを確認する。OneDriveの仮想項目への誤解決が起きる環境の不具合は、通常の一時フォルダーでの成功だけで解消済みとしない。解決経路とCOM所有権は [references/architecture.md](references/architecture.md) の「Win32/Shell COM 相互運用」を参照する。

ギャラリーのキー処理を変更するときは、Debug exeで倍率・ガンマのスライダーをマウス操作した後も ← / → と Ctrl+← / Ctrl+→ でファイルを送れること、↑ / ↓ でガンマを調整できることを確認する。動画の全画面・最大化時のシーク、Shift付きのシーク、テキスト入力中の矢印とAltの履歴移動も確認する。フォーカスとイベント経路は [references/architecture.md](references/architecture.md) の「入力とDnD」を参照する。

DnD の自動スクロールを変更するときは、端の判定ロジックのテストに加え、実際のドラッグでポインターを端へ静止させた継続スクロールと、一覧外への移動・ドロップ・キャンセル後の停止を確認する。責務と選択解除の設計は [DESIGN.md](DESIGN.md#ファイル操作) と [お気に入りの選択と起動](DESIGN.md#お気に入りの選択と起動) を参照する。

管理者実行を変更するときは、Debug exeで右クリックメニューの3方式（Modern／Shell／System）を確認する。exeのShell項目と単一ps1の専用項目の表示・重複排除、複数選択や背景でps1項目が出ないこと、起動先だけの昇格、UAC取消後に再試行しないことを実操作で確認する。ホスト選択と権限境界は [DESIGN.md](DESIGN.md#管理者としての起動) を参照する。

Steam連携を変更するときは `SteamScreenshotExplorerBridgeTests` に加え、Debug exeで既定フォルダーアプリ設定のON/OFF、トレイ格納中、既存Explorerウィンドウの再利用と新規ウィンドウの両方を確認する。通常の「エクスプローラーで開く」とSteam以外からの起動が影響を受けないことも確認する。責務と監視のライフタイムは [DESIGN.md](DESIGN.md#windows連携とsteamからのフォルダー表示) を参照する。

**Tests must never touch the real `%LocalAppData%\Kiriha.UserData`, `%LocalAppData%\Kiriha.SetupData`, legacy `%LocalAppData%\Kagayoi\Kiriha` / `Kiriha.SetupData`, `%LocalAppData%\Kiriha`, or `HKCU\Software\Kiriha`.** `AppStoragePaths.OverrideForTests` redirects file and registry storage and skips real-data migration; `AppStorageScope` (tests/Kiriha.Tests/TestSupport.cs) is the `using`-scoped wrapper that sets and restores them. Migration and Setup verification must explicitly use isolated source, destination, and install paths. Because that override is static, every test that touches persistence must join the `AppStorageCollection` xUnit collection so they run serially — parallel runs race on the override and can write to the developer's real settings. `FileUndoService` also stores global mutable history, so tests that exercise it directly must join `FileHistoryCollection` and run serially. `TempDirectory` builds throwaway trees (and strips Hidden/System/ReadOnly on cleanup), and `CultureScope.With` pins a culture on a dedicated thread so it can't leak into other tests through async flow.

診断ログの保存先も `AppStoragePaths.LogsDirectory` を使い、`LocalApplicationData` から独自に組み立てない。保存先の変更時は `AppStoragePathsTests` でテスト用ディレクトリへの隔離を確認する。

データ移行・Setup保全を変更するときは `UserDataRelocationTests`・`StorageLayoutTests`・`InstallRegistrationMigrationTests` の隔離テストで、新旧保存先の移行、衝突時の保全、中断後の再開、リセット後に旧データを再導入しないこと、リンクと危険なSetup引数の拒否を確認する。`%LocalAppData%\Kiriha` 配下の `App`・`UserData`・`SetupData`、旧3フォルダー、インストール移動中の退避先、セットアップ登録も必ず隔離する。終了コード0だけでは統合成功とせず、新Setupで削除登録先を確認し、既存の自動起動・Shell登録だけを補正すること、未登録機能や別の起動先を変更しないことも検証する。自動移行・Setupのプロセス検出を変更するときは `AutomaticStorageMigrationTests`・`SetupProcessDiscoveryTests` も実行し、移行対象の限定、テスト保存先での実移行抑止、不正なSetupや不完全・過大な取得の拒否、同名でも別パスのファイルを使用するプロセスの除外を確認する。自動移行の起動確認は実ユーザーの配置を使わず、隔離した旧インストール・データ・レジストリで、Setupへの引継ぎ、登録・データ確定後の引数付き再起動、取得失敗時の旧配置での起動を確認する。保存先と移行の設計は [DESIGN.md](DESIGN.md#更新と配信) を参照する。

`xUnit1051` is suppressed in the test csproj on purpose: the concurrency tests coordinate with `Barrier`/`CountdownEvent`, so honoring a cancellation token would turn a failure into a hang instead of a deterministic assert.

## Architecture

システム全体の目的・責務・境界・データフロー・設計判断は [DESIGN.md](DESIGN.md) が正本。実装領域ごとの詳細と過去に実害が出た罠は [references/architecture.md](references/architecture.md) にある。**下の領域を触る前に該当する詳細を必ず読む**。

| 触る対象 | 読む節 |
| --- | --- |
| タブ / サイドバー / ブックマークペイン（DnD・複数選択・並び替え） | MVVM とタブ状態、ブックマーク |
| 多言語リソース、`Text.*` キー追加 | ローカライズ（17言語） |
| ライセンス、アクティベーション、単一プロセス化 | ライセンス |
| 右クリックメニュー、シェル連携、クリップボード、ファイル操作 | Win32/Shell COM 相互運用、統合メニュー |
| アドレスバー、パンくず、パス解決 | パス解決とパンくず |
| ファイル一覧の描画、表示モード、列幅、サムネイル | ファイルリスト描画 |
| ギャラリー（全画面・ズーム・シャープニング・プリフェッチ） | ギャラリー |
| 画像回転、Exif、ファイル書き換え | 回転と AtomicFile |
| 動画再生 | Media Foundation フレームサーバ |
| キーボード操作、型先行入力、ドラッグ&ドロップ | 入力とDnD |
| テーマ、アクセント、アクリル、コンテンツアイランド | テーマ |
| 自動更新、アイコン | Velopack |

## Conventions specific to this repo

- Code comments, XML docs, log messages and commit messages are Japanese (see any existing file). Keep writing them in Japanese to match. User-facing strings are the exception: they are no longer literals at all — add a `Text.*` key to every locale file and reference it (see the localization section).
- No dependency injection container — everything is constructed directly and wired via constructor params / shared instances passed down from `MainWindowViewModel`.
- ML超解像のビルドには兄弟リポジトリ `../LlmChamber/src/LlmChamber.SuperResolution/` が必須です。別配置では `LlmChamberSuperResolutionProject` にcsprojの絶対パスを指定します。未配置ではrestore・buildがエラーになるため、AI機能のON/OFFにかかわらず用意してください。未公開モジュールの架空のNuGet代替参照は設けません。依存検証CIはLlmChamberの`main`を`.ci/LlmChamber`へ取得し、このプロパティを指定します。KirihaのCI実行前に対応するモジュールをLlmChamber側へ公開する必要があります。責務の境界は [DESIGN.md](DESIGN.md#ギャラリーとメディア) を参照してください。
- 問い合わせAPIの認証・検証・送信契約は `Kagayoi.Support.Client` が正本。ローカルに兄弟リポジトリ `Kagayoi.Support` があるときは `Kiriha.csproj` がそのプロジェクトを参照し、それ以外は `KagayoiSupportClientVersion` で固定したNuGetパッケージを使う。`KagayoiSupportClientUsePackage=true` でパッケージ経路を明示できる。共通処理をKiriha側へ複製せず、UIとローカライズだけをここに置く。
- For app-supplied helper commands (terminal, PowerShell, cmd, Explorer, editor), use `TrustedProcessLauncher` and argument lists instead of concatenating a command line. Direct `UseShellExecute` remains appropriate when opening the user-selected file itself through its registered shell handler.
- ウィンドウ装飾を変更するときは [DESIGN.md](DESIGN.md#ウィンドウ装飾とギャラリーの余白) の状態分岐を維持する。`ApplyWindowDecorations` は `Opened` からも再適用する（プラットフォームウィンドウ生成前の設定だけでは反映されない）。最大化での起動、復元後のリサイズ、タスクバー領域の保持を実画面で確認する。
- ギャラリーの余白を変更するときは `ContentIslandMargin` / `ContentIslandCornerRadius` / `IsContentIslandOutlineVisible` / `GalleryImageMargin` を併せて確認する。`IsWindowMaximized` は `WindowState` 変更時と状態復元後にViewから同期する。クリップ用 `RectangleGeometry` は論理ツリー外なので `$parent[Window]` を使わず、`ElementName=ContentIsland` の `CornerRadius.TopLeft` にバインドする。

**Screenshots of this app can be taken headlessly with `PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT)`** even when the console session is locked, which `Graphics.CopyFromScreen` cannot do. That is the way to verify layout changes here: capture the current build and the installed release the same way and compare pixel extents.

UIの操作検証は、Avaloniaのautomation peerを通じてPowerShellの `System.Windows.Automation` から実行できます。`pwsh -STA` でアプリのプロセスIDからウィンドウを取得し、実際のボタンを操作してクリップボードやステータスバーの結果を確認します。日本語を含む `.ps1` をWindows PowerShell 5.1で実行すると文字コードの違いで名前検索が失敗するため、`pwsh` を使ってください。アイコンだけのボタンには `AutomationProperties.Name` を設定します。ファイル行は子の `Text` から `TreeWalker.ControlViewWalker` で `ControlType.ListItem` まで親をたどり、`SelectionItemPattern` で選択します。垂直タブは `MainWindowStyles.axaml` の `ListBoxItem` に `AutomationProperties.Name="{Binding Title}"` を設定しているため、フォルダー名で直接検索できます。コンパイル済みバインディングのため、この `Style` には `x:DataType="vm:TabViewModel"` が必要です。名前はautomation peerを持つコンテナーへ設定し、peerのないDataTemplateのルート `Grid` へ移さないでください。
- `ApplicationIcon` (exe icon) and the `AvaloniaResource` `icon\app_icon.png` (window/taskbar icon) are two independent things that both need updating if the icon changes.

## ドメイン移行（2026-07 開始・期限 2027/05/31）

屋号を **Kagayoi** に統一したため、配信ドメインを `nephilim.jp` から `kagayoi.com` へ移行中。方針の全体像はユーザーグローバルの `AGENTS.md` §屋号とドメイン を参照する。

- **旧ドメイン `nephilim.jp` はレジストラで廃止申請済みで 2027/05/31 に失効する**（延長しない）。それまでに出荷済みバイナリを新ドメインへ移行しきる。
- 旧ホストの Worker route / custom domain は**期限まで消さない**。消すと出荷済みアプリの自動更新が止まる。
- `nephilim.jp` の Redirect Rules は `/` だけを 301 する。`releases.*.json` / `*.nupkg` / `*-Setup.exe` は転送せず R2 が配信を続ける。
- 配信は `kiriha.kagayoi.com`、ライセンス照会は `sekisho.kagayoi.com`。旧 `kiriha.nephilim.jp` / `sekisho.nephilim.jp` は併記して残してある。**出荷済みバイナリは旧ホストへライセンス照会する**ので消さないこと。
- Kiriha の landing Worker は `custom_domain = true` でホストを所有するため、`kiriha.kagayoi.com` に **R2 カスタムドメインを重ねない**（重ねると `wrangler deploy` の trigger が失敗する）。

## 製品ページの配信先

製品ページの構成と配置先は [DESIGN.md](DESIGN.md#製品ページの配信先) を参照する。製品ページの配信を依頼されたときは `../vps-web/deploy/deploy-lp.ps1` を使い、公開URLと既存のR2・ライセンス通信を維持する。
