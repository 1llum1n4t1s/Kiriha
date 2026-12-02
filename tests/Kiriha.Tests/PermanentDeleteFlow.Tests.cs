using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// 名前が NUL の項目の確認つき完全削除の全体の流れ（事前の列挙 → 確認 → NUL だけの完全削除 → 残りの Shell の通常削除）。
/// 流れは Shell を差し替え口で置き換え、Shell の UI を出さない。
/// 純関数（Classify / TargetsForShell / Combine / IsNulLeaf / FormatCandidateList）は cognitive が 5 以下で正規表現も無いため、
/// 単体のテストを書かず、この流れで確かめる。
/// 削除の流れへ渡すパスは、すべて隔離した一時フォルダーの中だけにする（保護の判定は差し替え口で確かめ、実在のルートは渡さない）。
/// </summary>
[Collection(AppStorageCollection.Name)]
public sealed class PermanentDeleteFlowTests
{
    private static FileOperationResult Failed(int code, params string[] itemFailures)
        => new(FileOperationOutcome.Failed, code, itemFailures.FirstOrDefault(), ItemFailurePaths: itemFailures);

    private static readonly FileOperationResult Success = new(FileOperationOutcome.Success, 0);

    private static readonly FileOperationResult Cancelled = new(FileOperationOutcome.Cancelled, 0);

    private static string Ext(string path) => @"\\?\" + path;

    private static bool NotProtected(string path) => false;

    private static bool ProtectedUnderGuarded(string path) => path.Contains("guarded", StringComparison.OrdinalIgnoreCase);

    /// <summary>本番の Shell のフラグは、確認（FOF_NOCONFIRMATION）と進捗の確認を省かない。
    /// 省くと、ごみ箱へ入らない項目が警告なしで完全に消える。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 本番のShellのフラグは削除の確認を省かない(bool permanent)
    {
        const uint noConfirmation = 0x0010;

        Assert.Equal(0u, FileOperationService.GetDeleteOperationFlags(permanent) & noConfirmation);
        Assert.Equal(0u, FileOperationService.GetInteractiveDeleteOperationFlags(permanent) & noConfirmation);
    }

    // ここから下は全体の流れ。Shell は差し替え口の関数で置き換える（本物の Shell は NulDeleteIntegrationTests が無音で使う）。

    private sealed class Probe
    {
        public List<string> Asked { get; } = [];

        public List<IReadOnlyList<string>> Conventional { get; } = [];

        /// <summary>1 回目の通常削除（Shell）へ渡された対象。</summary>
        public List<IReadOnlyList<string>> FirstPasses { get; } = [];

        /// <summary>1 回目の通常削除（Shell）へ渡された permanent の値。</summary>
        public List<bool> FirstPassPermanent { get; } = [];

        public Func<string, Task<bool>> Confirm(bool answer) => message =>
        {
            Asked.Add(message);
            return Task.FromResult(answer);
        };

        public Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult> Retry(FileOperationResult result)
            => (paths, _, _) =>
            {
                Conventional.Add(paths.ToList());
                return result;
            };

        /// <summary>渡された対象を記録して結果を返す 1 回目の通常削除。<paramref name="delete"/> が true なら対象（ファイル・フォルダー）を消す。
        /// <paramref name="atShell"/> は Shell が呼ばれた時点の状態を確かめる処理。</summary>
        public Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult> First(
            FileOperationResult result,
            bool delete = false,
            Action? atShell = null)
            => (paths, permanent, _) =>
            {
                FirstPasses.Add(paths.ToList());
                FirstPassPermanent.Add(permanent);
                atShell?.Invoke();
                if (delete)
                {
                    foreach (var path in paths)
                    {
                        if (Directory.Exists(path))
                        {
                            Directory.Delete(path, recursive: true);
                        }
                        else
                        {
                            File.Delete(path);
                        }
                    }
                }

                return result;
            };
    }

