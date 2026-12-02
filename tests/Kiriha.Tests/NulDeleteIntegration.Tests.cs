using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// 実際の IFileOperation（Shell）で、名前が NUL の項目を含む削除の流れを確かめる。隔離した一時フォルダーだけを対象にする。
/// Shell の UI を一切出さないため、すべての Shell 呼び出しは <see cref="SilentShellFlags"/>（FOFX_SHOWELEVATIONPROMPT を外し、
/// FOF_NOERRORUI | FOF_NOCONFIRMATION | FOF_SILENT | FOFX_EARLYFAILURE を付ける）で行い、呼ぶ前にフラグを確かめる。
/// 本番の 1 回目のフラグは昇格の確認を含み、NUL のファイルを含むフォルダーでは「管理者の権限が必要です」が出るため使わない。
/// 標準 UI での続行（FOF_NOERRORUI を外す 2 回目）は実際の Shell では呼ばず、差し替え口の記録だけを確かめる。
/// 名前が NUL の項目は Shell へ渡さず（事前の列挙で集め、確認のうえ Win32 で完全削除する）、残りの対象だけを Shell の通常削除へ渡す。
/// 完全削除の対象はごみ箱へ送らない（permanent: true）ので、利用者のごみ箱にも触れない。
/// </summary>
[Collection(AppStorageCollection.Name)]
public sealed class NulDeleteIntegrationTests
{
    private static string Ext(string path) => @"\\?\" + path;

    private static FileOperationResult SilentShell(IReadOnlyList<string> paths, bool permanent, List<RecycledItem> recycled)
        => FileOperationService.Delete(paths, SilentShellFlags.For(permanent), "削除", recycled);

    private sealed class Run
    {
        public List<string> Asked { get; } = [];

        public List<IReadOnlyList<string>> Conventional { get; } = [];

        /// <summary>1 回目の通常削除（実 Shell）へ渡された対象。</summary>
        public List<string> GivenToShell { get; } = [];

        /// <summary>名前が NUL の対象は、Shell へは渡されない（事前の列挙で集め、Win32 で完全削除する）。</summary>
        public void AssertNotGivenToShell(string target) => Assert.DoesNotContain(target, GivenToShell);

        public async Task<(FileOperationResult Result, int Deleted)> ExecuteAsync(List<string> targets, bool approve = true)
            => await TabViewModel.DeleteWithPermanentFallbackAsync(
                owner: null,
                targets,
                permanent: true,
                [],
                confirm: message =>
                {
                    Asked.Add(message);
                    return Task.FromResult(approve);
                },
                firstPass: (paths, permanent, recycled) =>
                {
                    GivenToShell.AddRange(paths);
                    return SilentShell(paths, permanent, recycled);
                },
                isProtected: _ => false,
                retryDelete: (paths, _, _) =>
                {
                    Conventional.Add(paths.ToList());
                    return new FileOperationResult(FileOperationOutcome.Success, 0);
                });
    }

    [Fact]
    public async Task 名前がNULのディレクトリは確認して完全削除する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nul-int-dir");
        var nulDir = Path.Combine(temp.Root, "NUL");
        Directory.CreateDirectory(Ext(nulDir));
        var run = new Run();

        var (result, deleted) = await run.ExecuteAsync([nulDir]);

