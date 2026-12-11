using System.Text;

namespace Kiriha.Services;

/// <summary>従来の通常削除（Shell）1 回分の結果の分類。</summary>
internal enum FirstPassKind
{
    /// <summary>対象が残っていない。何もすることが無い。</summary>
    Finished,

    /// <summary>取消（Cancelled / 1223）。何もしない。</summary>
    Cancelled,

    /// <summary>それ以外の残り。従来の流れ（ロック元を閉じる確認・標準 UI での続行・失敗ダイアログ）へ通す。</summary>
    Other,
}

/// <summary>
/// Shell で削除できない NUL の項目を、確認のうえ完全削除する流れの、COM・I/O を使わない判定と整形。
/// 実行（事前の列挙・確認ダイアログ・<see cref="ExtendedPathDeleter"/>・従来の通常削除）は
/// <c>DeleteWorkflow.DeleteWithPermanentFallbackAsync</c> が行う。
/// 実測で確かめた事実（Shell で失敗するのは葉の名前が NUL の項目だけ）にだけ頼り、
/// 完全削除するのは NUL の項目だけで、ほかの項目は Shell の通常削除（ごみ箱・確認つき）へ渡す。
/// </summary>
internal static class PermanentDeleteFlow
{
    /// <summary>ごみ箱へ送れたと Shell が報告したのに元の場所に残ったときの失敗コード（ERROR_INVALID_NAME）。
    /// ごみ箱へ送った項目は元の場所から消えるので、残存は元の場所の存在だけで判定できる。</summary>
    internal const int RemainedAfterSuccessCode = 123;

    /// <summary>NUL の項目を完全削除できない（保護された場所・確認先なし）ときの失敗コード（ERROR_INVALID_NAME）。</summary>
    internal const int NulNotDeletedCode = 123;

    /// <summary>失敗詳細・候補の一覧に並べる項目数の上限。</summary>
    internal const int MaxDetailLines = 5;

    private const int ErrorCancelled = 1223;
    private const int HResultCancelled = unchecked((int)0x800704C7);

    /// <summary>パスの葉の名前が <c>NUL</c>（大文字小文字は問わない）か。
    /// AUX・CON・PRN・COM1・LPT1・CON.txt・NUL.txt・NUL1 は Shell でも消えるので含めない（実測）。</summary>
    internal static bool IsNulLeaf(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var trimmed = path.TrimEnd('\\', '/');
        var leaf = trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..];
        return string.Equals(leaf, "NUL", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCancelCode(int code) => code is ErrorCancelled or HResultCancelled;

    /// <summary>
    /// 従来の通常削除 1 回分の結果を分ける。取消（Cancelled / 1223）は残っているかより先に判定する。
    /// </summary>
    /// <param name="remaining">削除を依頼した対象のうち、まだ残っているもの。</param>
    internal static FirstPassKind Classify(FileOperationResult result, IReadOnlyList<string> remaining)
    {
        if (result.IsCancelled || IsCancelCode(result.NativeErrorCode))
        {
            return FirstPassKind.Cancelled;
        }

        return remaining.Count == 0 ? FirstPassKind.Finished : FirstPassKind.Other;
    }

    /// <summary>
    /// NUL の完全削除の後に Shell へ渡す対象。<paramref name="failedNuls"/>（完全削除できなかった・保護された
    /// NUL の項目）を自身か配下に含む対象は、Shell へ渡しても消えないので除く（失敗として報告する）。
    /// </summary>
    internal static List<string> TargetsForShell(IReadOnlyList<string> targets, IReadOnlyList<string> failedNuls)
        => targets
            .Where(target => !failedNuls.Any(failed => WindowsPathIdentity.IsSelfOrDescendant(target, failed)))
            .ToList();

    /// <summary>
    /// NUL の完全削除の結果（<paramref name="permanent"/>）と従来の通常削除の結果（<paramref name="conventional"/>）から、
    /// 最終結果を決める。NUL の完全削除の失敗（保護された NUL など）があれば、従来の流れが取消でも失敗として返す
    /// （完全削除した件数と並べて、利用者へ伝えるため）。次に従来の流れの取消、従来の流れの失敗。
    /// どれでもなければ成功。
    /// </summary>
    internal static FileOperationResult Combine(FileOperationResult? conventional, FileOperationResult? permanent)
    {
        if (permanent is { IsSuccess: false } permanentFailure)
        {
            return permanentFailure;
        }

        if (conventional is { IsCancelled: true } cancelled)
        {
            return cancelled;
        }

        return conventional is { IsSuccess: false } conventionalFailure
            ? conventionalFailure
            : new FileOperationResult(FileOperationOutcome.Success, 0);
    }

    /// <summary>確認ダイアログに出す候補の一覧（パスを 1 行ずつ。上限を超えた分は件数だけ添える）。</summary>
    internal static string FormatCandidateList(IReadOnlyList<string> candidates, Func<int, string> describeMore)
    {
        var builder = new StringBuilder();
        foreach (var path in candidates.Take(MaxDetailLines))
        {
            builder.Append('\n').Append(path);
        }

        if (candidates.Count > MaxDetailLines)
        {
            builder.Append('\n').Append(describeMore(candidates.Count - MaxDetailLines));
        }

        return builder.ToString();
    }

    /// <summary>失敗した項目を「パス（エラー説明）」の行にする。上限を超えた分は件数だけ添える。</summary>
    internal static string FormatFailureDetail(
        IReadOnlyList<ExtendedDeleteFailure> failures,
        Func<int, string> describeError,
        Func<int, string> describeMore)
    {
        var builder = new StringBuilder();
        foreach (var failure in failures.Take(MaxDetailLines))
        {
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(failure.Path).Append(" (").Append(describeError(failure.Win32Error)).Append(')');
        }

        if (failures.Count > MaxDetailLines)
        {
            builder.Append('\n').Append(describeMore(failures.Count - MaxDetailLines));
        }

        return builder.ToString();
    }
}
