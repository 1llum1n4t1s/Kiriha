# 概要

Kiriha は Windows 向けのデスクトップ ファイルマネージャー（Avalonia UI、.NET 11、Native AOT）。次の2つの UI 語彙を意図的に組み合わせる。

- Chrome 風: 縦タブ、ブックマーク、設定。
- Explorer 風: ナビゲーション、ファイル動作。編集中以外はパンくずを出すアドレスバー、コマンドバー、シェルのコンテキストメニュー、クイックアクセス、クリップボードと DnD の挙動。

機能を実装するときの既定は「Explorer と同じにする」。タブやブラウザーに固有の機能だけ「Chrome と同じにする」。

## ソリューション構成

`Kiriha.slnx` に3つの .NET プロジェクトがある。

- アプリ本体: `src/Kiriha/Kiriha.csproj`
- テスト（xUnit 4）: `tests/Kiriha.Tests/Kiriha.Tests.csproj`
- Native AOT の Setup ラッパー: `src/Kiriha.Setup/Kiriha.Setup.csproj`。リリース時に署名済みの Velopack Setup を埋め込み、旧ユーザーデータを保全してから Setup を実行する。

そのほか、署名つきリリースのスクリプト `scripts/release-local.ps1` と、VPS のランディングページ `../vps-web/lp/kiriha/` がある。

## CI

`.github/workflows/dependency-validation.yml` は、`main` への push・すべての PR・手動実行で Windows 上に次を行う。

- R2 転送フィクスチャの確認（`tests/R2Transfer/Run.ps1`）
- ロック済み restore
- Setup ラッパーの Release ビルド
- Release テスト（`tests/Kiriha.Tests/Run.ps1`。アプリとテストプロジェクトのビルドを含み、3プロセスに分けて同時に流す）

NuGet パッケージはキャッシュせず、毎回取得する。キャッシュの復元（約73秒）が、キャッシュなしの restore（約60秒）より長かったため。ここに含まれない変更は、ローカルで検証する。

### R2 転送の確認

`tests/R2Transfer/` は、リリーススクリプトが使う R2 の共有転送処理 `scripts/R2Transfer.Core.cs` と、その PowerShell 入口 `scripts/R2Distribution.Common.ps1` を検証する。`TransferTests.cs` が HttpClient を in-memory の偽物に差し替えるため、ネットワークにも本物の R2 にも接続しない。`dotnet test` には含まれない。

PowerShell 7.2 以降で、存在しない新しい絶対パスを作業先に指定して実行する（既存パスとリンクを含む祖先は拒否される）。

```powershell
pwsh -NoProfile -File tests/R2Transfer/Run.ps1 -WorkRoot $env:TEMP\r2-transfer-check
```

ワークフローは `-WorkRoot (Join-Path $env:RUNNER_TEMP 'r2-transfer-check')` を渡す。

## 設計文書

システムの目的・責務・境界・データフロー・設計判断の正本は [DESIGN.md](../../DESIGN.md)。実装領域ごとの詳細と過去の罠は [architecture.md](architecture.md) から辿る。
