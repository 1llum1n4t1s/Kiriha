# ウィンドウ装飾とギャラリーの余白

[DESIGN.md](../../DESIGN.md) から分離した節です。

## ウィンドウ装飾とギャラリーの余白

キャプションボタンはアプリが描画するため、通常のウィンドウ装飾は `BorderOnly` です。`MainWindow.ApplyWindowDecorations` は最大化・全画面で `None` に切り替え、Windowsのサイズ変更枠による画面外への張り出しを避けます。

画面内の余白と輪郭は別の責務です。`MainWindowViewModel.IsGalleryEdgeToEdge` がギャラリー全画面、またはギャラリー表示中の最大化を判定し、コンテンツ領域と画像の余白・角丸・輪郭をなくします。それ以外では通常の角丸領域を保ちます。ウィンドウ状態はViewからViewModelへ同期します。
