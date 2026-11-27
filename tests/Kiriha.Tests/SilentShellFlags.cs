using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// テストが実際の IFileOperation で削除するときのフラグ（テスト専用。本番の流れでは使わない）。利用者の画面に Shell の UI を出さない。
/// 本番の 1 回目のフラグ（<see cref="FileOperationService.GetDeleteOperationFlags"/>）は FOFX_SHOWELEVATIONPROMPT を含み、
/// 名前が NUL のファイルを含むフォルダーでは FOF_NOERRORUI があっても「管理者の権限が必要です」が出るため、
/// テストでは使わない。確認も出さないため FOF_NOCONFIRMATION を付ける（テストの対象は隔離した一時フォルダーだけ）。
/// 呼ぶ前にフラグを確かめる。
/// </summary>
internal static class SilentShellFlags
{
    private const uint FofAllowUndo = 0x0040;
    private const uint FofxRecycleOnDelete = 0x00080000;
    private const uint FofSilent = 0x0004;
    private const uint FofNoConfirmation = 0x0010;
    private const uint FofNoErrorUi = 0x0400;
    private const uint FofxShowElevationPrompt = 0x00040000;
    private const uint FofxEarlyFailure = 0x00100000;

    /// <summary>昇格の確認を含まず、エラー UI・確認・進捗 UI をすべて抑えたフラグを返す。</summary>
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
