using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Kiriha.Controls;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

/// <summary>アドレスバーのパンくずから開くドロップダウン（「›」のサブフォルダーと「…」の上位フォルダー）。
/// 挙動はエクスプローラーに合わせる。</summary>
public partial class MainWindow
{
    /// <summary>ドロップダウンに並べる上限。メニューは仮想化されないため、WinSxS のような
    /// 数万件のフォルダーで画面が固まらないように止める。</summary>
    private const int MaxCrumbMenuItems = 1000;

    /// <summary>ドロップダウンを閉じた押下が、そのまま同じボタンのクリックとして届くまでの猶予。</summary>
    private const long CrumbReopenGuardMs = 500;

    private MenuFlyout? _crumbFlyout;
    private Button? _crumbFlyoutOwner;
    private Button? _crumbClosedOwner;
    private long _crumbClosedAt;

    /// <summary>ドロップダウンを開く要求の世代。列挙を待つ間に別の「›」が押されたら古い結果を捨てる。</summary>
    private int _crumbMenuRequest;

    private static Button? FindBreadcrumbButton(Visual? source)
        => source?.FindAncestorOfType<Button>(true) is { DataContext: BreadcrumbSegment } button ? button : null;

    /// <summary>「›」「…」のクリック。開いているボタンをもう一度押したときは閉じるだけにする。</summary>
    private void CrumbMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        if (_crumbFlyout is { } open && ReferenceEquals(_crumbFlyoutOwner, button))
        {
            open.Hide();
            _crumbClosedOwner = null;
            return;
        }

