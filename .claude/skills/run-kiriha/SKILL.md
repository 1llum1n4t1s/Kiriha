---
name: run-kiriha
description: Kiriha（Windows 向けの Avalonia ファイルマネージャー）のビルド、起動、実行、操作、スクリーンショット、動作確認、テストを行うときに使う。
---

`.claude/skills/run-kiriha/driver.cs` が実際の `MainWindow` を Avalonia.Headless で描画して操作する。画面にウィンドウを出さず、常用中の Kiriha（単一起動の Mutex を持つ）にも触れない。`Kiriha.exe` は起動しない。
コマンドはすべてリポジトリ直下の pwsh で実行する。必要なもの: Windows x64、`global.json` の .NET SDK。

## ビルド

```powershell
dotnet restore src/Kiriha/Kiriha.csproj --locked-mode
dotnet build src/Kiriha/Kiriha.csproj --no-restore
```

## フォルダーを開いて移動する

```powershell
$d = '.claude/skills/run-kiriha/driver.cs'
$w = "$env:TEMP\run-skills\Kiriha"
if (Test-Path $w) { Remove-Item -LiteralPath $w -Recurse -Force }
New-Item -ItemType Directory -Force "$w\sample\docs" | Out-Null
Set-Content "$w\sample\readme.txt" 'x'
Set-Content "$w\sample\docs\note.md" 'y'
dotnet run $d -- open "$w\sample" list shot "$w\before.png" dblclick docs list shot "$w\after.png"
```

`list` の出力が `sample`（`docs` と `readme`）から `sample\docs`（`note`）へ変われば成功。画像は開いて確かめる。

| 手順 | 内容 |
|---|---|
| `open <フォルダー>` | 新しいタブで開く |
| `dblclick <表示名>` | 一覧の項目をダブルクリック（拡張子は表示されない） |
| `list` | 現在のパスと一覧の表示名 |
| `shot <png>` | ウィンドウを描画して保存 |
| `wait <ミリ秒>` | 待つ |

手順は1回の実行に順に並べる（実行が終わるとアプリも終わる）。ほかの操作は `driver.cs` の `switch` に足す。

## テスト

```powershell
dotnet restore tests/Kiriha.Tests/Kiriha.Tests.csproj --locked-mode
dotnet test --project tests/Kiriha.Tests/Kiriha.Tests.csproj --no-restore --filter "FullyQualifiedName~LocaleDetectionTests"
```

## 注意

- driver は設定の保存先を一時フォルダーへ差し替える。クイックアクセスとドライブは本人の実環境を読んで表示するので、画像を公開しない。
- ファイル操作（削除・名前変更・移動）は本物のファイルに効く。自分で作った一時フォルダーの中だけで行う。
- 設定のスタートアップ登録などはレジストリを書くので操作しない。
- UI Automation、Shell のメニューやダイアログ、OS のウィンドウ装飾は Headless では確かめられない。
- `global.json` の `sdk.paths` により、SDK の版を列挙する行が出力に混ざる。
