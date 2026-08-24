using Kiriha.Views;
using Xunit;

namespace Kiriha.Tests;

public sealed class SupportDialogLayoutTests
{
    [Fact]
    public void VerificationLayout_ReservesSpaceForCodeControls()
    {
        Assert.True(SupportDialog.CompactHeight >= SupportDialog.CompactMinHeight);
        Assert.True(SupportDialog.VerificationMinHeight >= SupportDialog.CompactMinHeight + 100);
        Assert.True(SupportDialog.VerificationHeight >= SupportDialog.VerificationMinHeight);
    }
}
