using Kiriha.Views;
using Xunit;

namespace Kiriha.Tests;

public class FileDragScrollTests
{
    [Theory]
    [InlineData(0, 400, 1000, 400, -16)]
    [InlineData(31, 400, 1000, 400, -16)]
    [InlineData(32, 400, 1000, 400, 0)]
    [InlineData(200, 400, 1000, 400, 0)]
    [InlineData(368, 400, 1000, 400, 0)]
    [InlineData(369, 400, 1000, 400, 16)]
    [InlineData(400, 400, 1000, 400, 16)]
    [InlineData(-1, 400, 1000, 400, 0)]
    [InlineData(401, 400, 1000, 400, 0)]
    [InlineData(1, 400, 400, 400, 0)]
    [InlineData(399, 400, 200, 400, 0)]
    [InlineData(0, 0, 1000, 0, 0)]
    [InlineData(10, 20, 1000, 20, 0)]
    [InlineData(19, 20, 1000, 20, 16)]
    public void EdgeScrollingRespectsViewport(double position, double size, double extent, double viewport, double expected)
        => Assert.Equal(expected, MainWindow.FileDragScrollStep(position, size, extent, viewport));
}
