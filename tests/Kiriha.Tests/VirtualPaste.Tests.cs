using Kiriha.Views;
using Xunit;

namespace Kiriha.Tests;

public sealed class VirtualPasteTests
{
    [Fact]
    public void 仮想ファイルだけなら指定フォルダーのShell貼り付けを呼ぶこと()
    {
        string? invokedDestination = null;

        var result = MainWindow.TryInvokeVirtualPaste(
            [],
            hasVirtualFiles: true,
            @"C:\destination",
            destination =>
            {
                invokedDestination = destination;
                return true;
            });

        Assert.Equal(VirtualPasteInvocationResult.Invoked, result);
        Assert.Equal(@"C:\destination", invokedDestination);
    }

    [Fact]
    public void 仮想ファイルのShell貼り付けに失敗したら失敗結果を返すこと()
    {
        var result = MainWindow.TryInvokeVirtualPaste(
            [],
            hasVirtualFiles: true,
            @"C:\destination",
            _ => false);

        Assert.Equal(VirtualPasteInvocationResult.Failed, result);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void 仮想ファイルだけでなければShell貼り付けを呼ばないこと(
        bool hasPhysicalFiles,
        bool hasVirtualFiles)
    {
        var invoked = false;
        IReadOnlyCollection<string> files = hasPhysicalFiles ? [@"C:\source.txt"] : [];

        var result = MainWindow.TryInvokeVirtualPaste(
            files,
            hasVirtualFiles,
            @"C:\destination",
            _ =>
            {
                invoked = true;
                return true;
            });

        Assert.Equal(VirtualPasteInvocationResult.NotApplicable, result);
        Assert.False(invoked);
    }
}