        run.AssertNotGivenToShell(nulDir);
        Assert.Single(run.Asked);
        Assert.Contains(nulDir, run.Asked[0], StringComparison.Ordinal);
        Assert.Empty(run.Conventional);
        Assert.True(result.IsSuccess);
        Assert.Equal(1, deleted);
        Assert.False(ExtendedPathDeleter.Exists(nulDir));
    }

    [Fact]
    public async Task フォルダー内のNULファイルだけを完全削除しフォルダーは実Shellの通常削除で消える()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nul-int-file");
        var target = temp.CreateSubDirectory("target");
        var nul = Path.Combine(target, "NUL");
        File.WriteAllText(Ext(nul), "x");
        File.WriteAllText(Path.Combine(target, "ok.txt"), "x");
        var run = new Run();

        var (result, deleted) = await run.ExecuteAsync([target]);

        // 確認に出るのは NUL だけ。NUL を Win32 で消した後、フォルダー（ok.txt を含む）は Shell の通常削除へ渡る
        // （NUL が残っていないので昇格の確認も出ない）。
        Assert.Single(run.Asked);
        Assert.Contains(nul, run.Asked[0], StringComparison.Ordinal);
        Assert.DoesNotContain("ok.txt", run.Asked[0], StringComparison.Ordinal);
        Assert.Equal([target], run.GivenToShell);
        Assert.Empty(run.Conventional);
        Assert.True(result.IsSuccess);
        Assert.Equal(1, deleted);
        Assert.False(ExtendedPathDeleter.Exists(target));
    }

    [Fact]
    public async Task 名前がNULのファイルそのものも確認して完全削除する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nul-int-direct");
        var target = Path.Combine(temp.Root, "NUL");
        File.WriteAllText(Ext(target), "x");
        var run = new Run();

        var (result, deleted) = await run.ExecuteAsync([target]);

        run.AssertNotGivenToShell(target);
        Assert.Single(run.Asked);
        Assert.True(result.IsSuccess);
        Assert.Equal(1, deleted);
        Assert.False(ExtendedPathDeleter.Exists(target));
    }

    [Fact]
    public async Task 普通のファイルだけなら確認せずに消える()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nul-int-plain");
        var file = temp.CreateFile("plain.txt", 1);
        var run = new Run();

        var (result, deleted) = await run.ExecuteAsync([file]);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, deleted);
        Assert.Empty(run.Asked);
        Assert.Empty(run.Conventional);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task 普通のファイルとNULの二種類を同時に選ぶと確認にはNULの項目だけが並び残りは実Shellで消える()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nul-int-mixed");
        var plain = temp.CreateFile("plain.txt", 1);
        var folder = temp.CreateSubDirectory("folder");
        File.WriteAllText(Ext(Path.Combine(folder, "NUL")), "x");
        var nulDir = Path.Combine(temp.Root, "nul");
        Directory.CreateDirectory(Ext(nulDir));
        var plain2 = temp.CreateFile("plain2.txt", 1);
        var run = new Run();

        var (result, deleted) = await run.ExecuteAsync([plain, folder, nulDir, plain2]);

        Assert.Single(run.Asked);
        Assert.Contains(Path.Combine(folder, "NUL"), run.Asked[0], StringComparison.Ordinal);
        Assert.Contains(nulDir, run.Asked[0], StringComparison.Ordinal);
        Assert.DoesNotContain(plain, run.Asked[0], StringComparison.Ordinal);
        Assert.DoesNotContain(plain2, run.Asked[0], StringComparison.Ordinal);
        Assert.Empty(run.Conventional);
        // NUL だけを Win32 で消した後、NUL の対象自身（消えている）を除く全てを Shell の通常削除へ渡す。
        Assert.Equal([plain, folder, plain2], run.GivenToShell);
        Assert.True(result.IsSuccess);
        Assert.Equal(2, deleted);
        Assert.False(File.Exists(plain));
        Assert.False(File.Exists(plain2));
        Assert.False(ExtendedPathDeleter.Exists(folder));
        Assert.False(ExtendedPathDeleter.Exists(nulDir));
    }

    [Fact]
    public async Task 使用中の普通のファイルは従来の流れへ回しNULの項目だけを確認する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nul-int-locked");
        var nulDir = Path.Combine(temp.Root, "NUL");
        Directory.CreateDirectory(Ext(nulDir));
        var locked = temp.CreateFile("locked.txt", 1);
        var plain = temp.CreateFile("plain.txt", 1);
        var run = new Run();

        FileOperationResult result;
        int deleted;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            (result, deleted) = await run.ExecuteAsync([nulDir, locked, plain]);
        }

        Assert.Single(run.Asked);
        Assert.Contains(nulDir, run.Asked[0], StringComparison.Ordinal);
        Assert.DoesNotContain(locked, run.Asked[0], StringComparison.Ordinal);
        // 使用中のファイルは従来の流れへ回る（早期失敗で未処理の普通のファイルが一緒に残ることもある）。
        run.AssertNotGivenToShell(nulDir);
        Assert.Single(run.Conventional);
        Assert.Contains(locked, run.Conventional[0]);
        Assert.Equal(1, deleted);
        Assert.False(ExtendedPathDeleter.Exists(nulDir));
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task 確認で拒否すると何も消えず取消になる()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("nul-int-decline");
        var nulDir = Path.Combine(temp.Root, "NUL");
        Directory.CreateDirectory(Ext(nulDir));
        var run = new Run();

        var (result, deleted) = await run.ExecuteAsync([nulDir], approve: false);

        Assert.True(result.IsCancelled);
        Assert.Equal(0, deleted);
        Assert.Empty(run.GivenToShell);
        Assert.True(ExtendedPathDeleter.Exists(nulDir));
        ExtendedPathDeleter.DeleteAll([nulDir]);
    }
}
