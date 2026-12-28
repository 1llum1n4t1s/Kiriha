using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>← / → を動画の位置の移動に使うか、項目の移動へ回すか。</summary>
public sealed class VideoArrowTests
{
    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, false, false)]
    public void 再生が始まった再生できる動画だけ位置を動かすこと(bool session, bool started, bool unavailable, bool expected)
        => Assert.Equal(expected, VideoPlayerViewModel.CanSeek(session, started, unavailable));
}
