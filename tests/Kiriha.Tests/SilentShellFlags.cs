using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

internal static class SilentShellFlags
{
    private const uint FofAllowUndo = 0x0040;
    private const uint FofxRecycleOnDelete = 0x00080000;
    private const uint FofSilent = 0x0004;
    private const uint FofNoConfirmation = 0x0010;
    private const uint FofNoErrorUi = 0x0400;
    private const uint FofxShowElevationPrompt = 0x00040000;
    private const uint FofxEarlyFailure = 0x00100000;

    internal static uint For(bool permanent)
    {
        var flags = (permanent ? 0 : FofAllowUndo | FofxRecycleOnDelete)
            | FofxEarlyFailure | FofNoErrorUi | FofNoConfirmation | FofSilent;
        Assert.Equal(0u, flags & FofxShowElevationPrompt);
        const uint required = FofNoErrorUi | FofNoConfirmation | FofSilent | FofxEarlyFailure;
        Assert.Equal(required, flags & required);
        return flags;
    }
}
