using System.Text;

namespace Kiriha.Services;

internal enum FirstPassKind
{
    Finished,

    Cancelled,

    Other,
}

internal static class PermanentDeleteFlow
{
    internal const int RemainedAfterSuccessCode = 123;

    internal const int NulNotDeletedCode = 123;

    internal const int MaxDetailLines = 5;

    private const int ErrorCancelled = 1223;
    private const int HResultCancelled = unchecked((int)0x800704C7);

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

    internal static FirstPassKind Classify(FileOperationResult result, IReadOnlyList<string> remaining)
    {
        if (result.IsCancelled || IsCancelCode(result.NativeErrorCode))
        {
            return FirstPassKind.Cancelled;
        }

        return remaining.Count == 0 ? FirstPassKind.Finished : FirstPassKind.Other;
    }

    internal static List<string> TargetsForShell(IReadOnlyList<string> targets, IReadOnlyList<string> failedNuls)
        => targets
            .Where(target => !failedNuls.Any(failed => WindowsPathIdentity.IsSelfOrDescendant(target, failed)))
            .ToList();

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
