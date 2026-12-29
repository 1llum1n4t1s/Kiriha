using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Kiriha.Controls;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

/// <summary>
/// 左ペインのフォルダーツリーの右クリックメニュー。
/// </summary>
/// <remarks>
/// 中身の組み立ては統一ビルダー（MainWindow.UnifiedMenu.cs）に任せ、ここは
/// 「どのノードが対象か」を決めてツリー固有の項目を渡すだけにしてある。
/// ファイル操作はいずれも <see cref="ContextMenuSource"/> ごとの分岐を持たず、
/// パス指定版（MainWindow.PathOperations.cs）を通る。
/// </remarks>
public partial class MainWindow
{
    /// <summary>ツリーの右クリック。ノード上ならそのフォルダー、余白ならツリー全体の操作を出す。</summary>
    private void SidebarTree_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not FolderTreeList tree || e.InitialPressMouseButton != MouseButton.Right)
        {
            return;
        }

        if (_suppressContextMenuAfterDrag)
        {
            _suppressContextMenuAfterDrag = false;
            e.Handled = true;
            return;
        }

        if (ViewModel is not { } vm)
        {
            return;
        }

        var node = (e.Source as Visual)?.FindAncestorOfType<FolderTreeRow>(true)?.Node;
        if (node is NewTreeItemNode)
        {
            return;
        }

        e.Handled = true;
        var screen = this.PointToScreen(e.GetPosition(this));

        var target = node is { Path.Length: > 0 } folder
            ? new ContextMenuTarget(ContextMenuSource.Tree, [folder.Path], vm, screen)
            {
                AllDirectories = true,
                TreeNode = folder,
                ExtendedVerbs = e.KeyModifiers.HasFlag(KeyModifiers.Shift),
            }
            : null;

        ShowUnifiedContextMenu(tree, target, BuildTreeOwnEntries(vm, node), screen);
    }

    /// <summary>ツリー固有の項目（新規作成・再読み込み・折りたたみ）。</summary>
    private List<ExplorerMenuEntry> BuildTreeOwnEntries(MainWindowViewModel vm, FolderTreeNode? node)
    {
        var entries = new List<ExplorerMenuEntry>();
        if (node is { Path.Length: > 0 } target)
        {
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Tree.NewFile"),
                Invoke = () => _ = vm.BeginNewTreeItemAsync(isFile: true, target),
            });
            entries.Add(new ExplorerMenuEntry
            {
                Text = LocalizationService.Text("Text.Tree.NewFolder"),
                Glyph = GlyphNewFolder,
                Invoke = () => _ = vm.BeginNewTreeItemAsync(isFile: false, target),
            });
            entries.Add(ExplorerMenuEntry.Separator);
        }

        entries.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Tree.Refresh"),
            Glyph = GlyphRefresh,
            Invoke = () => _ = vm.RefreshSidebarTreeAsync(),
        });
        entries.Add(new ExplorerMenuEntry
        {
            Text = LocalizationService.Text("Text.Tree.CollapseAll"),
            Invoke = vm.CollapseSidebarTree,
        });
        return entries;
    }
}
