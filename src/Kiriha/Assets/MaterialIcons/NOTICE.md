# Material Icon Theme

このディレクトリのアイコン（`icons/*.png`）と `manifest.json` の元データは
[material-icon-theme](https://github.com/material-extensions/vscode-material-icon-theme)
（npm パッケージ `material-icon-theme` v5.39.0）から取得したものです。

- 取得元: https://registry.npmjs.org/material-icon-theme/-/material-icon-theme-5.39.0.tgz
- 元アーカイブの SHA256: 73bd2c6bfeea79ec1f7122445b7ff808c46e8b30097a11ae779ff683d7ad1ba4
- ライセンス: MIT（[LICENSE-material-icon-theme.txt](LICENSE-material-icon-theme.txt) 参照）
- `manifest.json` は同パッケージの `dist/material-icons.json`（VS Code アイコンテーマのマニフェスト形式）を
  Kiriha 用に変換したもの（アイコン識別子を `iconDefinitions.iconPath` の実ファイル名へ解決し、キーを一部小文字化し、`light` セクションを `light*` プレフィックスへフラット化）。
- `icons/*.png` は元の SVG（1,251 個）を [resvg](https://github.com/linebender/resvg) v0.47.0 で
  256×256 にラスタライズしたもの。v5.39.0 の SVG は v5.38.1 と全て同一のため、PNG は再生成せず継続使用している。
  Avalonia.Svg.Skia（Avalonia 11 系向けビルドしか存在しない）を
  Avalonia 12 の Kiriha で使うと実機でウィンドウが描画されなくなる致命的な非互換があったため、
  実績のある Bitmap 読み込み経路に統一する目的でビルド時変換に切り替えた。

# Material Icons（UI アイコン）

ギャラリーのコントロールバーにある回転ボタンのパスデータは
[material-design-icons](https://github.com/google/material-design-icons) の
`rotate_left` / `rotate_right`（`src/image/rotate_*/materialicons/24px.svg`、
upstream commit `d3d4aca5a7cf50bc68bbd401cefa708e364194e8`）をそのまま埋め込んだもの。

- ライセンス: Apache License 2.0
- 埋め込み先: `src/Kiriha/Views/MainWindow.axaml`（`Path.Data` として直書き）
