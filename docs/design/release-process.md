# 更新と配信

[DESIGN.md](../../DESIGN.md) から分離した、更新・リリース・製品ページ配信の設計です。保存先と移行は [data-model.md](data-model.md#保存先とデータ移行) を参照してください。

## 更新と配信

1. `UpdateService` が `kiriha.kagayoi.com` のVelopack manifestを確認します。
2. リリース（通常は版タグ `v<x.y.z>` の push で起動する `release.yml` がGitHub Actionsで `release-local.ps1` を実行し、ローカルでも同じ手順で動く）はx64／ARM64をNative AOT publishし、Velopackで署名・パッケージ化します。署名済みのVelopack SetupをNative AOTの `Kiriha.Setup` に埋め込み、データ保全を先に行うSetupとして外側のラッパーを署名します。署名はSigiluneがCertumのクラウド鍵で行い、同一ファイルへの入れ子署名は使いません。
3. 公開前に検証した成果物をR2へ置き、固定URLのキャッシュを全件パージします。R2上の実体は成果物ごとにS3 APIで全文を取得してサイズとSHA-256を照合し、不一致や取得失敗なら止めます。パージ失敗は警告して続行します。公開URLからの再取得とCDNの反映待ちは行いません。旧版清掃では全公開manifestを取得し、参照中の成果物を保護します。
4. `../vps-web/deploy/lp-gateways/kiriha/worker.js` がlanding pageとR2成果物を同一ホストで配信します。

AI の処理中（`GalleryMlService.IsProcessing`）とファイル操作の実行中（`FileOperationService.IsRunning`。始まって500 ms以上たつもの。適用の直前は始まったばかりのものも含む `HasPending`）は更新の知らせと適用を見送り、終了には確認を求めます。更新の再起動は確認なしで処理を中断するためです。処理中には演算だけでなく、動画の高画質化の確認を出している間や、貸した PC が結果を送り終えるまでも含めます（`HoldProcessing`）。演算の順番は結果の送信前に譲るため、順番の保持とは別に数えます。

Native AOT publishは `UseOptimizedPublish=false` で通常のBuild経路を使います。.NET 11の最適化経路ではAvaloniaのリソース登録より先にリソース準備が終わり、XAMLが実行ファイルから欠落するためです。署名前には中間アセンブリのAvaloniaリソースとコンパイル済みXAMLを検査し、欠落していれば配信を止めます。

旧成果物の清掃は全公開チャネルの現行manifestが参照するファイルと、直近2バージョンを保持します。今回更新しなかったCPU版のmanifestも取得し、取得・解析に失敗した場合は削除前に停止します。

ローカル成果物は `local-release/<version>/artifacts/` に版ごとに保持し、既存成果物がある場合は再生成を拒否します。publish時はCPUごとにVisual Studioの開発環境を読み込み、初期化のたびにPATHをスクリプト開始時の基準へ戻して累積を防ぎ、対象CPUの切替結果を確認します。配信前にmanifestの版、パッケージのサイズ・SHA-256、インストーラーの存在と署名を検証します。さらに `Assert-PackagePayload` がパッケージとPortable ZIP内の `Kiriha.exe`、`DirectML.dll`、`onnxruntime.dll`、`onnxruntime_providers_shared.dll` の存在とPEの対象CPU、本体の版と署名を確認し、MLランタイムの欠落やCPUの混在を防ぎます。全成果物のファイル一覧・サイズ・ハッシュと対象RIDを `verified-artifacts.json` へ記録し、配信だけの再開時にも同じ検証と記録との一致を要求します。再開時は署名環境やvpkの準備を省き、確認済みの同じファイルで配信を再開します。リリースの成果物ハッシュはSetupの置換・再署名後に記録します。実行手順は [release-process.md](../agents/release-process.md) を参照してください。

配信再開では `UploadFiles` によって送信対象だけを絞れます。除外した成果物の配信一致は呼び出し側が事前に確認し、スクリプトは保存済みファイル名であることを検証します。送信対象内ではパッケージなどを先に、manifestを後に送信し、対象を絞っても後続の固定URL全件のキャッシュパージ・旧成果物清掃は省略しません。

## 製品ページの配信先

製品ページの配信HTMLは `../vps-web/lp/kiriha/`（編集元は `../vps-web/tools/lp/templates/`）、公開実体はVPSの `/srv/www/lp/kiriha/` です。Cloudflare側の中継設定は `../vps-web/deploy/lp-gateways/kiriha/` に置きます。配信経路は `../vps-web/deploy/deploy-lp.ps1` で、公開URLと既存のR2通信を維持したまま、VPS側のHTMLを更新します。

## Setupの保全とプロセス検出

`Kiriha.Setup` のプロセス検出は、対象インストールの `current\Kiriha.exe` と `Update.exe` を使用するPIDと開始時刻をRestart Managerから取得し、保持したプロセスハンドルで開始時刻と実行パスを再照合します。同名プロセスの全列挙を避け、PID再利用による誤終了を防ぎます。画面のない元アプリと対象のUpdate.exeは終了を待ち、確認できない場合は移動を中止します。

`Kiriha.Setup` はセットアップとアプリ単一起動の名前付きmutexで排他し、インストール済みアプリを通常終了させてから、`SetupUserDataBackup.Prepare` でSetup保全先の `<GUID>` に旧データをコピーしてハッシュを照合します。保全先を `pending.txt` に記録してから埋め込みのVelopack Setupを実行し、登録先の確認後だけ `Commit` で新保存先へ補完します。新保存先の既存ファイルを優先し、失敗後の再試行では最新の旧データを優先して保全し直します。

アプリは更新後を含む通常起動時に、ログ・設定を開く前に `SetupUserDataBackup.Initialize` を呼びます。旧データ移行の完了記録がなければ旧保存先から移行し、未確定の保全データも救済します。AfterInstall／AfterUpdateのfast callbackでは移行しません。Setup保全先に `legacy-migration-complete.txt` を記録した後は旧保存先を再移行せず、リセットを保ちます。`pending.txt` が残る場合は確定保存を再開しますが、`last-success.txt` が指す成功済みスナップショットは手動復旧用として保持し、自動では再導入しません。
