using Avalonia;
using Avalonia.Media;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

public sealed class FolderTreeIconTests
{
    [Fact]
    public async Task パスを持つノードだけへ適用し絵文字セットで画像を外すこと()
    {
        var folders = Enumerable.Range(0, 150).Select(i => Node($@"C:\{i}")).ToList();
        var placeholder = Node("");
        var image = new FakeImage();

        await MainWindowViewModel.ApplyTreeIconsAsync(
            [placeholder, .. folders], FileIconSet.Windows, _ => image, () => false);

        Assert.All(folders, node => Assert.Same(image, node.IconImage));
        Assert.False(placeholder.HasIconImage);

        await MainWindowViewModel.ApplyTreeIconsAsync(
            folders, FileIconSet.Original, _ => throw new InvalidOperationException(), () => false);

        Assert.All(folders, node => Assert.False(node.HasIconImage));
        Assert.Equal(0, image.DisposeCount);
    }

    [Fact]
    public async Task ツリーから外れたノードは解決しないこと()
    {
        var child = Node(@"C:\a\b");
        var parent = Node(@"C:\a");
        parent.Children.Add(child);
        parent.Discard();

        await MainWindowViewModel.ApplyTreeIconsAsync(
            [parent, child], FileIconSet.Windows, _ => new FakeImage(), () => false);

        Assert.False(parent.HasIconImage);
        Assert.False(child.HasIconImage);
    }

    [Fact]
    public async Task 切替前の解決結果は反映せず共有画像を解放しないこと()
    {
        var node = Node(@"C:\a");
        var image = new FakeImage();

        await MainWindowViewModel.ApplyTreeIconsAsync([node], FileIconSet.Windows, _ => image, () => true);

        Assert.False(node.HasIconImage);
        Assert.Equal(0, image.DisposeCount);
    }

    private static FolderTreeNode Node(string path) => new() { Name = path, Path = path, Icon = "📁" };

    private sealed class FakeImage : IImage, IDisposable
    {
        public int DisposeCount { get; private set; }

        public Size Size => new(16, 16);

        public void Draw(DrawingContext context, Rect sourceRect, Rect destRect)
        {
        }

        public void Dispose() => DisposeCount++;
    }
}
