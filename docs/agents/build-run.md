# ビルドと実行

## SDK

SDK は `global.json` の `11.0.100` に固定する。公式の Windows x64 SDK ZIP をリポジトリ直下の `.dotnet/`（Git 対象外）へ展開するか、同じ SDK をシステムへ入れる。.NET 10 以降の `dotnet` ホストは `sdk.paths` に従ってローカル SDK を選ぶ。ローカルランタイムで直接起動するときは次を使う。

```powershell
.\.dotnet\dotnet.exe run --project src/Kiriha/Kiriha.csproj
```

別の SDK へ移すときは、SDK の固定値と lock file を一緒に更新・検証する。

## ビルドと起動

```bash
dotnet build src/Kiriha/Kiriha.csproj      # または dotnet build Kiriha.slnx
dotnet run --project src/Kiriha/Kiriha.csproj
```

`dotnet build Kiriha.slnx` と `dotnet build <csproj>` は出力先が異なる。slnx は `Platform=x64` を固定するため `bin/x64/<Config>/…` に出力し、csproj の直接ビルドと `dotnet test` は `bin/<Config>/…` を使う。slnx でビルドして `dotnet test --no-build` を実行すると、別の出力先の古いアセンブリを黙って実行し、古い成功件数を報告する。`--no-build` を使うときは、先にテスト csproj 自体をビルドする。

## Native AOT publish

```bash
dotnet publish src/Kiriha/Kiriha.csproj -c Release
# 出力: src/Kiriha/bin/Release/win-x64/publish/Kiriha.exe
```

- `Kiriha.csproj` の `UseOptimizedPublish=false` を維持する。
- リリーススクリプトの `Assert-CompiledAvaloniaResources` による署名前検証を省略しない。理由と検証対象は [DESIGN.md](../design/release-process.md#更新と配信) を参照する。
- SDK・Avalonia・publish 設定を変えたときは、Debug 起動とテストに加え、publish 済みの実行ファイルをテスト用の保存先へ隔離して起動し、画面表示と操作を署名・アップロード前に確認する。

Git Bash から AOT のリンクを行うときは、vswhere を PATH に足す。

```bash
export PATH="$PATH:/c/Program Files (x86)/Microsoft Visual Studio/Installer"
```

## ビルド設定の注意

- `TreatWarningsAsErrors` が有効（`Directory.Build.props`）。
- `IL3053` はcsproj で抑制済み。Velopack の COM 相互運用を ILC が不正な IL と誤認する既知の偽陽性なので、「直さない」。
- `RestorePackagesWithLockFile` が有効。アプリとテストは、NuGet パッケージのグラフを `packages.lock.json` に、兄弟プロジェクト参照のグラフを `packages.project.lock.json` にコミットする。`KagayoiSupportClientProject` が設定されていると `Directory.Build.props` が後者を選ぶ。Setup ラッパーは常に自前の `packages.lock.json` を使う。
- 両経路を次で検証する。
  - `dotnet restore Kiriha.slnx --locked-mode`
  - `dotnet restore Kiriha.slnx --locked-mode -p:KagayoiSupportClientUsePackage=true`
- `PackageReference` を変えるときは、両経路で通常の restore を実行して影響する lock file を再生成し、csproj の変更と一緒にコミットする。lock file を削除したり手で編集したりしない。

## 兄弟リポジトリ

- ML 超解像のビルドには `../LlmChamber/src/LlmChamber.SuperResolution/` が必須。別の場所にあるときは `LlmChamberSuperResolutionProject` に csproj の絶対パスを指定する。未配置だと AI 機能の ON/OFF に関係なく restore・build が失敗する。未公開モジュールの架空の NuGet 代替参照は設けない。依存検証 CI は LlmChamber の `main` を `.ci/LlmChamber` へ取得してこのプロパティを指定するため、Kiriha の CI 実行前に、対応するモジュールを LlmChamber 側へ公開しておく。責務の境界は [DESIGN.md](../design/gallery-and-media.md#ギャラリーとメディア) を参照する。
- 問い合わせ API の認証・検証・送信契約の正本は `Kagayoi.Support.Client`。兄弟リポジトリ `Kagayoi.Support` があれば `Kiriha.csproj` がそのプロジェクトを参照し、なければ `KagayoiSupportClientVersion` で固定した NuGet パッケージを使う。`KagayoiSupportClientUsePackage=true` でパッケージ経路を明示できる。共通処理を Kiriha へ複製せず、UI とローカライズだけをここに置く。
