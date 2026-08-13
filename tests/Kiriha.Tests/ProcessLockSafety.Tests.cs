using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class ProcessLockSafetyTests
{
    [Theory]
    [InlineData((int)RestartManagerApplicationType.MainWindow, true)]
    [InlineData((int)RestartManagerApplicationType.OtherWindow, true)]
    [InlineData((int)RestartManagerApplicationType.Console, true)]
    [InlineData((int)RestartManagerApplicationType.Unknown, false)]
    [InlineData((int)RestartManagerApplicationType.Service, false)]
    [InlineData((int)RestartManagerApplicationType.Explorer, false)]
    [InlineData((int)RestartManagerApplicationType.Critical, false)]
    [InlineData(42, false)]
    public void 対話型アプリ以外は終了対象にしないこと(int applicationType, bool expected)
        => Assert.Equal(
            expected,
            ProcessLockService.CanTerminate((RestartManagerApplicationType)applicationType));

    [Theory]
    [InlineData("explorer")]
    [InlineData("SVCHOST")]
    [InlineData("csrss")]
    [InlineData("dwm")]
    [InlineData("lsass")]
    [InlineData("MsMpEng")]
    [InlineData("SearchIndexer")]
    public void OSの重要プロセス名は大文字小文字に関係なく保護すること(string processName)
        => Assert.True(ProcessLockService.IsProtectedProcessName(processName));

    [Fact]
    public void 通常の利用者アプリ名は保護プロセス扱いしないこと()
        => Assert.False(ProcessLockService.IsProtectedProcessName("notepad"));
}
