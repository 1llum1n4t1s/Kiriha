# テストと検証

## 基本

- 完了の条件は、警告 0 件のビルド、`dotnet test` の成功、そして XAML や操作に触れた変更では Debug exe を起動した実画面での確認。ビルドとテストが通っても、画面で動く保証にはならない。
- テストの対象は、純粋なロジック、パスと書式、設定のシリアライズ、ロケールリソース、隔離した一時データでの Windows 連携（ディレクトリ監視の復旧、Shell アイコン取得を含む）。実ユーザーデータと実 UI には触れない。
- テストは xUnit 4 と Microsoft Testing Platform で動く（ランナーは `global.json` で選ぶ）。

```bash
dotnet test --project tests/Kiriha.Tests/Kiriha.Tests.csproj
dotnet test --project tests/Kiriha.Tests/Kiriha.Tests.csproj --filter "FullyQualifiedName~LocaleDetectionTests"
```

- PATH 上に PowerShell 7 の `pwsh.exe` が必要。`ProcessLockSafetyTests` がファイルをロックする独立プロセスとして起動する。アプリ利用者の必須環境ではない。
- ビルド出力先の違いで古いアセンブリを実行しないよう、`dotnet test` にビルドさせる（詳細は [build-run.md](build-run.md)）。
- `xUnit1051` はテスト csproj で意図的に抑制している。並行性のテストは `Barrier` / `CountdownEvent` で同期するため、キャンセルトークンを尊重すると失敗がハングに変わる。

## 保存先の隔離

テストは次の実データに触れない。

- `%LocalAppData%\Kiriha.UserData`、`%LocalAppData%\Kiriha.SetupData`
- 旧 `%LocalAppData%\Kagayoi\Kiriha`、旧 `Kiriha.SetupData`、`%LocalAppData%\Kiriha`
- `HKCU\Software\Kiriha`

隔離の仕組みは次のとおり。

- `AppStoragePaths.OverrideForTests` がファイルとレジストリの保存先を差し替え、実データの移行を省く。`using` で囲うラッパーが `tests/Kiriha.Tests/TestSupport.cs` の `AppStorageScope`。
- この差し替えは static なので、永続化に触れるテストは必ず xUnit コレクション `AppStorageCollection` に入れて直列で実行する（並列だと競合し、開発者の実設定へ書く恐れがある）。
- `FileUndoService` はグローバルな変更可能履歴を持つため、直接使うテストは `FileHistoryCollection` に入れて直列にする。
- `TempDirectory` は使い捨てのツリーを作り、片付け時に Hidden / System / ReadOnly を外す。`CultureScope.With` は専用スレッドでカルチャーを固定し、async の流れで他のテストへ漏れないようにする。
- 診断ログの保存先は `AppStoragePaths.LogsDirectory` を使い、`LocalApplicationData` から独自に組み立てない。保存先を変えたら `AppStoragePathsTests` で隔離を確認する。

## 領域別の確認

アイコン・Shell 削除・ギャラリー・DnD・管理者実行・Steam・データ移行を変えたときの追加確認は [area-checks.md](area-checks.md) を参照する。

## 画面の検証手順

スクリーンショットと UI 自動操作の手順は [workflow.md](workflow.md) を参照する。
