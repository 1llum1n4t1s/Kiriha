using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

/// <summary>タブの集合・固定タブの永続化・共有表示オプションを管理するメインウィンドウの ViewModel。</summary>
public partial class MainWindowViewModel : ObservableObject
{
    private const int CurrentDetailColumnDefaultsVersion = 1;
    private const double LegacySizeColumnDefaultWidth = 100;
    private const double SizeColumnDefaultWidth = 60;

    private readonly AppSettings _settings;
    private readonly FolderViewSettingsService _folderViewSettings;
    private DispatcherTimer? _settingsSaveTimer;

    /// <summary>設定の一括リセット中は個々の保存を止め、最後に 1 回だけ書く。</summary>
    private bool _isResettingSettings;

    /// <summary>コンパクトビューの全タブ伝播中に PropertyChanged の再入で多重処理しないためのフラグ。</summary>
    private bool _isPropagatingCompactView;

    /// <summary>共有アプリ設定（UpdateService が IgnoreUpdateTag を読み書きする）。</summary>
    public AppSettings Settings => _settings;

    public ObservableCollection<TabViewModel> Tabs { get; } = new();

    /// <summary>左ペイン項目（SidebarHeader / SidebarLink の混在リスト）。</summary>
    public ObservableCollection<object> SidebarItems { get; } = new();

    /// <summary>全タブ共通の表示オプション（隠しファイル / 拡張子 / チェックボックス）。</summary>
    public ShellOptions Options { get; }

    /// <summary>お気に入りの内容（settings.json に永続化。左ペインの「お気に入り」表示のツリーが束縛する）。</summary>
    public ObservableCollection<BookmarkNode> BookmarkItems { get; } = new();

    [ObservableProperty]
    private TabViewModel? _selectedTab;

    /// <summary>ウィンドウタイトル（現在のフォルダー名 - Kiriha、タスクバー表示用）。</summary>
    public string WindowTitle
        => SelectedTab is { } tab && tab.Title.Length > 0 ? $"{tab.Title} - Kiriha" : "Kiriha";

    /// <summary>選択タブが変わったときの処理をここへ集約する
    /// （<c>[ObservableProperty]</c> は 1 引数版と 2 引数版の両方を呼ぶため、分けると追いにくい）。
    ///
    /// 離れるタブのギャラリー動画は止め、戻ってきたタブは再開する
    /// （非表示のタブで音が鳴り続けるのを防ぐ）。</summary>
    partial void OnSelectedTabChanged(TabViewModel? oldValue, TabViewModel? newValue)
    {
        // 並べ替え中は ListBox の選択バインディングが一時的に選択を落とす（→直後に復元する）。
        // その往復に反応してツリー同期や動画の停止・再開を走らせると、同期の折り返しで
        // 選択中タブが別フォルダーへ飛ばされるなどの副作用が出るため、確定するまで何もしない。
        if (_isMovingTab)
        {
            return;
        }

        OnPropertyChanged(nameof(WindowTitle));
        newValue?.EnsureCurrentPathAvailable();
        if (SidebarTreeSyncActive)
        {
            _ = SyncSidebarTreeToCurrentPathAsync();
        }

        oldValue?.SuspendGalleryVideo();
        newValue?.ResumeGalleryVideo();

        // 全画面はギャラリー表示中だけの状態。別のタブへ移ったら通常のウィンドウへ戻す。
        if (newValue is not { IsGalleryView: true })
        {
            IsGalleryFullScreen = false;
        }

        NotifyGalleryEdgeToEdge();
    }

    /// <summary>ステータスバーの表示状態（表示メニューで切替）。</summary>
    [ObservableProperty]
    private bool _showStatusBar = true;

    [RelayCommand]
    private void ToggleStatusBar() => ShowStatusBar = !ShowStatusBar;

    /// <summary>プレビューペインの幅（Thumb ドラッグで変更）。</summary>
    [ObservableProperty]
    private double _previewWidth = AppSettings.DefaultPreviewWidth;

    /// <summary>ギャラリー表示の下部サムネイルストリップの高さ（Thumb ドラッグで変更、全タブ共通で永続化）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GalleryThumbSize))]
    private double _galleryStripHeight = AppSettings.DefaultGalleryStripHeight;

    /// <summary>ストリップ高さに追従するサムネイル一辺のサイズ（枠・余白・スクロールバー分を差し引く）。</summary>
    public double GalleryThumbSize => Math.Clamp(GalleryStripHeight - 36, 18, 424);

    /// <summary>ギャラリーの全画面表示。画像だけを画面いっぱいに出し、コントロールバーと
    /// 閉じるボタンはマウスを動かしている間だけオーバーレイで見せる（永続化しない一時的な状態）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGalleryChromeVisible))]
    private bool _isGalleryFullScreen;

    /// <summary>全画面表示でないこと。フィルムストリップやステータスバーなど、全画面で畳む
    /// 部品の <c>IsVisible</c> 用（<c>MultiBinding</c> では否定を挟めないため肯定形で持つ）。</summary>
    public bool IsGalleryChromeVisible => !IsGalleryFullScreen;

    /// <summary>ウィンドウが最大化されている。<c>MainWindow</c> が WindowState の変化ごとに書き込む。</summary>
    [ObservableProperty]
    private bool _isWindowMaximized;

    partial void OnIsWindowMaximizedChanged(bool value) => NotifyGalleryEdgeToEdge();

    partial void OnIsGalleryFullScreenChanged(bool value) => NotifyGalleryEdgeToEdge();

    /// <summary>
    /// ギャラリーを画面の端まで使う。
    ///
    /// 通常のコンテンツ島は Chrome ふうに 6px の余白と角丸・1px の輪郭を持つが、
    /// 画面いっぱいに映像を見たいときはそれがディスプレイの端に走る「枠」に見える
    /// （OS のウィンドウ枠ではなくアプリが描いているもの）。全画面表示のあいだと、
    /// 最大化してギャラリーを見ているあいだだけ余白・角丸・輪郭を落とす。
    /// </summary>
    public bool IsGalleryEdgeToEdge
        => IsGalleryFullScreen || (IsWindowMaximized && SelectedTab is { IsGalleryView: true });

    /// <summary>コンテンツ島の外周余白。</summary>
    public Thickness ContentIslandMargin => IsGalleryEdgeToEdge ? default : new Thickness(0, 6, 6, 6);

    /// <summary>コンテンツ島の角丸。</summary>
    public CornerRadius ContentIslandCornerRadius => IsGalleryEdgeToEdge ? default : new CornerRadius(10);

    /// <summary>コンテンツ島の輪郭線を出すか。</summary>
    public bool IsContentIslandOutlineVisible => !IsGalleryEdgeToEdge;

    /// <summary>ギャラリーのメイン画像領域の余白。</summary>
    public Thickness GalleryImageMargin => IsGalleryEdgeToEdge ? default : new Thickness(18, 18, 18, 6);

    private void NotifyGalleryEdgeToEdge()
    {
        OnPropertyChanged(nameof(IsGalleryEdgeToEdge));
        OnPropertyChanged(nameof(ContentIslandMargin));
        OnPropertyChanged(nameof(ContentIslandCornerRadius));
        OnPropertyChanged(nameof(IsContentIslandOutlineVisible));
        OnPropertyChanged(nameof(GalleryImageMargin));
    }

    /// <summary>閉じたタブのパス履歴（Ctrl+Shift+T で開き直す）。</summary>
    private readonly Stack<string> _closedTabPaths = new();

    /// <summary>左ペインの表示状態。</summary>
    [ObservableProperty]
    private bool _showSidebar = true;

    /// <summary>左ペインの幅（Thumb ドラッグで変更、永続化）。</summary>
    [ObservableProperty]
    private double _sidebarWidth = AppSettings.DefaultSidebarWidth;

    /// <summary>垂直タブバーの幅（Thumb ドラッグで変更、永続化）。</summary>
    [ObservableProperty]
    private double _verticalTabWidth = AppSettings.DefaultVerticalTabWidth;

    /// <summary>プレビューペインの表示状態（Alt+P）。</summary>
    [ObservableProperty]
    private bool _showPreviewPane;

    partial void OnShowSidebarChanged(bool value)
    {
        _settings.ShowSidebar = value;
        SaveSettings();
    }

    partial void OnShowStatusBarChanged(bool value)
    {
        _settings.ShowStatusBar = value;
        SaveSettings();
    }

    /// <summary>左ペインの表示内容（クイックアクセス / ツリー / お気に入りの 3 択、永続化）。
    /// bool を並べると「ツリーかつお気に入り」という不正状態を作れてしまうため単一の列挙で持つ。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSidebarQuickAccess))]
    [NotifyPropertyChangedFor(nameof(IsSidebarTree))]
    [NotifyPropertyChangedFor(nameof(IsSidebarBookmarks))]
    private Models.SidebarMode _sidebarMode;

    /// <summary>チップ（ToggleButton）用の 1 モード 1 プロパティ。true を書いたときだけモードを移す
    /// （選択中のチップをもう一度押しても外れない = ラジオボタン相当の振る舞い）。</summary>
    public bool IsSidebarQuickAccess
    {
        get => SidebarMode == Models.SidebarMode.QuickAccess;
        set { if (value) { SidebarMode = Models.SidebarMode.QuickAccess; } else { OnPropertyChanged(); } }
    }

    public bool IsSidebarTree
    {
        get => SidebarMode == Models.SidebarMode.Tree;
        set { if (value) { SidebarMode = Models.SidebarMode.Tree; } else { OnPropertyChanged(); } }
    }

    public bool IsSidebarBookmarks
    {
        get => SidebarMode == Models.SidebarMode.Bookmarks;
        set { if (value) { SidebarMode = Models.SidebarMode.Bookmarks; } else { OnPropertyChanged(); } }
    }

    /// <summary>ツリー表示のルート（デスクトップ 1 ノード。子は展開時に遅延列挙）。</summary>
    public ObservableCollection<Models.FolderTreeNode> SidebarTreeRoots { get; } = [];

    /// <summary>ツリーに表示する行（展開状態どおりに <see cref="SidebarTreeRoots"/> を深さ優先で並べたもの）。</summary>
    public FolderTreeRows SidebarTreeRows { get; } = [];

    private Models.FolderTreeNode? _sidebarTreeSelectedItem;

    /// <summary>ツリービューの選択ノード（画面側の SelectedItem と双方向。プログラム側からの現在地同期にも使う）。
    /// 画面側は選択中の行が一覧から消えると null を書き戻すため、null の代入は無視して選択を保つ。
    /// 行が戻ったら画面側が <see cref="RestoreSidebarTreeSelection"/> で選び直す。</summary>
    public Models.FolderTreeNode? SidebarTreeSelectedItem
    {
        get => _sidebarTreeSelectedItem;
        set
        {
            if (value is not null && SetProperty(ref _sidebarTreeSelectedItem, value) && !IsSyncingSidebarTree)
            {
                _treeUserSelectionVersion++;
            }
        }
    }

    /// <summary>保持している選択の行が一覧にあれば、同期中（<see cref="IsSyncingSidebarTree"/>）として
    /// <paramref name="select"/> を呼ぶ。画面側が行の追加後や一覧の生成時に、選択を表示へ戻すために使う。</summary>
    internal void RestoreSidebarTreeSelection(Action<Models.FolderTreeNode> select)
    {
        if (SidebarTreeSelectedItem is not { } node || !SidebarTreeRows.Contains(node))
        {
            return;
        }

        _sidebarTreeSyncDepth++;
        try
        {
            select(node);
        }
        finally
        {
            _sidebarTreeSyncDepth--;
        }
    }

    /// <summary>再列挙で外れたノードは選び直せないので、選択に残さない。</summary>
    private void ClearDiscardedTreeSelection()
    {
        if (_sidebarTreeSelectedItem is { IsDiscarded: true })
        {
            SetProperty(ref _sidebarTreeSelectedItem, null, nameof(SidebarTreeSelectedItem));
        }
    }

    partial void OnSidebarModeChanged(Models.SidebarMode value)
    {
        _settings.SidebarMode = value.ToString();
        SaveSettings();
        if (value == Models.SidebarMode.Tree)
        {
            EnsureSidebarTree();
            if (SidebarTreeSyncActive)
            {
                _ = SyncSidebarTreeToCurrentPathAsync();
            }
        }
    }

    /// <summary>ツリーを現在のフォルダーへ自動追従させる（VS のソリューションエクスプローラーの
    /// 「アクティブ ドキュメントとの同期」と同じトグル）。オンにした瞬間にも 1 回同期する。</summary>
    [ObservableProperty]
    private bool _sidebarTreeSyncActive = true;

    partial void OnSidebarTreeSyncActiveChanged(bool value)
    {
        _settings.SidebarTreeSyncActive = value;
        SaveSettings();
        if (value)
        {
            _ = SyncSidebarTreeToCurrentPathAsync();
        }
    }

    /// <summary>同期処理の世代。ナビゲーション連打時に古い同期結果で選択を上書きしない。</summary>
    private int _treeSyncGeneration;

    /// <summary>「現在地同期」でアプリ側からツリー選択を動かしている間の入れ子数。
    /// TreeView.SelectionChanged はユーザーのクリックだけでなく、この同期やノード展開に伴う
    /// 再通知でも発火する。ユーザー操作と取り違えると選択中タブが別フォルダーへ移動し、
    /// 固定タブでは「移動先を新しいタブで開く」規則が働いてタブが増えてしまう。
    /// TreeView は SelectedItem の代入中に同期的に SelectionChanged を通知するため、
    /// アプリ側の選択の折り返しはこの区間内かどうかだけで判定できる。</summary>
    private int _sidebarTreeSyncDepth;

    /// <summary>同期中（アプリ側がツリー選択を動かしている最中）かどうか。</summary>
    internal bool IsSyncingSidebarTree => _sidebarTreeSyncDepth > 0 || SidebarTreeRows.IsChanging;

    /// <summary>利用者がツリーの選択を変えた回数。列挙を待つ間の選択を、完了時に上書きしないために見る。</summary>
    private int _treeUserSelectionVersion;

    /// <summary>選択中タブの現在フォルダーまでツリーを展開して選択状態にする。
    /// 呼び出し元は「アクティブ ドキュメントとの同期」（<see cref="SidebarTreeSyncActive"/>）が
    /// オンのときのナビゲーション・タブ切り替え、トグルをオンへ切り替えた瞬間、
    /// ツリー表示をオンにした瞬間の初期位置決め。</summary>
    public async Task SyncSidebarTreeToCurrentPathAsync()
    {
        try
        {
            await SyncSidebarTreeToCurrentPathCoreAsync();
        }
        catch (Exception ex)
        {
            // 呼び出し元は fire-and-forget のため、ここで握りつぶさず必ずログへ残す
            Logger.LogException("サイドバーツリーの現在地同期に失敗しました", ex);
        }
    }

    private async Task SyncSidebarTreeToCurrentPathCoreAsync()
    {
        if (!IsSidebarTree || SidebarTreeRoots.Count == 0
            || SelectedTab is not { IsSettingsTab: false } tab)
        {
            return;
        }

        var path = tab.CurrentPath;
        var generation = Interlocked.Increment(ref _treeSyncGeneration);
        var userSelection = _treeUserSelectionVersion;
        var node = SidebarTreeRoots[0];

        // PC（ドライブ一覧）はルートそのもの
        if (path == FileSystemService.ComputerPath)
        {
            SelectTreeNode(node);
            return;
        }

        node.IsExpanded = true;
        await node.EnsureChildrenAsync();
        if (generation != _treeSyncGeneration || userSelection != _treeUserSelectionVersion)
        {
            return;
        }

        // ルートの PC からドライブ → 実フォルダーへと、物理パスをそのまま 1 段ずつ降りる
        while (!WindowsPathIdentity.Instance.Equals(node.Path, path))
        {
            var next = node.Children.FirstOrDefault(c => IsSelfOrAncestorOf(c.Path, path));
            if (next is null)
            {
                Logger.Log(
                    $"ツリー同期: {node.Name} (子 {node.Children.Count} 件) から {path} へ降下できませんでした",
                    LogLevel.Warning);
                return;
            }

            node = next;
            node.IsExpanded = true;
            await node.EnsureChildrenAsync();
            if (generation != _treeSyncGeneration || userSelection != _treeUserSelectionVersion)
            {
                return;
            }
        }

        SelectTreeNode(node);
    }

    private void SelectTreeNode(Models.FolderTreeNode? node)
    {
        if (node is null)
        {
            return;
        }

        node.IsExpanded = true;
        if (ReferenceEquals(SidebarTreeSelectedItem, node))
        {
            return;
        }

        AssignTreeSelection(node);
    }

    /// <summary>アプリ側の選択の代入。折り返しの SelectionChanged を移動として扱わせない。</summary>
    private void AssignTreeSelection(Models.FolderTreeNode node)
    {
        _sidebarTreeSyncDepth++;
        try
        {
            SidebarTreeSelectedItem = node;
        }
        finally
        {
            _sidebarTreeSyncDepth--;
        }
    }

    /// <summary>再列挙で同じパスのノードが作り直されていれば、選択を付け替える。</summary>
    private void ReselectTreeNodeByPath(Models.FolderTreeNode root)
    {
        if (SidebarTreeSelectedItem?.Path is { Length: > 0 } path
            && FindLoadedNodeByPath(root, path) is { } node)
        {
            AssignTreeSelection(node);
        }

        ClearDiscardedTreeSelection();
    }

    /// <summary>candidate が target 自身またはその祖先ディレクトリかどうか。</summary>
    private static bool IsSelfOrAncestorOf(string candidate, string target)
        => WindowsPathIdentity.IsSelfOrDescendant(candidate, target);

    private void EnsureSidebarTree()
    {
        if (SidebarTreeRoots.Count > 0)
        {
            return;
        }

        // ツリーの階層は物理パスと一致させる（PC > C: > Users > … ）。仮想フォルダーは挟まない。
        var root = new Models.FolderTreeNode
        {
            Name = LocalizationService.Text("Text.Tree.Computer"),
            Path = FileSystemService.ComputerPath,
            Icon = "💻",
            Kind = Models.FolderTreeNode.NodeKind.Computer,
        };
        SidebarTreeRoots.Add(root);
        SidebarTreeRows.SetRoot(root);
        // 既定でドライブ一覧まで開く（子はここで遅延ロードされる）
        root.IsExpanded = true;
    }

    // ===== ツリーのヘッダー操作（VSCode のエクスプローラーと同じ 4 ボタン） =====

    /// <summary>表示中のインライン新規作成入力行（無ければ null）。</summary>
    private Models.NewTreeItemNode? _treeInputNode;

    /// <summary>入力行を挿入した親ノード（作成先フォルダー）。</summary>
    private Models.FolderTreeNode? _treeInputParent;

    /// <summary>入力の開始と取り消しの世代。</summary>
    private int _treeInputGeneration;

    /// <summary>入力中の存在確認の世代。最後の打鍵の結果だけを反映する。</summary>
    private int _treeValidationGeneration;

