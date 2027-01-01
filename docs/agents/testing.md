# テストと検証

## 基本

- 完了の条件は、警告 0 件のビルド、全テストの成功、そして XAML や操作に触れた変更では[画面を占有しない確認](#画面を占有しない確認)。ビルドとテストが通っても、画面で動く保証にはならない。
- テストの対象は、純粋なロジック、パスと書式、設定のシリアライズ、ロケールリソース、隔離した一時データでの Windows 連携（ディレクトリ監視の復旧、Shell アイコン取得を含む）。実ユーザーデータと実 UI には触れない。
- テストは xUnit 4 と Microsoft Testing Platform で動く（ランナーは `global.json` で選ぶ）。

```bash
dotnet test --project tests/Kiriha.Tests/Kiriha.Tests.csproj
dotnet test --project tests/Kiriha.Tests/Kiriha.Tests.csproj --filter "FullyQualifiedName~LocaleDetectionTests"
```

- 全件を流すときは `pwsh -NoProfile -File tests/Kiriha.Tests/Run.ps1` を使う（CI とリリースも同じ）。1回ビルドし、3プロセスに分けて同時に流すので、`dotnet test` の全件より短い。分け方はスクリプトの `$groups` にあり、どの組にも入らないクラスは `remaining` が受け持つので、テストを足しても漏れない。
- 待ちの上限は `TestWait` の共通定数を使い、実時間の短い上限で成否を決めない。同時実行や4コアの CI で遅れると、正しい実装でも失敗するため。
- PATH 上に PowerShell 7 の `pwsh.exe` が必要。`tests/Kiriha.Tests/Support/FileLockHolder.cs` がファイルをロックする独立プロセスとして起動する（`ProcessLockServiceTests` などが使う）。アプリ利用者の必須環境ではない。
- ビルド出力先の違いで古いアセンブリを実行しないよう、`dotnet test` にビルドさせる（詳細は [build-run.md](build-run.md)）。
- `xUnit1051` はテスト csproj で意図的に抑制している。並行性のテストは `Barrier` / `CountdownEvent` で同期するため、キャンセルトークンを尊重すると失敗がハングに変わる。

## 保存先の隔離

テストは次の実データに触れない。

- `%LocalAppData%\Kiriha.UserData`、`%LocalAppData%\Kiriha.SetupData`
- 旧 `%LocalAppData%\Kagayoi\Kiriha`、旧 `Kiriha.SetupData`、`%LocalAppData%\Kiriha`
- `HKCU\Software\Kiriha`

隔離の仕組みは次のとおり。

- `AppStoragePaths.OverrideForTests` がファイルとレジストリの保存先を差し替え、実データの移行を省く。`using` で囲うラッパーが `tests/Kiriha.Tests/Support/AppStorageScope.cs` の `AppStorageScope`。
- この差し替えは static なので、永続化に触れるテストは必ず xUnit コレクション `AppStorageCollection` に入れて直列で実行する（並列だと競合し、開発者の実設定へ書く恐れがある）。
- `HKEY_CLASSES_ROOT` の登録を読む処理のテストは、`TempRegistryRoot` が `HKCU\Software\Kiriha.Tests\<guid>` に作る偽の Classes を渡す。PC ごとに登録が違い、実際の登録を読むと結果が環境に左右されるため。
- `FileUndoService` はグローバルな変更可能履歴を持つため、直接使うテストは `FileHistoryCollection` に入れて直列にする。
- `TempDirectory` は使い捨てのツリーを作り、片付け時に Hidden / System / ReadOnly を外す。作ったフォルダーを改名・移動するテストは `TempDirectory.MoveDirectoryWhenReleasedAsync` を使う（一瞬だけ開かれていると `Directory.Move` が失敗するため）。`CultureScope.With` は専用スレッドでカルチャーを固定し、async の流れで他のテストへ漏れないようにする。
- 診断ログの保存先は `AppStoragePaths.LogsDirectory` を使い、`LocalApplicationData` から独自に組み立てない。この値は `AppStoragePaths.Directory` の下なので、`AppStorageScope` の差し替え先に収まる。専用のテストは無いため、保存先の組み立てを変えたら `AppStoragePaths.cs` で差し替えが効くことを確認する。

## 領域別の確認

アイコン・Shell 削除・ギャラリー・DnD・管理者実行・Steam・データ移行を変えたときの追加確認は [area-checks.md](area-checks.md) を参照する。

## 画面を占有しない確認

- 利用者のデスクトップにウィンドウ、ダイアログ、メニューを出さない。画面の外へ置いたウィンドウも、タスクバーやフォーカスに影響するため同じ扱いにする。
- 表示と操作は Avalonia.Headless で確かめる。実際の `MainWindow` を描画・操作・撮影する `.claude/skills/run-kiriha/driver.cs` を使う（使い方と制約は [SKILL.md](../../.claude/skills/run-kiriha/SKILL.md)）。繰り返し使う操作は driver の `switch` に足し、その場限りの確認用コードは一時置き場に作ってリポジトリへ足さない。
- driver は `Avalonia.Headless` と `Avalonia.Skia` の版をファイル内で固定し、ソリューションのビルドにも CI にも含まれない。`Kiriha.csproj` の Avalonia や対象フレームワークを変えたら、driver の指定もそろえて実行できることを確かめる。
- 実画面でしか確かめられない項目（UI Automation の実クライアント、Shell のダイアログやメニュー、実マウスとドラッグ＆ドロップ、見た目）は、項目と所要時間を示して利用者の了承を得てから、最後に1回、10分以内で行う。了承が無ければ未確認として報告する。
- 画面の確認と性能の計測は、変更がそろってから1回にまとめる。途中の担当ごとに起動せず、同じ条件で繰り返さない。1回の確認が30分を超える見込みなら、範囲を絞る。

## 画面の検証手順

利用者の了承を得て実画面を使う場合の、スクリーンショットと UI 自動操作の手順は [workflow.md](workflow.md) を参照する。
