using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Kiriha.Controls;
using Kiriha.Services;
using Kiriha.Views;
using Xunit;

namespace Kiriha.Tests;

public sealed class 画面の判定Tests
{
    [Fact]
    public void AltGrはCtrlショートカットにもAltショートカットにもしない()
    {
        var altGr = KeyModifiers.Control | KeyModifiers.Alt;

        Assert.False(ShortcutKeys.IsControl(altGr));
        Assert.False(ShortcutKeys.IsAlt(altGr));
        Assert.True(ShortcutKeys.IsControl(KeyModifiers.Control | KeyModifiers.Shift));
        Assert.True(ShortcutKeys.IsAlt(KeyModifiers.Alt));
    }

    [Fact]
    public void メニューキーとShiftF10だけを右クリックメニューのキーにする()
    {
        Assert.True(ShortcutKeys.IsContextMenu(Key.Apps, KeyModifiers.None));
        Assert.True(ShortcutKeys.IsContextMenu(Key.F10, KeyModifiers.Shift));
        Assert.False(ShortcutKeys.IsContextMenu(Key.F10, KeyModifiers.None));
    }

    [Fact]
    public void 左右のボタンを入れ替えた環境では左の物理ボタンを右クリックとして調べる()
    {
        Assert.NotEqual(MouseButtonState.SecondaryButtonKey(false), MouseButtonState.SecondaryButtonKey(true));
        Assert.Equal(0x01, MouseButtonState.SecondaryButtonKey(true));
    }

    [Fact]
    public void 名前が別の項目になるものとドライブ直下はドラッグから外す()
    {
        var (entries, skipped) = MainWindow.SelectDragEntries(
            [(@"C:\work\foo", false), (@"C:\work\foo.", false), (@"C:\", true)]);

        Assert.Equal([(@"C:\work\foo", false)], entries);
        Assert.Equal([@"C:\work\foo."], skipped);
    }

    [Fact]
    public async Task コピーする文字列を作れないときは失敗として知らせる()
    {
        Exception? failure = null;
        var copied = false;

        await MainWindow.CopyGeneratedTextAsync(
            () => throw new UriFormatException(),
            _ => { copied = true; return Task.CompletedTask; },
            () => { },
            ex => failure = ex);

        Assert.IsType<UriFormatException>(failure);
        Assert.False(copied);
    }

    [Theory]
    [InlineData(true, true, "Text.Gallery.MlExitConfirmation")]
    [InlineData(true, false, "Text.Gallery.MlExitConfirmation")]
    [InlineData(false, true, "Text.FileOperation.ExitConfirmation")]
    [InlineData(false, false, null)]
    public void 終了の確認はAI処理中の文面を優先して一度だけ尋ねる(bool ml, bool files, string? expected)
        => Assert.Equal(expected, MainWindow.ExitConfirmationKey(ml, files));

    [Theory]
    [InlineData("delete", "Delete")]
    [InlineData("Rename", "Rename")]
    [InlineData("cut", "Cut")]
    [InlineData("copy", "Copy")]
    [InlineData("copyaspath", "CopyPath")]
    [InlineData("properties", "None")]
    [InlineData(null, "None")]
    public void ビューアーのシェルメニューのファイル操作はKirihaで実行する(string? verb, string expected)
        => Assert.Equal(expected, MediaViewerWindow.ResolveShellAction(verb).ToString());

    [Fact]
    public Task 幅からはみ出したコマンドはキーボードで到達できない() => UiThread.Instance.Run(() =>
    {
        var first = new Button { Width = 40, Height = 20 };
        var second = new Button { Width = 40, Height = 20 };
        var panel = new ClippingStackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
        panel.Children.Add(first);
        panel.Children.Add(second);

        panel.Measure(new Size(50, 20));
        panel.Arrange(new Rect(0, 0, 50, 20));

        Assert.True(first.IsTabStop);
        Assert.False(second.IsTabStop);
        Assert.Equal(KeyboardNavigationMode.None, KeyboardNavigation.GetTabNavigation(second));
        return Task.CompletedTask;
    });
}

[Collection(NetworkAuthenticationCollection.Name)]
public sealed class パンくずの一覧Tests
{
    [Fact]
    public void 認証を拒否された共有はポインター移動では列挙し直さない()
    {
        const string path = @"\\kiriha-crumb-test\share";
        var original = NetworkAuthenticationError.ReadAttributes;
        var attempts = 0;
        IEnumerable<Kiriha.Models.FileSystemEntry> Deny(string _)
        {
            attempts++;
            throw new IOException("拒否", unchecked((int)0x8007052E));
        }

        NetworkAuthenticationError.ReadAttributes = _ => FileAttributes.Directory;
        try
        {
            Assert.Throws<IOException>(() => MainWindow.LoadCrumbFolders(path, false, Deny));
            Assert.ThrowsAny<Exception>(() => MainWindow.LoadCrumbFolders(path, true, Deny));
            Assert.Equal(1, attempts);
        }
        finally
        {
            NetworkAuthenticationError.ReadAttributes = original;
            NetworkAuthenticationError.ClearDenial(path);
        }
    }
}
