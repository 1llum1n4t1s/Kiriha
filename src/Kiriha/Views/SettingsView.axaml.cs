using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Views;

/// <summary>設定タブの中身（MainWindow.axaml から分離）。DataContext は設定タブの TabViewModel。</summary>
public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private void StartupPath_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (box.ContextFlyout is { IsOpen: true } menu)
        {
            // メニューは全欄で共有される。別の欄で開いたときに書き換えると閉じてしまうので、閉じてから整える。
            if (menu.Target != box) menu.Closed += OnClosed;
            return;

            void OnClosed(object? s, EventArgs args)
            {
                menu.Closed -= OnClosed;
                if (!box.IsFocused && TopLevel.GetTopLevel(box) is not Window { IsActive: false }) TrimText(box);
            }
        }
        // 別ウィンドウへ移っただけでも LostFocus が来る。書きかけの欄は整えない。
        Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(box) is not Window { IsActive: false }) TrimText(box);
        });
    }

    private void StartupPath_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox box) TrimText(box);
    }

    private static void TrimText(TextBox box)
    {
        if (box.Text is { } text) box.Text = text.Trim();
    }

    private void CheckUpdate_Click(object? sender, RoutedEventArgs e)
    {
        // Avalonia 12 では Window の内容が TopLevelHost 配下にホストされるため、VisualRoot は Window ではなく
        // TopLevelHost になる。VisualRoot を Window として見ると常に外れて、ボタンが無反応になる。
        // この画面の XAML が使っている $parent[Window] と同じく論理ツリーを辿って所有ウィンドウを得る。
        if (this.FindLogicalAncestorOfType<Window>() is not { } window)
        {
            Logger.Log("更新チェック: 所有ウィンドウを特定できませんでした", LogLevel.Warning);
            return;
        }

        if (window.DataContext is not MainWindowViewModel vm)
        {
            Logger.Log(
                $"更新チェック: ウィンドウの DataContext が想定外です ({window.DataContext?.GetType().Name ?? "null"})",
                LogLevel.Warning);
            return;
        }

        UpdateService.Check4Update(window, vm.Settings, manually: true);
    }

    private async void AddMlComputer_Click(object? sender, RoutedEventArgs e)
    {
        if (this.FindLogicalAncestorOfType<Window>() is not { } window
            || window.DataContext is not MainWindowViewModel vm)
        {
            Logger.Log("超解像を任せる PC の登録: 所有ウィンドウを特定できませんでした", LogLevel.Warning);
            return;
        }

        var dialog = new AddMlComputerDialog(vm.OptUseAcrylicBackground, GalleryMlService.GetRemoteIdentity);
        if (await dialog.ShowDialog<RemoteMlPeer?>(window) is { } peer) vm.AddMlComputer(peer);
    }

    private async void OpenSupport_Click(object? sender, RoutedEventArgs e)
    {
        if (this.FindLogicalAncestorOfType<Window>() is not { } window
            || window.DataContext is not MainWindowViewModel vm)
        {
            Logger.Log("お問い合わせ: 所有ウィンドウを特定できませんでした", LogLevel.Warning);
            return;
        }

        var dialog = new SupportDialog(vm.OptUseAcrylicBackground);
        await dialog.ShowDialog(window);
    }
}
