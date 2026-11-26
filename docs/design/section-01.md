# Windows連携とSteamからのフォルダー表示

[DESIGN.md](../../DESIGN.md) から分離した節です。

## Windows連携とSteamからのフォルダー表示

通常のフォルダー起動は `WindowsIntegrationService` がユーザー単位の `Directory` / `Drive` の既定verbを登録し、起動引数を `MainWindowViewModel.OpenShellPaths` へ渡す経路を使います。Steamのスクリーンショット操作はこの登録を経由しないため、`App` が補完用の `SteamScreenshotExplorerBridge` のライフタイムを管理します。

1. `App` は起動時と `OptDefaultFolderApp` の変更時に設定を読み、有効な間だけ監視します。トレイ格納中も監視を続け、設定を無効にすると監視を破棄し、アプリ終了要求時には購読も解除します。
2. Bridgeは専用STAスレッドでWindowsイベントとShellの表示先を照合します。対象の限定条件と既存Explorerウィンドウを保護する判定は [references/architecture.md](../../references/architecture.md) のSteam連携の説明を参照してください。
3. 対象パスを受け取った `App` がUIスレッドへ処理を送り、`OpenShellPaths` でタブを開いて `RestoreFromTray` でウィンドウを表示します。Shell照会とUI操作のスレッドを分離し、通常のタブ起動経路を共有します。

既定アプリの登録を広げず、実行中のKirihaによる限定的な補完とする設計です。ShellWindowsの照会は生COMポインターと明示的な解放を使い、Native AOTで利用できない動的COM呼び出しを避けます。