        var closedByThisPress = ReferenceEquals(_crumbClosedOwner, button)
            && Environment.TickCount64 - _crumbClosedAt < CrumbReopenGuardMs;
        _crumbClosedOwner = null;
        if (!closedByThisPress)
        {
            _ = OpenCrumbMenuAsync(button, automatic: false);
        }
    }

    /// <summary>ドロップダウンを開いたまま隣の「›」へ移ると、そちらのドロップダウンに切り替える。</summary>
    private void CrumbMenu_PointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Button button && _crumbFlyout is not null && !ReferenceEquals(_crumbFlyoutOwner, button))
        {
            _ = OpenCrumbMenuAsync(button, automatic: true);
        }
    }

    private void CloseCrumbMenu()
    {
        var flyout = _crumbFlyout;
        _crumbFlyout = null;
        _crumbFlyoutOwner = null;
        flyout?.Hide();
    }

    /// <param name="automatic">ポインター移動で開いたか。直前に認証を拒否された共有へは試し直さない。</param>
    private async Task OpenCrumbMenuAsync(Button button, bool automatic)
    {
        var request = ++_crumbMenuRequest;
        IReadOnlyList<MenuItem> items;
        var crumbBar = button.Parent as InputElement;
        if (button.DataContext is BreadcrumbSegment segment
            && button.FindAncestorOfType<ItemsControl>() is { DataContext: TabViewModel tab } crumbs)
        {
            crumbBar = crumbs.Parent as InputElement;
            items = await BuildSubfolderItemsAsync(tab, segment, automatic);
        }
        else if (button.DataContext is TabViewModel overflowTab)
        {
            items = BuildOverflowItems(overflowTab, button);
        }
        else
        {
            return;
        }

        if (request != _crumbMenuRequest || items.Count == 0 || !button.IsAttachedToVisualTree()
            || !button.IsEffectivelyVisible)
        {
            return;
        }

        CloseCrumbMenu();

        var flyout = new MenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            OverlayInputPassThroughElement = crumbBar,
        };
        flyout.FlyoutPresenterClasses.Add("crumbmenu");
        foreach (var item in items)
        {
            flyout.Items.Add(item);
        }

        flyout.Closed += (_, _) =>
        {
            button.Classes.Remove("open");
            if (ReferenceEquals(_crumbFlyout, flyout))
            {
                _crumbClosedOwner = button;
                _crumbClosedAt = Environment.TickCount64;
                _crumbFlyout = null;
                _crumbFlyoutOwner = null;
            }
        };
        _crumbFlyout = flyout;
        _crumbFlyoutOwner = button;
        button.Classes.Add("open");
        flyout.ShowAt(button);
        items.FirstOrDefault(item => item.Classes.Contains("current"))?.BringIntoView();
    }

    /// <summary>
    /// 幅に収まらず畳まれた上位フォルダーを、近い階層から順に並べる。
    ///
    /// 畳んだ個数は <see cref="BreadcrumbPanel"/> が兄弟の ItemsControl へ添付プロパティで
    /// 載せている。ここはアドレスバー（＝タブごとの DataTemplate の中）なので、コードから
    /// x:Name で ItemsControl を引けない。同じ Grid の子から型で拾う。
    /// </summary>
    private static List<MenuItem> BuildOverflowItems(TabViewModel tab, Button button)
    {
        if ((button.Parent as Grid)?.Children.OfType<ItemsControl>().FirstOrDefault() is not { } crumbs)
        {
            return [];
        }

        return tab.Breadcrumbs
            .Take(BreadcrumbPanel.GetOverflowCount(crumbs))
            .Reverse()
            .Select(segment => CreateFolderNavigationItem(
                segment.Name, () => _ = tab.NavigateToBreadcrumbAsync(segment.Path)))
            .ToList();
    }

    /// <summary>指定した階層のサブフォルダーを、一覧と同じ表示条件・名前順で並べる。
    /// いま通っている階層は太字にする。</summary>
    private async Task<IReadOnlyList<MenuItem>> BuildSubfolderItemsAsync(
        TabViewModel tab, BreadcrumbSegment segment, bool automatic)
    {
        if (ViewModel?.Options is not { } options)
        {
            return [];
        }

        List<FileSystemEntry> folders;
        try
        {
            folders = await Task.Run(() => LoadCrumbFolders(
                segment.Path, automatic, path => FileSystemService.GetFolders(path, options)));
        }
        catch (Exception ex)
        {
            Logger.LogException($"パンくずのサブフォルダーを列挙できませんでした: {segment.Path}", ex);
            return [new MenuItem { Header = LocalizationService.Text("Text.Menu.AccessDenied"), IsEnabled = false }];
        }

        if (folders.Count == 0)
        {
            return [new MenuItem { Header = LocalizationService.Text("Text.Menu.NoSubfolders"), IsEnabled = false }];
        }

        var current = tab.Breadcrumbs.SkipWhile(crumb => crumb.Path != segment.Path).Skip(1).FirstOrDefault()?.Path;
        return folders.ConvertAll(folder =>
        {
            var item = CreateFolderNavigationItem(
                folder.DisplayName, () => tab.NavigateTo(folder.FullPath), folder.IsDrive ? "💾" : "📁");
            if (current is not null && WindowsPathIdentity.Instance.Equals(folder.FullPath, current))
            {
                item.Classes.Add("current");
                item.FontWeight = FontWeight.Bold;
            }

            return item;
        });
    }

    /// <summary>ドロップダウンに並べるフォルダーを読む。共有は認証の拒否を確かめてから列挙し、拒否は控える。</summary>
    internal static List<FileSystemEntry> LoadCrumbFolders(
        string path, bool automatic, Func<string, IEnumerable<FileSystemEntry>> getFolders)
    {
        if (path == FileSystemService.ComputerPath)
        {
            return getFolders(path).Take(MaxCrumbMenuItems).ToList();
        }

        NetworkAuthenticationError.ThrowIfDenied(path, automatic);
        try
        {
            return getFolders(path)
                .OrderBy(entry => NameSortKey.Create(entry.SortName))
                .Take(MaxCrumbMenuItems)
                .ToList();
        }
        catch (Exception ex)
        {
            NetworkAuthenticationError.RecordDenial(path, ex);
            throw;
        }
    }

    /// <summary>フォルダーアイコン付きの移動用メニュー項目を作る。「›」「…」と「上へ」の祖先メニューで共用する。</summary>
    private static MenuItem CreateFolderNavigationItem(string name, Action navigate, string icon = "📁")
    {
        var item = new MenuItem
        {
            Header = new TextBlock { Text = name },
            Icon = new TextBlock { Text = icon },
        };
        item.Click += (_, _) => navigate();
        return item;
    }
}
