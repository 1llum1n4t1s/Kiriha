using System.Security.AccessControl;
using System.Security.Principal;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;
using static Kiriha.Tests.TestWait;

namespace Kiriha.Tests;

/// <summary>
/// アクセス拒否のフォルダーを開くときの確認と権限付与の流れ。
/// 実際の UAC・icacls・システムフォルダーの ACL には触れず、一時フォルダーに拒否規則を付けて再現し、
/// 権限付与は差し替え（拒否規則を外すだけ）で模擬する。
/// </summary>
[Collection(AppStorageCollection.Name)]
public sealed class FolderAccessNavigationTests
{
    /// <summary>読み取り（一覧）拒否の規則。Directory.Exists は true のまま、列挙だけが拒否される。</summary>
    private static FileSystemAccessRule DenyListRule()
        => new(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory,
            InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);

    private static void Deny(string path)
    {
        var security = new DirectoryInfo(path).GetAccessControl();
        security.AddAccessRule(DenyListRule());
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static void Allow(string path)
    {
        var security = new DirectoryInfo(path).GetAccessControl();
        security.RemoveAccessRuleSpecific(DenyListRule());
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private sealed class Scenario : IDisposable
    {
        private readonly TempDirectory _temp = new("folder-access");

        public Scenario()
        {
            var home = _temp.CreateSubDirectory("home");
            File.WriteAllText(Path.Combine(home, "a.txt"), "a");
            Denied = _temp.CreateSubDirectory("denied");
            File.WriteAllText(Path.Combine(Denied, "secret.txt"), "s");
            Tab = new TabViewModel(home, new ShellOptions(), folderViewSettings: null, initialViewSettings: null);
            Assert.True(SpinWait.SpinUntil(() => Tab.Entries.Count == 1, TimeSpan.FromSeconds(5)),
                "初期フォルダーが読み込まれませんでした。");
            Deny(Denied);
        }

        public string Denied { get; }

        public TabViewModel Tab { get; }

        public List<string> Confirmed { get; } = [];

        public List<string> Granted { get; } = [];

        public void Setup(bool confirm, FolderAccessGrantResult result, bool removeDeny)
        {
            Tab.FolderAccessConfirm = path =>
            {
                Confirmed.Add(path);
                return Task.FromResult(confirm);
            };
            Tab.FolderAccessGranter = path =>
            {
                Granted.Add(path);
                if (removeDeny) Allow(path);
                return Task.FromResult(result);
            };
        }

        public string Combine(string name) => _temp.Combine(name);

        public void Dispose()
        {
            // 途中で失敗しても拒否規則とジャンクションが残らないよう、段階ごとに finally で後片付けする。
            try
            {
                Tab.Detach();
            }
            finally
            {
                try
                {
                    // 後片付けで削除できるよう拒否規則を外す。
                    Allow(Denied);
                }
                finally
                {
                    _temp.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task 再解析ポイントは対象外で確認を出さず失敗を表示すること()
    {
        using var s = new Scenario();
        var link = s.Combine("link");
        TestJunction.Create(link, s.Denied);
        try
        {
            var home = s.Tab.CurrentPath;
            s.Setup(confirm: true, FolderAccessGrantResult.Granted, removeDeny: true);

            await s.Tab.NavigateToAsync(link);

            Assert.Empty(s.Confirmed);
            Assert.Empty(s.Granted);
            Assert.Equal(home, s.Tab.CurrentPath);
            Assert.Contains(LocalizationService.Text("Text.Error.AccessDenied"), s.Tab.StatusText);
        }
        finally
        {
            // リンクだけを消す（再帰しない）。
            Directory.Delete(link);
        }
    }

    [Fact]
    public void ドライブ直下とUNCとドライブ形式でないパスは付与の対象外であること()
    {
        using var temp = new TempDirectory("folder-access-eligible");

        Assert.True(FolderAccessGrant.IsGrantableDirectory(temp.Root));
        Assert.False(FolderAccessGrant.IsGrantableDirectory(Path.GetPathRoot(temp.Root)!));
        Assert.False(FolderAccessGrant.IsGrantableDirectory(@"\\server\share\folder"));
        Assert.False(FolderAccessGrant.IsGrantableDirectory(temp.Combine("missing")));
    }

    [Fact]
    public async Task 権限の取得中は確認を伴わない読み直しを飛ばして付与後に移動すること()
    {
        using var s = new Scenario();
        var release = new TaskCompletionSource<FolderAccessGrantResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var granting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Setup(confirm: true, FolderAccessGrantResult.Granted, removeDeny: true);
        s.Tab.FolderAccessGranter = async path =>
        {
            s.Granted.Add(path);
            granting.SetResult();
            var result = await release.Task;
            Allow(path);
            return result;
        };

        var navigation = s.Tab.NavigateToAsync(s.Denied);
        await granting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // 付与の最中に、再読み込みとタブ選択時の確認が走っても、世代を進めない。
        s.Tab.ReloadForExternalChange();
        s.Tab.EnsureCurrentPathAvailable();
        release.SetResult(FolderAccessGrantResult.Granted);
        await navigation.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(s.Denied, s.Tab.CurrentPath);
        Assert.Single(s.Tab.Entries);
        Assert.Single(s.Confirmed);
    }

    /// <summary>確認の表示中に飛ばされた読み直しは、取得が失敗に終わったあとに 1 回だけやり直され、
    /// 失敗表示を消さない。読み直しが無ければ余分に流さない。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 取得が失敗した後は飛ばした読み直しを1回だけやり直し失敗表示を残すこと(bool reloadDuringPrompt)
    {
        using var s = new Scenario();
        var home = s.Tab.CurrentPath;
        s.Setup(confirm: false, FolderAccessGrantResult.Granted, removeDeny: false);
        var prompting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Tab.FolderAccessConfirm = path =>
        {
            s.Confirmed.Add(path);
            prompting.SetResult();
            return answer.Task;
        };

        var navigation = s.Tab.NavigateToAsync(s.Denied);
        await prompting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var loadStartedDuringPrompt = s.Tab.LastListLoadStartUtc;
        if (reloadDuringPrompt)
        {
            s.Tab.ReloadForExternalChange();
        }
        answer.SetResult(false);
        await navigation.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(home, s.Tab.CurrentPath);
        Assert.Contains(LocalizationService.Text("Text.Error.AccessDenied"), s.Tab.StatusText);
        Assert.Equal(reloadDuringPrompt, s.Tab.LastListLoadStartUtc > loadStartedDuringPrompt);

        // 印が残らないこと: 取得が終わったあとの読み直しは飛ばされない。
        var before = s.Tab.LastListLoadStartUtc;
        await Task.Delay(20);
        await s.Tab.NavigateToAsync(home, record: false);
        Assert.True(s.Tab.LastListLoadStartUtc > before);
    }

    /// <summary>確認を出したまま止まる移動を始める。</summary>
    private static async Task<(Task Navigation, TaskCompletionSource<bool> Answer)> StartPromptingAsync(Scenario s)
    {
        var prompting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Tab.FolderAccessConfirm = _ =>
        {
            prompting.SetResult();
            return answer.Task;
        };

        var navigation = s.Tab.NavigateToAsync(s.Denied);
        await prompting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return (navigation, answer);
    }

    [Fact]
    public async Task 確認中に見送った変更は別の移動が失敗しても一覧へ出ること()
    {
        using var s = new Scenario();
        await UiThread.Instance.Run(async () =>
        {
            var (navigation, answer) = await StartPromptingAsync(s);
            File.WriteAllText(Path.Combine(s.Tab.CurrentPath, "b.txt"), "b");
            s.Tab.ReloadForExternalChange();
            await s.Tab.NavigateToAsync(s.Combine("bad|name"));
            answer.SetResult(false);
            await navigation.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(2, s.Tab.Entries.Count);
        });
    }

    [Fact]
    public async Task 確認を残して移動した先の読み直しは見送られないこと()
    {
        using var s = new Scenario();
        var other = s.Combine("other");
        Directory.CreateDirectory(other);
        await UiThread.Instance.Run(async () =>
        {
            var (navigation, answer) = await StartPromptingAsync(s);
            await s.Tab.NavigateToAsync(other);
            File.WriteAllText(Path.Combine(other, "x.txt"), "x");
            await s.Tab.NavigateToAsync(other, record: false);
            var count = s.Tab.Entries.Count;
            answer.SetResult(false);
            await navigation.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, count);
        });
    }

    /// <summary>移動の途中で読み直しを見送ったら、消えたはずの行や名前入力の途中でない項目を操作の対象にしない。</summary>
    [Fact]
    public async Task 移動中に終わった新規作成は名前入力の取消で消えないこと()
    {
        using var s = new Scenario();
        var home = s.Tab.CurrentPath;
        await UiThread.Instance.Run(async () =>
        {
            var (navigation, answer) = await StartPromptingAsync(s);
            var requested = 0;
            s.Tab.RenameRequested += (_, _) => requested++;
            // 作成は 1 件ずつ進むので、2 件目ができた時点で 1 件目の処理は終わっている。
            s.Tab.CreateNewFolder();
            s.Tab.CreateNewFolder();
            await WaitUntilAsync(() => Directory.GetDirectories(home).Length == 2, "2 件の新規フォルダー");
            var first = Path.Combine(home, LocalizationService.Text("Text.New.FolderName"));
            await s.Tab.CancelPendingNewItemAsync(new FileSystemEntry
            {
                Name = Path.GetFileName(first), DisplayName = Path.GetFileName(first), FullPath = first, IsDirectory = true,
            });
            answer.SetResult(false);
            await navigation.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal((true, 0), (Directory.Exists(first), requested));
        });
    }

    [Fact]
    public async Task 削除の途中で始めた移動は完了時の選択で妨げられないこと()
    {
        using var s = new Scenario();
        var nul = @"\\?\" + Path.Combine(s.Tab.CurrentPath, "NUL");
        File.WriteAllText(nul, "x");
        await UiThread.Instance.Run(async () =>
        {
            await s.Tab.NavigateToAsync(s.Tab.CurrentPath, record: false);
            (Task Navigation, TaskCompletionSource<bool> Answer)? pending = null;
            async Task<bool> Confirm(string message)
            {
                pending = await StartPromptingAsync(s);
                return true;
            }

            var revealed = 0;
            void CountReveal(TabViewModel tab, TabViewModel.RevealRequest request)
            {
                if (ReferenceEquals(tab, s.Tab)) revealed++;
            }

            TabViewModel.RevealEntryRequested += CountReveal;
            DeleteWorkflow.PermanentDeleteRequested += Confirm;
            try
            {
                var target = s.Tab.Entries.Single(e => e.Name == "NUL");
                s.Tab.SetSelection([target]);
                s.Tab.SelectedEntry = target;
                await s.Tab.DeleteCommand.ExecuteAsync(null);
                var revealedDuringMove = revealed;
                pending!.Value.Answer.SetResult(false);
                await pending.Value.Navigation.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.Equal((false, 0, 1), (File.Exists(nul), revealedDuringMove, s.Tab.Entries.Count));
            }
            finally
            {
                DeleteWorkflow.PermanentDeleteRequested -= Confirm;
                TabViewModel.RevealEntryRequested -= CountReveal;
                if (File.Exists(nul)) File.Delete(nul);
            }
        });
    }

    /// <summary>取得中に別のパスへの <c>record: false</c> の移動（ドラッグ＆ドロップ後に移動先を開く等）が入ったら、
    /// 取得が失敗に終わったあとにそのパスへ移り、元のフォルダーの失敗表示は残さない。</summary>
    [Fact]
    public async Task 取得中に入った別パスへの移動は取得が失敗した後にそのパスへ移ること()
    {
        using var s = new Scenario();
        var other = s.Combine("other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "x.txt"), "x");
        File.WriteAllText(Path.Combine(other, "y.txt"), "y");
        s.Setup(confirm: false, FolderAccessGrantResult.Granted, removeDeny: false);
        var prompting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Tab.FolderAccessConfirm = path =>
        {
            prompting.SetResult();
            return answer.Task;
        };

        var navigation = s.Tab.NavigateToAsync(s.Denied);
        await prompting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // 取得中なので飛ばされて保持される。
        await s.Tab.NavigateToAsync(other, record: false);
        Assert.NotEqual(other, s.Tab.CurrentPath);
        answer.SetResult(false);
        await navigation.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(other, s.Tab.CurrentPath);
        Assert.Equal(2, s.Tab.Entries.Count);
        Assert.DoesNotContain(LocalizationService.Text("Text.Error.AccessDenied"), s.Tab.StatusText);
    }

    /// <summary>利用者が開いた新しいタブ（固定タブから委譲された移動を含む）の初回読み込みは確認を出す。
    /// 確認は取り消して返すため、付与（UAC）は走らない。</summary>
    private static async Task<int> CountPromptsForNewTabAsync(string path, bool openedByUser, TabNavigationRequest? request)
    {
        var prompts = 0;
        Task<bool> Handler(string p)
        {
            Interlocked.Increment(ref prompts);
            return Task.FromResult(false);
        }

        TabViewModel.FolderAccessRequested += Handler;
        TabViewModel? tab = null;
        try
        {
            tab = new TabViewModel(path, new ShellOptions(), folderViewSettings: null, initialViewSettings: null,
                navigationRequest: request, openedByUser: openedByUser);
            // 初回読み込みの Task が完了するまで待つ（失敗表示や確認の有無に関わらず確実な合図）。
            await tab.InitialNavigationTask.WaitAsync(TimeSpan.FromSeconds(10));
            return Volatile.Read(ref prompts);
        }
        finally
        {
            TabViewModel.FolderAccessRequested -= Handler;
            tab?.Detach();
        }
    }

    [Fact]
    public async Task 固定タブから委譲された新しいタブの初回読み込みは確認を出すこと()
    {
        using var s = new Scenario();
        var pinned = new TabViewModel(s.Combine("home"), new ShellOptions(), folderViewSettings: null,
            initialViewSettings: null, initiallyPinned: true);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => pinned.Entries.Count == 1, TimeSpan.FromSeconds(5)));
            TabNavigationRequest? request = null;
            pinned.PinnedNavigationRequested += r => request = r;

            await pinned.NavigateToAsync(s.Denied);

            Assert.NotNull(request);
            Assert.Equal(s.Denied, request.Path);
            // MainWindowViewModel.OpenPinnedNavigationInNewTab は openedByUser: true で新しいタブを作る。
            Assert.Equal(1, await CountPromptsForNewTabAsync(request.Path, openedByUser: true, request));
        }
        finally
        {
            pinned.Detach();
        }
    }

    [Fact]
    public async Task 利用者が開いていない新しいタブの初回読み込みは確認を出さないこと()
    {
        using var s = new Scenario();

        Assert.Equal(0, await CountPromptsForNewTabAsync(s.Denied, openedByUser: false, request: null));
    }

    [Fact]
    public async Task 続行で権限を付与できたら同じフォルダーへ移動し直すこと()
    {
        using var s = new Scenario();
        s.Setup(confirm: true, FolderAccessGrantResult.Granted, removeDeny: true);

        await s.Tab.NavigateToAsync(s.Denied);

        Assert.Equal([s.Denied], s.Confirmed);
        Assert.Equal([s.Denied], s.Granted);
        Assert.Equal(s.Denied, s.Tab.CurrentPath);
        Assert.Single(s.Tab.Entries);
    }

    [Fact]
    public async Task 確認を取り消したら付与せず失敗を表示すること()
    {
        using var s = new Scenario();
        var home = s.Tab.CurrentPath;
        s.Setup(confirm: false, FolderAccessGrantResult.Granted, removeDeny: true);

        await s.Tab.NavigateToAsync(s.Denied);

        Assert.Single(s.Confirmed);
        Assert.Empty(s.Granted);
        Assert.Equal(home, s.Tab.CurrentPath);
        Assert.Contains(LocalizationService.Text("Text.Error.AccessDenied"), s.Tab.StatusText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 昇格の取消や失敗では確認を繰り返さず失敗を表示すること(bool uacCancelled)
    {
        using var s = new Scenario();
        var home = s.Tab.CurrentPath;
        s.Setup(confirm: true,
            uacCancelled ? FolderAccessGrantResult.Cancelled : FolderAccessGrantResult.Failed,
            removeDeny: false);

        await s.Tab.NavigateToAsync(s.Denied);

        Assert.Single(s.Confirmed);
        Assert.Single(s.Granted);
        Assert.Equal(home, s.Tab.CurrentPath);
        Assert.Contains(LocalizationService.Text("Text.Error.AccessDenied"), s.Tab.StatusText);
    }

    [Fact]
    public async Task 付与後も拒否される場合は確認を繰り返さず失敗を表示すること()
    {
        using var s = new Scenario();
        var home = s.Tab.CurrentPath;
        s.Setup(confirm: true, FolderAccessGrantResult.Granted, removeDeny: false);

        await s.Tab.NavigateToAsync(s.Denied);

        Assert.Single(s.Confirmed);
        Assert.Single(s.Granted);
        Assert.Equal(home, s.Tab.CurrentPath);
        Assert.Contains(LocalizationService.Text("Text.Error.AccessDenied"), s.Tab.StatusText);
    }

    [Fact]
    public async Task 利用者が明示していない移動では確認を出さないこと()
    {
        using var s = new Scenario();
        s.Setup(confirm: true, FolderAccessGrantResult.Granted, removeDeny: true);

        // record: false は再読み込み・タブ切り替え時の確認・起動時の復元と同じ経路。
        await s.Tab.NavigateToAsync(s.Denied, record: false);

        Assert.Empty(s.Confirmed);
        Assert.Empty(s.Granted);
        Assert.Contains(LocalizationService.Text("Text.Error.AccessDenied"), s.Tab.StatusText);
    }
}