    private static Task<(FileOperationResult Result, int PermanentlyDeleted)> RunAsync(
        List<string> targets,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult> firstPass,
        Probe probe,
        bool approve = true,
        FileOperationResult? conventionalResult = null,
        bool noConfirm = false,
        bool permanent = true,
        Func<string, bool>? isProtected = null,
        Func<string, Task<bool>>? confirm = null)
        => TabViewModel.DeleteWithPermanentFallbackAsync(
            owner: null,
            targets,
            permanent,
            [],
            confirm: noConfirm ? null : confirm ?? probe.Confirm(approve),
            firstPass: firstPass,
            retryDelete: probe.Retry(conventionalResult ?? Success),
            isProtected: isProtected ?? NotProtected);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 取消なら確認せずShellにも渡さず何も消えない(bool permanent)
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-cancel");
        var file = temp.CreateFile("keep.txt", 1);
        var probe = new Probe();

        var (result, deleted) = await RunAsync([file], probe.First(Cancelled), probe, permanent: permanent);

        Assert.True(result.IsCancelled);
        Assert.Equal(0, deleted);
        Assert.Empty(probe.Asked);
        Assert.Empty(probe.Conventional);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task 全部消えていれば成功として返し何も確認しない()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-gone");
        var probe = new Probe();

        var (result, _) = await RunAsync([temp.Combine("gone.txt")], probe.First(Failed(5)), probe);

