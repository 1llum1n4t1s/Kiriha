# 画面の検証手順

[testing.md](testing.md) から分離した、Debug exe の画面を撮影・自動操作する手順です。

- スクリーンショットは、コンソールセッションがロック中でも `PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT)` で撮れる（`Graphics.CopyFromScreen` は撮れない）。レイアウト変更は、現在のビルドとインストール済みリリースを同じ方法で撮り、ピクセル範囲を比べる。
- UI 操作は Avalonia の automation peer 経由で、`System.Windows.Automation` から実行する。
  - `pwsh -STA` でプロセス ID からウィンドウを取得し、実際のボタンを操作して結果を確かめる。日本語を含む `.ps1` は Windows PowerShell 5.1 では名前検索が失敗するため、必ず `pwsh` を使う。
  - アイコンだけのボタンには `AutomationProperties.Name` を設定する。名前は peer を持つコンテナーに設定し、DataTemplate のルート `Grid` へ移さない。
  - ファイル行は、子の `Text` から `TreeWalker.ControlViewWalker` で `ControlType.ListItem` まで親をたどり、`SelectionItemPattern` で選ぶ。
  - 垂直タブは `MainWindowStyles.axaml` の `ListBoxItem` に `AutomationProperties.Name="{Binding Title}"` があり、フォルダー名で検索できる。この `Style` には `x:DataType="vm:TabViewModel"` が必要。
