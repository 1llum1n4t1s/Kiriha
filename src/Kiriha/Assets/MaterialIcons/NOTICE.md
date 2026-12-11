# Material Icon Theme

このディレクトリのアイコン（`icons/*.png`）と `manifest.json` の元データは
[material-icon-theme](https://github.com/material-extensions/vscode-material-icon-theme)
（npm パッケージ `material-icon-theme` v5.40.0）から取得したものです。

- 取得元: https://registry.npmjs.org/material-icon-theme/-/material-icon-theme-5.40.0.tgz
- 元アーカイブの SHA256: 6ea13a2dece7ca953c0315b1e93348660c02bb235706275d215be69f09d98efb
- ライセンス: MIT（[LICENSE-material-icon-theme.txt](LICENSE-material-icon-theme.txt) 参照）
- `manifest.json` は同パッケージの `dist/material-icons.json`（VS Code アイコンテーマのマニフェスト形式）を
  Kiriha 用に変換したもの（アイコン識別子を `iconDefinitions.iconPath` の実ファイル名へ解決し、キーを一部小文字化し、`light` セクションを `light*` プレフィックスへフラット化）。
- `icons/*.png` は元の SVG（1,256 個）を [resvg](https://github.com/linebender/resvg) で
  長辺 256 px でラスタライズしたもの。既存の 1,251 個の SVG は v5.39.0 と同一のため、v0.47.0 で生成した PNG を継続使用し、v5.40.0 で追加された 5 個は v0.49.0 で生成した。
  Avalonia.Svg.Skia（Avalonia 11 系向けビルドしか存在しない）を
  Avalonia 12 の Kiriha で使うと実機でウィンドウが描画されなくなる致命的な非互換があったため、
  実績のある Bitmap 読み込み経路に統一する目的でビルド時変換に切り替えた。
- 展開状態用アイコン（`*-open.png` / `*-open_light.png` / `*-open.clone.png`）は参照されないため、ファイルは残したまま `Kiriha.csproj` の `Exclude` でアプリへの取り込みから外している。

# Material Icons（UI アイコン）

ギャラリーのコントロールバーにある回転ボタンのパスデータは
[material-design-icons](https://github.com/google/material-design-icons) の
`rotate_left` / `rotate_right`（`src/image/rotate_*/materialicons/24px.svg`、
upstream commit `d3d4aca5a7cf50bc68bbd401cefa708e364194e8`）をそのまま埋め込んだもの。

- ライセンス: Apache License 2.0
- 埋め込み先: `src/Kiriha/Views/MainWindowStyles.axaml` の `Styles.Resources`（`RotateLeftIconGeometry` / `RotateRightIconGeometry`）。`MainWindow.axaml` と `MediaViewerWindow.axaml` の `Path.Data` が参照する