        Assert.True(result.IsSuccess);
        Assert.Empty(probe.Asked);
        Assert.Empty(probe.Conventional);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(32, false)]
    [InlineData(5, true)]
    [InlineData(206, true)]
    public async Task NULが無ければ確認せず従来の流れを通し完全削除を提案しない(int code, bool permanent)
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-other");
        var file = temp.CreateFile("busy.txt", 1);
        var probe = new Probe();
        var continued = new FileOperationResult(FileOperationOutcome.Failed, 5);

        var (result, deleted) = await RunAsync(
            [file],
            probe.First(Failed(code)),
            probe,
            conventionalResult: continued,
            permanent: permanent,
            confirm: _ => throw new Xunit.Sdk.XunitException("NUL が無いのに確認が呼ばれた"));

        Assert.Equal(continued, result);
        Assert.Equal(0, deleted);
        Assert.Equal([[file]], probe.FirstPasses);
        Assert.Equal([permanent], probe.FirstPassPermanent);
        Assert.Equal([[file]], probe.Conventional);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task 成功を返したのに残っていてもNULが無ければ従来の流れへ回す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-remain");
        var file = temp.CreateFile("stay.txt", 1);
        var probe = new Probe();
        var continued = new FileOperationResult(FileOperationOutcome.Failed, 5);

        var (result, deleted) = await RunAsync([file], probe.First(Success), probe, conventionalResult: continued);

        Assert.Equal(continued, result);
        Assert.Equal(0, deleted);
        Assert.Empty(probe.Asked);
        Assert.Equal([[file]], probe.Conventional);
    }

    [Fact]
    public async Task 葉がNULの対象はShellへ渡さず確認して承認されればそれだけを完全削除する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-single");
        var nul = Path.Combine(temp.Root, "nul");
        Directory.CreateDirectory(Ext(nul));
        var probe = new Probe();

        var (result, deleted) = await RunAsync([nul], probe.First(Failed(1)), probe);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, deleted);
        Assert.Empty(probe.FirstPasses);
        Assert.Single(probe.Asked);
        Assert.Contains(nul, probe.Asked[0], StringComparison.Ordinal);
        Assert.Empty(probe.Conventional);
        Assert.False(ExtendedPathDeleter.Exists(nul));
    }

    /// <summary>(1) と (3): フォルダー内に NUL とほかのファイルがある。承認すると NUL だけが Win32 で消え、
    /// フォルダーは完全削除に回らず、Shell の通常削除へ（ごみ箱なら permanent=false、Shift+Delete なら true のまま）渡る。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task フォルダー内のNULだけを完全削除しほかの中身はShellの通常削除へ渡す(bool permanent)
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-enum");
        var folder = temp.CreateSubDirectory("folder");
        var nul = Path.Combine(folder, "NUL");
        File.WriteAllText(Ext(nul), "x");
        var keep = Path.Combine(folder, "keep.txt");
        File.WriteAllText(keep, "x");
        var plain = temp.CreateFile("plain.txt", 1);
        var probe = new Probe();
        bool? nulGoneAtShell = null;
        bool? keepKeptAtShell = null;

        var (result, deleted) = await RunAsync(
            [plain, folder],
            probe.First(
                Success,
                delete: true,
                atShell: () =>
                {
                    nulGoneAtShell = !ExtendedPathDeleter.Exists(nul);
                    keepKeptAtShell = File.Exists(keep);
                }),
            probe,
            permanent: permanent);

        Assert.Single(probe.Asked);
        Assert.Contains(nul, probe.Asked[0], StringComparison.Ordinal);
        Assert.DoesNotContain("keep.txt", probe.Asked[0], StringComparison.Ordinal);
        Assert.DoesNotContain(plain, probe.Asked[0], StringComparison.Ordinal);
        // NUL だけが先に Win32 で消え、そのとき keep.txt はまだ残っている。残りは Shell（確認つきの通常削除）へ渡る。
        Assert.Equal([[plain, folder]], probe.FirstPasses);
        Assert.Equal([permanent], probe.FirstPassPermanent);
        Assert.True(nulGoneAtShell);
        Assert.True(keepKeptAtShell);
        Assert.Empty(probe.Conventional);
        Assert.True(result.IsSuccess);
        Assert.Equal(1, deleted);
        Assert.False(File.Exists(plain));
        Assert.False(Directory.Exists(folder));
    }

    /// <summary>(2) と (3): キャンセルすると何も消えず、Shell も呼ばれない。ごみ箱でも Shift+Delete でも同じ。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NULの確認で拒否されたら何も消さずShellにも渡さない取消を返す(bool permanent)
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-decline");
        var folder = temp.CreateSubDirectory("folder");
        var nul = Path.Combine(folder, "NUL");
        File.WriteAllText(Ext(nul), "x");
        var keep = Path.Combine(folder, "keep.txt");
        File.WriteAllText(keep, "x");
        var plain = temp.CreateFile("plain.txt", 1);
        var probe = new Probe();

        try
        {
            var (result, deleted) = await RunAsync(
                [plain, folder],
                probe.First(Success, delete: true),
                probe,
                approve: false,
                permanent: permanent);

            Assert.True(result.IsCancelled);
            Assert.Equal(0, deleted);
            Assert.Single(probe.Asked);
            Assert.Empty(probe.FirstPasses);
            Assert.Empty(probe.Conventional);
            Assert.True(ExtendedPathDeleter.Exists(nul));
            Assert.True(File.Exists(keep));
            Assert.True(File.Exists(plain));
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([nul]);
        }
    }

    [Fact]
    public async Task 確認先が無いときは何も消さずShellにも渡さず失敗として返す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-noconfirm");
        var nul = Path.Combine(temp.Root, "NUL");
        File.WriteAllText(Ext(nul), "x");
        var plain = temp.CreateFile("plain.txt", 1);
        var probe = new Probe();

        try
        {
            // テストでは PermanentDeleteRequested の購読者（MainWindow）がいないので、confirm を渡さなければ確認先が無い。
            var (result, deleted) = await RunAsync([nul, plain], probe.First(Success), probe, noConfirm: true);

            Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
            Assert.Equal(PermanentDeleteFlow.NulNotDeletedCode, result.NativeErrorCode);
            Assert.Equal(0, deleted);
            Assert.Empty(probe.FirstPasses);
            Assert.True(ExtendedPathDeleter.Exists(nul));
            Assert.True(File.Exists(plain));
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([nul]);
        }
    }

    /// <summary>どの経路でも、利用者が Kiriha の確認に答える前に、NUL も普通のファイルも Shell へ渡らず消えない。
    /// 承認後は、NUL が先に消えてから普通のファイルが Shell（確認つき）で処理される。</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task 混在でも確認に答える前にはNULも普通のファイルもShellへ渡らない(bool permanent, bool approve)
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-order");
        var nul = Path.Combine(temp.Root, "NUL");
        File.WriteAllText(Ext(nul), "x");
        var plain = temp.CreateFile("a.txt", 1);
        var probe = new Probe();
        bool? nulExistedAtConfirm = null;
        bool? plainKeptAtConfirm = null;
        var shellCallsAtConfirm = -1;

        try
        {
            var (result, deleted) = await RunAsync(
                [nul, plain],
                probe.First(Success, delete: true),
                probe,
                permanent: permanent,
                confirm: message =>
                {
                    probe.Asked.Add(message);
                    nulExistedAtConfirm = ExtendedPathDeleter.Exists(nul);
                    plainKeptAtConfirm = File.Exists(plain);
                    shellCallsAtConfirm = probe.FirstPasses.Count;
                    return Task.FromResult(approve);
                });

            Assert.True(nulExistedAtConfirm);
            Assert.True(plainKeptAtConfirm);
            Assert.Equal(0, shellCallsAtConfirm);
            Assert.Equal(approve ? 1 : 0, probe.FirstPasses.Count);
            Assert.Equal(approve, result.IsSuccess);
            Assert.Equal(approve, result.Outcome != FileOperationOutcome.Cancelled);
            Assert.Equal(approve ? 1 : 0, deleted);
            Assert.Equal(!approve, ExtendedPathDeleter.Exists(nul));
            Assert.Equal(!approve, File.Exists(plain));
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([nul]);
        }
    }

    [Fact]
    public async Task 混在でShellの確認が取消ならNULは先に消えるが全体は取消になる()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-order-cancel");
        var nul = Path.Combine(temp.Root, "NUL");
        File.WriteAllText(Ext(nul), "x");
        var plain = temp.CreateFile("a.txt", 1);
        var probe = new Probe();

        var (result, deleted) = await RunAsync([nul, plain], probe.First(Cancelled), probe);

        // NUL は利用者が承認した完全削除なので消える。普通のファイルは Shell の取消で残る。
        Assert.True(result.IsCancelled);
        Assert.Equal(1, deleted);
        Assert.Equal([[plain]], probe.FirstPasses);
        Assert.False(ExtendedPathDeleter.Exists(nul));
        Assert.True(File.Exists(plain));
    }

    /// <summary>NUL がディレクトリなら、中身も一緒に完全削除されることと中身の件数を確認文に出す。NUL がファイルなら出さない。</summary>
    [Fact]
    public async Task NULのディレクトリは中身も消えることと件数を確認文に出す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-contents");
        var nulDir = Path.Combine(temp.Root, "NUL");
        Directory.CreateDirectory(Ext(Path.Combine(nulDir, "sub")));
        File.WriteAllText(Ext(Path.Combine(nulDir, "a.txt")), "x");
        File.WriteAllText(Ext(Path.Combine(nulDir, "sub", "b.txt")), "x");
        var nulFile = Path.Combine(temp.CreateSubDirectory("file"), "NUL");
        File.WriteAllText(Ext(nulFile), "x");
        var probe = new Probe();

        try
        {
            var (_, deleted) = await RunAsync([nulDir], probe.First(Success), probe);
            var (_, fileDeleted) = await RunAsync([nulFile], probe.First(Success), probe);

            // a.txt・sub・sub\b.txt の 3 件。中身ごと消える。
            Assert.Equal(2, probe.Asked.Count);
            Assert.StartsWith(LocalizationService.Text("Text.Op.PermanentDeleteMessageFolders", 1, 1, 3), probe.Asked[0], StringComparison.Ordinal);
            Assert.Equal(LocalizationService.Text("Text.Op.PermanentDeleteMessage", 1) + "\n" + nulFile, probe.Asked[1]);
            Assert.Equal(1, deleted);
            Assert.Equal(1, fileDeleted);
            Assert.False(ExtendedPathDeleter.Exists(nulDir));
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([nulDir, nulFile]);
        }
    }

    /// <summary>承認して完全削除したあとに Shell の確認が取消になっても、完全削除した件数は返し、
    /// 保護されて消さなかった NUL の失敗は取消に埋もれさせず失敗として返す。</summary>
    [Fact]
    public async Task Shellの確認が取消でも完全削除の件数を返し保護されたNULの失敗も報告する()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-cancel-report");
        var nul = Path.Combine(temp.Root, "NUL");
        File.WriteAllText(Ext(nul), "x");
        var guardedNul = Path.Combine(temp.CreateSubDirectory("guarded"), "NUL");
        File.WriteAllText(Ext(guardedNul), "x");
        var plain = temp.CreateFile("a.txt", 1);
        var probe = new Probe();

        try
        {
            var (result, deleted) = await RunAsync(
                [nul, guardedNul, plain], probe.First(Cancelled), probe, isProtected: ProtectedUnderGuarded);

            Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
            Assert.Equal(guardedNul, result.FailedPath);
            Assert.Contains(guardedNul, result.FailureDetail, StringComparison.Ordinal);
            // Shell が実際に呼ばれ（取消を返し）、普通のファイルだけが渡っている
            Assert.Equal([[plain]], probe.FirstPasses);
            Assert.Equal(1, deleted);
            Assert.False(ExtendedPathDeleter.Exists(nul));
            Assert.True(ExtendedPathDeleter.Exists(guardedNul));
            Assert.True(File.Exists(plain));
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([nul, guardedNul], isProtected: _ => false);
        }
    }

    /// <summary>(6): 保護された場所の NUL は消えず、確認にも出ない。ほかの対象は Shell へ渡り、保護された NUL は失敗として報告する。</summary>
    [Fact]
    public async Task 保護された場所のNULは消さず確認にも出さずほかの対象だけをShellへ渡す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-protected");
        var nul = Path.Combine(temp.CreateSubDirectory("guarded"), "NUL");
        Directory.CreateDirectory(Ext(nul));
        var plain = temp.CreateFile("plain.txt", 1);
        var probe = new Probe();

        try
        {
            // 保護の判定は差し替え口で「一時フォルダーの guarded 配下」を保護扱いにして確かめる。
            // 確認が呼ばれたら（保護が退行したら）失敗にする。
            var (result, deleted) = await RunAsync(
                [nul, plain],
                probe.First(Success, delete: true),
                probe,
                isProtected: ProtectedUnderGuarded,
                confirm: _ => throw new Xunit.Sdk.XunitException("保護された場所で確認が呼ばれた"));

            Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
            Assert.Equal(nul, result.FailedPath);
            Assert.Contains(nul, result.FailureDetail, StringComparison.Ordinal);
            Assert.Equal(0, deleted);
            Assert.Equal([[plain]], probe.FirstPasses);
            Assert.True(ExtendedPathDeleter.Exists(nul));
            Assert.False(File.Exists(plain));
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([nul], isProtected: _ => false);
        }
    }

    [Fact]
    public async Task NULの完全削除が一部失敗したらその項目を含む対象はShellへ渡さず失敗として返す()
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("flow-partial");
        var target = temp.CreateSubDirectory("target");
        var nulDir = Path.Combine(target, "NUL");
        Directory.CreateDirectory(Ext(nulDir));
        var locked = Path.Combine(nulDir, "locked.txt");
        File.WriteAllText(Ext(locked), "x");
        var plain = temp.CreateFile("plain.txt", 1);
        var probe = new Probe();

        FileOperationResult result;
        try
        {
            using (new FileStream(Ext(locked), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                (result, _) = await RunAsync([target, plain], probe.First(Success, delete: true), probe);
            }

            Assert.Equal(FileOperationOutcome.Failed, result.Outcome);
            Assert.Contains("locked.txt", result.FailureDetail, StringComparison.Ordinal);
            Assert.Equal(32, result.NativeErrorCode);
            // 失敗した NUL を含む target は Shell へ渡さず、残りの plain だけが渡る。
            Assert.Equal([[plain]], probe.FirstPasses);
            Assert.True(ExtendedPathDeleter.Exists(nulDir));
        }
        finally
        {
            ExtendedPathDeleter.DeleteAll([target]);
        }
    }

    /// <summary>失敗ダイアログの対象名は、選んだ対象の先頭ではなく、失敗したパスから作る。</summary>
    [Fact]
    public async Task 失敗ダイアログの対象名は失敗したパスから作る()
    {
        string? shown = null;
        Task Handler(string message)
        {
            shown = message;
            return Task.CompletedTask;
        }

        TabViewModel.DeleteFailureReported += Handler;
        try
        {
            await TabViewModel.ReportDeleteFailureAsync(
                [@"C:\x\first.txt", @"C:\x\other.txt"],
                new FileOperationResult(FileOperationOutcome.Failed, 5, @"C:\x\other.txt"));
        }
        finally
        {
            TabViewModel.DeleteFailureReported -= Handler;
        }

        Assert.NotNull(shown);
        Assert.Contains("other.txt", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("first.txt", shown, StringComparison.Ordinal);
    }
}
