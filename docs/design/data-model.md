# 保存先とデータ移行

[DESIGN.md](../../DESIGN.md) から分離した、利用者データの保存先と移行・保全の設計です。更新・配信は [release-process.md](release-process.md#更新と配信) を参照してください。

## 保存先とデータ移行

既定の保存先は `%LocalAppData%\Kiriha` の1フォルダーにまとめます。Velopackのインストール先はその中の `App`、設定・MLモデル・ログは `UserData`、セットアップ保全は `SetupData` です。アンインストール対象を `App` に限定し、再インストールでも利用者データを守ります。`HKCU\Software\Kiriha` は変更しません。`StorageLayout` が統合完了状態から保存先を選びます。

`UserDataMigration` は設定・フォルダー別表示のJSONと各 `.bak`、破損退避ファイル、`logs` ツリーを旧保存先からコピーし、ハッシュで照合します。旧データは変更せず、新保存先の既存ファイルを優先します。リンク、読取り失敗、コピー中の構成変更などで安全に保全できない場合は、アプリ起動・セットアップを中止します。

`FolderViewSettingsService` はJSONの読込失敗や `Folders: null` に加え、現行スキーマ以降の配列にnull項目や空白のパスがある場合も、辞書へ取り込む前にバックアップを試します。両方を読めなければ空の記録から開始し、旧スキーマの記録は破棄します。

設定とフォルダー別表示の読み込みは、ファイルが無い場合と一時的に開けない場合を区別し、後者は短い間隔で再試行します。読めなかったファイルや壊れたファイルは、上書きする前に `*.corrupt.json` へ退避し、退避できない間は保存を見送ります。一時的な読み取り失敗を既定値で上書きして、利用者の設定を失わないためです。

### 旧インストール先からの統合

旧インストール先 `%LocalAppData%\Kiriha` からの統合は新しいSetupで行います。旧インストール全体を同一ボリュームの `%LocalAppData%\Kiriha.InstallMigration` へ移し、`Kiriha\App` へ収めてからVelopack Setupを実行します。退避中に中断した場合はSetupの再実行で再開します。Velopackは取消時にも終了コード0を返すため、成功コードに加えてアンインストール登録の `InstallLocation`・`UninstallString`・`QuietUninstallString` が新しい `App` を指すことを確認し、既存の自動起動・Shell登録の旧パスを補正してから `Kiriha\storage-layout.txt` に統合完了を記録します。補正は旧パスと一致する既存値だけに限定し、未登録の機能は有効にしません。確認が済むまではデータを従来の外側に保ちます。

自動更新後の通常起動でも、画面・ファイル操作・ML処理の開始前に `AutomaticStorageMigration` が同じアプリ版・CPUの公式Setupを取得します。Authenticodeの信頼・正規発行者・製品名・版・CPUを検証し、専用の `--migrate-storage` モードで引き継いで元プロセスは終了します。取得・検証に失敗した場合は旧保存先で起動し、次回起動で再試行します。Setupは `--silent` で内側を実行し、登録検証とデータ確定後に起動引数を引き継いで本体を再起動します。移行失敗時は自動モードでもエラーを表示します。専用モードの後続引数は本体の再起動専用で、内側のVelopack Setupへは渡しません。

`InstallArguments` はSetupの引数を保全前に検証し、インストール先がユーザーデータ・保全先・移行中の退避先と重なる指定やリンク経由の保存先を拒否します。旧既定ルートの指定は `App` へ正規化します。旧インストールが残る間は先に既定先へのSetupを必要とし、別のインストール先への変更は受け付けません。対応する引数はインストール先、silent、verbose、ログ指定とhelpで、未知の引数や `--` 以降のアプリ起動引数は保全前に拒否します。後者は使用中のVelopackで型不一致になるためです。

### 従来の保存先の移行

従来の `%LocalAppData%\Kiriha.UserData` と `%LocalAppData%\Kiriha.SetupData`、さらに古い `%LocalAppData%\Kagayoi\Kiriha` と `%LocalAppData%\Kagayoi\Kiriha.SetupData` は、新しい `Kiriha\UserData` と `Kiriha\SetupData` へ移します。旧・新のSetup保全先のロックを取得して、起動時・Setupの保全や確定保存より先に行います。ユーザーデータの移行先がなければフォルダー全体を移動し、既にある場合は旧データ全体をSetup保全先に退避し、不足ファイルを照合して補います。インストール先からの選別コピーと異なり、モデルなどを含む全ファイルを対象にします。衝突したファイルは移行先を優先し、保全した旧ファイルは手動復旧用に残します。移行元ごとの完了記録はリセット後の再導入を防ぎます。新旧両方のSetup保全先が存在する場合は統合を推測せず停止します。空になった `Kagayoi` フォルダーは可能なら削除します。

### Setupの保全とプロセス検出

`Kiriha.Setup` の排他・保全・確定と、起動時の未確定データの救済は [release-process.md](release-process.md#setupの保全とプロセス検出) を参照してください。
