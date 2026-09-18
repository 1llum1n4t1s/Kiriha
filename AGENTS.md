# AGENTS.md

This file provides guidance to Codex (Codex.ai/code) when working with code in this repository.

## What this is

Kiriha is a Windows desktop file manager (Avalonia UI, .NET 11 RC 1, native AOT) that intentionally combines two UI vocabularies: **Chrome-inspired vertical tabs / bookmarks / settings**, and **Windows Explorer's** navigation and file behavior (plain-text address bar with status-bar breadcrumbs, command bar, shell context menus, quick access, clipboard/DnD semantics). When implementing a feature, the default is "match what Explorer does" unless the feature is inherently tab/browser-shaped (in which case "match what Chrome does").

`Kiriha.slnx` holds two .NET projects: the app (`src/Kiriha/Kiriha.csproj`) and its xUnit 4 test project (`tests/Kiriha.Tests/Kiriha.Tests.csproj`). There is no CI config — verification is local. The repository also contains the local signed-release pipeline in `scripts/release-local.ps1` and the VPS landing page in `../vps-web/lp/kiriha/`.

## Build & run

SDK は `global.json` の `11.0.100-rc.1.26425.128` に固定する。公式の Windows x64 SDK ZIP をリポジトリ直下の `.dotnet/`（Git 対象外）へ展開するか、同じ SDK をシステムへインストールする。`.NET 10` 以降の `dotnet` ホストは `sdk.paths` に従ってローカル SDK を選択する。ローカルランタイムで直接起動するときは `.\.dotnet\dotnet.exe run --project src/Kiriha/Kiriha.csproj` を使う。別の SDK へ移す場合は SDK の固定値と lock file を一緒に更新・検証する。

```bash
dotnet build src/Kiriha/Kiriha.csproj      # or: dotnet build Kiriha.slnx
dotnet run --project src/Kiriha/Kiriha.csproj
```

Tests (xUnit 4 + Microsoft Testing Platform; `global.json` selects the runner):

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

From Git Bash, AOT's link step needs vswhere on PATH or it fails:
```bash
export PATH="$PATH:/c/Program Files (x86)/Microsoft Visual Studio/Installer"
```

When an explicit release is requested, use the `vava` workflow: `vava.config.json` invokes `scripts/release-local.ps1`, which publishes and signs the x64/ARM64 Velopack artifacts, uploads them to Cloudflare R2, verifies delivery, and prunes obsolete packages. The script has external effects and reads the Cloudflare credential from `C:\Users\IMT\dev\Secret\secrets.json`; do not use it as a normal build or verification command. `../vps-web/deploy/lp-gateways/kiriha/worker.js` serves both the landing page and R2-hosted update files through `kiriha.kagayoi.com`.

**`CHANGELOG.md` is the user-facing release notes and every release adds a section to it.** `vava` only updates a changelog that already exists (it deliberately never creates one), so the file's presence is what keeps release notes happening — don't delete it. Entries are Japanese, written for the person using Kiriha: what changed on screen, not which class changed. Work that is finished but not yet in a release goes under `## 未リリース`, which the next release renames to its version heading. `README.md` is user-facing too (install / features / settings / shortcuts / troubleshooting) — developer-facing facts belong here in `AGENTS.md` instead.

`TreatWarningsAsErrors` is on (`Directory.Build.props`). `IL3053` is suppressed in the csproj — it's a known false-positive from Velopack's COM interop that ILC misreads as invalid IL; don't "fix" it, it's already handled.

`RestorePackagesWithLockFile` is on, and both projects commit `packages.lock.json`. Use `dotnet restore Kiriha.slnx --locked-mode` to verify that dependency resolution matches the lock files. When changing a `PackageReference`, run a normal restore to regenerate the affected lock files and commit them with the project edit; do not delete them.

Verification is: build clean (0 warnings), `dotnet test` green, and — for anything touching XAML or interaction — run the Debug exe and screenshot/exercise the actual UI. Tests cover pure logic, path/format handling, settings serialization, locale resources, and Windows integration with isolated temporary data (including directory watcher recovery and Shell icon queries); they must not touch real user data or a live UI. A green build and green tests still do not mean a feature works on screen.

Windows 標準アイコンを変更するときは `ShellThumbnailServiceTests` に加え、Debug exe で通常ファイル・フォルダー・実行ファイル・ショートカットの表示を確認する。テストホストとアプリでは manifest の適用条件が異なるため、テストの成功だけでアプリのシステムアイコン一覧を検証済みとしない。`ApplicationManifest` と実行権限の制約は [references/architecture.md](references/architecture.md) を参照する。