    /// <summary>打鍵が続く間は存在確認を始めないための待ち時間。</summary>
    private static readonly TimeSpan TreeValidationDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>確定中の入力行。Enter の確定中に LostFocus の確定が重ならないようにする。
    /// 取り消して始めた別の入力の確定は止めないよう、行で区別する。</summary>
    private Models.NewTreeItemNode? _committingTreeItem;

    /// <summary>
    /// 「新しいファイル / 新しいフォルダー」の入力行をツリーへ挿入する。
    /// VSCode と同じく、選択中のフォルダーの直下へ作成する。ルートの PC はドライブ一覧であって
    /// 実在するフォルダーではないため、そこが選択されているときは何もしない。
    /// </summary>
    /// <param name="node">
    /// 作成先フォルダー。右クリックメニューから呼ぶときは、選択とは別の対象になり得るため明示する。
    /// null なら従来どおり選択中のノードへ作成する。
    /// </param>
    public async Task BeginNewTreeItemAsync(bool isFile, Models.FolderTreeNode? node = null)
    {
        if (!IsSidebarTree || SidebarTreeRoots.Count == 0)
        {
            return;
        }

        CancelNewTreeItem();
        if ((node ?? SidebarTreeSelectedItem) is not Models.FolderTreeNode { Path.Length: > 0, IsDiscarded: false } target
            || target is Models.NewTreeItemNode)
        {
            return;
        }

        var generation = _treeInputGeneration;
        try
        {
            target.IsExpanded = true;
            await target.EnsureChildrenAsync();
        }
        catch (Exception ex)
        {
            Logger.LogException($"新規作成先の子フォルダーを列挙できませんでした: {target.Path}", ex);
        }

        // 列挙を待つ間に始め直しや取り消しがあれば、この入力は出さない
        if (generation != _treeInputGeneration || target.IsDiscarded)
        {
            return;
        }

        var input = new Models.NewTreeItemNode
        {
            Name = "",
            Path = "",
            Icon = isFile ? "📄" : "📁",
            IsFile = isFile,
        };
        input.PropertyChanged += TreeInputNode_PropertyChanged;
        _treeInputNode = input;
        _treeInputParent = target;
        target.Children.Insert(0, input);
    }

