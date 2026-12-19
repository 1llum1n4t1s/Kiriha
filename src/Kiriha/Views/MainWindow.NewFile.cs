using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

/// <summary>コマンドバーの「新規ファイル作成」ボタンが開く、作れる種類の一覧。</summary>
public partial class MainWindow
{
    /// <summary>初回の走査（この PC の ShellNew 登録）が終わるのを、メニューを開くときに待つ上限。</summary>
    private static readonly TimeSpan NewFileFirstScanWait = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 一覧を <paramref name="button"/> の下に開く。並びは利用者の項目（保存順）→ 区切り線 → Windows の項目。
    /// 手元の結果で即表示し、前回の走査から時間が経っていれば背景で再走査して次回に反映する。
    /// </summary>
    private async Task ShowNewFileMenuAsync(Button button, TabViewModel tab)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        var catalog = viewModel.NewFileCatalog;
        catalog.RefreshIfStale();
        if (!catalog.HasScanned)
        {
            // 起動直後に押された場合だけ、短く待って Windows の項目も並べる。
            await catalog.WaitForFirstScanAsync(NewFileFirstScanWait);

            // 待つ間にタブが切り替わっていたら、別のタブへ作ってしまわないよう開かない。
            if (!ReferenceEquals(button.DataContext, tab) || !tab.CanCreateNew)
            {
                return;
            }
        }

        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        var choices = catalog.GetChoices();
        if (choices.Count == 0)
        {
            flyout.Items.Add(new MenuItem { Header = LocalizationService.Text("Text.NewFile.Empty"), IsEnabled = false });
        }

        var separated = false;
        foreach (var choice in choices)
        {
            // 利用者の項目と Windows の項目の境目に区切り線を入れる。
            if (choice.IsFromWindows && !separated && flyout.Items.Count > 0)
            {
                flyout.Items.Add(new Separator());
            }

            separated |= choice.IsFromWindows;
            var captured = choice;
            var item = new MenuItem { Header = EscapeAccessKey(choice.DisplayName), Icon = CreateNewFileMenuIcon(choice) };
            item.Click += (_, _) => tab.CreateNewFile(captured);
            flyout.Items.Add(item);
        }

        flyout.ShowAt(button);
    }

    /// <summary>
    /// メニューの見出しは「_」をアクセスキーとして解釈するので、利用者が付けた名前の「_」を「__」にしてそのまま見せる。
    /// </summary>
    private static string EscapeAccessKey(string text) => text.Replace("_", "__", StringComparison.Ordinal);

    /// <summary>メニュー項目の左のアイコン（16×16）。まだ取れていなければ Document のグリフで代用する。</summary>
    private static Control CreateNewFileMenuIcon(NewFileChoice choice)
    {
        if (choice.Icon is { } icon)
        {
            return new Image { Source = icon, Width = 16, Height = 16 };
        }

        var glyph = new TextBlock
        {
            Text = GlyphNewFile,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        glyph.Classes.Add("fico");
        return glyph;
    }

    /// <summary>
    /// 背景の右クリックメニュー（Modern）の「新規ファイル」サブメニュー。子の並びと区切りはコマンドバーの一覧と同じ。
    /// 作れる種類が 1 件も無いときは、子を持たない無効項目にする。
    /// </summary>
    private ExplorerMenuEntry BuildNewFileSubMenu(TabViewModel tab)
    {
        var catalog = ViewModel?.NewFileCatalog;
        catalog?.RefreshIfStale();
        var choices = catalog?.GetChoices() ?? [];

        var children = new List<ExplorerMenuEntry>();
        var separated = false;
        foreach (var choice in choices)
        {
            if (choice.IsFromWindows && !separated && children.Count > 0)
            {
                children.Add(ExplorerMenuEntry.Separator);
            }

            separated |= choice.IsFromWindows;
            var captured = choice;
            children.Add(new ExplorerMenuEntry
            {
                Text = EscapeAccessKey(choice.DisplayName),
                Image = choice.Icon,
                Glyph = choice.Icon is null ? GlyphNewFile : null,
                Invoke = () => tab.CreateNewFile(captured),
            });
        }

        return new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Command.NewFile"),
            Glyph = GlyphNewFile,
            IsEnabled = tab.CanCreateNew && children.Count > 0,
            Children = children,
        };
    }

    /// <summary>
    /// 背景の右クリックメニュー（System = Win32 のメニュー）へ足す「新規ファイル作成」サブメニュー。
    /// 子の並びと区切りは <see cref="BuildNewFileSubMenu"/> と同じ。アイコンは拡張子に登録された Windows のものを使う。
    /// </summary>
    private ShellMenuExtraItem BuildNewFileShellItem(TabViewModel tab)
    {
        var catalog = ViewModel?.NewFileCatalog;
        catalog?.RefreshIfStale();
        var choices = catalog?.GetChoices() ?? [];
        var canCreate = tab.CanCreateNew;

        var children = new List<ShellMenuExtraItem>();
        var separated = false;
        foreach (var choice in choices)
        {
            if (choice.IsFromWindows && !separated && children.Count > 0)
            {
                children.Add(ShellMenuExtraItem.Separator);
            }

            separated |= choice.IsFromWindows;
            var captured = choice;
            children.Add(new ShellMenuExtraItem(
                EscapeWin32AccessKey(choice.DisplayName), () => tab.CreateNewFile(captured), StockIconDocument)
            {
                IconExtension = choice.Extension,
                IsEnabled = canCreate,
            });
        }

        // Windows の「新規作成」は同じ役割なので外す（フォルダーは BuildNewFolderShellItem が代わりに出す）。
        // アイコンは、シェルの標準アイコンだと白紙の書類しか無いので、ツールバーと同じ字形をアクセントカラーで描く。
        return new ShellMenuExtraItem(LocalizationService.Text("Text.Command.NewFile"), static () => { }, StockIconDocument)
        {
            Glyph = GlyphNewFile,
            GlyphColor = GetAccentRgb(),
            Children = children,
            IsEnabled = canCreate && children.Count > 0,
            ReplacesShellVerbs = [ShellContextMenuService.NewMenuVerb],
        };
    }

    /// <summary>背景の右クリックメニュー（System）の「新規フォルダー作成」。Windows の「新規作成」を外す代わりに置く。</summary>
    private static ShellMenuExtraItem BuildNewFolderShellItem(TabViewModel tab)
        => new(LocalizationService.Text("Text.Command.NewFolder"), tab.CreateNewFolder, ShellContextMenuService.StockIconFolder)
        {
            IsEnabled = tab.CanCreateNew,
        };

    /// <summary>ThemeService が入れた Windows のアクセントカラー（0xRRGGBB）。取れなければ Windows 既定の青。</summary>
    private static uint GetAccentRgb()
        => Application.Current?.Resources.TryGetValue("SystemAccentColor", out var value) == true && value is Color color
            ? (uint)(color.R << 16 | color.G << 8 | color.B)
            : 0x0078D4;

    /// <summary>SIID_DOCNOASSOC。拡張子のアイコンや字形が取れないときの代わり。</summary>
    private const uint StockIconDocument = 0;

    /// <summary>Win32 のメニューは「&amp;」をアクセスキーとして解釈するので、利用者が付けた名前の「&amp;」を重ねてそのまま見せる。</summary>
    private static string EscapeWin32AccessKey(string text) => text.Replace("&", "&&", StringComparison.Ordinal);
}
