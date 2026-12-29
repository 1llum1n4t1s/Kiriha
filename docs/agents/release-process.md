# リリース

明示的にリリースを依頼されたときだけ、`vava` のワークフローで行う。通常のビルドや検証に `scripts/release-local.ps1` を使わない（外部への影響がある）。

## 公式リリース（CI）

- `.github/workflows/release.yml` が `scripts/release-local.ps1` を実行する。`/vava` が、版を上げた `main` のコミットへ軽量タグ `v<version>` を push すると自動で始まる。
- 最初に `guard` ジョブが、押したコミットに軽量タグがあること、既定ブランチの祖先であること、`Directory.Build.props` の版と一致することを確かめる。
- 続く `test` ジョブ（R2 転送の確認、ロック済み restore、Setup ビルド、Release テスト）が通ってから、署名・配信のジョブに進む。
- Environment `release` が `SIGILUNE_EMAIL` / `SIGILUNE_TOTP_URI` / `CLOUDFLARE_API_TOKEN` を持つ。タグのポリシーは `v[0-9]*.[0-9]*.[0-9]*` だけを許すため、ブランチ上の実行は拒否される。
- `workflow_dispatch` は同じタグの再実行専用。GitHub Release は作らない。

```bash
gh workflow run release.yml --repo 1llum1n4t1s/Kiriha --ref v<version> -f skip_upload=false
```

## スクリプトの動き

- 署名は Sigilune（`scripts/Sigilune.Common.ps1`、Certum のクラウド鍵を signtool の `/dlib` で使う。SimplySign Desktop は不要）。vpk がアプリと Velopack Setup に署名し、続いてスクリプトが、署名済み Setup を埋め込んだ新しい `Kiriha.Setup.exe` ラッパーに署名する。
- x64 / ARM64 の Velopack 成果物を publish・署名し、Cloudflare R2 へアップロードし、固定 URL のキャッシュパージを要求し、不要なパッケージを削除する。
- R2 上の実体は成果物ごとに S3 API で全文を取得してサイズと SHA-256 を照合し、不一致や取得失敗なら止める。キャッシュパージの失敗は既存の警告扱いのまま。公開 URL の再取得と CDN の反映待ちはしない。
- Cloudflare の認証は `CLOUDFLARE_API_TOKEN`、ローカルでは `D:\Dev\Secret\secrets.json` から読む。
- `../vps-web/deploy/lp-gateways/kiriha/worker.js` が、`kiriha.kagayoi.com` でランディングページと R2 上の更新ファイルの両方を配信する。

## ローカルで公開する場合

リポジトリルートで、Sigilune のクラウドログインを含む事前確認を行い、成功したときだけ実行する。ログインを自動で再試行せず、署名を省略して続けない。

```powershell
pwsh -NoProfile -File scripts/release-local.ps1 -PreflightOnly
if ($LASTEXITCODE -ne 0) { throw 'リリースの事前確認に失敗したよ。sigilune status での登録、ネットワーク、Cloudflare 認証（R2 バケットとゾーンの読み取り）、vpk の取得を確認してから /vava を再実行してね' }
pwsh -NoProfile -File scripts/release-local.ps1
```

## 成果物と再開

- 成果物は `local-release/<version>/artifacts/` に残る。CI はジョブ終了で消えるため、`artifacts/` と `verified-artifacts.json` を Actions の成果物として 7 日間残す。CI だけで配信を再開することはできない。失敗時は、成果物を同じ配置へ取得してローカルで `-UploadOnly` を使うか、版を確認してリリースし直す。
- 同じ版の成果物があるときは再ビルドで上書きせず、配信の再開に `pwsh -File scripts/release-local.ps1 -UploadOnly` を使う。初回に `-Runtimes` を指定していたら、同じ対象・順序を指定する。`-UploadOnly` と `-SkipUpload` は併用できない。再開時の検証と成果物の保持理由は [DESIGN.md](../design/release-process.md#更新と配信) を参照する。
- 未完了の成果物だけを再送するときは、送信対象から外す成果物を公開 URL から取得して保存済みの成果物と照合してから、`./scripts/release-local.ps1 -UploadOnly -UploadFiles @('Kiriha-win-Setup.exe')` のように保存済みのファイル名を指定する。この照合は、通信結果が不明な成果物への重複送信を避けるための判断。`-UploadFiles` は `-UploadOnly` 専用で、空配列なら送信せずキャッシュパージへ進む。省略すると全成果物を再送する。

## CHANGELOG

`CHANGELOG.md` は利用者向けのリリースノートで、リリースのたびに節を足す。`vava` は既存の changelog だけを更新し、新規作成はしないので、ファイルを削除しない。

- 日本語で、利用者に見える変化を書く（変えたクラス名ではない）。
- 完了済みで未リリースの作業は `## [Unreleased]` に置く。次のリリースがこれを版の見出しへ改名する。
- `README.md` も利用者向け（導入・機能・設定・ショートカット・トラブルシューティング）。開発者向けの事実は AGENTS.md と docs/agents/ に書く。

## 製品ページの配信

構成と配置先は [DESIGN.md](../design/release-process.md#製品ページの配信先) を参照する。配信を依頼されたら `../vps-web/deploy/deploy-lp.ps1` を使い、公開 URL と既存の R2 通信を維持する。