    /// <summary>入力中の逐次検証（VSCode と同じく、無効な名前や重複はその場でエラー表示する）。</summary>
    private void TreeInputNode_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Models.NewTreeItemNode.EditText)
            && sender is Models.NewTreeItemNode node
            && ReferenceEquals(node, _treeInputNode)
            && _treeInputParent is { } parent)
        {
            var generation = ++_treeValidationGeneration;
            node.ValidationError = ValidateNewTreeItemFormat(node.EditText);
            if (node.ValidationError is null)
            {
                _ = ValidateNewTreeItemExistenceAsync(node, parent.Path, node.EditText, generation);
            }
        }
    }

    private async Task ValidateNewTreeItemExistenceAsync(
        Models.NewTreeItemNode node, string parentPath, string input, int generation)
    {
        await Task.Delay(TreeValidationDelay);
        if (generation != _treeValidationGeneration)
        {
            return;
        }

        var name = input.Trim();
        var exists = await Task.Run(() =>
        {
            try
            {
                return !IsShareDenied(parentPath) && NewTreeItemExists(parentPath, name);
            }
            catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
            {
                // 入力中の確認なので表示はせず、拒否を控えて以後の自動の確認を止める
                NetworkAuthenticationError.RecordDenial(parentPath, ex);
                return false;
            }
        });
        if (exists && generation == _treeValidationGeneration && ReferenceEquals(node, _treeInputNode))
        {
            node.ValidationError = LocalizationService.Text("Text.Tree.NewItemExists", name);
        }
    }

    /// <summary>入力行を確定せずに取り除く（Esc・別操作の開始時）。</summary>
    public void CancelNewTreeItem()
    {
        _treeInputGeneration++;
        if (_treeInputNode is { } node)
        {
            RemoveTreeInput(node);
        }
    }

    private void RemoveTreeInput(Models.NewTreeItemNode node)
    {
        if (!ReferenceEquals(node, _treeInputNode))
        {
            return;
        }

        node.PropertyChanged -= TreeInputNode_PropertyChanged;
        var parent = _treeInputParent;
        _treeInputNode = null;
        _treeInputParent = null;
        // 行を取り除くとその場で LostFocus の確定が呼ばれるため、先に入力状態を無効にする
        parent?.Children.Remove(node);
    }

    /// <summary>
    /// 入力行を確定して実際に作成する。VSCode と同じく「a/b/c」のような入力は中間フォルダーごと作る。
    /// 戻り値 false は入力継続（検証エラーや作成失敗をその場に表示したまま）。
    /// </summary>
    public async Task<bool> CommitNewTreeItemAsync()
    {
        if (_treeInputNode is not { } node || _treeInputParent is not { } parent
            || ReferenceEquals(node, _committingTreeItem))
        {
            return true;
        }

        var name = node.EditText.Trim();
        if (name.Length == 0)
        {
            node.ValidationError = LocalizationService.Text("Text.Tree.NewItemEmpty");
            return false;
        }

        if (ValidateNewTreeItemFormat(name) is { } error)
        {
            node.ValidationError = error;
            return false;
        }

        _committingTreeItem = node;
        _treeValidationGeneration++;
        try
        {
            var (denial, exists) = await Task.Run(() =>
            {
                try
                {
                    // 確定は利用者の操作なので、直前の拒否があっても一度は試す
                    NetworkAuthenticationError.ThrowIfDenied(parent.Path, automatic: false);
                    return ((string?)null, NewTreeItemExists(parent.Path, name));
                }
                catch (Exception ex) when (ex is IOException || NetworkAuthenticationError.GetCode(ex) is not null)
                {
                    NetworkAuthenticationError.RecordDenial(parent.Path, ex);
                    return (ex.Message, false);
                }
            });
            // 待つ間に取り消されたか、別の入力が始まっていれば何も作らない
            if (!ReferenceEquals(node, _treeInputNode))
            {
                return true;
            }

            if (denial is not null)
            {
                node.ValidationError = LocalizationService.Text("Text.Tree.CreateFailed", denial);
                return false;
            }

            if (exists)
            {
                node.ValidationError = LocalizationService.Text("Text.Tree.NewItemExists", name);
                return false;
            }

            var segments = name.Split(TreeInputSeparators, StringSplitOptions.RemoveEmptyEntries);
            var isFile = node.IsFile;
            var userSelection = _treeUserSelectionVersion;
            string? firstCreatedDirectory = null;
            try
            {
                var undoRoot = await Task.Run(() =>
                {
                    var dirPath = isFile
                        ? Path.Combine([parent.Path, .. segments[..^1]])
                        : Path.Combine([parent.Path, .. segments]);
                    var current = parent.Path;
                    var directorySegments = isFile ? segments[..^1] : segments;
                    foreach (var segment in directorySegments)
                    {
                        current = Path.Combine(current, segment);
                        if (FileSystemService.TryCreateDirectory(current))
                        {
                            // 入力が a/b/c なら、最初に新規作成した a だけをごみ箱へ送れば
                            // その下の b/c も一緒に戻せる。中間項目を個別に履歴へ積んで、
                            // Undo 時に親子を二重削除しないようにする。
                            firstCreatedDirectory ??= current;
                        }
                    }

                    if (isFile)
                    {
                        // CreateNew: 検証後に外から同名ファイルが作られていても上書きしない
                        var filePath = Path.Combine(dirPath, segments[^1]);
                        using var stream = new FileStream(filePath, FileMode.CreateNew);
                        return firstCreatedDirectory ?? filePath;
                    }

                    return firstCreatedDirectory;
                });
                if (undoRoot is not null)
                {
                    FileUndoService.RecordCreated([undoRoot]);
                    Logger.Log($"ツリーから新規作成しました: {undoRoot}");
                }
            }
            catch (Exception ex)
            {
                Logger.LogException($"ツリーからの新規作成に失敗しました: {parent.Path} / {name}", ex);
                node.ValidationError = LocalizationService.Text("Text.Tree.CreateFailed", ex.Message);
                // 途中まで作れたフォルダーは、元に戻せるようにしてツリーへ出す
                if (firstCreatedDirectory is not null)
                {
                    FileUndoService.RecordCreated([firstCreatedDirectory]);
                    await ReloadTreeNodeAsync(parent);
                    ReselectTreeNodeByPath(SidebarTreeRoots[0]);
                }

                return false;
            }

            // 成功: 入力行を外し、親を再列挙して作成したフォルダーを選択状態で見せる
            // （ファイル自体はツリーに出ないため、フォルダー階層ぶんだけ辿る）
            RemoveTreeInput(node);
            var current = await ReloadTreeNodeAsync(parent);
            var walked = parent.Path;
            Models.FolderTreeNode? reveal = null;
            var folderDepth = isFile ? segments.Length - 1 : segments.Length;
            for (var i = 0; i < folderDepth; i++)
            {
                walked = Path.Combine(walked, segments[i]);
                await current.EnsureChildrenAsync();
                var child = current.Children.FirstOrDefault(
                    c => WindowsPathIdentity.Instance.Equals(c.Path, walked));
                if (child is null)
                {
                    break;
                }

                reveal = child;
                current = child;
            }

            if (userSelection == _treeUserSelectionVersion)
            {
                SelectTreeNode(reveal);
                ClearDiscardedTreeSelection();
            }
            else
            {
                ReselectTreeNodeByPath(SidebarTreeRoots[0]);
            }

            return true;
        }
        finally
        {
            if (ReferenceEquals(node, _committingTreeItem)) _committingTreeItem = null;
        }
    }

    private static readonly char[] TreeInputSeparators = ['/', '\\'];

    /// <summary>Windows で予約されているデバイス名（拡張子を付けても不可）。</summary>
    private static readonly string[] ReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>作成先に同じ名前の項目があるか。認証の拒否は「無い」に変えず例外のまま返す。</summary>
    internal static bool NewTreeItemExists(string parentPath, string name)
    {
        var fullPath = Path.Combine([parentPath, .. name.Split(TreeInputSeparators, StringSplitOptions.RemoveEmptyEntries)]);
        return NetworkAuthenticationError.ItemExists(fullPath);
    }

    /// <summary>名前の形式だけの検査（VSCode と同じ観点の空 / 無効文字 / 予約名。ディスクを読まない）。問題なければ null。</summary>
    internal static string? ValidateNewTreeItemFormat(string input)
    {
        var name = input.Trim();
        if (name.Length == 0)
        {
            return LocalizationService.Text("Text.Tree.NewItemEmpty");
        }

        var segments = name.Split(TreeInputSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return LocalizationService.Text("Text.Tree.NewItemInvalid", name);
        }

        foreach (var segment in segments)
        {
            if (segment is "." or ".."
                || segment.EndsWith('.') || segment.EndsWith(' ')
                || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || ReservedDeviceNames.Contains(
                    segment.Split('.')[0].TrimEnd(), StringComparer.OrdinalIgnoreCase))
            {
                return LocalizationService.Text("Text.Tree.NewItemInvalid", segment);
            }
        }

        return null;
    }

    /// <summary>
    /// ツリーを再列挙する（「最新の情報に更新」）。展開状態と選択パスは可能な範囲で引き継ぐ。
    /// ツリーはファイルシステムの監視を持たないため、これが唯一の内容更新経路。
    /// </summary>
    public Task RefreshSidebarTreeAsync()
    {
        if (SidebarTreeRoots.Count == 0)
        {
            return Task.CompletedTask;
        }

        CancelNewTreeItem();
        // 更新中の要求は 1 本にまとめ、今の回が終わってから 1 回だけやり直す
        _treeRefreshRequested = true;
        if (_treeRefreshTask is not { IsCompleted: false })
        {
            _treeRefreshTask = RunTreeRefreshAsync();
        }

        return _treeRefreshTask;
    }

    /// <summary>
    /// 1 つのノードを、開いている階層を保って列挙し直す。全体の更新と重ならないよう 1 本ずつ行い、
    /// 今のツリーにある同じ場所のノードを返す。
    /// </summary>
    private async Task<Models.FolderTreeNode> ReloadTreeNodeAsync(Models.FolderTreeNode node)
    {
        while (_treeRefreshTask is { IsCompleted: false } running) await running;
        node = Live(node);
        await (_treeRefreshTask = ReloadAsync(node));
        return Live(node);

        Models.FolderTreeNode Live(Models.FolderTreeNode target)
            => target.IsDiscarded ? FindLoadedNodeByPath(SidebarTreeRoots[0], target.Path) ?? target : target;

        async Task ReloadAsync(Models.FolderTreeNode target)
        {
            try
            {
                await ReloadNodeRecursivelyAsync(target, target);
            }
            catch (Exception ex)
            {
                Logger.LogException($"ツリーの再列挙に失敗しました: {target.Path}", ex);
            }

            // 待つ間に届いた全体の更新
            await RunTreeRefreshAsync();
        }
    }

    private Task? _treeRefreshTask;
    private bool _treeRefreshRequested;

    private async Task RunTreeRefreshAsync()
    {
        while (_treeRefreshRequested)
        {
            _treeRefreshRequested = false;
            try
            {
                // Windows のフォルダー画像の変化も拾う
                RefreshTreeIcons();
                var root = SidebarTreeRoots[0];
                await ReloadNodeRecursivelyAsync(root, root);
                // 待つ間に利用者が選び直していれば、そのパスを引き継ぐ
                ReselectTreeNodeByPath(root);
            }
            catch (Exception ex)
            {
                Logger.LogException("ツリーの再列挙に失敗しました", ex);
            }
        }
    }

    /// <summary>fresh の子を列挙し直し、previous（再列挙前の同じパスのノード）の展開状態を
    /// 同じパスの新しい子へ引き継ぐ。列挙済みだった子は同様に再帰で列挙し直す。
    /// 兄弟は、認証を拒否する共有へ同時に試さないよう 1 つずつ処理する。</summary>
    internal static async Task ReloadNodeRecursivelyAsync(
        Models.FolderTreeNode fresh, Models.FolderTreeNode previous)
    {
        if (!previous.HasLoadedChildren)
        {
            return;
        }

        var old = new Dictionary<string, Models.FolderTreeNode>(WindowsPathIdentity.Instance);
        foreach (var child in previous.Children)
        {
            if (ReloadKeyOf(child) is { } key)
            {
                old[key] = child;
            }
        }

        // 新しい子が列挙済みなら、更新中に利用者が開いたもの。結果は新しいので列挙し直さない
        await (ReferenceEquals(fresh, previous) || !fresh.HasLoadedChildren
            ? fresh.ReloadChildrenAsync()
            : fresh.EnsureChildrenAsync());

        // 待つ間に Children が変わっても列挙が壊れないように控える
        foreach (var child in fresh.Children.ToArray())
        {
            if (ReloadKeyOf(child) is not { } key || !old.TryGetValue(key, out var prev))
            {
                continue;
            }

            // 利用者が先に開いた（その後畳んだ）ノードは、展開状態を変えない
            var openedByUser = child.HasLoadedChildren;
            // 列挙を始めてから展開する（展開は始まった列挙を使うので、二重に列挙しない）
            var reload = ReloadNodeRecursivelyAsync(child, prev);
            if (prev.IsExpanded && !openedByUser)
            {
                child.IsExpanded = true;
            }

            await reload;
        }
    }

    /// <summary>再列挙の前後でノードを対応付けるキー。マイ コンピュータは Path が空
    /// （<see cref="FileSystemService.ComputerPath"/>）なので Kind で照合する。
    /// プレースホルダーや入力行（どちらも Path が空の Folder）は対応付けない。</summary>
    private static string? ReloadKeyOf(Models.FolderTreeNode node)
        => node.Path.Length > 0
            ? node.Path
            : node.Kind == Models.FolderTreeNode.NodeKind.Computer ? "\0computer" : null;

    /// <summary>読み込み済みのノードから path に一致するものを探す（見つからなければ null）。</summary>
    internal static Models.FolderTreeNode? FindLoadedNodeByPath(Models.FolderTreeNode node, string path)
    {
        if (node.Path.Length > 0 && WindowsPathIdentity.Instance.Equals(node.Path, path))
        {
            return node;
        }

        foreach (var child in node.Children)
        {
            if (FindLoadedNodeByPath(child, path) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>ツリーの全ノードを畳む。ルートのデスクトップは VSCode のワークスペースルートに
    /// 相当するため展開したまま残す（VSCode の「フォルダーを折りたたむ」と同じ見え方）。</summary>
    public void CollapseSidebarTree()
    {
        CancelNewTreeItem();
        _sidebarTreeSyncDepth++;
        try
        {
            foreach (var root in SidebarTreeRoots)
            {
                foreach (var child in root.Children)
                {
                    CollapseRecursively(child);
                }
            }
        }
        finally
        {
            _sidebarTreeSyncDepth--;
        }
    }

    /// <summary>親から先に畳む（行の一覧は部分木を 1 回で外せて、隠れた子孫の変更を処理しない）。</summary>
    private static void CollapseRecursively(Models.FolderTreeNode node)
    {
        node.IsExpanded = false;
        foreach (var child in node.Children)
        {
            CollapseRecursively(child);
        }
    }

    partial void OnPreviewWidthChanged(double value)
    {
        _settings.PreviewWidth = value; // 保存自体は終了時の SaveWindowBounds でまとめて行う
    }

    partial void OnGalleryStripHeightChanged(double value)
    {
        _settings.GalleryStripHeight = value; // 保存自体は終了時の SaveWindowBounds でまとめて行う
    }

    partial void OnSidebarWidthChanged(double value)
    {
        _settings.SidebarWidth = value; // 保存自体は終了時の SaveWindowBounds でまとめて行う
    }

    /// <summary>垂直タブバーの幅の下限。ファイル一覧を広く使いたいときのために、
    /// タブ名がほとんど読めなくなるところまで縮められるようにしてある
    /// （アイコンと閉じるボタンが並ぶ幅が実質の下限）。</summary>
    public const double MinVerticalTabWidth = 96;

    public const double MaxVerticalTabWidth = 420;

    partial void OnVerticalTabWidthChanged(double value)
    {
        _settings.VerticalTabWidth = value; // 保存自体は終了時の SaveWindowBounds でまとめて行う
    }

    /// <summary>タブ 1 行の高さの下限。行の中身（18px の閉じるボタン、14px のピン、12.5px の文字）が
    /// 潰れずに収まるところまで詰められるようにしてある。</summary>
    public const double MinVerticalTabHeight = 26;

    /// <summary>タブ 1 行の高さの上限。これ以上は 1 画面に並ぶタブが減るだけで実用にならない。</summary>
    public const double MaxVerticalTabHeight = 60;

    /// <summary>設定タブ: タブ 1 行の高さ（厚み）。幅と違ってドラッグでは変えられないので、
    /// 幅（終了時にまとめて保存）とは別に、変更のたびその場で保存する。</summary>
    public double VerticalTabHeight
    {
        get => _settings.VerticalTabHeight;
        set
        {
            var clamped = Math.Round(Math.Clamp(
                double.IsFinite(value) ? value : AppSettings.DefaultVerticalTabHeight, MinVerticalTabHeight, MaxVerticalTabHeight));
            if (Math.Abs(_settings.VerticalTabHeight - clamped) < 0.01)
            {
                return;
            }

            _settings.VerticalTabHeight = clamped;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    partial void OnShowPreviewPaneChanged(bool value)
    {
        _settings.ShowPreviewPane = value;
        SaveSettings();
        foreach (var tab in Tabs)
        {
            tab.SetPreviewEnabled(value);
        }
    }

    [RelayCommand]
    private void ToggleSidebar() => ShowSidebar = !ShowSidebar;

    [RelayCommand]
    private void TogglePreviewPane() => ShowPreviewPane = !ShowPreviewPane;

    /// <summary>テーマ設定（System / Light / Dark）。設定タブの ComboBox から変更。</summary>
    public string OptTheme
    {
        get => _settings.ThemePreference;
        set
        {
            _settings.ThemePreference = value;
            SaveSettings();
            ApplyTheme(value);
            OnPropertyChanged();
        }
    }

    private void ApplyTheme(string preference)
    {
        if (Avalonia.Application.Current is { } app)
        {
            app.RequestedThemeVariant = preference switch
            {
                "Light" => Avalonia.Styling.ThemeVariant.Light,
                "Dark" => Avalonia.Styling.ThemeVariant.Dark,
                "OneDark" => Services.ThemeService.OneDark,
                "Dim" => Services.ThemeService.Dim,
                _ => Avalonia.Styling.ThemeVariant.Default,
            };

            // テーマ（明暗）が変わると背景の基準色も変わるため、アクリル半透明色を現在の設定で再計算する
            Services.ThemeService.SetAcrylicEnabled(app, _settings.UseAcrylicBackground);
        }
    }

    /// <summary>設定タブ: ウィンドウのアクリル（半透明ぼかし）効果（Lhamiel / RealTimeTranslator 同等）。</summary>
    public bool OptUseAcrylicBackground
    {
        get => _settings.UseAcrylicBackground;
        set
        {
            _settings.UseAcrylicBackground = value;
            SaveSettings();
            if (Avalonia.Application.Current is { } app)
            {
                Services.ThemeService.SetAcrylicEnabled(app, value);
            }

            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 設定タブ: ターミナルを管理者として開く。Kiriha 自身は昇格せず、起動するターミナルだけを
    /// ShellExecuteEx の "runas" で昇格させる（詳細は <see cref="Services.TerminalLauncher.RunAsAdmin"/>）。
    /// </summary>
    public bool OptRunTerminalAsAdmin
    {
        get => _settings.RunTerminalAsAdmin;
        set
        {
            _settings.RunTerminalAsAdmin = value;
            SaveSettings();
            Services.TerminalLauncher.RunAsAdmin = value;
            // コマンドバーのボタンと「…」メニューの表示名が「管理者として〜」に変わるので取り直させる。
            foreach (var tab in Tabs)
            {
                tab.NotifyTerminalOptionChanged();
            }

            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: ギャラリー表示の鮮鋭化（RCAS）。切り替えたら、見ている画像にも即座に反映する。</summary>
    public bool OptSharpenGallery
    {
        get => _settings.SharpenGallery;
        set
        {
            _settings.SharpenGallery = value;
            SaveSettings();
            Services.ContrastAdaptiveSharpenService.Enabled = value;
            // 動画は次のフレームから変わるが、静止画は表示済みのビットマップが残るので読み直す。
            foreach (var tab in Tabs)
            {
                tab.ReloadGalleryPreview();
            }

            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: 鮮鋭化の強さ（Low / Normal / High）。切り替えたら今の画像へも即座に反映する。</summary>
    public string OptSharpenStrength
    {
        get => _settings.SharpenStrength;
        set
        {
            _settings.SharpenStrength = value;
            SaveSettings();
            Services.ContrastAdaptiveSharpenService.Strength = ParseSharpenStrength(value);
            foreach (var tab in Tabs)
            {
                tab.ReloadGalleryPreview();
            }

            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: ギャラリーの超解像モデル。</summary>
    public string OptGalleryMlModel
    {
        get => Services.GalleryMlService.NormalizeModel(_settings.GalleryMlModel);
        set
        {
            var normalized = Services.GalleryMlService.NormalizeModel(value);
            if (OptGalleryMlModel == normalized) return;
            _settings.GalleryMlModel = normalized;
            SaveSettings();
            Services.GalleryMlService.Model = _settings.GalleryMlModel;
            OnPropertyChanged();
            OnGalleryMlModelChanged();
        }
    }

    /// <summary>設定タブ: 動画の早送り・巻き戻し 1 回あたりの秒数（コントロールバーのボタンと ← / →）。</summary>
    public double OptVideoSeekSeconds
    {
        get => _settings.VideoSeekSeconds;
        set
        {
            var clamped = Math.Clamp(double.IsFinite(value) ? value : 1.0, 0.1, 60.0);
            _settings.VideoSeekSeconds = clamped;
            SaveSettings();
            VideoPlayerViewModel.SeekStepSeconds = clamped;
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: Kiriha 内で画像をダブルクリックしたら別ウィンドウのビューアーで開く。</summary>
    public bool OptOpenImagesInGallery
    {
        get => _settings.OpenImagesInGallery;
        set
        {
            _settings.OpenImagesInGallery = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: Kiriha 内で動画をダブルクリックしたら別ウィンドウのビューアーで開く。</summary>
    public bool OptOpenVideosInGallery
    {
        get => _settings.OpenVideosInGallery;
        set
        {
            _settings.OpenVideosInGallery = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定文字列から強さへ。未知の値（手書きされた settings.json）は標準に倒す。</summary>
    private static Services.SharpenStrength ParseSharpenStrength(string value)
        => Enum.TryParse<Services.SharpenStrength>(value, ignoreCase: true, out var parsed)
            ? parsed
            : Services.SharpenStrength.Normal;

    /// <summary>設定タブ: タブのダブルクリック動作（None / Pin / Close）。</summary>
    public string OptTabDoubleClickAction
    {
        get => _settings.TabDoubleClickAction;
        set
        {
            _settings.TabDoubleClickAction = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: タブのホイールクリック動作（None / Pin / Close）。</summary>
    public string OptTabMiddleClickAction
    {
        get => _settings.TabMiddleClickAction;
        set
        {
            _settings.TabMiddleClickAction = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: 通常タブを同じパスの固定タブへ統合する。</summary>
    public bool OptAvoidDuplicateTabs
    {
        get => _settings.AvoidDuplicateTabs;
        set
        {
            _settings.AvoidDuplicateTabs = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: フォルダー背景のダブルクリック動作（None / Up / Refresh）。</summary>
    public string OptBackgroundDoubleClickAction
    {
        get => _settings.BackgroundDoubleClickAction;
        set
        {
            _settings.BackgroundDoubleClickAction = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: フォルダー背景のホイールクリック動作（None / Up / Refresh）。</summary>
    public string OptBackgroundMiddleClickAction
    {
        get => _settings.BackgroundMiddleClickAction;
        set
        {
            _settings.BackgroundMiddleClickAction = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: フォルダーツリーからのドラッグを禁止。</summary>
    public bool OptSidebarTreeDragDisabled
    {
        get => _settings.SidebarTreeDragDisabled;
        set
        {
            _settings.SidebarTreeDragDisabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: フォルダーツリーへのドロップを禁止。</summary>
    public bool OptSidebarTreeDropDisabled
    {
        get => _settings.SidebarTreeDropDisabled;
        set
        {
            _settings.SidebarTreeDropDisabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    private string? _startupPathInput;

    /// <summary>設定タブ: 起動フォルダー。</summary>
    public string OptStartupPath
    {
        // 整えた値を入力中の欄へ返すとカーソルがずれるので、入力したままを返す。欄は確定時に View がそろえる。
        get => _startupPathInput is { } input && input.Trim() == _settings.StartupPath ? input : _settings.StartupPath;
        set
        {
            _startupPathInput = value ?? "";
            _settings.StartupPath = _startupPathInput.Trim();
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: 前回のタブを復元。</summary>
    public bool OptRestoreAllTabs
    {
        get => _settings.RestoreAllTabs;
        set
        {
            _settings.RestoreAllTabs = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: ウィンドウのサイズと位置を保存して次回復元する。</summary>
    public bool OptRememberWindowBounds
    {
        get => _settings.RememberWindowBounds;
        set
        {
            _settings.RememberWindowBounds = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: 最小化時にタスクバーではなくタスクトレイに格納する（Discord 相当）。</summary>
    public bool OptMinimizeToTray
    {
        get => _settings.MinimizeToTray;
        set
        {
            _settings.MinimizeToTray = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: 起動時にウィンドウを表示せずタスクトレイに格納した状態で開始する（Discord 相当）。</summary>
    public bool OptStartMinimizedToTray
    {
        get => _settings.StartMinimizedToTray;
        set
        {
            _settings.StartMinimizedToTray = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: Windows のスタートアップに登録する（真実の源は HKCU Run キー）。</summary>
    public bool OptRunAtStartup
    {
        get => WindowsIntegrationService.IsStartupEnabled();
        set
        {
            WindowsIntegrationService.SetStartupEnabled(value);
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: エクスプローラーの右クリックメニューに「Kiriha で開く」を追加する（真実の源は HKCU レジストリ）。</summary>
    public bool OptExplorerContextMenu
    {
        get => WindowsIntegrationService.IsExplorerMenuEnabled();
        set
        {
            WindowsIntegrationService.SetExplorerMenuEnabled(value);
            OnPropertyChanged();
        }
    }

    /// <summary>設定タブ: フォルダーとドライブを開く既定アプリを Kiriha にする。</summary>
    public bool OptDefaultFolderApp
    {
        get => WindowsIntegrationService.IsDefaultFolderAppEnabled();
        set
        {
            _ = WindowsIntegrationService.SetDefaultFolderAppEnabled(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(OptDefaultFolderAppStatus));
        }
    }

    public string OptDefaultFolderAppStatus => OptDefaultFolderApp
        ? LocalizationService.Text("Text.Settings.DefaultFolderApp.On")
        : LocalizationService.Text("Text.Settings.DefaultFolderApp.Off");

    /// <summary>設定タブ: 設定を既定値に戻す（固定タブとお気に入りは保持）。
    /// 表示言語も保持する。戻すと画面の言語が切り替わり、利用者が読めなくなることがあるため。</summary>
    [RelayCommand]
    private void ResetSettings()
    {
        _isResettingSettings = true;
        try
        {
            ApplyDefaultSettings();
        }
        finally
        {
            _isResettingSettings = false;
            SaveSettings();
        }
    }

    private void ApplyDefaultSettings()
    {
        var defaults = new AppSettings();

        // 超解像は先に無効化する。有効なままモデルを戻すと、ダウンロードが始まる。
        OptGalleryMlEnabled = false;
        OptGalleryMlModel = defaults.GalleryMlModel;
        OptGalleryMlStrengthPercent = defaults.GalleryMlStrengthPercent;
        OptGalleryMlMemoryMode = defaults.GalleryMlMemoryMode;
        OptVideoEnhanceKind = defaults.VideoEnhanceKind;
        // 登録・許可した PC は残す（消すと、両方の PC で番号の確認からやり直しになる）。
        SelectMlComputer(defaults.GalleryMlRemoteId);
        OptGalleryMlFallbackToLocal = defaults.GalleryMlFallbackToLocal;
        OptGalleryMlLend = defaults.GalleryMlLend;

        // 鮮鋭化は切り替えるたびに全タブのプレビューを読み直すので、違うときだけ戻す。
        if (OptSharpenGallery != defaults.SharpenGallery) OptSharpenGallery = defaults.SharpenGallery;
        if (OptSharpenStrength != defaults.SharpenStrength) OptSharpenStrength = defaults.SharpenStrength;

        OptContextMenuStyle = nameof(Models.ContextMenuStyle.Modern);
        OptRunTerminalAsAdmin = defaults.RunTerminalAsAdmin;
        OptVideoSeekSeconds = defaults.VideoSeekSeconds;
        OptOpenImagesInGallery = defaults.OpenImagesInGallery;
        OptOpenVideosInGallery = defaults.OpenVideosInGallery;
        SidebarTreeSyncActive = defaults.SidebarTreeSyncActive;

        OptShowHidden = false;
        OptShowExtensions = false;
        OptShowCheckBoxes = false;
        OptIconSet = nameof(FileIconSet.Original);
        OptCheckUpdatesOnStartup = true;
        OptRestoreAllTabs = false;
        OptStartupPath = "";
        OptTheme = "System";
        OptUseAcrylicBackground = true;
        OptRememberWindowBounds = true;
        OptRunAtStartup = false;
        OptExplorerContextMenu = false;
        OptDefaultFolderApp = false;
        OptMinimizeToTray = false;
        OptStartMinimizedToTray = false;
        ShowSidebar = true;
        SidebarMode = Models.SidebarMode.QuickAccess;
        OptSidebarTreeDragDisabled = false;
        OptSidebarTreeDropDisabled = false;
        OptAvoidDuplicateTabs = true;
        OptTabDoubleClickAction = "None";
        OptTabMiddleClickAction = "Close";
        OptBackgroundDoubleClickAction = "None";
        OptBackgroundMiddleClickAction = "None";
        SidebarWidth = AppSettings.DefaultSidebarWidth;
        VerticalTabWidth = AppSettings.DefaultVerticalTabWidth;
        VerticalTabHeight = AppSettings.DefaultVerticalTabHeight;
        ShowPreviewPane = false;
        PreviewWidth = AppSettings.DefaultPreviewWidth;
        GalleryStripHeight = AppSettings.DefaultGalleryStripHeight;
        ShowStatusBar = true;

        // コンパクトビューは開いているタブへも反映する（タブ側の変更通知が _settings.CompactView も既定へ戻す）
        foreach (var tab in Tabs.Where(t => !t.IsSettingsTab))
        {
            tab.IsCompactView = false;
        }

        _settings.CompactView = false;

        // 詳細表示の列幅・列の表示/非表示・既定の表示モード/アイコンサイズ/並べ替えも既定へ戻す
        // （AppSettings の初期値と一致させる。新規タブに反映される）。
        _settings.ColNameWidth = AppSettings.DefaultColNameWidth;
        _settings.ColModifiedWidth = AppSettings.DefaultColModifiedWidth;
        _settings.ColCreatedWidth = AppSettings.DefaultColCreatedWidth;
        _settings.ColTypeWidth = AppSettings.DefaultColTypeWidth;
        _settings.ColSizeWidth = AppSettings.DefaultColSizeWidth;
        _settings.ColLocationWidth = AppSettings.DefaultColLocationWidth;
        _settings.ShowColModified = true;
        _settings.ShowColCreated = false;
        _settings.ShowColType = true;
        _settings.ShowColSize = true;
        _settings.DefaultViewMode = "Details";
        _settings.DefaultIconSize = 28;
        _settings.DefaultSortKey = SortKeys.Name;
        _settings.DefaultSortAscending = true;
        // setter を通さず書いたので、設定画面のドロップダウンへは通知する。
        OnPropertyChanged(nameof(OptDefaultViewMode));
        OnPropertyChanged(nameof(OptDefaultSortKey));
        OnPropertyChanged(nameof(OptDefaultSortOrder));
        ResetNewFileItems();
        _folderViewSettings.Clear();
        _folderViewSettings.Flush();
    }

    /// <summary>設定タブ: ログフォルダーを開く。</summary>
    [RelayCommand]
    private void OpenLogFolder()
    {
        var dir = AppStoragePaths.LogsDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            TrustedProcessLauncher.Start("explorer.exe", [dir], Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }
        catch (Exception ex)
        {
            // 開けなくても致命的ではないが、ボタンが無反応になる理由は記録に残す。
            Logger.LogException("ログフォルダーを開けませんでした", ex);
        }
    }

    /// <summary>設定タブ: クイックアクセスを再読み込み。</summary>
    [RelayCommand]
    private void ReloadSidebar() => RefreshSidebar();

    // ===== オプションパネル用のバインディングプロパティ =====

    public bool OptShowHidden
    {
        get => Options.ShowHidden;
        set { Options.ShowHidden = value; OnPropertyChanged(); }
    }

    public bool OptShowExtensions
    {
        get => Options.ShowExtensions;
        set { Options.ShowExtensions = value; OnPropertyChanged(); }
    }

    public bool OptShowCheckBoxes
    {
        get => Options.ShowCheckBoxes;
        set { Options.ShowCheckBoxes = value; OnPropertyChanged(); }
    }

    /// <summary>設定タブのアイコンセット選択（表示ラベルは XAML 側の ComboBoxItem、
    /// ここで扱うのは enum 名の文字列。テーマ設定と同じ Tag 方式）。</summary>
    public string? OptIconSet
    {
        get => Options.IconSet.ToString();
        set
        {
            if (!Enum.TryParse<FileIconSet>(value, out var selected) || !Enum.IsDefined(selected)) return;
            if (Options.IconSet == selected) return;
            Options.IconSet = selected;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 右クリックメニューの実装方式。表示ラベルは XAML 側の ComboBoxItem が持ち、
    /// ここで扱うのは enum 名の文字列（アイコンセット・テーマ設定と同じ Tag 方式）。
    /// </summary>
    public string? OptContextMenuStyle
    {
        get => ContextMenuStyle.ToString();
        set
        {
            if (value is null || !Enum.TryParse<ContextMenuStyle>(value, out var style) || !Enum.IsDefined(style)) return;
            if (ContextMenuStyle == style) return;
            ContextMenuStyle = style;
            _settings.ContextMenuStyle = style.ToString();
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>右クリックメニューの実装方式（View が右クリック時に読む）。</summary>
    public ContextMenuStyle ContextMenuStyle { get; private set; } = Models.ContextMenuStyle.Modern;

    // ===== フォルダーの既定表示（表示設定を保存していないフォルダーで使う） =====
    //
    // フォルダーごとの記憶（folder-views.json）が無いフォルダーは、ここで決めた表示方法と
    // 並べ替えで開く。以前は「最後に使った表示方法」を自動で既定にしていたが、設定画面から
    // 明示的に決められるようにしたので、操作に追従して勝手に書き換わらないようにしてある。
    // 値は ViewMode / SortKeys の名前そのままで、表示ラベルは XAML 側の ComboBoxItem が持つ。

    public string? OptDefaultViewMode
    {
        get => _settings.DefaultViewMode;
        set
        {
            if (value is null || !Enum.TryParse<ViewMode>(value, out var mode) || !Enum.IsDefined(mode)) return;
            if (_settings.DefaultViewMode == value) return;
            _settings.DefaultViewMode = value;
            // アイコン系の既定は「最後に使った大きさ」を引き継ぐと意図と食い違うので、
            // 表示方法を選び直したらプリセットの大きさへ揃える（表示メニューと同じ値）。
            _settings.DefaultIconSize = mode switch
            {
                ViewMode.ExtraLargeIcons => 96,
                ViewMode.LargeIcons => 56,
                ViewMode.MediumIcons => 32,
                _ => _settings.DefaultIconSize,
            };
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string? OptDefaultSortKey
    {
        get => _settings.DefaultSortKey;
        set
        {
            if (value is not (SortKeys.Name or SortKeys.Modified or SortKeys.Created or SortKeys.Type or SortKeys.Size)) return;
            if (_settings.DefaultSortKey == value) return;
            _settings.DefaultSortKey = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>昇順 / 降順。ドロップダウンで扱うため bool ではなく文字列で持つ。</summary>
    public string? OptDefaultSortOrder
    {
        get => _settings.DefaultSortAscending ? "Ascending" : "Descending";
        set
        {
            if (value is not ("Ascending" or "Descending")) return;
            var ascending = value == "Ascending";
            if (_settings.DefaultSortAscending == ascending) return;
            _settings.DefaultSortAscending = ascending;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>フォルダー別表示設定のリセット結果（設定画面に出す一言）。</summary>
    [ObservableProperty]
    private string _folderViewResetMessage = "";

    /// <summary>フォルダーごとに覚えた表示方法・並べ替え・列幅をすべて捨てる。
    /// 開いているタブにも既定を当て直して、その場で結果が見えるようにする。</summary>
    [RelayCommand]
    private void ResetFolderViewSettings()
    {
        _folderViewSettings.Clear();

        // 既定を当て直す。ApplyFolderViewSettings は適用中フラグで保存を止めるので、
        // ここで消したばかりの記憶が書き戻されることはない。
        foreach (var tab in Tabs.Where(tab => !tab.IsSettingsTab))
        {
            var defaults = CreateDefaultFolderViewSettings(tab.CurrentPath);
            if (tab.CurrentPath == FileSystemService.ComputerPath)
            {
                // 「PC」はドライブの容量バーを読める並べて表示に固定する。
                defaults.ViewMode = nameof(ViewMode.Tiles);
            }

            tab.ApplyFolderViewSettings(defaults);
            // 並べ替えキーを替えただけでは一覧の順序は変わらないので、並べ直す。
            tab.ResortEntries();
        }

        FolderViewResetMessage = LocalizationService.Text("Text.Settings.DefaultView.ResetDone");
    }

    /// <summary>設定タブ: 表示言語のドロップダウン項目（対応言語の一覧そのもの）。</summary>
    public IReadOnlyList<Models.Locale> LocaleOptions { get; } = Models.Locale.Supported;

    /// <summary>設定タブ: UI 表示言語。settings.json が空文字（初回インストール直後）のときは
    /// OS の UI 言語から自動判定した言語が選択済みとして見える。</summary>
    public Models.Locale? OptLocale
    {
        get => Models.Locale.Supported.FirstOrDefault(l => l.Key == LocalizationService.CurrentLocale);
        set
        {
            if (value is null || value.Key == LocalizationService.CurrentLocale) return;
            _settings.Locale = value.Key;
            SaveSettings();
            LocalizationService.SetLocale(value.Key);
            OnPropertyChanged();
        }
    }

    public bool OptCheckUpdatesOnStartup
    {
        get => _settings.CheckUpdatesOnStartup;
        set
        {
            _settings.CheckUpdatesOnStartup = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string VersionText => $"Kiriha {typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "?"}";

    /// <summary>Chrome の chrome://settings と同じく、設定を専用タブとして開く（既存があれば選択）。</summary>
    [RelayCommand]
    private void OpenSettings()
    {
        var existing = Tabs.FirstOrDefault(t => t.IsSettingsTab);
        if (existing is not null)
        {
            SelectedTab = existing;
            return;
        }

        var tab = AddSettingsTab(pinned: false);
        SelectedTab = tab;
    }

    /// <summary>Ctrl+Shift+T: 最後に閉じたタブを開き直す（Chrome 互換）。</summary>
    [RelayCommand]
    private void ReopenClosedTab()
    {
        if (_closedTabPaths.Count > 0)
        {
            var path = _closedTabPaths.Pop();
            // 消失・切断パスの確認はタブのバックグラウンド列挙へ任せる。
            OpenInNewTab(path);
        }
    }

    /// <summary>Ctrl+Shift+B。左ペインの「お気に入り」表示と、その前に見ていた表示を行き来する
    /// （旧「お気に入りバーの表示切替」の置き換え。ペイン自体が隠れているときは開く）。</summary>
    [RelayCommand]
    private void ToggleBookmarksPane()
    {
        ShowSidebar = true;
        SidebarMode = IsSidebarBookmarks ? Models.SidebarMode.QuickAccess : Models.SidebarMode.Bookmarks;
    }

    /// <summary>お気に入りへ追加したことが分かるように、左ペインをお気に入り表示にして見せる。</summary>
    public void ShowBookmarksPane()
    {
        ShowSidebar = true;
        SidebarMode = Models.SidebarMode.Bookmarks;
    }

    /// <summary>
    /// v1.0.71 以前の既定値 100px が保存された「サイズ」列だけを 60px へ移す。
    /// 既定値以外はユーザーが調整した幅なので変更しない。
    /// </summary>
    private void MigrateDetailColumnDefaults()
    {
        if (_settings.DetailColumnDefaultsVersion >= CurrentDetailColumnDefaultsVersion)
        {
            return;
        }

        if (_settings.ColSizeWidth.Equals(LegacySizeColumnDefaultWidth))
        {
            _settings.ColSizeWidth = SizeColumnDefaultWidth;
        }

        _folderViewSettings.ReplaceDefaultColumnWidth(
            SortKeys.Size,
            LegacySizeColumnDefaultWidth,
            SizeColumnDefaultWidth);
        _folderViewSettings.Flush();

        _settings.DetailColumnDefaultsVersion = CurrentDetailColumnDefaultsVersion;
        SaveSettings();
    }

    public MainWindowViewModel()
    {
        _settings = SettingsService.Load();
        // 表示言語はウィンドウ構築前に確定させる（MainWindow の DynamicResource が初回解決される前）。
        LocalizationService.SetLocale(_settings.Locale);
        LocalizationService.Changed += OnLocalizationChanged;
        MaterialIconService.ThemeChanged += OnIconThemeChanged;
        _folderViewSettings = new FolderViewSettingsService();
        InitializeNewFileItems();
        MigrateDetailColumnDefaults();
        Options = new ShellOptions
        {
            ShowHidden = _settings.ShowHidden,
            ShowExtensions = _settings.ShowExtensions,
        };
        Options.ShowCheckBoxes = _settings.ShowCheckBoxes;
        // Enum.TryParse は "5" のような数値文字列も成功扱いにするため IsDefined で未定義値を弾く
        Options.IconSet = Enum.TryParse<FileIconSet>(_settings.IconSet, out var iconSet) && Enum.IsDefined(iconSet)
            ? iconSet
            : _settings.UseMaterialIcons ? FileIconSet.Material : FileIconSet.Original;
        _settings.IconSet = Options.IconSet.ToString();
        _settings.UseMaterialIcons = false;
        ContextMenuStyle = Enum.TryParse<ContextMenuStyle>(_settings.ContextMenuStyle, out var menuStyle)
                           && Enum.IsDefined(menuStyle)
            ? menuStyle
            : Models.ContextMenuStyle.Modern;
        Options.Changed += (_, e) =>
        {
            _settings.ShowHidden = Options.ShowHidden;
            _settings.ShowExtensions = Options.ShowExtensions;
            _settings.ShowCheckBoxes = Options.ShowCheckBoxes;
            _settings.IconSet = Options.IconSet.ToString();
            _settings.UseMaterialIcons = false;
            SaveSettings();
            // サイドバー（クイックアクセス・ツリー）とお気に入りのアイコンもセット設定に追従させる
            if (e.Kind == ShellOptionKind.IconSet)
            {
                RefreshSidebar();
                RefreshTreeIcons();
                _ = RefreshBookmarkIconsAsync();
            }
        };

        _showSidebar = _settings.ShowSidebar;
        _sidebarWidth = _settings.SidebarWidth is > 120 and < 600 ? Math.Round(_settings.SidebarWidth) : AppSettings.DefaultSidebarWidth;
        _verticalTabWidth = _settings.VerticalTabWidth is >= MinVerticalTabWidth and <= MaxVerticalTabWidth
            ? Math.Round(_settings.VerticalTabWidth)
            : AppSettings.DefaultVerticalTabWidth;
        // 旧バージョンが保存した小数幅はレイアウト丸めで線がぼやけない整数値へ移行する。
        _settings.SidebarWidth = _sidebarWidth;
        _settings.VerticalTabWidth = _verticalTabWidth;
        // タブの高さも壊れた値・旧版の未設定を既定へ寄せてから使う（プロパティ経由だと保存が走るので直接入れる）。
        _settings.VerticalTabHeight =
            _settings.VerticalTabHeight is >= MinVerticalTabHeight and <= MaxVerticalTabHeight
                ? Math.Round(_settings.VerticalTabHeight)
                : AppSettings.DefaultVerticalTabHeight;
        _showPreviewPane = _settings.ShowPreviewPane;
        _previewWidth = _settings.PreviewWidth is >= 180 and <= 600 ? _settings.PreviewWidth : AppSettings.DefaultPreviewWidth;
        _galleryStripHeight = _settings.GalleryStripHeight is >= 54 and <= 460 ? _settings.GalleryStripHeight : AppSettings.DefaultGalleryStripHeight;

        // ターミナルの昇格も全タブ共通なので、鮮鋭化と同じくサービス側へ反映しておく。
        Services.TerminalLauncher.RunAsAdmin = _settings.RunTerminalAsAdmin;

        // 鮮鋭化も全タブ・動画で共通の状態なので、設定の値をサービス側へ反映しておく。
        Services.ContrastAdaptiveSharpenService.Enabled = _settings.SharpenGallery;
        Services.ContrastAdaptiveSharpenService.Strength = ParseSharpenStrength(_settings.SharpenStrength);
        InitializeGalleryMl();
        VideoPlayerViewModel.SeekStepSeconds = _settings.VideoSeekSeconds is >= 0.1 and <= 60 ? _settings.VideoSeekSeconds : 1.0;

        // ギャラリー動画の音量・ミュート・速度は全タブ共通かつ次回起動へ持ち越す。
        // タブ側は AppSettings を持たないので、読み込みと保存の経路をここから渡す。
        VideoPlayerViewModel.LoadVideoPreferences(_settings.VideoVolume, _settings.VideoMuted, _settings.VideoRate);
        VideoPlayerViewModel.VideoPreferencesChanged = (volume, muted, rate) =>
        {
            var onlyVolume = muted == _settings.VideoMuted && rate.Equals(_settings.VideoRate);
            _settings.VideoVolume = volume;
            _settings.VideoMuted = muted;
            _settings.VideoRate = rate;
            if (onlyVolume)
            {
                // 音量はスライダー操作中に連続して届くので、落ち着いてから 1 回だけ保存する。
                ScheduleSettingsSave();
                return;
            }

            SaveSettings();
        };
        _showStatusBar = _settings.ShowStatusBar;
        // 左ペインの表示内容。旧バージョンは bool の SidebarShowTree だけを持っていたので、
        // 未設定（空文字）なら旧フラグから引き継ぐ。IconSet と同じく移行後は旧フィールドを寝かせる。
        _sidebarMode = Models.SidebarModes.Resolve(_settings.SidebarMode, _settings.SidebarShowTree);
        _settings.SidebarMode = _sidebarMode.ToString();
        _settings.SidebarShowTree = false;
        _sidebarTreeSyncActive = _settings.SidebarTreeSyncActive;
        if (_sidebarMode == Models.SidebarMode.Tree)
        {
            EnsureSidebarTree();
        }
        ApplyTheme(_settings.ThemePreference);

        RefreshBookmarks();
        // 起動時はドライブ列挙（ブロックしうる I/O）をせず、フォールバックのクイックアクセスだけで即描画する。
        // ドライブと画像アイコンはウィンドウ表示直後の RefreshSidebarAsync（バックグラウンド）で埋まる。
        BuildSidebar(QuickAccessService.GetFallbackSnapshot(), [], [], ownsIcons: false);

        // 終了時に選択していたタブを次回も選択状態で復元するため、これから作るタブの中から該当するものを
        // 追いかける。NavigateToAsync は非同期のため、作成直後は CurrentPath がまだ反映されていない
        // （既定値のまま）。よってタブの実際の CurrentPath ではなく、AddTab に渡した「復元先パス」自体で
        // 照合する（同期的に確定しているため、非同期のタイミング競合を受けない）。
        TabViewModel? lastSelectedCandidate = null;

        if (_settings.PinnedSettingsTab)
        {
            var settingsTab = AddSettingsTab(pinned: true);
            if (_settings.LastSelectedTabIsSettings)
            {
                lastSelectedCandidate = settingsTab;
            }
        }

        // 前回の固定タブを復元してから通常タブを開く。
        // ここで Directory.Exists による存在確認はしない: コンストラクタはウィンドウ生成前に UI スレッドで
        // 同期実行されるため、切断中のネットワークパスに対する存在確認が起動全体をブロックする。
        // 削除済みのパスは各タブの NavigateToAsync（バックグラウンド）が PC 表示へフォールバックするため、
        // ここでは無条件に復元してよい。
        // 保存はループ後に 1 回だけ行う（AddTab ごとの同期保存を避ける）。保存自体は省かない:
        // タブの入口で正規化されたパスを PinnedPaths へ書き戻す役目があるため。
        var addedPinnedTab = false;
        foreach (var path in _settings.PinnedPaths)
        {
            var tab = AddTab(path, pinned: true, savePinned: false);
            addedPinnedTab = true;
            if (!_settings.LastSelectedTabIsSettings && WindowsPathIdentity.Instance.Equals(path, _settings.LastSelectedTabPath))
            {
                lastSelectedCandidate = tab;
            }
        }

        if (addedPinnedTab)
        {
            SavePinned();
        }

        // 「前回開いていたタブを復元」設定（Chrome 互換）
        var restored = false;
        if (_settings.RestoreAllTabs)
        {
            if (_settings.OpenSettingsTab && !_settings.PinnedSettingsTab)
            {
                var settingsTab = AddSettingsTab(pinned: false);
                SelectedTab = settingsTab;
                restored = true;
                if (_settings.LastSelectedTabIsSettings)
                {
                    lastSelectedCandidate = settingsTab;
                }
            }

            foreach (var path in _settings.OpenTabPaths)
            {
                var tab = AddTab(path, pinned: false);
                SelectedTab = tab;
                restored = true;
                if (!_settings.LastSelectedTabIsSettings && WindowsPathIdentity.Instance.Equals(path, _settings.LastSelectedTabPath))
                {
                    lastSelectedCandidate = tab;
                }
            }
        }

        // コマンドライン引数のフォルダーを開く（kiriha.exe C:\path）
        var openedFromArgs = OpenShellPaths(Program.StartupArgs);
        restored |= openedFromArgs;

        if (!restored)
        {
            NewTab();
        }

        // シェル引数からの起動でなければ、終了時に選択していたタブを次回も選択状態で復元する
        // （固定タブは RestoreAllTabs 設定に関わらず常に復元されるため対象になりうる）。
        if (!openedFromArgs && lastSelectedCandidate is not null)
        {
            SelectedTab = lastSelectedCandidate;
        }

    }

    /// <summary>新しいタブの既定フォルダー（設定 > 起動フォルダー、無効ならユーザーフォルダー）。</summary>
    private string NewTabPath
        => _settings.StartupPath is { Length: > 0 } p
            && WindowsPathIdentity.TryNormalizeShellPath(p, out var normalized)
            ? normalized
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [RelayCommand]
    private void NewTab()
    {
        var tab = AddTab(NewTabPath, pinned: false);
        SelectedTab = tab;
    }

    // savePinned: 固定タブとして足したときに固定タブ一覧を保存するか。既定は保存する。
    // 起動時の復元など複数をまとめて足す呼び出し側は false にし、ループ後に SavePinned を 1 回だけ呼ぶ
    // （ウィンドウ表示前に同期保存が N 回走るのを避けるため）。並べ替え（ReorderPinned）は毎回行う。
    private TabViewModel AddTab(string path, bool pinned, TabNavigationRequest? navigationRequest = null, bool savePinned = true,
        bool openedByUser = false)
    {
        var initialViewSettings = _folderViewSettings.TryGet(path, out var savedViewSettings)
            ? savedViewSettings
            : CreateDefaultFolderViewSettings(path);
        var tab = new TabViewModel(path, Options, _folderViewSettings, initialViewSettings,
            defaultViewSettings: () => CreateDefaultFolderViewSettings(""), initiallyPinned: pinned,
            navigationRequest: navigationRequest, openedByUser: openedByUser)
        {
            ColNameWidth = _settings.ColNameWidth,
            ColModifiedWidth = _settings.ColModifiedWidth,
            ColCreatedWidth = _settings.ColCreatedWidth,
            ColTypeWidth = _settings.ColTypeWidth,
            ColSizeWidth = _settings.ColSizeWidth,
            ColLocationWidth = _settings.ColLocationWidth,
            ShowColModified = _settings.ShowColModified,
            ShowColCreated = _settings.ShowColCreated,
            ShowColType = _settings.ShowColType,
            ShowColSize = _settings.ShowColSize,
            IsCompactView = _settings.CompactView,
        };

        // 選ばれるまでは背景のタブとして扱い、見えないところで動画を始めさせない。
        tab.SuspendGalleryVideo();

        // 列幅はオブジェクト初期化子（＝コンストラクター実行後）で全体既定を入れているため、
        // フォルダーごとに覚えた幅はここで上書きし直す。順序を入れ替えると記憶した幅が消える。
        tab.ApplyFolderViewSettings(initialViewSettings);

        Tabs.Add(tab);
        tab.CloseRequested += (_, _) => CloseTab(tab);
        tab.PinnedNavigationRequested += OpenPinnedNavigationInNewTab;
        tab.RenamedByHistory += Tab_RenamedByHistory;
        tab.PropertyChanged += Tab_PropertyChanged;
        if (pinned)
        {
            // 初期読み込みより先に固定状態を渡すため PropertyChanged は購読前に発火している。
            // 従来 IsPinned の変更通知から行っていた並べ替えと保存をここで明示的に補う。
            ReorderPinned(tab);
            if (savePinned)
            {
                SavePinned();
            }
        }
        tab.SetPreviewEnabled(ShowPreviewPane);
        return tab;
    }

    /// <summary>設定画面で決めた「フォルダーの既定表示」。表示設定を保存していないフォルダーで使う。
    /// 列幅は設定画面に項目が無いので、直近の幅（AppSettings の Col*Width）を全体の既定として載せる。</summary>
    private FolderViewSettings CreateDefaultFolderViewSettings(string path)
        => new()
        {
            Path = path,
            ViewMode = _settings.DefaultViewMode,
            IconSize = _settings.DefaultIconSize,
            SortKey = _settings.DefaultSortKey,
            SortAscending = _settings.DefaultSortAscending,
            ColumnWidths = new Dictionary<string, double>
            {
                [SortKeys.Name] = _settings.ColNameWidth,
                [SortKeys.Modified] = _settings.ColModifiedWidth,
                [SortKeys.Created] = _settings.ColCreatedWidth,
                [SortKeys.Type] = _settings.ColTypeWidth,
                [SortKeys.Size] = _settings.ColSizeWidth,
                [SortKeys.Location] = _settings.ColLocationWidth,
            },
        };

    private TabViewModel AddSettingsTab(bool pinned)
    {
        var tab = new TabViewModel(FileSystemService.ComputerPath, Options, isSettingsTab: true)
        {
            IsPinned = pinned,
        };
        Tabs.Add(tab);
        tab.CloseRequested += (_, _) => CloseTab(tab);
        tab.RenamedByHistory += Tab_RenamedByHistory;
        tab.PropertyChanged += Tab_PropertyChanged;
        tab.SetPreviewEnabled(false);
        return tab;
    }

    /// <summary>元に戻す・やり直しでの改名にも、通常の改名と同じ追従をする。</summary>
    private void Tab_RenamedByHistory(string oldPath, string newPath)
    {
        FollowRename(oldPath, newPath);
        // 大文字・小文字だけの変更はツリーの表記が変わらないので、読み直す
        if (RenameWorkflow.IsCaseOnly(oldPath, newPath)) _ = RefreshSidebarTreeAsync();
    }

    private void Tab_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TabViewModel tab)
        {
            return;
        }

        if (e.PropertyName == nameof(TabViewModel.IsGalleryView))
        {
            // ギャラリーを抜けたら（Esc・✕・スライダー・ホイールのいずれでも）全画面も一緒に解除する
            if (ReferenceEquals(tab, SelectedTab))
            {
                if (!tab.IsGalleryView)
                {
                    IsGalleryFullScreen = false;
                }

                // 最大化中はギャラリーの出入りで余白の有無が変わる
                NotifyGalleryEdgeToEdge();
            }
        }
        else if (e.PropertyName == nameof(TabViewModel.IsPinned))
        {
            ReorderPinned(tab);
            if (!_isPinningTabs) SavePinned();
        }
        else if (e.PropertyName == nameof(TabViewModel.Title) && ReferenceEquals(tab, SelectedTab))
        {
            OnPropertyChanged(nameof(WindowTitle));
        }
        else if (e.PropertyName == nameof(TabViewModel.IconSize))
        {
            if (tab.IsApplyingFolderViewSettings) return;
            // アイコンの大きさだけは設定画面に項目が無いので、最後に使った値を既定として引き継ぐ。
            // マウスホイールで連続発火するため、Col*Width と同様に即時保存はせず終了時にまとめて保存する。
            // 表示方法と並べ替えの既定は設定画面で明示的に決めるものなので、ここでは追従させない
            //（追従させると、設定した既定が操作のたびに勝手に書き換わってしまう）。
            _settings.DefaultIconSize = tab.IconSize;
        }
        else if (e.PropertyName is nameof(TabViewModel.ColNameWidth) or nameof(TabViewModel.ColModifiedWidth)
                 or nameof(TabViewModel.ColCreatedWidth) or nameof(TabViewModel.ColTypeWidth) or nameof(TabViewModel.ColSizeWidth)
                 or nameof(TabViewModel.ColLocationWidth))
        {
            // フォルダーに覚えた幅の適用は、全体の既定へ写さない
            if (tab.IsApplyingFolderViewSettings) return;
            // Thumb ドラッグ中に高頻度で発火するため、SidebarWidth と同様に即時保存はせず終了時にまとめて保存する。
            // 変わった列だけを写し、このフォルダーの他の列の幅を既定へ持ち込まない
            switch (e.PropertyName)
            {
                case nameof(TabViewModel.ColNameWidth): _settings.ColNameWidth = tab.ColNameWidth; break;
                case nameof(TabViewModel.ColModifiedWidth): _settings.ColModifiedWidth = tab.ColModifiedWidth; break;
                case nameof(TabViewModel.ColCreatedWidth): _settings.ColCreatedWidth = tab.ColCreatedWidth; break;
                case nameof(TabViewModel.ColTypeWidth): _settings.ColTypeWidth = tab.ColTypeWidth; break;
                case nameof(TabViewModel.ColSizeWidth): _settings.ColSizeWidth = tab.ColSizeWidth; break;
                case nameof(TabViewModel.ColLocationWidth): _settings.ColLocationWidth = tab.ColLocationWidth; break;
            }
        }
        else if (e.PropertyName == nameof(TabViewModel.CurrentPath))
        {
            // 「アクティブ ドキュメントとの同期」がオンのときだけ、選択中タブのフォルダー移動へ
            // ツリービューの展開・選択を追従させる
            if (SidebarTreeSyncActive && ReferenceEquals(tab, SelectedTab))
            {
                _ = SyncSidebarTreeToCurrentPathAsync();
            }
        }
        else if (e.PropertyName == nameof(TabViewModel.IsCompactView))
        {
            // コンパクトビューはアプリ一律の設定。どのタブで切り替えても全タブへ反映し、
            // 次回起動時の状態として保存する（伝播中の再入は無視）。
            if (!_isPropagatingCompactView)
            {
                _isPropagatingCompactView = true;
                try
                {
                    foreach (var t in Tabs)
                    {
                        t.IsCompactView = tab.IsCompactView;
                    }
                }
                finally
                {
                    _isPropagatingCompactView = false;
                }

                _settings.CompactView = tab.IsCompactView;
                SaveSettings();
            }
        }
        else if (e.PropertyName is nameof(TabViewModel.ShowColModified) or nameof(TabViewModel.ShowColCreated)
                 or nameof(TabViewModel.ShowColType) or nameof(TabViewModel.ShowColSize))
        {
            _settings.ShowColModified = tab.ShowColModified;
            _settings.ShowColCreated = tab.ShowColCreated;
            _settings.ShowColType = tab.ShowColType;
            _settings.ShowColSize = tab.ShowColSize;
            SaveSettings();
        }
    }

    /// <summary>Chrome と同じく、固定タブは左端の固定ブロックへ移動する。</summary>
    private void ReorderPinned(TabViewModel tab)
    {
        var index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        var target = Tabs.Count(t => t != tab && t.IsPinned);
        if (index != target)
        {
            MoveTabPreservingSelection(index, target);
        }
    }

    /// <summary>ObservableCollection.Move の通知を ListBox の SelectedItem 双方向バインディングが
    /// 正しく維持しないことがあり、並べ替えで SelectedTab が null になる。null になると
    /// SelectedTab を参照する IsVisible バインディングが軒並み既定値（表示）へ戻り、
    /// タブ一覧とギャラリーの Exif パネルが同時に出るなど表示が壊れるため、移動後に明示的に復元する。</summary>
    private void MoveTabPreservingSelection(int from, int to)
        => MutateTabsPreservingSelection(() => Tabs.Move(from, to));

    internal void InsertTransientTab(TabViewModel tab, int index)
        => MutateTabsPreservingSelection(() => Tabs.Insert(Math.Clamp(index, 0, Tabs.Count), tab));

    internal void RemoveTransientTab(TabViewModel tab)
        => MutateTabsPreservingSelection(() => Tabs.Remove(tab));

    private void MutateTabsPreservingSelection(Action mutation)
    {
        var previousSelection = SelectedTab;
        _isMovingTab = true;
        try
        {
            mutation();
            if (!ReferenceEquals(SelectedTab, previousSelection))
            {
                SelectedTab = previousSelection;
            }
        }
        finally
        {
            _isMovingTab = false;
        }
    }

    /// <summary>MoveTabPreservingSelection 実行中の印（OnSelectedTabChanged の副作用抑止用）。</summary>
    private bool _isMovingTab;

    private void SavePinned()
    {
        _settings.PinnedPaths = Tabs.Where(t => t.IsPinned && !t.IsSettingsTab).Select(t => t.CurrentPath).ToList();
        _settings.PinnedSettingsTab = Tabs.Any(t => t.IsSettingsTab && t.IsPinned);
        SaveSettings();
    }

    /// <summary>移動完了した通常タブと同じ場所の固定タブがあれば、通常タブを閉じて固定タブへ統合する。</summary>
    internal TabViewModel? MergeDuplicateTabIntoPinned(TabViewModel navigatedTab)
    {
        var pinnedTab = FindPinnedDuplicateTab(Tabs, navigatedTab, _settings.AvoidDuplicateTabs);
        if (pinnedTab is null)
        {
            return null;
        }

        var selectPinnedTab = ReferenceEquals(SelectedTab, navigatedTab);
        if (selectPinnedTab)
        {
            // 選択中の移動経路を固定タブへ引き継ぐ。背景タブの統合では上書きしない。
            pinnedTab.RestoreNavigationHistory(navigatedTab.BackHistory, navigatedTab.ForwardHistory);
            SelectedTab = pinnedTab;
        }

        RemoveTab(navigatedTab, rememberAsClosed: false);
        // ObservableCollection.Remove の通知で ListBox 側が一時的に選択を動かす場合があるため、
        // 遷移元が選択中だった契約を最後にもう一度固定する。
        if (selectPinnedTab && !ReferenceEquals(SelectedTab, pinnedTab))
        {
            SelectedTab = pinnedTab;
        }
        return pinnedTab;
    }

    /// <summary>統合先にできる、同じ実パスの固定タブを返す。</summary>
    internal static TabViewModel? FindPinnedDuplicateTab(
        IEnumerable<TabViewModel> tabs,
        TabViewModel navigatedTab,
        bool avoidDuplicateTabs)
    {
        if (!avoidDuplicateTabs || navigatedTab.IsPinned || navigatedTab.IsSettingsTab)
        {
            return null;
        }

        return tabs.FirstOrDefault(candidate =>
            !ReferenceEquals(candidate, navigatedTab)
            && candidate.IsPinned
            && !candidate.IsSettingsTab
            && WindowsPathIdentity.Instance.Equals(candidate.CurrentPath, navigatedTab.CurrentPath));
    }

    [RelayCommand]
    private void CloseTab(TabViewModel tab)
        => RemoveTab(tab, rememberAsClosed: true);

    private void RemoveTab(TabViewModel tab, bool rememberAsClosed)
    {
        var index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        tab.Detach();
        tab.PinnedNavigationRequested -= OpenPinnedNavigationInNewTab;
        tab.PropertyChanged -= Tab_PropertyChanged;
        if (rememberAsClosed && !tab.IsSettingsTab)
        {
            _closedTabPaths.Push(tab.CurrentPath);
        }

        Tabs.RemoveAt(index);
        if (tab.IsPinned)
        {
            SavePinned();
        }

        // Chrome と同じく最後の 1 タブを閉じたら新しいタブで維持する（ウィンドウは残す）
        if (Tabs.Count == 0)
        {
            NewTab();
            return;
        }

        if (SelectedTab is null || !Tabs.Contains(SelectedTab))
        {
            SelectedTab = Tabs[Math.Min(index, Tabs.Count - 1)];
        }
    }

    // ===== お気に入り =====

    public bool HasNoBookmarks => BookmarkItems.Count == 0;

    /// <summary>settings の Bookmarks から表示用コレクションを再構築する。</summary>
    public void RefreshBookmarks()
    {
        BookmarkItems.Clear();
        foreach (var node in _settings.Bookmarks)
        {
            BookmarkItems.Add(node);
        }

        OnPropertyChanged(nameof(HasNoBookmarks));
        _ = RefreshBookmarkIconsAsync();
    }

    /// <summary>お気に入りの表示アイコンを、いまのアイコンセット設定で付け直す。
    /// 実体がフォルダーかファイルかの判定（切断中のネットワークパスでブロックしうる）と
    /// シェルアイコンの取得はバックグラウンドで行い、結果だけを各ノードへ書き戻す。</summary>
    public async Task RefreshBookmarkIconsAsync()
    {
        // 実体を持たない「PC」はアイコン解決の対象外なので、ここで先に付ける
        ApplyComputerBookmarkIcons(_settings.Bookmarks);

        var generation = ++_bookmarkIconGeneration;
        var nodes = new List<BookmarkNode>();
        CollectBookmarkLinks(_settings.Bookmarks, nodes);
        if (nodes.Count == 0)
        {
            return;
        }

        var iconSet = Options.IconSet;
        var preferLight = iconSet == FileIconSet.Material && MaterialIconService.IsLightTheme();
        var paths = nodes.Select(n => n.Path!).ToList();
        var known = nodes.Select(n => (n.ResolvedDisplayName, n.IsDirectoryTarget)).ToList();
        var resolved = await Task.Run(() => ResolveBookmarkIcons(paths, known, iconSet, preferLight));

        // 並走した新しい呼び出しがある場合、こちらの（古い）結果は適用せず破棄する
        if (generation != _bookmarkIconGeneration)
        {
            if (iconSet == FileIconSet.Windows)
            {
                foreach (var entry in resolved)
                {
                    if (entry.Image is Avalonia.Media.Imaging.Bitmap stale) stale.Dispose();
                }
            }

            return;
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            var (displayName, icon, image, isDirectory) = resolved[i];
            nodes[i].ResolvedDisplayName = displayName;
            nodes[i].SetIcon(icon, image, ownsImage: iconSet == FileIconSet.Windows, isDirectory);
        }
    }

    /// <summary>連続呼び出し時に古い結果が新しい結果を上書きしないための世代番号。</summary>
    private int _bookmarkIconGeneration;

    /// <summary>お気に入りのうちリンク（パスを持つ項目）だけを、ツリー順に集める。</summary>
    private static void CollectBookmarkLinks(List<BookmarkNode> nodes, List<BookmarkNode> into)
    {
        foreach (var node in nodes)
        {
            if (node.Children is { } children)
            {
                CollectBookmarkLinks(children, into);
            }
            else if (node.Path is { Length: > 0 })
            {
                into.Add(node);
            }
        }
    }

    /// <summary>「PC」（ドライブ一覧）のお気に入り項目へアイコンを付ける。
    /// <see cref="CollectBookmarkLinks"/> は実体のあるパスだけを集めるため、ここを通さないと
    /// 既定の 📁 のままになり、ただのフォルダーと見分けが付かなくなる。絵文字はサイドバーの「PC」と同じ。
    /// アイコンセットが Material / Windows でも実体が無く画像は引けないので、絵文字のまま出す。</summary>
    private static void ApplyComputerBookmarkIcons(List<BookmarkNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Children is { } children)
            {
                ApplyComputerBookmarkIcons(children);
            }
            else if (node.Path == FileSystemService.ComputerPath)
            {
                node.Icon = "🖥";
            }
        }
    }

    /// <summary>UI スレッド外で実行する部分。パスごとに（絵文字, 画像アイコン, フォルダーか）を返す。</summary>
    private static List<(string? DisplayName, string Icon, Avalonia.Media.IImage? Image, bool IsDirectory)> ResolveBookmarkIcons(
        List<string> paths,
        List<(string? DisplayName, bool IsDirectory)> known,
        FileIconSet iconSet,
        bool preferLight)
    {
        var result = new List<(string?, string, Avalonia.Media.IImage?, bool)>(paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } n ? n : path;
            // 認証を拒否した共有には触れず、分かっていた名前と種別を保つ。
            var denied = IsShareDenied(path);
            // 実体が消えていても列挙は続ける（お気に入りは実体より長生きしうる）。
            // その場合はファイル扱いの既定アイコンになる。
            var isDirectory = denied ? known[i].IsDirectory : SafeIsDirectory(path);
            var displayName = denied
                ? known[i].DisplayName
                : isDirectory ? ShellDisplayService.GetFolderDisplayName(path, name) : null;
            var icon = FileSystemEntry.ResolveEmojiIcon(name, isDirectory);
            var image = denied && iconSet == FileIconSet.Windows
                ? null
                : ResolveIconImage(path, name, isDirectory, iconSet, preferLight);
            result.Add((displayName, icon, image, isDirectory));
        }

        return result;
    }

    /// <summary>お気に入りとフォルダーツリーで共通の画像アイコン解決。絵文字セット、または対応する画像が
    /// 無ければ null。Windows Shell アイコンは呼び出し側が所有し、Material はキャッシュ共有。</summary>
    private static Avalonia.Media.IImage? ResolveIconImage(
        string path,
        string name,
        bool isDirectory,
        FileIconSet iconSet,
        bool preferLight)
        => iconSet switch
        {
            FileIconSet.Windows => ShellThumbnailService.TryGetIcon(path, 32, isDirectory),
            FileIconSet.Material => MaterialIconService.ResolveIconKey(name, isDirectory, preferLight) is { Length: > 0 } key
                ? MaterialIconService.GetImage(key)
                : null,
            _ => null,
        };

    /// <summary>共有へ触れる直前に呼ぶ。認証を拒否した共有なら true で、同じ共有の残りは試さない。
    /// Shell 経由の取得は拒否を控えられないので、項目ごとにここを通す。</summary>
    internal static bool IsShareDenied(string path)
    {
        try
        {
            NetworkAuthenticationError.ThrowIfDenied(path, automatic: true);
            return false;
        }
        catch (Exception ex)
        {
            return NetworkAuthenticationError.GetCode(ex) is not null;
        }
    }

    private static bool SafeIsDirectory(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception ex)
        {
            Logger.LogException($"お気に入りの実体を判定できませんでした: {path}", ex);
            return false;
        }
    }

    public void SaveBookmarks()
    {
        SaveSettings();
        RefreshBookmarks();
    }

    /// <summary>お気に入りへ追加（parent が null ならルート）。
    /// 「PC」（ドライブ一覧＝空文字パス）も登録できる。実体が無いだけで移動先としては有効な場所のため。</summary>
    public void AddBookmark(string path, BookmarkNode? parent = null)
        => AddBookmarks([path], parent);

    /// <summary>未登録のパスだけをまとめてお気に入りへ追加し、保存と表示更新を一度に行う。</summary>
    public void AddBookmarks(IReadOnlyList<string> paths, BookmarkNode? parent = null)
    {
        var missing = MissingBookmarkPaths(_settings.Bookmarks, paths);
        if (missing.Count == 0)
        {
            return;
        }

        var target = parent?.Children ?? _settings.Bookmarks;
        foreach (var path in missing)
        {
            target.Add(NewBookmark(path));
        }

        SaveBookmarks();
    }

    /// <summary>既存ツリー全体と入力内の重複を除き、追加が必要なパスを入力順で返す。</summary>
    internal static List<string> MissingBookmarkPaths(List<BookmarkNode> existing, IEnumerable<string> paths)
    {
        var missing = new List<string>();
        var seen = new HashSet<string>(WindowsPathIdentity.Instance);
        IndexBookmarkPaths(existing, seen);
        foreach (var path in paths)
        {
            if (!seen.Add(path))
            {
                continue;
            }

            missing.Add(path);
        }

        return missing;
    }

    private static void IndexBookmarkPaths(List<BookmarkNode> bookmarks, HashSet<string> paths)
    {
        foreach (var node in bookmarks)
        {
            if (node.Children is { } children)
            {
                IndexBookmarkPaths(children, paths);
            }
            else if (node.Path is { } path)
            {
                // グループ自身のパスは登録済みリンクに含めず、「PC」の空文字は含める。
                paths.Add(path);
            }
        }
    }

    /// <summary>＋ボタンでは一覧の選択を優先し、未選択時だけ現在の場所を登録対象にする。</summary>
    internal static List<string> ResolveBookmarkAddPaths(
        string currentPath,
        IReadOnlyList<FileSystemEntry> selection)
        => selection.Count > 0
            ? selection.Select(entry => entry.FullPath).ToList()
            : [currentPath];

    /// <summary>お気に入りの新規リンク項目。名前は実体から導く（<see cref="BookmarkNode.DisplayName"/>）ので持たせない。
    /// 実体を持たない「PC」（Path が空文字）だけは表示名が必要なので Name に入れる。</summary>
    private static BookmarkNode NewBookmark(string path)
        => new()
        {
            Name = path == FileSystemService.ComputerPath ? "PC" : "",
            Path = path,
        };

    /// <summary>
    /// ドラッグ＆ドロップで示された位置へお気に入りを挿入する。
    /// reference が null（項目の無い余白へのドロップ）なら末尾へ足す。
    /// 既に同じパスが登録されているときは、その項目を指定位置へ移動する
    /// （追加できずに何も起きないと、ユーザーからは並べ替えに失敗したように見えるため）。
    /// </summary>
    public void InsertBookmark(string path, BookmarkNode? reference, BookmarkDropMark mark)
    {
        InsertBookmarkCore(_settings.Bookmarks, path, reference, mark);
        SaveBookmarks();
    }

    /// <summary>
    /// <see cref="InsertBookmark"/> の挿入本体（保存と表示更新はしない）。
    /// 登録済みならその項目を指定位置へ移動し、未登録なら新規項目を指定位置へ足す。
    /// 保存を呼び出し側へ任せることで、複数件の挿入でも保存と再構築を 1 回にまとめられる。
    /// </summary>
    private static void InsertBookmarkCore(
        List<BookmarkNode> bookmarks, string path, BookmarkNode? reference, BookmarkDropMark mark)
    {
        var (target, index) = ResolveBookmarkInsertion(bookmarks, reference, mark);

        if (FindBookmarkByPath(bookmarks, path) is { } existing)
        {
            // 元の位置を抜く前に挿入位置を求めてあるので、同じリスト内で前を抜いた分だけ詰める
            var sourceIndex = target.IndexOf(existing);
            if (sourceIndex >= 0 && sourceIndex < index)
            {
                index--;
            }

            RemoveBookmarkRecursive(bookmarks, existing);
            target.Insert(Math.Clamp(index, 0, target.Count), existing);
            return;
        }

        target.Insert(Math.Clamp(index, 0, target.Count), NewBookmark(path));
    }

    /// <summary>
    /// ドラッグ＆ドロップで示された位置へ複数のお気に入りをまとめて挿入する。
    /// <para>
    /// 2 件以上のときは<b>登録済みのパスを飛ばし、不足分だけを足す</b>。A/B/C が登録済みの状態で
    /// A/B/C/D を落としたら D だけが増える、という動き。まとめて落とすのは「この一式を入れておきたい」
    /// という操作なので、既にあるものを移動させると並びが崩れるだけで得がない。
    /// </para>
    /// <para>
    /// 1 件だけのときは <see cref="InsertBookmark"/> にそのまま任せる。こちらは登録済みなら
    /// 指定位置へ移動する（お気に入りペインを並べ替えの受け皿にしている経路なので変えない）。
    /// </para>
    /// </summary>
    public void InsertBookmarks(IReadOnlyList<string> paths, BookmarkNode? reference, BookmarkDropMark mark)
    {
        if (paths.Count == 1)
        {
            InsertBookmark(paths[0], reference, mark);
            return;
        }

        // 保存（ファイル書き込み）とお気に入り表示の再構築はパスごとではなく最後に 1 回だけ行う。
        // 全件登録済み・空リストで何も足さなかったときは、従来どおり保存しない。
        if (InsertMissingBookmarks(_settings.Bookmarks, paths, reference, mark))
        {
            SaveBookmarks();
        }
    }

    /// <summary>
    /// <see cref="InsertBookmarks"/>（2 件以上）の挿入本体。保存はしない。
    /// 登録済みのパスを飛ばし、未登録のものだけを掴んだ順に指定位置へ続けて足す。
    /// 入力内の重複は、直前の挿入を <see cref="FindBookmarkByPath"/> が拾うので 2 回目以降が飛ばされる。
    /// テストから直接叩けるよう internal static にしてある。
    /// </summary>
    /// <returns>1 件以上挿入したら true（＝保存が必要）。</returns>
    internal static bool InsertMissingBookmarks(
        List<BookmarkNode> bookmarks, IReadOnlyList<string> paths, BookmarkNode? reference, BookmarkDropMark mark)
    {
        var inserted = false;
        var node = reference;
        var current = mark;
        foreach (var path in paths)
        {
            // 判定は毎回ツリー全体に対して行う（同じ入力内で先に足したものも登録済みとして扱う）
            if (FindBookmarkByPath(bookmarks, path) is not null)
            {
                continue;
            }

            InsertBookmarkCore(bookmarks, path, node, current);
            inserted = true;

            // 掴んだ順を保つため、2 件目以降は 1 件前の後ろへ続ける
            node = FindBookmarkByPath(bookmarks, path) ?? node;
            current = node is null ? BookmarkDropMark.None : BookmarkDropMark.After;
        }

        return inserted;
    }

    /// <summary>目印の付いた項目から「どのリストの何番目か」を求める。</summary>
    internal static (List<BookmarkNode> Target, int Index) ResolveBookmarkInsertion(
        List<BookmarkNode> bookmarks, BookmarkNode? reference, BookmarkDropMark mark)
    {
        if (reference is null || mark == BookmarkDropMark.None)
        {
            return (bookmarks, bookmarks.Count);
        }

        if (mark == BookmarkDropMark.Into && reference.Children is { } children)
        {
            return (children, children.Count);
        }

        var parent = FindBookmarkParent(bookmarks, reference) ?? bookmarks;
        var index = parent.IndexOf(reference);
        if (index < 0)
        {
            return (bookmarks, bookmarks.Count);
        }

        return (parent, mark == BookmarkDropMark.After ? index + 1 : index);
    }

    private static List<BookmarkNode>? FindBookmarkParent(List<BookmarkNode> list, BookmarkNode node)
    {
        if (list.Contains(node))
        {
            return list;
        }

        foreach (var child in list)
        {
            if (child.Children is { } children && FindBookmarkParent(children, node) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>お気に入りツリーからそのパスの項目を探す。テストから直接叩けるよう internal にしてある。</summary>
    internal static BookmarkNode? FindBookmarkByPath(List<BookmarkNode> list, string path)
    {
        foreach (var node in list)
        {
            if (node.Children is { } children)
            {
                if (FindBookmarkByPath(children, path) is { } found)
                {
                    return found;
                }
            }
            else if (node.Path is { } target && WindowsPathIdentity.Instance.Equals(target, path))
            {
                // 空文字（「PC」）も対象にする。ここで弾くと、登録済みの「PC」を見つけられず
                // ドロップのたびに同じ「PC」が増えていく（InsertBookmark の重複判定がここに乗っている）。
                return node;
            }
        }

        return null;
    }

    /// <summary>登録済みのお気に入りから、そのパスの項目を探す（連続ドロップの基準点に使う）。</summary>
    public BookmarkNode? FindBookmark(string path) => FindBookmarkByPath(_settings.Bookmarks, path);

    /// <summary>ドラッグ終了時に、全項目の挿入位置の目印を消す。</summary>
    public void ClearBookmarkDropMarks() => ClearBookmarkDropMarks(_settings.Bookmarks);

    private static void ClearBookmarkDropMarks(List<BookmarkNode> list)
    {
        foreach (var node in list)
        {
            node.DropMark = BookmarkDropMark.None;
            if (node.Children is { } children)
            {
                ClearBookmarkDropMarks(children);
            }
        }
    }

    /// <summary>指定の項目だけに目印を付け、他は消す。</summary>
    public void SetBookmarkDropMark(BookmarkNode? node, BookmarkDropMark mark)
    {
        ClearBookmarkDropMarks();
        if (node is not null)
        {
            node.DropMark = mark;
        }
    }

    public void RemoveBookmark(BookmarkNode node)
    {
        RemoveBookmarkRecursive(_settings.Bookmarks, node);
        SaveBookmarks();
    }

    /// <summary>選択した複数のお気に入りをまとめて削除する（保存と再構築は最後に 1 回だけ）。</summary>
    public void RemoveBookmarks(IReadOnlyList<BookmarkNode> nodes)
    {
        if (RemoveBookmarksRecursive(_settings.Bookmarks, nodes))
        {
            SaveBookmarks();
        }
    }

    /// <summary>複数ノードの削除本体。グループフォルダーとその子が同時に選ばれていても、
    /// 先に親が消えた時点で子の削除は空振りするだけなので順序を気にしなくてよい。
    /// 1 件でも消えたら true を返す（何も消えなければ保存しない）。</summary>
    internal static bool RemoveBookmarksRecursive(List<BookmarkNode> list, IReadOnlyList<BookmarkNode> nodes)
    {
        var removed = false;
        foreach (var node in nodes)
        {
            removed |= RemoveBookmarkRecursive(list, node);
        }

        return removed;
    }

    private static bool RemoveBookmarkRecursive(List<BookmarkNode> list, BookmarkNode node)
    {
        if (list.Remove(node))
        {
            return true;
        }

        return list.Any(child => child.Children is not null && RemoveBookmarkRecursive(child.Children, node));
    }

    /// <summary>
    /// リネームでパスが変わったお気に入りを追従させる。<paramref name="oldPath"/> 自身と、
    /// その配下を指す登録（親フォルダーをリネームしたとき）の両方を書き換える。
    /// </summary>
    /// <remarks>
    /// お気に入りは名前を持たず実体名を表示する（<see cref="BookmarkNode.DisplayName"/>）ので、
    /// パスを放置すると表示名が古いまま、しかもリンク切れになる。呼び出し元は
    /// ファイル一覧とそれ以外の場所の改名が共通で通る <see cref="FollowRename"/>。
    /// </remarks>
    public void UpdateBookmarkPaths(string oldPath, string newPath)
    {
        if (oldPath.Length == 0 || newPath.Length == 0)
        {
            return;
        }

        if (UpdateBookmarkPaths(_settings.Bookmarks, oldPath.TrimEnd(Path.DirectorySeparatorChar), newPath.TrimEnd(Path.DirectorySeparatorChar)))
        {
            SaveBookmarks();
        }
    }

    /// <summary>付け替えの本体。テストから直接叩けるよう internal にしてある。</summary>
    internal static bool UpdateBookmarkPaths(List<BookmarkNode> list, string oldPath, string newPath)
    {
        var changed = false;
        foreach (var node in list)
        {
            if (node.Children is { } children)
            {
                changed |= UpdateBookmarkPaths(children, oldPath, newPath);
                continue;
            }

            if (node.Path is not { Length: > 0 } path)
            {
                continue;
            }

            if (RebasePath(path.TrimEnd(Path.DirectorySeparatorChar), oldPath, newPath) is { } rebased)
            {
                node.Path = rebased;
                changed = true;
            }
        }

        return changed;
    }

    /// <summary><paramref name="path"/> が改名した項目かその配下なら、新しい表記へ付け替えたパスを返す。</summary>
    private static string? RebasePath(string path, string oldPath, string newPath)
    {
        if (WindowsPathIdentity.Instance.Equals(path, oldPath))
        {
            return newPath;
        }

        // 親フォルダーのリネーム。配下を指すパスも同じだけ付け替える
        return path.Length > oldPath.Length
               && path[oldPath.Length] == Path.DirectorySeparatorChar
               && WindowsPathIdentity.Instance.Equals(path[..oldPath.Length], oldPath)
            ? newPath + path[oldPath.Length..]
            : null;
    }

    /// <summary>改名したフォルダーがクイックアクセスの末尾へ移らないよう、保存した並び順のパスを付け替える。</summary>
    private void UpdateQuickAccessOrder(string oldPath, string newPath)
    {
        var changed = false;
        var order = _settings.QuickAccessOrder;
        for (var i = 0; i < order.Count; i++)
        {
            if (RebasePath(order[i], oldPath, newPath) is not { } path) continue;
            order[i] = path;
            changed = true;
        }

        if (changed) SaveSettings();
    }

    /// <summary>アプリ内の改名のあと、元のパスを持つ表示を新しいパスへ追従させる。</summary>
    public void FollowRename(string oldPath, string newPath)
    {
        UpdateBookmarkPaths(oldPath, newPath);
        UpdateQuickAccessOrder(oldPath, newPath);

        // 大文字・小文字だけの変更は同じ場所とみなされ、監視や読み直しでは表記が変わらないので、ここで付け替える。
        if (!RenameWorkflow.IsCaseOnly(oldPath, newPath))
        {
            return;
        }

        foreach (var tab in Tabs.Where(tab => !tab.IsSettingsTab).ToList())
        {
            tab.FollowEntryFolderCase(newPath);
            if (RebasePath(tab.CurrentPath, oldPath, newPath) is { } path)
            {
                _ = tab.FollowCaseRenameAsync(path);
            }
        }

        for (var i = 0; i < SidebarItems.Count; i++)
        {
            if (SidebarItems[i] is SidebarLink { IsQuickAccess: true } link
                && RebasePath(link.Path, oldPath, newPath) is { } path)
            {
                // 画像は新しい項目へ引き継ぐので、古い項目は解放しない。
                SidebarItems[i] = new SidebarLink
                {
                    Name = QuickAccessDisplayName(path),
                    Path = path,
                    Icon = link.Icon,
                    IconImage = link.IconImage,
                    OwnsIconImage = link.OwnsIconImage,
                    IsQuickAccess = true,
                    Tooltip = path,
                };
            }
        }
    }

    /// <summary>Chrome の「名前順で並べ替え / パス名順で並べ替え」（フォルダー優先、ネスト内も再帰的に）。
    /// <paramref name="ascending"/> が false なら同じ基準の降順。</summary>
    public void SortBookmarks(bool byPath, bool ascending = true)
    {
        _settings.Bookmarks = SortBookmarkList(_settings.Bookmarks, byPath, ascending);
        SaveBookmarks();
    }

    /// <summary>並べ替えの本体。グループフォルダーを先頭に集める規則は昇順・降順で変えない
    /// （降順で反転させるとフォルダーが下に落ち、ツリーの見え方が別物になるため）。</summary>
    internal static List<BookmarkNode> SortBookmarkList(List<BookmarkNode> list, bool byPath, bool ascending)
    {
        foreach (var folder in list.Where(b => b.Children is not null))
        {
            folder.Children = SortBookmarkList(folder.Children!, byPath, ascending);
        }

        var ordered = list.OrderByDescending(b => b.IsFolder);
        return (ascending
                ? ordered.ThenBy(Key, StringComparer.CurrentCultureIgnoreCase)
                : ordered.ThenByDescending(Key, StringComparer.CurrentCultureIgnoreCase))
            .ToList();

        // 名前順は表示どおり（実体名）で並べる。node.Name は実体を持たないノードだけが持つ
        string Key(BookmarkNode node) => byPath ? node.Path ?? "" : node.DisplayName;
    }

    /// <summary>ウィンドウの位置・サイズ・最大化状態・開いていたタブの保存（終了時に呼ばれる）。</summary>
    public void SaveWindowBounds(
        double width,
        double height,
        int x,
        int y,
        bool maximized,
        (int X, int Y, int Width, int Height)? monitorWorkingArea)
    {
        // 「ウィンドウのサイズと位置を保存する」が OFF のときはウィンドウ枠の情報は書き換えず、
        // 開いていたタブなどセッション情報だけを保存する。
        if (_settings.RememberWindowBounds)
        {
            if (!maximized)
            {
                _settings.WindowWidth = width;
                _settings.WindowHeight = height;
                _settings.WindowX = x;
                _settings.WindowY = y;
            }

            _settings.WindowMaximized = maximized;
            SaveWindowMonitor(monitorWorkingArea);
        }

        SaveOpenTabsAndSettings();
    }

    /// <summary>最小化中に閉じられた場合の保存（Win32 は最小化中の座標をセンチネル値 (-32000,-32000)
    /// で返すため、位置・サイズは前回保存済みの値を維持し最大化フラグだけ更新する）。</summary>
    public void SaveWindowMaximizedFlag(
        bool maximized,
        (int X, int Y, int Width, int Height)? monitorWorkingArea)
    {
        if (_settings.RememberWindowBounds)
        {
            _settings.WindowMaximized = maximized;
            SaveWindowMonitor(monitorWorkingArea);
        }

        SaveOpenTabsAndSettings();
    }

    private void SaveWindowMonitor((int X, int Y, int Width, int Height)? monitorWorkingArea)
    {
        if (monitorWorkingArea is not { Width: > 0, Height: > 0 } monitor)
        {
            return;
        }

        _settings.WindowMonitorX = monitor.X;
        _settings.WindowMonitorY = monitor.Y;
        _settings.WindowMonitorWidth = monitor.Width;
        _settings.WindowMonitorHeight = monitor.Height;
    }

    /// <summary>プロセス終了時に呼ぶ。保留中の記憶を書き切って遅延保存タイマーを止める。</summary>
    public void Shutdown()
    {
        // 遅延保存の途中で終了しても、直前の操作を失わないようにする。
        if (_settingsSaveTimer is { IsEnabled: true }) SaveSettings();
        StopMlPreparation();
        GalleryMlService.Enabled = false;
        VideoEnhanceService.Shutdown();
        ShutdownRemoteMl();
        LocalizationService.Changed -= OnLocalizationChanged;
        MaterialIconService.ThemeChanged -= OnIconThemeChanged;
        ShutdownNewFileItems();
        try
        {
            _folderViewSettings.Dispose();
        }
        catch (Exception ex)
        {
            Logger.LogException("終了処理でフォルダー別表示設定を保存できませんでした", ex);
        }
    }

    /// <summary>設定を今すぐ保存する。全設定をまとめて書くので、保留中の遅延保存は取り消す。</summary>
    private void SaveSettings()
    {
        if (_isResettingSettings) return;
        _settingsSaveTimer?.Stop();
        SettingsService.Save(_settings);
    }

    /// <summary>連続して届く変更を、落ち着いてから 1 回だけ保存する。</summary>
    private void ScheduleSettingsSave()
    {
        if (_isResettingSettings) return;
        if (_settingsSaveTimer is null)
        {
            _settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _settingsSaveTimer.Tick += (_, _) => SaveSettings();
        }

        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    private void SaveOpenTabsAndSettings()
    {
        _settings.OpenTabPaths = Tabs
            .Where(t => !t.IsSettingsTab && !t.IsPinned)
            .Select(t => t.CurrentPath)
            .ToList();
        _settings.OpenSettingsTab = Tabs.Any(t => t.IsSettingsTab && !t.IsPinned);

        _settings.LastSelectedTabIsSettings = SelectedTab?.IsSettingsTab ?? false;
        _settings.LastSelectedTabPath = SelectedTab is { IsSettingsTab: false } selected ? selected.CurrentPath : "";

        _folderViewSettings.Flush();
        SaveSettings();
    }

    /// <summary>前回のウィンドウサイズ（未保存なら null）。</summary>
    public (double Width, double Height)? SavedWindowSize
        => _settings.WindowWidth > 200 && _settings.WindowHeight > 200
            ? (_settings.WindowWidth, _settings.WindowHeight)
            : null;

    /// <summary>前回のウィンドウ位置（未保存なら null）。</summary>
    public (int X, int Y)? SavedWindowPosition
        => _settings.WindowX != int.MinValue && _settings.WindowY != int.MinValue
            ? (_settings.WindowX, _settings.WindowY)
            : null;

    public bool SavedWindowMaximized => _settings.WindowMaximized;

    /// <summary>終了時にウィンドウが表示されていたモニターの作業領域。</summary>
    public (int X, int Y, int Width, int Height)? SavedWindowMonitorWorkingArea
        => _settings.WindowMonitorX != int.MinValue
           && _settings.WindowMonitorY != int.MinValue
           && _settings.WindowMonitorWidth > 0
           && _settings.WindowMonitorHeight > 0
            ? (_settings.WindowMonitorX, _settings.WindowMonitorY,
                _settings.WindowMonitorWidth, _settings.WindowMonitorHeight)
            : null;

    /// <summary>
    /// ビューアーを開くときの保存済み配置。「ウィンドウのサイズと位置を保存する」が OFF なら null
    /// （既定サイズで中央に開く）。
    /// </summary>
    internal MediaViewerSavedPlacement? MediaViewerPlacement
        => _settings.RememberWindowBounds
            ? new MediaViewerSavedPlacement(
                _settings.ViewerWindowWidth,
                _settings.ViewerWindowHeight,
                _settings.ViewerWindowX,
                _settings.ViewerWindowY,
                _settings.ViewerWindowMaximized)
            : null;

    /// <summary>
    /// ビューアーを閉じるときのサイズ・位置・最大化の保存。
    /// 「ウィンドウのサイズと位置を保存する」が OFF なら何もしない。
    /// </summary>
    public void SaveMediaViewerBounds(double width, double height, int x, int y, bool maximized)
    {
        if (!_settings.RememberWindowBounds)
        {
            return;
        }

        _settings.ViewerWindowWidth = width;
        _settings.ViewerWindowHeight = height;
        _settings.ViewerWindowX = x;
        _settings.ViewerWindowY = y;
        _settings.ViewerWindowMaximized = maximized;
        SaveSettings();
    }

    /// <summary>
    /// ダブルクリックを別ウィンドウのビューアーで受けるか。設定が ON の種類の画像・動画だけ true
    /// （フォルダーは除く）。Kiriha の中だけの動作で、Windows の関連付けには触らない
    /// （関連付けを取ると、他のアプリで開きたいファイルまで奪ってしまうため）。
    /// </summary>
    public bool ShouldOpenInViewer(FileSystemEntry entry)
        => !entry.IsDirectory
           && ((OptOpenImagesInGallery && TabViewModel.IsGalleryImage(entry.FullPath))
               || (OptOpenVideosInGallery && TabViewModel.IsGalleryVideo(entry.FullPath)));

    // ===== タブ操作（Chrome 互換） =====

    /// <summary>指定パスを新しいタブで開く（サイドバー / お気に入りの中クリックなど）。</summary>
    public void OpenInNewTab(string path)
    {
        // 利用者が開いたタブなので、アクセス拒否の確認を出せるよう印を付ける（復元・背景のタブは付けない）。
        var tab = AddTab(path, pinned: false, openedByUser: true);
        SelectedTab = tab;
    }

    /// <summary>固定タブの階層を維持したまま、移動先を選択状態の通常タブとして開く。</summary>
    private void OpenPinnedNavigationInNewTab(TabNavigationRequest request)
    {
        var tab = AddTab(request.Path, pinned: false, navigationRequest: request, openedByUser: true);
        SelectedTab = tab;
    }

    /// <summary>バックグラウンドの新しいタブで開く（Chrome の中クリックと同じく選択を移さない）。</summary>
    public void OpenInNewTabBackground(string path) => AddTab(path, pinned: false);

    /// <summary>最近閉じたタブの一覧（新しい順、最大 10 件）。</summary>
    public IReadOnlyList<string> ClosedTabPaths => _closedTabPaths.Take(10).ToList();

    /// <summary>「最近閉じたタブ」メニューから特定のパスを開き直す。</summary>
    public void ReopenClosedPath(string path)
    {
        var list = _closedTabPaths.ToList();
        if (list.Remove(path))
        {
            _closedTabPaths.Clear();
            for (var i = list.Count - 1; i >= 0; i--)
            {
                _closedTabPaths.Push(list[i]);
            }
        }

        OpenInNewTab(path);
    }

    /// <summary>タブを上下に 1 つ移動する（Ctrl+Shift+PgUp/PgDn）。</summary>
    public void MoveSelectedTab(int direction)
    {
        if (SelectedTab is { } tab)
        {
            MoveTab(tab, Tabs.IndexOf(tab) + direction);
        }
    }

    /// <summary>ウィンドウのアクティブ化で全タブの貼り付け活性を再評価する。</summary>
    public void NotifyClipboardChanged()
    {
        foreach (var tab in Tabs)
        {
            tab.NotifyClipboardChanged();
        }
    }

    /// <summary>「新しいタブを下に開く」。</summary>
    public void NewTabToRight(TabViewModel anchor)
    {
        var tab = AddTab(NewTabPath, pinned: false);
        var index = Tabs.IndexOf(anchor);
        Tabs.Move(Tabs.IndexOf(tab), Math.Min(Math.Max(index + 1, Tabs.Count(t => t.IsPinned)), Tabs.Count - 1));
        SelectedTab = tab;
    }

    /// <summary>次 / 前のタブへ切り替える（Ctrl+Tab / Ctrl+Shift+Tab）。</summary>
    public void SelectAdjacentTab(int direction)
    {
        if (Tabs.Count == 0 || SelectedTab is null)
        {
            return;
        }

        var index = (Tabs.IndexOf(SelectedTab) + direction + Tabs.Count) % Tabs.Count;
        SelectedTab = Tabs[index];
    }

    /// <summary>タブを複製する。</summary>
    public void DuplicateTab(TabViewModel source)
    {
        if (source.IsSettingsTab)
        {
            return;
        }

        var tab = AddTab(source.CurrentPath, pinned: false);
        var index = Tabs.IndexOf(source);
        Tabs.Move(Tabs.IndexOf(tab), Math.Min(Math.Max(index + 1, Tabs.Count(t => t.IsPinned)), Tabs.Count - 1));
        SelectedTab = tab;
    }

    /// <summary>下側のタブを閉じる（固定タブは残す）。</summary>
    public void CloseTabsToRight(TabViewModel anchor)
    {
        var index = Tabs.IndexOf(anchor);
        foreach (var tab in Tabs.Skip(index + 1).Where(t => !t.IsPinned).ToList())
        {
            CloseTab(tab);
        }
    }

    /// <summary>他のタブを閉じる（固定タブは残す）。</summary>
    public void CloseOtherTabs(TabViewModel keep)
    {
        foreach (var tab in Tabs.Where(t => t != keep && !t.IsPinned).ToList())
        {
            CloseTab(tab);
        }

        SelectedTab = keep;
    }

    /// <summary>タブのドラッグ並べ替え（固定 / 非固定の境界を越えない）。</summary>
    public void MoveTab(TabViewModel tab, int targetIndex)
    {
        var from = Tabs.IndexOf(tab);
        var target = ResolveTabMoveTarget(from, targetIndex, Tabs.Count, Tabs.Count(t => t.IsPinned), tab.IsPinned);
        if (target < 0)
        {
            return;
        }

        MoveTabPreservingSelection(from, target);

        if (tab.IsPinned)
        {
            SavePinned();
        }
    }

    /// <summary>タブの移動先を、固定 / 非固定の境界を越えない位置へ丸める。動かさないなら -1。
    /// テストから直接叩けるよう internal static にしてある。</summary>
    internal static int ResolveTabMoveTarget(int from, int targetIndex, int tabCount, int pinnedCount, bool isPinned)
    {
        if (from < 0 || targetIndex < 0 || targetIndex >= tabCount || from == targetIndex)
        {
            return -1;
        }

        if (isPinned && targetIndex >= pinnedCount)
        {
            targetIndex = pinnedCount - 1;
        }
        else if (!isPinned && targetIndex < pinnedCount)
        {
            targetIndex = pinnedCount;
        }

        return from == targetIndex ? -1 : targetIndex;
    }

    /// <summary>フォルダー群を指定位置へ新しいタブとして開いて選択する（タブバーへのドロップ用）。
    /// 固定タブブロックより前には挿入しない。</summary>
    public async Task OpenFolderTabsAtAsync(IEnumerable<string> paths, int index)
    {
        var snapshot = paths.ToArray();
        var folders = await Task.Run(() => FilterExistingFolderPaths(snapshot));
        OpenFolderTabsAtCore(folders, index);
    }

    private void OpenFolderTabsAtCore(IReadOnlyList<string> paths, int index)
    {
        var pinnedCount = Tabs.Count(t => t.IsPinned);
        index = Math.Clamp(index, pinnedCount, Tabs.Count);
        foreach (var path in paths)
        {
            var tab = AddTab(path, pinned: false);
            MoveTab(tab, Math.Min(index, Tabs.Count - 1));
            SelectedTab = tab;
            index = Tabs.IndexOf(tab) + 1;
        }
    }

    internal static List<string> FilterExistingFolderPaths(IEnumerable<string> paths)
        => NormalizeShellPaths(paths)
            .Where(path => !IsShareDenied(path) && Directory.Exists(path))
            .Distinct(WindowsPathIdentity.Instance)
            .ToList();

    /// <summary>選択したフォルダー群をまとめて末尾のタブとして開く（ファイル一覧の右クリック用）。
    /// 開いた順に並べ、最後の 1 つを選択状態にする。</summary>
    public void OpenFolderTabs(IEnumerable<string> paths)
    {
        TabViewModel? last = null;
        foreach (var path in NormalizeShellPaths(paths))
        {
            last = AddTab(path, pinned: false);
        }

        if (last is not null)
        {
            SelectedTab = last;
        }
    }

    /// <summary>選択したフォルダー群を固定タブとして追加する（ファイル一覧の右クリック用）。
    /// 固定タブは「そこに常駐させて後から参照する」ための置き場なので、開いても選択は移さない
    /// （今の作業タブから離れず、複数まとめて固定しても最後の 1 つへ飛ばされない）。
    /// AddTab の pinned 指定で固定ブロックへの並べ替えがタブごとに走り、固定タブ一覧の保存は
    /// 最後に 1 回だけ明示的に行う（1 件も追加しなかったときは保存しない）。</summary>
    public void PinFolderTabs(IEnumerable<string> paths)
    {
        var added = false;
        foreach (var path in NormalizeShellPaths(paths))
        {
            AddTab(path, pinned: true, savePinned: false);
            added = true;
        }

        if (added)
        {
            SavePinned();
        }
    }

    /// <summary>Explorer または二重起動から渡されたパスを新しいタブで開く。
    /// ファイルなら TabViewModel が親フォルダーを開き、その項目を選択する。
    /// <c>kiriha C:</c> のようなドライブ相対表記は、エクスプローラー同様ドライブ直下として扱う
    /// （素の <see cref="Path.GetFullPath(string)"/> だとインストール先が開いてしまう。
    /// <see cref="WindowsPathIdentity.ExpandDriveRelative"/> 参照）。</summary>
    public bool OpenShellPaths(IEnumerable<string> paths)
    {
        var opened = false;
        foreach (var path in NormalizeShellPaths(paths))
        {
            SelectedTab = AddTab(path, pinned: false);
            opened = true;
        }

        return opened;
    }

    private void OnIconThemeChanged()
    {
        if (Options.IconSet != FileIconSet.Material) return;
        RefreshSidebar();
        RefreshTreeIcons();
        _ = RefreshBookmarkIconsAsync();
        foreach (var tab in Tabs) tab.RefreshThemeIcons();
    }

    private void OnLocalizationChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(MlModelStatusText));
        OnPropertyChanged(nameof(MlLendStatusText));
        RefreshMlComputers();
        OnPropertyChanged(nameof(OptDefaultFolderAppStatus));
        RefreshNewFileItemsLocale();
        FolderViewResetMessage = "";
        _ = WindowsIntegrationService.RefreshMenuLabelAsync();
        // SidebarItem の見出し・名称・ツールチップは C# で生成済みの文字列なので、
        // DynamicResource と違って辞書交換だけでは変わらない。現在の言語で再構築する。
        RefreshSidebar();
    }

    /// <summary>起動・DnD・一括操作のパスを I/O 無しで正規化する。存在確認は各タブの
    /// NavigateToAsync がバックグラウンドで行い、消失済みなら PC へフォールバックする。</summary>
    private static IEnumerable<string> NormalizeShellPaths(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (WindowsPathIdentity.TryNormalizeShellPath(path, out var normalized))
            {
                yield return normalized;
            }
        }
    }

    /// <summary>タブ右クリックに追加した一括管理操作を実行する。</summary>
    public void ExecuteTabManagement(string actionId, TabViewModel anchor)
    {
        if (!Tabs.Contains(anchor)) return;
        var index = Tabs.IndexOf(anchor);
        var normal = Tabs.Where(t => !t.IsSettingsTab).ToList();
        switch (actionId)
        {
            case "tab.close-left":
                foreach (var tab in Tabs.Take(index).Where(t => !t.IsPinned).ToList()) CloseTab(tab);
                break;
            case "tab.close-duplicates":
                foreach (var group in normal.GroupBy(t => t.CurrentPath, WindowsPathIdentity.Instance))
                    foreach (var tab in group.Skip(1).Where(t => !t.IsPinned).ToList()) CloseTab(tab);
                break;
            case "tab.close-unpinned":
                foreach (var tab in normal.Where(t => !t.IsPinned).ToList()) CloseTab(tab);
                break;
            case "tab.pin-all": SetPinned(normal, true); break;
            case "tab.unpin-all": SetPinned(normal, false); break;
            case "tab.pin-left": SetPinned(Tabs.Take(index).Where(t => !t.IsSettingsTab).ToList(), true); break;
            case "tab.pin-right": SetPinned(Tabs.Skip(index + 1).Where(t => !t.IsSettingsTab).ToList(), true); break;
            case "tab.reload-all": RefreshTabs(normal); break;
            case "tab.reload-left": RefreshTabs(Tabs.Take(index)); break;
            case "tab.reload-right": RefreshTabs(Tabs.Skip(index + 1)); break;
            case "tab.move-first": MoveTab(anchor, anchor.IsPinned ? 0 : Tabs.Count(t => t.IsPinned)); break;
            case "tab.move-last": MoveTab(anchor, anchor.IsPinned ? Math.Max(0, Tabs.Count(t => t.IsPinned) - 1) : Tabs.Count - 1); break;
            // 並べ替え 3 種はタブ一覧下部のボタン（RelayCommand）と同じ本体を使う。
            // どちらも「設定タブを除く全タブ」を同じ比較子で並べるので、定義を 1 か所に保つ。
            case "tab.sort-title": SortTabsByName(); break;
            case "tab.sort-path": SortTabsByPath(); break;
            case "tab.reverse": ReverseTabOrder(); break;
            case "tab.open-parent":
                if (anchor.CurrentPath != FileSystemService.ComputerPath && Directory.GetParent(anchor.CurrentPath) is { } parent)
                    OpenInNewTab(parent.FullName);
                break;
            default:
                // ContextActionCatalog の起動時検証はカタログ内部の整合性しか見ないため、
                // カタログ→ハンドラーの対応漏れ（ID 追加・リネーム時の直し忘れ）はここで検出する
                Logger.Log($"未対応のタブ操作 ID です: {actionId}", LogLevel.Warning);
                break;
        }
    }

    /// <summary>タブ一覧下部の並べ替えボタン用。固定タブ・通常タブそれぞれのブロック内で名前順に並べる。</summary>
    [RelayCommand]
    private void SortTabsByName()
        => ReorderTabs(Tabs.Where(t => !t.IsSettingsTab)
            .OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList());

    /// <summary>同じくパス順。同じ親フォルダーのタブが隣り合うので、階層で揃えたいときはこちら。</summary>
    [RelayCommand]
    private void SortTabsByPath()
        => ReorderTabs(Tabs.Where(t => !t.IsSettingsTab)
            .OrderBy(t => t.CurrentPath, StringComparer.OrdinalIgnoreCase)
            .ToList());

    /// <summary>並び順の反転。並べ替えた直後に押せば降順になる。</summary>
    [RelayCommand]
    private void ReverseTabOrder()
        => ReorderTabs(Tabs.Where(t => !t.IsSettingsTab).Reverse().ToList());

    private static void RefreshTabs(IEnumerable<TabViewModel> tabs)
    {
        foreach (var tab in tabs.Where(t => !t.IsSettingsTab).ToList()) tab.RefreshCommand.Execute(null);
    }

    private void SetPinned(IEnumerable<TabViewModel> tabs, bool pinned)
    {
        // 解除したタブは固定の並びの直後へ移るので、後ろから解除すると元の順が保たれる。
        var targets = pinned ? tabs.ToList() : tabs.Reverse().ToList();
        _isPinningTabs = true;
        try
        {
            foreach (var tab in targets) tab.IsPinned = pinned;
        }
        finally
        {
            _isPinningTabs = false;
            SavePinned();
        }
    }

    /// <summary>まとめて固定・解除する間は、保存を最後の 1 回にする。</summary>
    private bool _isPinningTabs;

    /// <summary>並べ替えの本体。固定タブと通常タブはそれぞれのブロック内だけで並び替え、
    /// ブロックの境界（固定タブが必ず上）は動かさない。
    /// 設定タブは並べ替えの対象外（パスも表示名の意味も他のタブと違う）だが、
    /// 固定されているなら固定ブロックの末尾に残す。ここを一律で全体の末尾へ送ると、
    /// 固定した設定タブが並べ替えのたびに固定ブロックから弾き出されてしまう。</summary>
    private void ReorderTabs(IEnumerable<TabViewModel> ordered)
    {
        var orderedList = ordered.ToList();
        var settingsTabs = Tabs.Where(t => t.IsSettingsTab).ToList();
        var pinned = orderedList.Where(t => t.IsPinned)
            .Concat(settingsTabs.Where(t => t.IsPinned))
            .ToList();
        var unpinned = orderedList.Where(t => !t.IsPinned)
            .Concat(settingsTabs.Where(t => !t.IsPinned))
            .ToList();
        var target = pinned.Concat(unpinned).ToList();
        for (var i = 0; i < target.Count; i++)
        {
            var current = Tabs.IndexOf(target[i]);
            if (current != i) MoveTabPreservingSelection(current, i);
        }
        SavePinned();
    }

    // ===== サイドバー =====

    /// <summary>クイックアクセスのピン留め変更後などに左ペインを再構築する。</summary>
    public void RefreshSidebar()
        => _ = RefreshSidebarAsync();

    /// <summary>クイックアクセス内の現在の表示位置へパスを置き、順序を保存する。
    /// Windows Shell の反映を待つ間も行が即座に見えるよう、未表示なら仮の行を追加する。</summary>
    public void PlaceQuickAccessPath(string path, int insertionIndex)
    {
        var currentPaths = SidebarItems.OfType<SidebarLink>()
            .Where(link => link.IsQuickAccess)
            .Select(link => link.Path)
            .ToList();
        var ordered = ReorderQuickAccessPaths(currentPaths, path, insertionIndex);
        _settings.QuickAccessOrder = ordered;
        SaveSettings();

        var link = SidebarItems.OfType<SidebarLink>()
            .FirstOrDefault(item => item.IsQuickAccess && WindowsPathIdentity.Instance.Equals(item.Path, path));
        var quickHeaderIndex = SidebarItems
            .Select((item, index) => (item, index))
            .FirstOrDefault(pair => pair.item is SidebarHeader).index;
        var desiredIndex = ordered.FindIndex(item => WindowsPathIdentity.Instance.Equals(item, path));
        var collectionIndex = quickHeaderIndex + 1 + desiredIndex;

        if (link is null)
        {
            SidebarItems.Insert(collectionIndex, new SidebarLink
            {
                Name = QuickAccessDisplayName(path),
                Path = path,
                Icon = IconFor(path),
                IsQuickAccess = true,
                Tooltip = path,
            });
            return;
        }

        var oldIndex = SidebarItems.IndexOf(link);
        if (oldIndex != collectionIndex)
        {
            SidebarItems.Move(oldIndex, collectionIndex);
        }
    }

    /// <summary>ピン留め解除の成功を一覧と保存順へ即座に反映する。</summary>
    public void RemoveQuickAccessPath(string path)
    {
        _settings.QuickAccessOrder.RemoveAll(item => WindowsPathIdentity.Instance.Equals(item, path));
        SaveSettings();
        // 反映待ちのピン留めを残すと、次の再構築で行が戻る
        _pendingQuickAccess.Remove(path);

        var link = SidebarItems.OfType<SidebarLink>()
            .FirstOrDefault(item => item.IsQuickAccess && WindowsPathIdentity.Instance.Equals(item.Path, path));
        if (link is null)
        {
            return;
        }

        if (link is { OwnsIconImage: true, IconImage: Avalonia.Media.Imaging.Bitmap bitmap })
        {
            bitmap.Dispose();
        }
        SidebarItems.Remove(link);
    }

    /// <summary>現在の表示にまだ無いパスだけを、入力順と大小文字を保って返す。</summary>
    public List<string> GetNewQuickAccessPaths(IEnumerable<string> paths)
        => SelectNewQuickAccessPaths(
            SidebarItems.OfType<SidebarLink>()
                .Where(link => link.IsQuickAccess)
                .Select(link => link.Path),
            paths);

    internal static List<string> SelectNewQuickAccessPaths(
        IEnumerable<string> currentPaths,
        IEnumerable<string> candidatePaths)
    {
        var seen = currentPaths.ToHashSet(WindowsPathIdentity.Instance);
        var result = new List<string>();
        foreach (var path in candidatePaths)
        {
            if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
            {
                result.Add(path);
            }
        }

        return result;
    }

    /// <summary>既存パスの移動と新規パスの挿入を、同じ境界インデックス規則で解決する。</summary>
    internal static List<string> ReorderQuickAccessPaths(
        IReadOnlyList<string> currentPaths,
        string path,
        int insertionIndex)
    {
        var result = currentPaths.ToList();
        var oldIndex = result.FindIndex(item => WindowsPathIdentity.Instance.Equals(item, path));
        insertionIndex = Math.Clamp(insertionIndex, 0, result.Count);
        if (oldIndex >= 0)
        {
            result.RemoveAt(oldIndex);
            if (oldIndex < insertionIndex)
            {
                insertionIndex--;
            }
        }

        result.Insert(Math.Clamp(insertionIndex, 0, result.Count), path);
        return result;
    }

    /// <summary>Windows 側の項目集合を保ちつつ、Kiriha で保存したパスだけを保存順へ戻す。</summary>
    internal static List<(string Name, string Path)> OrderQuickAccessFolders(
        IReadOnlyList<(string Name, string Path)> folders,
        IReadOnlyList<string> preferredOrder)
    {
        var remaining = new Dictionary<string, (string Name, string Path)>(WindowsPathIdentity.Instance);
        foreach (var folder in folders)
        {
            remaining.TryAdd(folder.Path, folder);
        }

        var result = new List<(string Name, string Path)>(remaining.Count);
        foreach (var path in preferredOrder)
        {
            if (remaining.Remove(path, out var folder))
            {
                result.Add(folder);
            }
        }

        foreach (var folder in folders)
        {
            if (remaining.Remove(folder.Path, out var value))
            {
                result.Add(value);
            }
        }

        return result;
    }

    private static string QuickAccessDisplayName(string path)
        => Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            is { Length: > 0 } name ? name : path;

    /// <summary>連続呼び出し時に古い結果が新しい結果を上書きしないための世代番号。</summary>
    private int _sidebarRefreshGeneration;

    public Task RefreshSidebarAsync()
        => RefreshSidebarAsync(awaitShell: false);

    /// <summary>Shell verb の反映完了を待ってから再列挙する。期限内に反映されなくても、
    /// 成功済みの操作結果を一覧から消さないよう期待状態を最終スナップショットへ補う。</summary>
    public Task RefreshSidebarAfterQuickAccessChangeAsync(string path, bool expectedPresent)
        => RefreshSidebarAfterQuickAccessChangeAsync([path], expectedPresent);

    /// <summary>複数選択の Shell verb も全対象が反映されるまで待ち、未反映分をまとめて補正する。</summary>
    public Task RefreshSidebarAfterQuickAccessChangeAsync(
        IEnumerable<string> paths,
        bool expectedPresent)
    {
        var added = false;
        foreach (var path in paths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            // 同じパスの逆の操作は、後の方で置き換える
            _pendingQuickAccess[path] = new PendingQuickAccess(expectedPresent);
            added = true;
        }

        return RefreshSidebarAsync(awaitShell: added);
    }

    /// <summary>Shell への反映をまだ確かめていないピン留め・解除。後から始まった再構築にも引き継ぐ。</summary>
    private readonly Dictionary<string, PendingQuickAccess> _pendingQuickAccess = new(WindowsPathIdentity.Instance);

    /// <summary>反映を確かめられないまま補い続ける再構築の回数。</summary>
    private const int PendingQuickAccessLimit = 5;

    private sealed class PendingQuickAccess(bool expectedPresent)
    {
        public bool ExpectedPresent { get; } = expectedPresent;

        public int Waited { get; set; }
    }

    private async Task RefreshSidebarAsync(bool awaitShell)
    {
        // クイックアクセス列挙とドライブ列挙（DriveInfo.IsReady / 空き容量は切断中の
        // ネットワークドライブでブロックしうる）をまとめてバックグラウンドで取得してから再構築する。
        var generation = ++_sidebarRefreshGeneration;
        var iconSet = Options.IconSet;
        var preferLight = iconSet == FileIconSet.Material && MaterialIconService.IsLightTheme();
        var pending = _pendingQuickAccess.ToArray();
        var expected = pending.GroupBy(item => item.Value.ExpectedPresent, item => item.Key)
            .Select(group => (Present: group.Key, Paths: group.ToArray()))
            .ToArray();
        var (snapshot, reflected, drives, icons) = await Task.Run(() =>
        {
            var snap = QuickAccessService.GetSnapshot();
            if (awaitShell)
            {
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    if (!snap.IsLive
                        || expected.All(e => QuickAccessExpectationSatisfied(snap.Folders, e.Paths, e.Present)))
                    {
                        break;
                    }

                    Thread.Sleep(50 * (attempt + 1));
                    snap = QuickAccessService.GetSnapshot();
                }
            }

            var confirmed = snap.IsLive
                ? pending.Where(item => QuickAccessExpectationSatisfied(snap.Folders, [item.Key], item.Value.ExpectedPresent))
                    .Select(item => item.Key)
                    .ToHashSet(WindowsPathIdentity.Instance)
                : [];
            foreach (var e in expected) ApplyQuickAccessExpectation(snap.Folders, e.Paths, e.Present);

            var driveList = GetDriveDisplays();
            return (snap, confirmed, driveList, BuildSidebarIconImages(snap, driveList, iconSet, preferLight));
        });

        // 並走した新しい呼び出しがある場合、こちらの（古い）結果は適用せず破棄する
        if (generation != _sidebarRefreshGeneration)
        {
            foreach (var image in icons.Values)
            {
                if (iconSet == FileIconSet.Windows && image is Avalonia.Media.Imaging.Bitmap stale) stale.Dispose();
            }
            return;
        }

        foreach (var (path, item) in pending)
        {
            if (reflected.Contains(path) || ++item.Waited >= PendingQuickAccessLimit)
            {
                _pendingQuickAccess.Remove(path);
            }
        }

        // 待つ間の並べ替えを失わないよう、順序は反映する時点のものを使う
        snapshot = snapshot with { Folders = OrderQuickAccessFolders(snapshot.Folders, _settings.QuickAccessOrder) };

        // Windows Shell アイコンはこちらが所有しているため、旧項目の分を解放してから差し替える
        foreach (var link in SidebarItems.OfType<SidebarLink>())
        {
            if (link is { OwnsIconImage: true, IconImage: Avalonia.Media.Imaging.Bitmap bitmap }) bitmap.Dispose();
        }

        SidebarItems.Clear();
        BuildSidebar(snapshot, drives, icons, ownsIcons: iconSet == FileIconSet.Windows);
    }

    internal static bool QuickAccessExpectationSatisfied(
        IReadOnlyList<(string Name, string Path)> folders,
        IReadOnlyList<string> paths,
        bool expectedPresent)
    {
        if (paths.Count == 0) return true;
        if (folders.Count == 0) return !expectedPresent;

        // 単一対象は索引を作らず短絡走査し、複数対象だけ一度の索引化で照合する。
        if (paths.Count == 1)
        {
            foreach (var folder in folders)
            {
                if (WindowsPathIdentity.Instance.Equals(folder.Path, paths[0])) return expectedPresent;
            }

            return !expectedPresent;
        }

        var folderPaths = new HashSet<string>(WindowsPathIdentity.Instance);
        foreach (var folder in folders) folderPaths.Add(folder.Path);
        foreach (var path in paths)
        {
            if (folderPaths.Contains(path) != expectedPresent) return false;
        }

        return true;
    }

    internal static void ApplyQuickAccessExpectation(
        List<(string Name, string Path)> folders,
        IReadOnlyList<string> paths,
        bool expectedPresent)
    {
        foreach (var path in paths.Distinct(WindowsPathIdentity.Instance))
        {
            var index = folders.FindIndex(folder =>
                WindowsPathIdentity.Instance.Equals(folder.Path, path));
            if (expectedPresent && index < 0)
            {
                folders.Add((QuickAccessDisplayName(path), path));
            }
            else if (!expectedPresent && index >= 0)
            {
                folders.RemoveAt(index);
            }
        }
    }

    /// <summary>サイドバー項目のパス→画像アイコン対応表を、現在のアイコンセット設定で構築する。</summary>
    internal static Dictionary<string, Avalonia.Media.IImage> BuildSidebarIconImages(
        QuickAccessService.Snapshot quickAccess,
        IReadOnlyList<DriveDisplay> drives,
        FileIconSet iconSet,
        bool preferLight)
    {
        var icons = new Dictionary<string, Avalonia.Media.IImage>(WindowsPathIdentity.Instance);
        if (iconSet == FileIconSet.Original)
        {
            return icons;
        }

        void Add(string path, string name, bool isDirectory)
        {
            if (path.Length == 0 || icons.ContainsKey(path))
            {
                return;
            }

            Avalonia.Media.IImage? image;
            if (iconSet == FileIconSet.Windows)
            {
                image = IsShareDenied(path) ? null : ShellThumbnailService.TryGetIcon(path, 32, isDirectory);
            }
            else
            {
                var key = MaterialIconService.ResolveIconKey(name, isDirectory, preferLight);
                image = key.Length > 0 ? MaterialIconService.GetImage(key) : null;
            }

            if (image is not null)
            {
                icons[path] = image;
            }
        }

        foreach (var (name, path) in quickAccess.Folders) Add(path, name, isDirectory: true);
        foreach (var (name, path) in quickAccess.RecentFiles) Add(path, name, isDirectory: false);
        if (iconSet == FileIconSet.Windows)
        {
            // ドライブとごみ箱の Shell アイコンはエクスプローラー同等。Material には対応アイコンが無いため絵文字のまま
            foreach (var drive in drives) Add(drive.Path, drive.Name, isDirectory: true);
            Add("shell:RecycleBinFolder", LocalizationService.Text("Text.Sidebar.RecycleBin"), isDirectory: true);
        }

        return icons;
    }

    /// <summary>左ペインに並べるドライブ情報。DriveInfo へのアクセスは UI スレッドをブロックしうるため
    /// 必ずバックグラウンドスレッドで生成し、この不変データだけを UI スレッドへ渡す。</summary>
    internal readonly record struct DriveDisplay(string Name, string Path, string Tooltip);

    private static List<DriveDisplay> GetDriveDisplays()
    {
        var result = new List<DriveDisplay>();
        // 列挙も容量取得もドライブ単位で失敗を隔離する（PC ビューの GetEntries と同じ契約）。
        // ここは Task.Run の中なので、1 台の例外を漏らすとサイドバー更新ごと落ちて未観測例外になる。
        foreach (var drive in FileSystemService.GetReadyDrives())
        {
            try
            {
                result.Add(new DriveDisplay(
                    FileSystemService.GetDriveLabel(drive),
                    drive.RootDirectory.FullName,
                    FileSystemService.GetDriveSpace(drive).SizeText));
            }
            catch (Exception ex)
            {
                Logger.LogException($"ドライブをサイドバーに追加できませんでした: {drive.Name}", ex);
            }
        }

        return result;
    }

    private void BuildSidebar(
        QuickAccessService.Snapshot quickAccess,
        IReadOnlyList<DriveDisplay> drives,
        Dictionary<string, Avalonia.Media.IImage> icons,
        bool ownsIcons)
    {
        SidebarItems.Add(new SidebarHeader { Title = LocalizationService.Text("Text.Sidebar.QuickAccess") });
        // 特殊フォルダーの解決は構築 1 回につき 1 度だけ行い、各行ではそれを引く
        var specialFolderIcons = ResolveSpecialFolderIcons();
        foreach (var (name, path) in quickAccess.Folders)
        {
            SidebarItems.Add(new SidebarLink
            {
                Name = name,
                Path = path,
                Icon = IconFor(path, specialFolderIcons),
                IconImage = icons.GetValueOrDefault(path),
                OwnsIconImage = ownsIcons,
                IsQuickAccess = true,
                Tooltip = path,
            });
        }

        SidebarItems.Add(new SidebarHeader { Title = "PC" });
        SidebarItems.Add(new SidebarLink { Name = "PC", Path = FileSystemService.ComputerPath, Icon = "🖥", Tooltip = LocalizationService.Text("Text.Sidebar.Drives") });
        foreach (var drive in drives)
        {
            SidebarItems.Add(new SidebarLink
            {
                Name = drive.Name,
                Path = drive.Path,
                Icon = "💾",
                IconImage = icons.GetValueOrDefault(drive.Path),
                OwnsIconImage = ownsIcons,
                Tooltip = drive.Tooltip,
            });
        }

        SidebarItems.Add(new SidebarLink
        {
            Name = LocalizationService.Text("Text.Sidebar.RecycleBin"),
            Path = "shell:RecycleBinFolder",
            Icon = "🗑",
            IconImage = icons.GetValueOrDefault("shell:RecycleBinFolder"),
            OwnsIconImage = ownsIcons,
            IsShellCommand = true,
            Tooltip = LocalizationService.Text("Text.Sidebar.RecycleBinTip"),
        });

        // 最近使用したファイル（クイックアクセスの列挙から。エクスプローラーのホーム相当）
        var recent = quickAccess.RecentFiles;
        if (recent.Count > 0)
        {
            SidebarItems.Add(new SidebarHeader { Title = LocalizationService.Text("Text.Sidebar.RecentFiles") });
            foreach (var (name, path) in recent)
            {
                SidebarItems.Add(new SidebarLink
                {
                    Name = name,
                    Path = path,
                    Icon = "🕒",
                    IconImage = icons.GetValueOrDefault(path),
                    OwnsIconImage = ownsIcons,
                    IsFile = true,
                    Tooltip = path,
                });
            }
        }
    }

    private static string IconFor(string path) => IconFor(path, ResolveSpecialFolderIcons());

    /// <summary>
    /// 特殊フォルダーのパスと絵文字アイコンの対応を、判定順（デスクトップ → ダウンロード → ドキュメント →
    /// ピクチャ → ミュージック → ビデオ）に並べて返す。<see cref="BuildSidebar"/> では構築 1 回につき 1 度だけ作り、
    /// クイックアクセスの各行で使い回す（行ごとに <see cref="Environment.GetFolderPath(Environment.SpecialFolder)"/> を
    /// 最大 6 回呼ばないため）。既知フォルダーは実行中にユーザーが移動し得るので static にはキャッシュしない。
    /// </summary>
    private static (string Path, string Icon)[] ResolveSpecialFolderIcons()
    {
        // 起動時に UI スレッドで呼ぶので、存在は確かめない（切断中のリダイレクト先で止まる）
        static string Known(Environment.SpecialFolder folder)
            => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

        return
        [
            (Known(Environment.SpecialFolder.Desktop), "🖥"),
            (Path.Combine(Known(Environment.SpecialFolder.UserProfile), "Downloads"), "⬇"),
            (Known(Environment.SpecialFolder.MyDocuments), "📄"),
            (Known(Environment.SpecialFolder.MyPictures), "🖼"),
            (Known(Environment.SpecialFolder.MyMusic), "🎵"),
            (Known(Environment.SpecialFolder.MyVideos), "🎬"),
        ];
    }

    /// <summary>解決済みの特殊フォルダー対応から、先頭一致のアイコンを返す（どれでもなければフォルダー）。</summary>
    private static string IconFor(string path, (string Path, string Icon)[] specialFolders)
    {
        foreach (var (folder, icon) in specialFolders)
        {
            if (WindowsPathIdentity.Instance.Equals(path, folder))
            {
                return icon;
            }
        }

        return "📁";
    }
}
