using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

public sealed class DetailColumnLayoutTests
{
    [Theory]
    [InlineData(true, 300, 1000, 570, 430)]
    [InlineData(true, 500, 900, 570, 500)]
    [InlineData(true, 300, 0, 570, 300)]
    [InlineData(false, 160, 1000, 570, 160)]
    public void 名前列だけが余剰幅を埋めて保存幅を下回らないこと(
        bool isFlexibleColumn,
        double preferredWidth,
        double availableWidth,
        double otherVisibleWidths,
        double expected)
    {
        var actual = DetailColumnViewModel.CalculateDisplayWidth(
            isFlexibleColumn,
            preferredWidth,
            availableWidth,
            otherVisibleWidths);

        Assert.Equal(expected, actual);
    }
}