DnD の自動スクロールを変更するときは、端の判定ロジックのテストに加え、実際のドラッグでポインターを端へ静止させた継続スクロールと、一覧外への移動・ドロップ・キャンセル後の停止を確認する。責務と選択解除の設計は [DESIGN.md](DESIGN.md#ファイル操作) と [お気に入りの選択と起動](DESIGN.md#お気に入りの選択と起動) を参照する。

Steam連携を変更するときは `SteamScreenshotExplorerBridgeTests` に加え、Debug exeで既定フォルダーアプリ設定のON/OFF、トレイ格納中、既存Explorerウィンドウの再利用と新規ウィンドウの両方を確認する。通常の「エクスプローラーで開く」とSteam以外からの起動が影響を受けないことも確認する。責務と監視のライフタイムは [DESIGN.md](DESIGN.md#windows連携とsteamからのフォルダー表示) を参照する。

**Tests must never touch the real `%LocalAppData%\Kiriha` or `HKCU\Software\Kiriha`.** `AppStoragePaths.OverrideForTests` redirects both, and `AppStorageScope` (tests/Kiriha.Tests/TestSupport.cs) is the `using`-scoped wrapper that sets and restores them. Because that override is static, every test that touches persistence must join the `AppStorageCollection` xUnit collection so they run serially — parallel runs race on the override and can write to the developer's real settings. `FileUndoService` also stores global mutable history, so tests that exercise it directly must join `FileHistoryCollection` and run serially. `TempDirectory` builds throwaway trees (and strips Hidden/System/ReadOnly on cleanup), and `CultureScope.With` pins a culture on a dedicated thread so it can't leak into other tests through async flow.

診断ログの保存先も `AppStoragePaths.LogsDirectory` を使い、`LocalApplicationData` から独自に組み立てない。保存先の変更時は `AppStoragePathsTests` でテスト用ディレクトリへの隔離を確認する。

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
- 問い合わせAPIの認証・検証・送信契約は `Kagayoi.Support.Client` が正本。ローカルに兄弟リポジトリ `Kagayoi.Support` があるときは `Kiriha.csproj` がそのプロジェクトを参照し、それ以外は `KagayoiSupportClientVersion` で固定したプライベートNuGetを使う。共通処理をKiriha側へ複製せず、UIとローカライズだけをここに置く。
- For app-supplied helper commands (terminal, PowerShell, cmd, Explorer, editor), use `TrustedProcessLauncher` and argument lists instead of concatenating a command line. Direct `UseShellExecute` remains appropriate when opening the user-selected file itself through its registered shell handler.
- ウィンドウ装飾を変更するときは [DESIGN.md](DESIGN.md#ウィンドウ装飾とギャラリーの余白) の状態分岐を維持する。`ApplyWindowDecorations` は `Opened` からも再適用する（プラットフォームウィンドウ生成前の設定だけでは反映されない）。最大化での起動、復元後のリサイズ、タスクバー領域の保持を実画面で確認する。
- ギャラリーの余白を変更するときは `ContentIslandMargin` / `ContentIslandCornerRadius` / `IsContentIslandOutlineVisible` / `GalleryImageMargin` を併せて確認する。`IsWindowMaximized` は `WindowState` 変更時と状態復元後にViewから同期する。クリップ用 `RectangleGeometry` は論理ツリー外なので `$parent[Window]` を使わず、`ElementName=ContentIsland` の `CornerRadius.TopLeft` にバインドする。

**Screenshots of this app can be taken headlessly with `PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT)`** even when the console session is locked, which `Graphics.CopyFromScreen` cannot do. That is the way to verify layout changes here: capture the current build and the installed release the same way and compare pixel extents.

**The app can also be *driven* headlessly through UI Automation**, which is how to verify an interaction end to end (click a real button, then read the clipboard or the status bar) without a human at the keyboard. Avalonia exposes automation peers on Windows, so `System.Windows.Automation` from PowerShell can find the window by process id and invoke controls. Three practical notes: run it from `pwsh` with `-STA` — a `.ps1` containing Japanese literals executed by Windows PowerShell 5.1 is read as ANSI and every `NameProperty` lookup silently misses; controls are found by their `AutomationProperties.Name`, which is exactly why new icon-only buttons should carry one; and a file row's name lives on a child `Text` element, not on the `ListItem`, so select a row by finding the `Text` and walking up with `TreeWalker.ControlViewWalker` until `ControlType.ListItem`, then use `SelectionItemPattern`. **The vertical tabs are the exception and show the pattern to copy: their `ListItem`s carry the folder name directly**, because `MainWindowStyles.axaml` sets `AutomationProperties.Name` on the `ListBoxItem` itself (`<Setter Property="AutomationProperties.Name" Value="{Binding Title}" />`, which needs `x:DataType` on the `Style` since compiled bindings are the default here). Putting that binding on the `DataTemplate`'s root `Grid` — where it used to sit — does nothing: a `Panel` has no automation peer, so it never reaches the UI tree, and `ListBoxItem`'s peer falls back to `Content.ToString()`, which is why all 11 tabs were named `Kiriha.ViewModels.TabViewModel`. Name the container, not the template root.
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
