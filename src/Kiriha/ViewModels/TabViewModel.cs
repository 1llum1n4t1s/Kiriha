using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

// 走査 API 側の FileSystemEntry（ref struct）は、このプロジェクトの Models.FileSystemEntry と名前が
// ぶつかるので別名で使う。
using SysEntry = System.IO.Enumeration.FileSystemEntry;

namespace Kiriha.ViewModels;

/// <summary>並べ替え・列を識別するキーの単一情報源。settings.json にこの名前のまま永続化されるため変更しないこと。
/// XAML の CommandParameter（MainWindow.axaml の並べ替えメニュー等）は文字列リテラルのままなので、
/// 追加時は両方を揃える。</summary>
public static class SortKeys
{
    public const string Name = "Name";
    public const string Modified = "Modified";
    public const string Created = "Created";
    public const string Type = "Type";
    public const string Size = "Size";
    public const string Location = "Location";
}

/// <summary>1 タブ分の状態（現在パス・エントリ一覧・履歴・表示モード・固定状態）を持つ ViewModel。</summary>
public partial class TabViewModel : ObservableObject
{
    private readonly Stack<string> _back = new();
    private readonly Stack<string> _forward = new();
    private object? _historyNavigationOwner;
    private readonly ShellOptions _options;
    private readonly FolderViewSettingsService? _folderViewSettings;

    /// <summary>設定画面で決めた「フォルダーの既定表示」を取り出す（表示設定を保存していない
    /// フォルダーへ移ったときに使う）。ドロップ表示用のタブなど、既定を持たない場合は null。</summary>
    private readonly Func<FolderViewSettings>? _defaultViewSettings;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _filterDebounceCts;
    private bool _isDetached;
    private bool _isApplyingFolderViewSettings;
    private bool _suppressSearchFilter;
    private long _searchGeneration;
    private long _navigationGeneration;
    private long _addressRequestGeneration;
    /// <summary>起動引数のファイルを親フォルダーへ解決し終えるまで、「上へ」が一時的なファイルパスを
    /// 現在地と誤認しないよう待ち合わせる初回ナビゲーション。</summary>
    private readonly Task _initialNavigationTask = Task.CompletedTask;

    /// <summary>初回読み込みの完了を待つための公開口（テスト用）。</summary>
    internal Task InitialNavigationTask => _initialNavigationTask;
    private long _tabIconGeneration;
    private string? _tabIconPath;
    private FileIconSet? _tabIconSet;
    private bool _ownsTabIconImage;

    internal bool IsApplyingFolderViewSettings => _isApplyingFolderViewSettings;

    [ObservableProperty]
    private string _title = "PC";

    /// <summary>タブ行へ出す絵文字アイコン。画像アイコンが無いときのフォールバックでもある。</summary>
    [ObservableProperty]
    private string _tabIcon = "📁";

    /// <summary>選択中のアイコンセットに応じたタブ画像（Material / Windows Shell）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTabIconImage))]
    private IImage? _tabIconImage;

    public bool HasTabIconImage => TabIconImage is not null;

    /// <summary>アドレスバーの編集用テキスト（確定前はナビゲーションに影響しない）。</summary>
    [ObservableProperty]
    private string _pathText = "";

    /// <summary>ステータスバー左側（項目数）。</summary>
    [ObservableProperty]
    private string _statusText = "";

    private string? _statusKey;
    private object?[] _statusArguments = [];
    private bool _isRefreshingStatusText;

    /// <summary>操作エラーは翻訳済み文字列ではなくコードを保持し、言語変更時にも再翻訳する。</summary>
    private sealed record StatusOperationError(int Code);

    /// <summary>操作エラーを表示した時点の <see cref="FileOperationService.OperationSequence"/>。</summary>
    private long _operationErrorSequence = -1;

    internal void SetStatus(string key, params object?[] arguments)
    {
        _statusKey = key;
        _statusArguments = arguments;
        if (arguments.Any(argument => argument is StatusOperationError))
        {
            _operationErrorSequence = FileOperationService.OperationSequence;
        }

        RefreshStatusText();
    }

    internal void SetStatusError(string key, int code)
        => SetStatus(key, new StatusOperationError(code));

    /// <summary>件数（{0}）とエラー（{1}）を 1 つの文にまとめた操作エラーを出す
    /// （完全削除した分と、残りの削除の失敗を、重ねずに伝えるため）。</summary>
    internal void SetStatusError(string key, int count, int code)
        => SetStatus(key, count, new StatusOperationError(code));

    /// <summary>ステータスバーが操作エラー（削除失敗など）を表示中か。</summary>
    internal bool IsShowingOperationError
        => _statusKey is not null && _statusArguments.Any(argument => argument is StatusOperationError);

    /// <summary>表示中の操作エラーが、その後に新しいファイル操作が始まっていない最新の結果か。
    /// 外部変更の読み直しで上書きしないのはこの間だけ。新しい操作が成功して監視の差分だけで
    /// 一覧が更新される経路（右クリックの削除・名前の変更等）では、古いエラーを件数表示へ戻す。
    /// FileOperationService を通らない Shell 独自の動詞（他社製メニュー項目等）は番号を進めないため、
    /// その後は移動・F5・検索・次の操作まで前のエラーが残る。右クリックの削除は Kiriha 側で処理し、
    /// その失敗がメニュー終了直後の再読込で消えないよう、ここでは明示的な消去口を設けていない。</summary>
    private bool IsShowingLatestOperationError
        => IsShowingOperationError && _operationErrorSequence == FileOperationService.OperationSequence;

    private void ShowItemCountStatus(int count, string query)
    {
        if (query.Length == 0)
        {
            SetStatus("Text.Status.ItemCount", count);
        }
        else
        {
            SetStatus("Text.Status.ItemCountFiltered", count, query);
        }
    }

    partial void OnStatusTextChanged(string value)
    {
        if (!_isRefreshingStatusText)
        {
            _statusKey = null;
            _statusArguments = [];
        }
    }

    private void RefreshStatusText()
    {
        if (_statusKey is { } key)
        {
            _isRefreshingStatusText = true;
            try
            {
                StatusText = LocalizationService.Text(key, _statusArguments.Select(argument =>
                    argument is StatusOperationError error ? FormatOpError(error.Code) : argument).ToArray());
            }
            finally
            {
                _isRefreshingStatusText = false;
            }
        }
    }

    /// <summary>ステータスバーの選択情報（「3 個の項目を選択 12.5 KB」）。</summary>
    [ObservableProperty]
    private string _selectionText = "";

    [ObservableProperty]
    private FileSystemEntry? _selectedEntry;

    /// <summary>Chrome のタブ固定に相当。固定タブは現在の階層に固定され、終了時に保存される。</summary>
    [ObservableProperty]
    private bool _isPinned;

    /// <summary>アドレスバーがパンくず表示ではなくテキスト編集中かどうか。</summary>
    [ObservableProperty]
    private bool _isEditingPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsDetailsView), nameof(IsListView), nameof(IsIconsView), nameof(IsTilesView),
        nameof(IconFontSize), nameof(UsesThumbnails),
        nameof(ListOrientation), nameof(IsGalleryView),
        nameof(IsViewExtraLarge), nameof(IsViewLarge), nameof(IsViewMedium),
        nameof(IsViewSmall), nameof(IsViewList), nameof(IsViewDetails), nameof(IsViewTiles),
        nameof(IsViewGallery))]
    private ViewMode _viewMode = ViewMode.Details;

    /// <summary>タブ自身（✕ ボタン / コンテキストメニュー）からの閉じる要求。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>固定タブから別階層へ移動しようとしたとき、新しい通常タブで開く要求。</summary>
    internal event Action<TabNavigationRequest>? PinnedNavigationRequested;

    /// <summary>名前の変更 UI の表示要求（View 側でダイアログを出す）。</summary>
    public event EventHandler<FileSystemEntry>? RenameRequested;

    /// <summary>再読み込み・表示モード切替後に複数選択の復元を View（ListBox 所有側）へ依頼する。
    /// タブは動的に生成・破棄されるため、購読管理が単純な static イベントにしている
    /// （ClipboardFileService.CutStateChanged と同じ方式。購読者は MainWindow 1 つ）。</summary>
    public static event Action<TabViewModel, IReadOnlyList<FileSystemEntry>>? SelectionRestoreRequested;

    /// <summary>一覧の特定行までスクロールする要求。スクロールは ListBox が持つ機能なので View へ委ねる
    /// （SelectionRestoreRequested と同じ理由で static イベント）。</summary>
    public static event Action<TabViewModel, RevealRequest>? RevealEntryRequested;

    /// <summary>クリップボード操作の結果をウィンドウ上のトーストで知らせる要求（購読者は MainWindow 1 つ）。</summary>
    public static event Action<TabViewModel, ToastRequest>? ToastRequested;

    /// <summary>移動・再読み込みが完了して一覧を入れ替えたことの通知。
    /// 一覧の行コンテナが作り直されるとフォーカスを持っていた行ごと消えるため、View 側で
    /// キーボードフォーカスの行き先を立て直す（<see cref="RevealEntryRequested"/> と同じ理由で static）。</summary>
    public static event Action<TabViewModel>? NavigationCompleted;

    /// <summary>手動更新で表示を作り直す前後。View がスクロール位置を保持し、再描画する。</summary>
    public static event Action<TabViewModel>? DisplayRefreshStarting;
    public static event Action<TabViewModel>? DisplayRefreshCompleted;

    /// <summary>ギャラリー表示に入った（true）/ 出た（false）ことの通知。
    /// 入る・出るで表示中のコントロールが丸ごと入れ替わり、フォーカスの行き先が無くなるため
    /// View 側で当て直す。</summary>
    public static event Action<TabViewModel, bool>? GalleryTransitioned;

    /// <summary>削除が使用中エラー（共有違反 / ロック違反）で失敗したとき、ロック中プロセスを閉じて
    /// 削除を続行してよいかの確認要求（購読者は MainWindow 1 つ）。確認ダイアログの結果を非同期で
    /// 待つ必要があるため、他の static イベントと異なり戻り値付きの Func にしている。
    /// 購読者がいない場合（?.Invoke が null）は呼び出し元が従来通りのエラー表示にフォールバックする。
    /// 第一引数はトースト等の他イベントに合わせた名残で、ハンドラーはタブに紐づく情報を使っていない
    /// （確認メッセージはロック中プロセス名だけで組み立つ）。ツリー / お気に入り経由の削除は選択タブを
    /// 持たないことがあるため null を許容する。</summary>
    public static event Func<TabViewModel?, IReadOnlyList<LockingProcessInfo>, Task<bool>>? DeleteLockedByProcessRequested;

    /// <summary>削除の最終結果が失敗で、シェルもエラー UI を出していないとき、利用者へ失敗を知らせる要求
    /// （購読者は MainWindow 1 つ）。引数は表示用のメッセージ全文（対象名とエラーの説明を含む）。
    /// ステータスバーは設定タブ選択中などで見えないことがあるため、ウィンドウ単位のダイアログで伝える。
    /// ダイアログを閉じるまで待つ。購読者がいなければ何もしない（ステータスバーの表示だけが残る）。</summary>
    public static event Func<string, Task>? DeleteFailureReported;

    /// <summary>Shell で削除できない、名前が NUL の項目を、元に戻せない完全削除（Win32）へ進めてよいかの確認要求
    /// （購読者は MainWindow 1 つ）。Shell へ渡す前に呼ぶ。引数は確認メッセージ全文。購読者が「完全に削除」を選んだときだけ
    /// true を返す（既定はキャンセル）。購読者がいなければ確認できないので、何も消さず Shell にも渡さず、
    /// 失敗（<see cref="PermanentDeleteFlow.NulNotDeletedCode"/>）として返す。</summary>
    public static event Func<string, Task<bool>>? PermanentDeleteRequested;

    /// <summary>アクセス拒否のフォルダーを、Explorer と同じく権限を取得して開いてよいかの確認要求
    /// （購読者は MainWindow 1 つ）。引数は対象フォルダーのパス。購読者が「続行」を選んだときだけ true を返す。
    /// 購読者がいなければ確認できないので、従来どおり失敗として表示する。</summary>
    public static event Func<string, Task<bool>>? FolderAccessRequested;

    /// <summary>確認中のフォルダー。同じフォルダーへ確認を重ねて出さないために使う（比較は Windows のパス規則）。</summary>
    private static readonly HashSet<string> FolderAccessPending = new(WindowsPathIdentity.Instance);

    /// <summary>確認の差し替え口（テスト用）。null なら <see cref="FolderAccessRequested"/> を使う。</summary>
    internal Func<string, Task<bool>>? FolderAccessConfirm { get; set; }

    /// <summary>権限付与の差し替え口（テスト用に、UAC・実 ACL 変更を起こさないため）。</summary>
    internal Func<string, Task<FolderAccessGrantResult>> FolderAccessGranter { get; set; }
        = FolderAccessGrant.GrantReadAsync;

    /// <summary>一覧の行を見せる要求。Center が true なら画面中央へ、false なら最小移動で収める。</summary>
    /// <param name="Entry">見せたい行。</param>
    /// <param name="Center">一覧の中央へスクロールするか。</param>
    public readonly record struct RevealRequest(FileSystemEntry Entry, bool Center);

    /// <summary>トーストの表示内容。Label は操作名のチップ、Message は本文。</summary>
    /// <param name="Label">操作名（「コピー」など）。</param>
    /// <param name="Message">結果の説明文。</param>
    public readonly record struct ToastRequest(string Label, string Message);

    private List<FileSystemEntry> _selection = new();
    private readonly HashSet<string> _pendingNewFolderPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _newItemGate = new(1, 1);
    /// <summary>アプリ全体の Ctrl+Z / Ctrl+Y を直列化し、キー連打で履歴を飛ばさない。</summary>
    private static readonly SemaphoreSlim FileHistoryGate = new(1, 1);

    public ObservableCollection<DetailColumnViewModel> DetailColumns { get; }

    /// <summary>現在の複数選択（切り取り / コピー / 削除の対象）。</summary>
    public IReadOnlyList<FileSystemEntry> Selection => _selection;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsSortByName), nameof(IsSortByModified), nameof(IsSortByCreated), nameof(IsSortByType), nameof(IsSortBySize), nameof(IsSortByLocation),
        nameof(NameSortGlyph), nameof(ModifiedSortGlyph), nameof(TypeSortGlyph), nameof(SizeSortGlyph), nameof(CreatedSortGlyph), nameof(LocationSortGlyph))]
    private string _sortKey = SortKeys.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsSortAscending), nameof(IsSortDescending),
        nameof(NameSortGlyph), nameof(ModifiedSortGlyph), nameof(TypeSortGlyph), nameof(SizeSortGlyph), nameof(CreatedSortGlyph), nameof(LocationSortGlyph))]
    private bool _sortAscendingFlag = true;

    /// <summary>実行中・表示中の検索語。アドレスバーに検索語を入力して Enter で設定され、解除すると空に戻る。</summary>
    [ObservableProperty]
    private string _searchText = "";

    /// <summary>サブフォルダーを含む再帰検索の結果を表示中か(詳細表示の「場所」列の表示切替に使う)。
    /// SearchRecursiveAsync が結果を反映する直前に true にする。通常のフォルダー内容へ戻る経路
    /// (ApplyFilter・NavigateToAsync 経由の移動 / 再読み込み)はすべて ApplyFilter を通るため、
    /// そこで false へ戻す一箇所に集約している。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private bool _isSearchResults;

    /// <summary>
    /// 詳細表示の列ヘッダーへ掛ける横方向のずらし（一覧の横スクロールに追従させる）。
    ///
    /// ヘッダーは一覧の外（別の Grid 行）にあるので一覧のスクロールには乗らない。
    /// ギャラリーの拡大縮小と同じ理由で、<c>RenderTransform</c> はビジュアルツリーの外に居て
    /// DataContext を継承しないため、X を個別に Binding しても効かない。ここで組み立てた
    /// Transform をまるごと渡し、値の更新はコードビハインドから <see cref="SetDetailHeaderOffset"/> で行う。
    /// </summary>
    public Transform DetailHeaderTransform { get; }

    private readonly TranslateTransform _detailHeaderTranslate = new();

    private double _detailContentWidth;
    private double _detailPreferredContentWidth;

    /// <summary>詳細表示で列が利用できる横幅（一覧の余白を除いた ScrollViewer の表示幅）。</summary>
    public double DetailContentWidth => _detailContentWidth;

    /// <summary>
    /// 列の実効幅が表示領域を超える場合だけ水平スクロールを有効にする。
    /// Avalonia の Auto は Extent と Viewport が同じでもバーの枠を残すことがあるため、
    /// 余裕がある状態は Hidden ではなく Disabled にしてテンプレートごと無効化する。
    /// </summary>
    public ScrollBarVisibility DetailHorizontalScrollBarVisibility
        => HasDetailHorizontalOverflow ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;

    internal bool HasDetailHorizontalOverflow
        => _detailContentWidth > 0
           && DetailColumns.Where(column => column.IsVisible).Sum(column => column.DisplayWidth)
              - _detailContentWidth > 0.5;

    /// <summary>
    /// 列の描画に使う横幅。固定列を右へ広げたとき、名前列を左へ押し縮めず一覧の横スクロールへ
    /// 逃がせるよう、一時的に Viewport より広くなる。ウィンドウ幅が変わると Viewport へ戻す。
    /// </summary>
    public double DetailLayoutWidth => Math.Max(_detailContentWidth, _detailPreferredContentWidth);

    /// <summary>一覧の横スクロール量をヘッダーへ反映する（コードビハインドの ScrollChanged から）。</summary>
    public void SetDetailHeaderOffset(double offsetX)
        => _detailHeaderTranslate.X = -offsetX;

    /// <summary>一覧の表示幅を実効列幅へ反映する（コードビハインドの ScrollChanged から）。</summary>
    public void SetDetailContentWidth(double width)
    {
        width = Math.Max(0, width);
        if (Math.Abs(_detailContentWidth - width) > 0.1)
        {
            _detailPreferredContentWidth = 0;
            SetProperty(ref _detailContentWidth, width, nameof(DetailContentWidth));
            OnPropertyChanged(nameof(DetailLayoutWidth));
            OnPropertyChanged(nameof(DetailHorizontalScrollBarVisibility));
        }
    }

    /// <summary>
    /// 詳細列をドラッグ量だけ変更する。名前列は星幅なので、Komorebi の DataGrid と同じく
    /// 右側の表示列へ逆向きに幅を受け渡し、一覧全体の充填を保つ。
    /// </summary>
    public void ResizeDetailColumn(DetailColumnViewModel column, double delta)
    {
        if (!double.IsFinite(delta) || Math.Abs(delta) < 0.01 || !DetailColumns.Contains(column))
        {
            return;
        }

        var columnIndex = DetailColumns.IndexOf(column);
        var followingColumns = DetailColumns
            .Skip(columnIndex + 1)
            .Where(candidate => candidate.IsVisible)
            .ToArray();

        if (!column.IsName)
        {
            ResizeFixedDetailColumn(column, delta, followingColumns);
            return;
        }

        var followingFixedColumns = followingColumns
            .Where(candidate => !candidate.IsName)
            .Reverse()
            .ToArray();
        if (followingFixedColumns.Length == 0)
        {
            return;
        }

        var currentDisplayWidth = column.DisplayWidth;
        if (delta < 0)
        {
            var requested = Math.Min(-delta, currentDisplayWidth - column.MinimumWidth);
            var capacity = followingFixedColumns.Sum(candidate =>
                Math.Max(0, DetailColumnViewModel.MaximumWidth - candidate.Width));
            var transferred = Math.Min(requested, capacity);
            if (transferred <= 0)
            {
                return;
            }

            // 余白で伸びている間は保存幅を維持するが、それが新しい表示幅を妨げる場合だけ下げる。
            column.Width = Math.Min(column.Width, currentDisplayWidth - transferred);
            TransferFollowingColumnWidths(followingFixedColumns, transferred, increase: true);
            return;
        }

        var shrinkCapacity = followingFixedColumns.Sum(candidate =>
            Math.Max(0, candidate.Width - candidate.MinimumWidth));
        var grown = Math.Min(delta, shrinkCapacity);
        if (grown <= 0)
        {
            return;
        }

        // 保存幅が表示幅そのものなら、狭いウィンドウでも同じ境界を保てるよう一緒に更新する。
        if (currentDisplayWidth <= column.Width + 0.1)
        {
            column.Width = currentDisplayWidth + grown;
        }

        TransferFollowingColumnWidths(followingFixedColumns, grown, increase: false);
    }

    /// <summary>
    /// 固定列のドラッグ中だけ使った一時的な描画幅を解除する。表示領域に収まる余地があれば
    /// 名前列が残り幅へ戻り、本当に最小幅の合計を超える場合だけ横スクロールが残る。
    /// </summary>
    internal void CompleteDetailColumnResize()
        => SetDetailPreferredContentWidth(0);

    /// <summary>
    /// 固定列の右境界をドラッグ方向へそのまま動かす。右側の固定列と幅を受け渡し、それだけでは
    /// 足りない拡大量は横スクロール可能な描画幅へ逃がすため、左側の名前列は動かない。
    /// </summary>
    private void ResizeFixedDetailColumn(
        DetailColumnViewModel column,
        double delta,
        IReadOnlyList<DetailColumnViewModel> followingColumns)
    {
        // 末尾列の右端は一覧の外縁なので、右側へ幅を受け渡さず従来どおり列単体で調整する。
        if (followingColumns.Count == 0)
        {
            column.Width += delta;
            return;
        }

        var followingFixedColumns = followingColumns
            .Where(candidate => !candidate.IsName)
            .ToArray();
        var nameFollows = followingColumns.FirstOrDefault(candidate => candidate.IsName);

        if (delta > 0)
        {
            var requested = Math.Min(delta, DetailColumnViewModel.MaximumWidth - column.Width);
            if (requested <= 0)
            {
                return;
            }

            var remaining = requested;
            var nameCapacity = nameFollows is null
                ? 0
                : Math.Max(0, nameFollows.DisplayWidth - nameFollows.MinimumWidth);
            var takenFromName = Math.Min(remaining, nameCapacity);
            remaining -= takenFromName;

            var fixedCapacity = followingFixedColumns.Sum(candidate =>
                Math.Max(0, candidate.Width - candidate.MinimumWidth));
            var takenFromFixed = Math.Min(remaining, fixedCapacity);
            remaining -= takenFromFixed;

            // 右側だけでは吸収できない分は一覧の Extent を広げ、名前列の左食い込みを防ぐ。
            if (remaining > 0)
            {
                SetDetailPreferredContentWidth(DetailLayoutWidth + remaining);
            }

            column.Width += requested;
            TransferFollowingColumnWidths(followingFixedColumns, takenFromFixed, increase: false);
            return;
        }

        var shrinkRequested = Math.Min(-delta, column.Width - column.MinimumWidth);
        if (shrinkRequested <= 0)
        {
            return;
        }

        var remainingShrink = shrinkRequested;
        var overflow = Math.Max(0, DetailLayoutWidth - DetailContentWidth);
        var removedFromOverflow = Math.Min(remainingShrink, overflow);
        remainingShrink -= removedFromOverflow;

        var givenToName = nameFollows is null ? 0 : remainingShrink;
        remainingShrink -= givenToName;

        var growCapacity = followingFixedColumns.Sum(candidate =>
            Math.Max(0, DetailColumnViewModel.MaximumWidth - candidate.Width));
        var givenToFixed = Math.Min(remainingShrink, growCapacity);
        var applied = removedFromOverflow + givenToName + givenToFixed;
        if (applied <= 0)
        {
            return;
        }

        if (removedFromOverflow > 0)
        {
            SetDetailPreferredContentWidth(DetailLayoutWidth - removedFromOverflow);
        }

        column.Width -= applied;
        TransferFollowingColumnWidths(followingFixedColumns, givenToFixed, increase: true);
    }

    private void SetDetailPreferredContentWidth(double width)
    {
        width = width <= _detailContentWidth + 0.1 ? 0 : width;
        if (Math.Abs(_detailPreferredContentWidth - width) <= 0.1)
        {
            return;
        }

        _detailPreferredContentWidth = width;
        OnPropertyChanged(nameof(DetailLayoutWidth));
        OnPropertyChanged(nameof(DetailHorizontalScrollBarVisibility));
    }

    private static void TransferFollowingColumnWidths(
        IReadOnlyList<DetailColumnViewModel> columns,
        double amount,
        bool increase)
    {
        var remaining = amount;
        foreach (var column in columns)
        {
            var capacity = increase
                ? Math.Max(0, DetailColumnViewModel.MaximumWidth - column.Width)
                : Math.Max(0, column.Width - column.MinimumWidth);
            var change = Math.Min(remaining, capacity);
            if (change <= 0)
            {
                continue;
            }

            column.Width += increase ? change : -change;
            remaining -= change;
            if (remaining <= 0.01)
            {
                break;
            }
        }
    }

    /// <summary>詳細表示のカラム幅（ヘッダーの Thumb ドラッグで変更）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colNameWidth = AppSettings.DefaultColNameWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colModifiedWidth = AppSettings.DefaultColModifiedWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colTypeWidth = AppSettings.DefaultColTypeWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colSizeWidth = AppSettings.DefaultColSizeWidth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colCreatedWidth = AppSettings.DefaultColCreatedWidth;

    /// <summary>「場所」列（再帰検索結果でだけ表示）の幅。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private double _colLocationWidth = AppSettings.DefaultColLocationWidth;

    /// <summary>列の表示 / 非表示（ヘッダー右クリックで切替、エクスプローラー互換）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private bool _showColModified = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private bool _showColType = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private bool _showColSize = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailHorizontalScrollBarVisibility))]
    private bool _showColCreated;

    /// <summary>ステータスバー右側（選択が 1 件のときだけ出す更新日時）。
    /// 複数選択では日時が一意に決まらないので空にする。</summary>
    [ObservableProperty]
    private string _selectionModifiedText = "";

    /// <summary>コンパクトビュー（行の高さを詰める）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowHeight), nameof(ListRowHeight))]
    private bool _isCompactView;

    // 通常時は Windows 11 エクスプローラーの標準間隔相当、コンパクト時は従来の詰めた行高
    public double RowHeight => IsCompactView ? 24 : 36;

    /// <summary>Windows エクスプローラーの一覧表示に合わせた行高。</summary>
    public double ListRowHeight => IsCompactView ? 18 : 22;

    // ===== プレビューペイン =====

    private bool _previewEnabled;
    private CancellationTokenSource? _previewCts;

    /// <summary>プレビュー画像（画像ファイル選択時）。</summary>
    [ObservableProperty]
    private Bitmap? _previewBitmap;

    /// <summary>プレビュー画像の伸縮方法。表示サイズちょうどで作った 1 枚は
    /// <see cref="Stretch.Fill"/> と明示サイズで「描画先＝画素数」に合わせて 1:1 で描く
    /// （ここで伸縮させると、鮮鋭化した輪郭が描画時の再サンプリングでまた鈍ってしまう）。
    /// それ以外は従来どおり <see cref="Stretch.Uniform"/> で領域へ収める。</summary>
    [ObservableProperty]
    private Stretch _previewStretch = Stretch.Uniform;

    /// <summary>プレビュー画像を描く論理サイズ。NaN は「指定なし（従来どおり領域に収める）」。
    /// ビットマップの DPI 解釈に頼らず、ここで描画先の大きさを直接決める。</summary>
    [ObservableProperty]
    private double _previewDisplayWidth = double.NaN;

    [ObservableProperty]
    private double _previewDisplayHeight = double.NaN;

    /// <summary>プレビューテキスト（テキストファイル選択時の先頭部分）。</summary>
    [ObservableProperty]
    private string _previewText = "";

    /// <summary>プレビュー下部のファイル情報。</summary>
    [ObservableProperty]
    private string _previewInfo = "";

    private static readonly string[] ImageExtensions =
        [".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".ico"];

    // Skia（Bitmap.DecodeToWidth）が対応しない新世代画像は、Explorer と同じく
    // シェルの WIC コーデック経由でサムネイル・プレビューを生成する（コーデック未導入なら従来どおりアイコン表示）。
    private static readonly string[] ShellImageThumbnailExtensions =
        [".jxl", ".avif", ".heic", ".heif"];

    private static readonly string[] RawThumbnailExtensions =
    [
        ".3fr", ".ari", ".arw", ".bay", ".cap", ".cr2", ".cr3", ".crw", ".dcr", ".dcs",
        ".dng", ".drf", ".eip", ".erf", ".fff", ".gpr", ".iiq", ".k25", ".kdc", ".mef",
        ".mos", ".mrw", ".nef", ".nrw", ".orf", ".pef", ".ptx", ".pxn", ".raf", ".raw",
        ".rw2", ".rwl", ".rwz", ".sr2", ".srf", ".srw", ".x3f",
    ];

    private static readonly string[] TextExtensions =
        [".txt", ".md", ".log", ".json", ".xml", ".yaml", ".yml", ".ini", ".cs", ".js", ".ts", ".py", ".html", ".css", ".csv", ".bat", ".ps1"];

    /// <summary>プレビューペインの有効 / 無効（ウィンドウ設定から伝播）。</summary>
    public void SetPreviewEnabled(bool enabled)
    {
        _previewEnabled = enabled;
        if (enabled)
        {
            UpdatePreview();
        }
        else
        {
            ClearPreview();
        }
    }

    partial void OnSelectedEntryChanged(FileSystemEntry? value)
    {
        RunGalleryMlCommand.NotifyCanExecuteChanged();
        TrimRetainedThumbnails();
        var extension = value is { IsDirectory: false }
            ? Path.GetExtension(value.Name).ToLowerInvariant()
            : "";
        // 静止画は無劣化回転（保存あり）、動画は表示だけの回転。どちらもボタンは同じ。
        CanRotateSelected = ImageRotationService.CanRotate(extension, value?.Size)
            || VideoPlaybackSession.IsPlayable(extension);

        if (_previewEnabled || IsGalleryView)
        {
            // 別の画像へ移ったら等倍に戻す（前の画像の拡大位置が残っていると何が写っているか分からなくなる）
            ResetGalleryZoom();
            UpdatePreview();
        }

        if (IsGalleryView)
        {
            UpdateGalleryMetadata();
        }
    }

    /// <summary>ギャラリー表示の左側に出す、選択中画像のメタ情報（Exif 等）。</summary>
    public ObservableCollection<GalleryMetadataItem> GalleryMetadata { get; } = new();

    /// <summary>ギャラリー表示中で、選択中画像のメタ情報が 1 件も取れなかったとき true（「情報なし」表示用）。</summary>
    [ObservableProperty]
    private bool _galleryMetadataEmpty;

    private CancellationTokenSource? _metadataCts;

    /// <summary>選択中画像のメタ情報を読み直してパネルへ反映する（ギャラリー表示時のみ）。</summary>
    private async void UpdateGalleryMetadata()
    {
        _metadataCts?.Cancel();
        _metadataCts?.Dispose();
        _metadataCts = null;

        GalleryMetadata.Clear();
        GalleryMetadataEmpty = false;

        var entry = SelectedEntry;
        if (!IsGalleryView || entry is null || entry.IsDirectory)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _metadataCts = cts;
        var path = entry.FullPath;
        List<(string Label, string Value)> items;
        try
        {
            items = await Task.Run(() => ImageMetadataService.Read(path), token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Log($"画像メタ情報の取得に失敗: {ex.Message}", LogLevel.Debug);
            return;
        }

        // 取得中に選択が変わった / ギャラリーを抜けた場合は破棄する
        if (token.IsCancellationRequested || _isDetached || SelectedEntry != entry || !IsGalleryView)
        {
            return;
        }

        foreach (var (label, value) in items)
        {
            GalleryMetadata.Add(new GalleryMetadataItem(label, value));
        }

        GalleryMetadataEmpty = GalleryMetadata.Count == 0;
    }

    private void ClearGalleryMetadata()
    {
        _metadataCts?.Cancel();
        _metadataCts?.Dispose();
        _metadataCts = null;
        GalleryMetadata.Clear();
        GalleryMetadataEmpty = false;
    }

    /// <summary>ギャラリー表示で選択を前後に送る（メイン画像上のホイールでの切り替え用）。delta 正=次, 負=前。</summary>
    public void MoveGallerySelection(int delta)
    {
        if (_entries.Count == 0)
        {
            return;
        }

        var current = SelectedEntry is { } sel ? _entries.IndexOf(sel) : -1;
        var next = current < 0
            ? (delta > 0 ? 0 : _entries.Count - 1)
            : Math.Clamp(current + delta, 0, _entries.Count - 1);
        SelectedEntry = _entries[next];
    }

    // ===== ギャラリーの拡大縮小 =====
    //
    // 拡大は RenderTransform で行う（レイアウトを動かさないので Stretch="Uniform" の
    // 「領域にぴったり収める」計算をそのまま活かせて、拡大中もフィルムストリップや
    // 各オーバーレイの位置が一切ずれない）。等倍が 1.0 で、そこからの倍率だけを持つ。

    /// <summary>ギャラリー拡大率の下限。</summary>
    public const double GalleryZoomMinimum = 0.2;

    /// <summary>ギャラリー拡大率の上限。</summary>
    public const double GalleryZoomMaximum = 8.0;

    /// <summary>表示領域の中心を原点へ寄せる（回転と拡大をこの原点まわりで掛けるため）。</summary>
    private readonly TranslateTransform _galleryCenter = new();
    private readonly RotateTransform _galleryRotate = new();
    private readonly ScaleTransform _galleryScale = new();
    private readonly TranslateTransform _galleryPan = new();

    /// <summary>メイン画像領域の大きさ（コードビハインドの SizeChanged から流し込む）。
    /// 拡大の基準点を領域の中心へ置くために要る。</summary>
    private Size _galleryViewport;

    /// <summary>ドラッグで動かした量。中心合わせの補正とは別に持ち、拡大率が変わっても保つ。</summary>
    private double _galleryPanX;
    private double _galleryPanY;

    /// <summary>メイン画像へ掛ける拡大・平行移動。RenderTransform はビジュアルツリーの外に居て
    /// DataContext を継承しないため、XAML から ScaleX 等を個別に Binding できない。
    /// ここで組み立てた Transform をまるごと渡す。</summary>
    public Transform GalleryImageTransform { get; }

    /// <summary>ギャラリーの拡大率（1.0 = 表示領域に収まるサイズ）。</summary>
    [ObservableProperty]
    private double _galleryZoom = 1.0;

    partial void OnGalleryZoomChanged(double value)
    {
        var clamped = Math.Clamp(value, GalleryZoomMinimum, GalleryZoomMaximum);
        if (Math.Abs(clamped - value) > double.Epsilon)
        {
            GalleryZoom = clamped;
            return;
        }

        // 縮小側へ戻したら、はみ出しを見るための移動量は意味を失うので戻す。
        if (clamped <= 1.0)
        {
            _galleryPanX = 0;
            _galleryPanY = 0;
        }

        ApplyGalleryTransform();
        OnPropertyChanged(nameof(IsGalleryZoomed));
        OnPropertyChanged(nameof(GalleryZoomText));
        OnPropertyChanged(nameof(CanResetGalleryView));
        ScheduleGalleryReloadIfModeChanged();
    }

    /// <summary>表示中の倍率（コントロールバーに出す文字列）。この表示自体が
    /// 「押すと 100% へ戻る」ボタンになっている。</summary>
    public string GalleryZoomText => $"{GalleryZoom * 100:0}%";

    /// <summary>等倍・回転なしの状態から動いている（＝リセットに意味がある）。</summary>
    public bool CanResetGalleryView
        => Math.Abs(GalleryZoom - 1.0) > 0.005 || GalleryDisplayRotation != 0;

    /// <summary>画面の拡大率（125% なら 1.25）。表示画素サイズを求めるのに要る。</summary>
    private double _galleryScaling = 1.0;

    /// <summary>領域サイズが変わったときの再デコードをまとめるタイマー（ドラッグ中に毎回走らせない）。</summary>
    private DispatcherTimer? _viewportReloadTimer;

    /// <summary>メイン画像領域の大きさが変わったときに呼ぶ（拡大の基準点が領域の中心のため）。
    /// 表示サイズでデコードし直す必要もあるので、画面の拡大率も一緒に受け取る。</summary>
    public void SetGalleryViewport(Size size, double scaling)
    {
        var scalingChanged = Math.Abs(_galleryScaling - scaling) > 0.001;
        if (_galleryViewport == size && !scalingChanged)
        {
            return;
        }

        // 1px 未満の揺れで再デコードしない（レイアウトの丸めでも SizeChanged は飛ぶ）。
        var needsReload = scalingChanged
                          || Math.Abs(_galleryViewport.Width - size.Width) >= 1
                          || Math.Abs(_galleryViewport.Height - size.Height) >= 1;

        _galleryViewport = size;
        _galleryScaling = scaling > 0 ? scaling : 1.0;
        ApplyGalleryTransform();

        if (!needsReload || !IsDisplaySizedPreview)
        {
            return;
        }

        // ウィンドウのドラッグリサイズ中は毎フレーム飛んでくるので、落ち着いてから 1 回だけ通す。
        _viewportReloadTimer ??= CreateViewportReloadTimer();
        _viewportReloadTimer.Stop();
        _viewportReloadTimer.Start();
    }

    private DispatcherTimer CreateViewportReloadTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            ReloadGalleryPreview();
        };
        return timer;
    }

    /// <summary>表示サイズちょうどでデコードする経路が有効か
    /// （＝鮮鋭化 ON・ギャラリー表示・領域サイズが分かっている・等倍表示）。
    ///
    /// 拡大中は除く。拡大は <see cref="GalleryImageTransform"/> で掛けるので、表示サイズで
    /// 作った 1 枚を拡大すると元の解像度より粗くなる。拡大中は元の解像度のまま渡して
    /// 従来どおり描画側に伸ばしてもらう（等倍へ戻したら作り直す）。</summary>
    private bool IsDisplaySizedPreview
        => IsGalleryView
           && ContrastAdaptiveSharpenService.Enabled
           && _galleryViewport is { Width: >= 1, Height: >= 1 }
           && Math.Abs(GalleryZoom - 1.0) < 0.005;

    /// <summary>いま出しているプレビューが表示サイズで作られたものか（拡大の出入りで作り直す判断に使う）。</summary>
    private bool _displaySizedPreviewActive;

    /// <summary>
    /// これから出す 1 枚の描き方を決める。表示サイズで作った画像は、描画先の論理サイズを
    /// 明示して <see cref="Stretch.Fill"/> で描く（画素数と描画先が一致するので実質 1:1 の転送になる）。
    /// <paramref name="bitmap"/> が null、または表示サイズ経路で作られていない場合は従来どおり領域に収める。
    /// </summary>
    private void ApplyPreviewDisplaySize(GalleryImage? image)
    {
        _displaySizedPreviewActive = image is { DisplaySized: true } && IsDisplaySizedPreview;
        if (_displaySizedPreviewActive && image is { } shown)
        {
            // ビットマップは 96dpi のまま（論理サイズ＝画素数）なので、画面の倍率で割った値が
            // 描くべき論理サイズ。Fill と組み合わせると、描画先の物理画素数と画素数が一致する。
            PreviewDisplayWidth = shown.Bitmap.PixelSize.Width / _galleryScaling;
            PreviewDisplayHeight = shown.Bitmap.PixelSize.Height / _galleryScaling;
            PreviewStretch = Stretch.Fill;
            return;
        }

        PreviewDisplayWidth = double.NaN;
        PreviewDisplayHeight = double.NaN;
        PreviewStretch = Stretch.Uniform;
    }

    /// <summary>拡大率が等倍を出入りしたら、その状態に合う 1 枚へ作り直す（連続操作はまとめる）。</summary>
    private void ScheduleGalleryReloadIfModeChanged()
    {
        if (IsDisplaySizedPreview != _displaySizedPreviewActive)
        {
            ScheduleGalleryReload();
        }
    }

    /// <summary>表示中の 1 枚を作り直す。連続操作（リサイズ・スライダー）は最後の 1 回にまとめる。</summary>
    private void ScheduleGalleryReload()
    {
        if (!IsGalleryView)
        {
            return;
        }

        _viewportReloadTimer ??= CreateViewportReloadTimer();
        _viewportReloadTimer.Stop();
        _viewportReloadTimer.Start();
    }

    /// <summary>
    /// ギャラリーで実際に画面へ出る画素サイズ。領域に収める倍率（拡大はしない。XAML の
    /// StretchDirection=DownOnly と同じ）に、画面の拡大率を掛けた大きさになる。
    /// </summary>
    private PixelSize? GalleryDisplayPixelSize(PixelSize source)
    {
        if (!IsDisplaySizedPreview || source.Width < 1 || source.Height < 1)
        {
            return null;
        }

        var fit = Math.Min(_galleryViewport.Width / source.Width, _galleryViewport.Height / source.Height);
        var scale = Math.Min(fit, 1.0) * _galleryScaling;
        var width = (int)Math.Round(source.Width * scale);
        var height = (int)Math.Round(source.Height * scale);
        return width >= 2 && height >= 2 ? new PixelSize(width, height) : null;
    }

    /// <summary>
    /// ギャラリーへ出す 1 枚をデコードする。鮮鋭化が有効なら「デコード → 表示サイズへ縮小拡大
    /// → 鮮鋭化」の順に通し、描画時の再サンプリングが要らない状態で返す
    /// （呼び出し側は <see cref="PreviewStretch"/> を Stretch.None にする）。
    /// </summary>
    /// <summary>
    /// ギャラリーへ出す 1 枚の元画像を作る。RAW と新世代フォーマットはシェルのコーデックに
    /// 現像してもらい、それ以外は表示領域とズームに応じて Skia でデコードする。
    /// 後段の鮮鋭化・ガンマ・表示サイズ調整は形式を問わず共通に掛かる。
    ///
    /// シェルは要求サイズを外接矩形として扱い、埋め込みプレビューの実寸を超えて拡大はしない。
    /// 実測（30MB の CR2）では要求 1024 と 2560 で所要時間が変わらない（どちらも現像 1 回で
    /// 620〜740ms）ため、ギャラリーでは常に GalleryDecodeWidth を要求してよい。
    /// </summary>
    private Bitmap? DecodeGallerySource(string path, CancellationToken token)
    {
        if (!IsShellDecodedImage(Path.GetExtension(path).ToLowerInvariant()))
        {
            // ズーム時は元の細部を残す。通常表示でも高 DPI / 4K の表示幅を下回らない。
            // 大きい画像はデコーダー側で既存の画素数上限へ収める。
            var width = !IsDisplaySizedPreview
                ? int.MaxValue
                : (int)Math.Min(int.MaxValue, Math.Max(GalleryDecodeWidth,
                    Math.Ceiling(Math.Max(_galleryViewport.Width, _galleryViewport.Height) * _galleryScaling)));
            return ImageDecodeService.TryDecodeToWidth(path, width, token, fitToPixelLimit: true);
        }

        // シェル呼び出しはキャンセルを受け付けないので、戻ってから世代を確認して捨てる。
        var shell = ShellThumbnailService.TryGetThumbnail(path, GalleryDecodeWidth);
        if (token.IsCancellationRequested)
        {
            shell?.Dispose();
            return null;
        }

        return shell;
    }

    private GalleryImage? DecodeGalleryBitmap(string path, CancellationToken token)
    {
        var bitmap = DecodeGallerySource(path, token);
        if (bitmap is null)
        {
            return null;
        }

        if (!ContrastAdaptiveSharpenService.Enabled)
        {
            return new GalleryImage(GammaAdjustService.Apply(bitmap), DisplaySized: false);
        }

        // 領域サイズは UI スレッドから書かれる値をそのまま読む。ずれても「1 世代前の
        // 大きさで作る」だけで、そのときは SetGalleryViewport のタイマーが作り直す。
        if (GalleryDisplayPixelSize(bitmap.PixelSize) is not { } size)
        {
            return new GalleryImage(
                GammaAdjustService.Apply(ContrastAdaptiveSharpenService.Apply(bitmap)),
                DisplaySized: false);
        }

        // ガンマは見た目の最終調整なので、鮮鋭化のあとに掛ける（画素数は変わらない）。
        var result = GammaAdjustService.Apply(ContrastAdaptiveSharpenService.ApplyScaled(bitmap, size));
        // 縮小拡大に失敗した場合は元の解像度のまま返ってくるので、そのときは従来どおりの描き方にする。
        return new GalleryImage(result, DisplaySized: result.PixelSize == size);
    }

    /// <summary>
    /// 回転・拡大・移動をまとめて Transform へ反映する。
    ///
    /// 基準点は表示領域の中心。<c>RenderTransformOrigin</c> に任せると要素の実寸に依存して
    /// 左上方向へ広がることがあるため、XAML 側の原点は左上に固定し、ここで
    /// 「中心へ寄せる → 回す → 拡大する → 中心へ戻す（＋ドラッグ量）」の順に組み立てる。
    /// </summary>
    private void ApplyGalleryTransform()
    {
        var centerX = _galleryViewport.Width / 2;
        var centerY = _galleryViewport.Height / 2;
        var scale = GalleryZoom * RotationFitScale();

        _galleryCenter.X = -centerX;
        _galleryCenter.Y = -centerY;
        _galleryRotate.Angle = GalleryDisplayRotation;
        _galleryScale.ScaleX = scale;
        _galleryScale.ScaleY = scale;
        _galleryPan.X = centerX + _galleryPanX;
        _galleryPan.Y = centerY + _galleryPanY;
    }

    /// <summary>
    /// 90 度・270 度回転したときに、回った映像が表示領域へ収まるよう掛ける補正倍率。
    ///
    /// 回転は表示領域と同じ大きさのパネルごと回すため、補正しないと横長の映像を縦にしたときに
    /// 左右がはみ出す。等倍時に実際に描かれている大きさ（Uniform で収めた結果）から算出する。
    /// </summary>
    private double RotationFitScale()
    {
        if (GalleryDisplayRotation % 180 == 0
            || _galleryViewport.Width <= 0 || _galleryViewport.Height <= 0)
        {
            return 1.0;
        }

        var source = VideoFrame?.Size ?? PreviewBitmap?.PixelSize;
        if (source is not { Width: > 0, Height: > 0 } pixels)
        {
            return 1.0;
        }

        var fit = Math.Min(_galleryViewport.Width / pixels.Width, _galleryViewport.Height / pixels.Height);
        var renderedWidth = pixels.Width * fit;
        var renderedHeight = pixels.Height * fit;
        return Math.Min(_galleryViewport.Width / renderedHeight, _galleryViewport.Height / renderedWidth);
    }

    /// <summary>表示だけの回転角（0 / 90 / 180 / 270）。動画はファイルを書き換えず、ここだけを回す。</summary>
    [ObservableProperty]
    private double _galleryDisplayRotation;

    partial void OnGalleryDisplayRotationChanged(double value)
    {
        ApplyGalleryTransform();
        OnPropertyChanged(nameof(CanResetGalleryView));
    }

    /// <summary>等倍より拡大されている（ドラッグでの移動を受け付ける）。</summary>
    public bool IsGalleryZoomed => GalleryZoom > 1.0;

    /// <summary>ホイールやスライダーからの相対ズーム。</summary>
    public void ZoomGalleryBy(double delta)
        => GalleryZoom = Math.Clamp(GalleryZoom + delta, GalleryZoomMinimum, GalleryZoomMaximum);

    /// <summary>拡大中に画像をドラッグで動かす。</summary>
    public void PanGalleryBy(double deltaX, double deltaY)
    {
        if (!IsGalleryZoomed)
        {
            return;
        }

        _galleryPanX += deltaX;
        _galleryPanY += deltaY;
        ApplyGalleryTransform();
    }

    /// <summary>拡大率と移動量を初期状態（100%）へ戻す。表示だけの回転も戻す。</summary>
    [RelayCommand]
    public void ResetGalleryZoom()
    {
        _galleryPanX = 0;
        _galleryPanY = 0;
        GalleryDisplayRotation = 0;
        GalleryZoom = 1.0;
        ApplyGalleryTransform();
    }

    // ===== ギャラリーの無劣化回転 =====

    /// <summary>選択中のファイルを無劣化で回転できるか（回転ボタンの活性制御）。</summary>
    [ObservableProperty]
    private bool _canRotateSelected;

    /// <summary>回転の書き込みに時間がかかっていると警告するまでの時間。Exif の書き換えは一瞬で終わるが、
    /// PNG は画素の並べ替えと再圧縮を挟むため、通常の大きな画像では警告されない長さにしてある。</summary>
    private static readonly TimeSpan RotateTimeout = TimeSpan.FromSeconds(60);

    /// <summary>いま回転の書き込みが走っているファイル。同じ画像が複数のタブで開かれていても
    /// 二重に回さないよう、タブ単位ではなくアプリ全体で 1 本持つ（<see cref="FileUndoService"/> と同じ考え方）。</summary>
    internal static readonly ConcurrentDictionary<string, byte> RotatingPaths = new(StringComparer.OrdinalIgnoreCase);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RotateSelectedLeft() => RotateSelectedAsync(clockwise: false);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RotateSelectedRight() => RotateSelectedAsync(clockwise: true);

    /// <summary>静止画を無劣化で回転して保存し、表示とサムネイルを作り直す
    /// （JPEG / TIFF は Exif の向きだけ、PNG は画素の並べ替えと再圧縮）。
    /// 動画はファイルを触らず、表示の向きだけを回す。</summary>
    private async Task RotateSelectedAsync(bool clockwise)
    {
        if (!CanRotateSelected || SelectedEntry is not { IsDirectory: false } entry)
        {
            return;
        }

        // 動画は無劣化での回転保存ができない（再エンコードになる）ので、見た目だけ回す。
        if (IsVideoPreview)
        {
            GalleryDisplayRotation = (GalleryDisplayRotation + (clockwise ? 90 : 270)) % 360;
            return;
        }

        var path = entry.FullPath;

        // 書き込み用のファイル open はキャンセルできないため、同じ画像が複数タブで開かれていても
        // 実際の処理が終わるまでは次の回転を受け付けない。
        if (!RotatingPaths.TryAdd(path, 0))
        {
            // 別タブから同じ画像を回転中。実処理の失敗ではないため失敗表示へ変えない。
            return;
        }

        bool rotated;
        var work = Task.Run(() => ImageRotationService.TryRotate(path, clockwise));
        try
        {
            rotated = await WaitForRotationCompletionAsync(
                work,
                RotateTimeout,
                () => Logger.Log(
                    $"画像の回転に時間がかかっています（ファイルがロックされている可能性）: {path}",
                    LogLevel.Warning));
        }
        finally
        {
            RotatingPaths.TryRemove(path, out _);
        }

        if (_isDetached)
        {
            return;
        }

        if (!rotated)
        {
            SetStatus("Text.Gallery.RotateFailed");
            return;
        }

        // 選択が変わっていたら、いま出ている別の画像を作り直さない。
        if (!ReferenceEquals(SelectedEntry, entry))
        {
            return;
        }

        ResetGalleryZoom();
        // 行は残るため可視登録を保ち、次の要求で回転後の画像を読み直す。
        ForgetRetainedThumbnail(entry);
        entry.DisposeThumbnail();
        UpdatePreview();
        UpdateGalleryMetadata();
        _ = EnsureThumbnailAsync(entry);
    }

    /// <summary>
    /// 所定時間を超えたことは通知するが、キャンセル不能な書き込みの最終結果が出るまで待つ。
    /// 遅延成功を失敗として返すと、利用者の再操作で同じ画像へ意図せず二度目の回転を適用し得るため。
    /// </summary>
    internal static async Task<bool> WaitForRotationCompletionAsync(
        Task<bool> work,
        TimeSpan warningAfter,
        Action delayed)
    {
        if (await Task.WhenAny(work, Task.Delay(warningAfter)) != work)
        {
            delayed();
        }

        return await work;
    }

    private void ClearPreview()
    {
        _previewCts?.Cancel();
        ClearPrefetched();
        StopVideo();
        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
        PreviewText = "";
        PreviewInfo = "";
    }

    // ===== ギャラリーの先読み =====
    //
    // ホイールやカーソルで隣の画像へ送るたびにその場でデコードを始めると、1 枚ごとに
    // 待ちが入る（このマシンの実測で 5MP の PNG が 40 ms 前後、大きい写真ならもっと）。
    // 表示中の 1 枚を出し終えてから前後 1 枚を裏でデコードしておき、選択が動いたら
    // 待たずに差し替える。先にデコードを始めてしまうと「今出したい 1 枚」と枠を取り合うので、
    // 仕込むのは必ず表示が済んだ後にする。
    //
    // 保持するのは前後 1 枚ずつだけ。ズーム時のビットマップは 1 枚で最大 64MiB あり、
    // 半径を広げるとメモリの伸びが体感の改善に見合わない。

    /// <summary>ギャラリー通常表示のデコード幅の下限。シェル経路ではこの幅を要求する。
    ///
    /// 高 DPI（例: 2560x1440 を 125% 表示）では画面幅そのものが 2560 物理画素あり、
    /// 1920 でデコードすると等倍で出せる素材まで 1.33 倍に引き伸ばされてぼける。
    /// 元より大きい幅を要求しても ImageDecodeService 側で元の幅に丸められるので、
    /// 小さい画像が無駄に大きなビットマップになることはない。</summary>
    private const int GalleryDecodeWidth = 2560;

    /// <summary>プレビューペインのデコード幅（ギャラリーと違い、脇に小さく出すだけ）。</summary>
    private const int PreviewPaneDecodeWidth = 480;

    /// <summary>ファイル全体をメモリへ読む通常画像のプレビュー上限。大容量PNGは別経路。</summary>
    private const long PreviewSizeLimit = 64 * 1024 * 1024;

    /// <summary>Skia が扱えないため、シェルのコーデックに現像してもらう拡張子か（RAW・新世代フォーマット）。</summary>
    internal static bool IsShellDecodedImage(string ext)
        => ShellImageThumbnailExtensions.Contains(ext) || RawThumbnailExtensions.Contains(ext);

    /// <summary>プレビュー・ギャラリーで画像としてデコードを試みる対象か。
    /// サイズ上限を掛けるのは Skia でデコードするものだけ。シェル経由はファイル全体を
    /// managed メモリへ読み込まないので、30MB 級の RAW でも上限を気にする必要がない。</summary>
    internal static bool IsPreviewableImage(FileSystemEntry entry)
    {
        if (entry.IsDirectory)
        {
            return false;
        }

        var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
        return IsShellDecodedImage(ext)
               || (ImageExtensions.Contains(ext) && (entry.Size is < PreviewSizeLimit
                   || (ext == ".png" && entry.Size is <= ImageDecodeService.MaxLargePngBytes)));
    }

    /// <summary>先読み済みのビットマップ（キーは絶対パス）。取り出した時点で所有権も渡す。
    /// 「表示サイズで作ったものか」も一緒に持つ（作った当時の状態でしか判断できないため）。</summary>
    private readonly Dictionary<string, GalleryImage> _prefetched = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>ギャラリーへ出す 1 枚と、それが表示サイズちょうどで作られたかどうか。</summary>
    /// <param name="Bitmap">表示するビットマップ。</param>
    /// <param name="DisplaySized">画面に出る画素数で作ってあり、Width / Height 指定で 1:1 に描けるか。</param>
    private readonly record struct GalleryImage(Bitmap Bitmap, bool DisplaySized);

    private CancellationTokenSource? _prefetchCts;

    /// <summary>先読み済みなら取り出す。取り出したものはキャッシュから外れ、破棄責任は呼び出し側へ移る。</summary>
    private GalleryImage? TakePrefetched(string path)
    {
        if (!IsGalleryView)
        {
            // プレビューペインはデコード幅が違うので、ギャラリー用の 1 枚は使わない。
            return null;
        }

        return _prefetched.Remove(path, out var image) ? image : null;
    }

    /// <summary>先読みを打ち切り、抱えているビットマップを破棄する。</summary>
    private void ClearPrefetched()
    {
        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        _prefetchCts = null;

        foreach (var image in _prefetched.Values)
        {
            image.Bitmap.Dispose();
        }

        _prefetched.Clear();
    }

    /// <summary>ギャラリーの表示中画像を読み直す（鮮鋭化の ON/OFF を今見ている画像へ反映するため）。
    /// 先読み済みのビットマップは切り替え前の設定で作られているので一緒に捨てる。</summary>
    public void ReloadGalleryPreview()
    {
        if (!IsGalleryView)
        {
            return;
        }

        // 動画は作り直さない。UpdatePreview は同じファイルでも Open からやり直すので
        // 再生位置が頭へ戻ってしまう。鮮鋭化もガンマも描画時のシェーダーが持っているため、
        // 「もう一度描き直して」と伝えるだけでよい（一時停止中でも反映される）。
        if (IsVideoPreview)
        {
            VideoRenderRevision++;
            return;
        }

        ClearPrefetched();
        UpdatePreview();
    }

    /// <summary>選択中の前後 1 枚を裏でデコードしておく。隣でなくなったものはここで捨てる。</summary>
    private void PrefetchGalleryNeighbors()
    {
        if (!IsGalleryView || SelectedEntry is not { } current)
        {
            ClearPrefetched();
            return;
        }

        var index = _entries.IndexOf(current);
        if (index < 0)
        {
            ClearPrefetched();
            return;
        }

        var targets = new List<FileSystemEntry>(2);
        foreach (var offset in new[] { -1, 1 })
        {
            var neighbor = index + offset;
            if (neighbor >= 0 && neighbor < _entries.Count && IsPrefetchable(_entries[neighbor]))
            {
                targets.Add(_entries[neighbor]);
            }
        }

        // 隣から外れた分は抱えていても使われないので、ここで解放する。
        foreach (var path in _prefetched.Keys.ToList())
        {
            if (!targets.Any(entry => string.Equals(entry.FullPath, path, StringComparison.OrdinalIgnoreCase)))
            {
                _prefetched[path].Bitmap.Dispose();
                _prefetched.Remove(path);
            }
        }

        var pending = targets.Where(entry => !_prefetched.ContainsKey(entry.FullPath)).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        var previous = _prefetchCts;
        var scope = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _prefetchCts = scope;
        // linked CTS は _lifetimeCts へコールバック登録が残るため、打ち切ったら必ず破棄する。
        previous?.Cancel();
        previous?.Dispose();

        var token = scope.Token;
        foreach (var entry in pending)
        {
            _ = PrefetchAsync(entry.FullPath, scope, token);
        }
    }

    /// <summary>この項目をギャラリーの先読み対象にできるか（動画・巨大ファイル・フォルダーは除く）。
    /// RAW と新世代フォーマットも対象に含める。シェルの現像は 1 枚あたり 0.6 秒ほどかかるので、
    /// Skia でデコードする通常の画像よりむしろ先読みの効果が大きい。</summary>
    private static bool IsPrefetchable(FileSystemEntry entry)
        => IsPreviewableImage(entry);

    private async Task PrefetchAsync(string path, CancellationTokenSource scope, CancellationToken token)
    {
        try
        {
            // ConfigureAwait(false) を外すと再開が Normal 優先度になり、利用者のクリックより前に
            // 割り込む（Views/MainWindow.axaml.cs のサムネイル読み込みと同じ理由）。
            var image = await Task.Run(() => DecodeGalleryBitmap(path, token), token)
                .ConfigureAwait(false);
            if (image is not { } decoded)
            {
                return;
            }

            Dispatcher.UIThread.Post(
                () =>
                {
                    // 待っている間に世代が変わっていたら（選択が動いた・ギャラリーを出た）捨てる。
                    if (!ReferenceEquals(scope, _prefetchCts) || _prefetched.ContainsKey(path))
                    {
                        decoded.Bitmap.Dispose();
                        return;
                    }

                    _prefetched[path] = decoded;
                },
                DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {
            // 選択が動いただけなので何もしない。
        }
        catch (Exception ex)
        {
            Logger.Log($"ギャラリーの先読みに失敗: {path} ({ex.Message})", LogLevel.Debug);
        }
    }

    // ===== ギャラリーの動画再生 =====
    //
    // Media Foundation の frame-server 再生（Services/VideoPlaybackSession）を、ここが所有する
    // 描画フレーム同期のループで駆動する（StartVideoPump 参照）。フレームは 2 枚のビットマップを
    // 交互に差し替えて Image へ流すので、描画のためにコードビハインドへ降りる必要がない。
    //
    // 音量・ミュート・速度は全タブ共通の設定として静的に持ち回り、settings.json へも保存する
    // （起動のたびに音量や速度が既定へ戻ると使いづらいため）。ループだけはファイル単位の一時的な
    // 指定として扱い、保存しない。

    private static double s_videoVolume = 0.7;
    private static bool s_videoMuted;
    private static bool s_videoLooping;
    private static double s_videoRate = 1.0;

    /// <summary>速度ドロップダウンに並べる倍率。</summary>
    private static readonly double[] VideoRates = [0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 4.0];

    /// <summary>音量・ミュート・速度が変わったときに呼ばれる。永続化は MainWindowViewModel が担う
    /// （タブは AppSettings を持たないため、保存経路をコールバックで受け取る）。</summary>
    internal static Action<double, bool, double>? VideoPreferencesChanged;

    /// <summary>保存済みの音量・ミュート・速度を起動時に流し込む。</summary>
    internal static void LoadVideoPreferences(double volume, bool muted, double rate)
    {
        s_videoVolume = double.IsFinite(volume) ? Math.Clamp(volume, 0, 1) : 0.7;
        s_videoMuted = muted;
        s_videoRate = VideoRates.Contains(rate) ? rate : 1.0;
    }

    private static void SaveVideoPreferences()
        => VideoPreferencesChanged?.Invoke(s_videoVolume, s_videoMuted, s_videoRate);

    // ===== 別ウィンドウのビューアー（MediaViewerViewModel）との共有 =====
    //
    // 音量・ミュート・ループ・速度は全タブ共通の静的な値なので、ビューアーも同じ値を読み書きする。
    // 保存は上の SaveVideoPreferences を通す（ビューアー側で別の保存経路を持たない）。

    /// <summary>速度ドロップダウンに並べる倍率（ビューアーと共有）。</summary>
    internal static IReadOnlyList<double> SharedVideoRates => VideoRates;

    /// <summary>速度ドロップダウンの表示文字列（ビューアーと共有）。</summary>
    internal static IReadOnlyList<string> SharedVideoRateOptions => s_videoRateOptions;

    /// <summary>共通の音量（0〜1）。変更は保存対象。</summary>
    internal static double SharedVideoVolume
    {
        get => s_videoVolume;
        set
        {
            var clamped = Math.Clamp(value, 0, 1);
            if (Math.Abs(clamped - s_videoVolume) < 0.0001) return;
            s_videoVolume = clamped;
            SaveVideoPreferences();
        }
    }

    /// <summary>共通のミュート。変更は保存対象。</summary>
    internal static bool SharedVideoMuted
    {
        get => s_videoMuted;
        set
        {
            if (s_videoMuted == value) return;
            s_videoMuted = value;
            SaveVideoPreferences();
        }
    }

    /// <summary>共通のループ指定（保存しない）。</summary>
    internal static bool SharedVideoLooping
    {
        get => s_videoLooping;
        set => s_videoLooping = value;
    }

    /// <summary>共通の再生速度。変更は保存対象。</summary>
    internal static double SharedVideoRate
    {
        get => s_videoRate;
        set
        {
            if (Math.Abs(s_videoRate - value) < 0.0001) return;
            s_videoRate = value;
            SaveVideoPreferences();
        }
    }

    private VideoPlaybackSession? _video;

    /// <summary>描画フレームごとの取り出しループが回っているか（StartVideoPump 参照）。</summary>
    private bool _videoPumpActive;

    /// <summary>再生位置をスライダーへ書き戻した最後の時刻（Stopwatch のタイムスタンプ）。</summary>
    private long _lastVideoUiSync;

    private bool _suppressSeek;

    /// <summary>ギャラリーで動画を表示中（コントロールバーの表示条件）。</summary>
    [ObservableProperty]
    private bool _isVideoPreview;

    /// <summary>メイン画像に重ねるオーバーレイ（＝ギャラリーを閉じるボタン）を今出しているか。
    /// 常時出しっぱなしだと鑑賞の邪魔になるので、プレビュー領域でマウスを動かしている間だけ
    /// true にして、止まったら自動で引っ込める
    /// （表示の起点と自動非表示のタイマーは MainWindow 側が持つ）。</summary>
    [ObservableProperty]
    private bool _isGalleryOverlayVisible;

    /// <summary>コーデックが無い等で再生できなかった。</summary>
    [ObservableProperty]
    private bool _isVideoUnavailable;

    /// <summary>いま画面に出すフレーム。</summary>
    [ObservableProperty]
    private VideoFrame? _videoFrame;

    /// <summary>
    /// 鮮鋭化設定のように、フレームが変わらなくても描き直したいときに増やす値。
    /// <see cref="Controls.VideoFrameView"/> がこれを見て再描画する
    /// （一時停止中は新しいフレームが来ないので、これが無いと設定変更が反映されない）。
    /// </summary>
    [ObservableProperty]
    private int _videoRenderRevision;

    [ObservableProperty]
    private bool _isVideoPlaying;

    [ObservableProperty]
    private double _videoDurationSeconds;

    [ObservableProperty]
    private double _videoPositionSeconds;

    [ObservableProperty]
    private string _videoPositionText = "0:00";

    [ObservableProperty]
    private string _videoDurationText = "0:00";

    public double VideoVolume
    {
        get => s_videoVolume;
        set
        {
            var clamped = Math.Clamp(value, 0, 1);
            if (Math.Abs(clamped - s_videoVolume) < 0.0001) return;
            s_videoVolume = clamped;
            _video?.SetVolume(clamped);
            OnPropertyChanged();
            SaveVideoPreferences();
        }
    }

    public bool IsVideoMuted
    {
        get => s_videoMuted;
        set
        {
            if (s_videoMuted == value) return;
            s_videoMuted = value;
            _video?.SetMuted(value);
            OnPropertyChanged();
            SaveVideoPreferences();
        }
    }

    public bool IsVideoLooping
    {
        get => s_videoLooping;
        set
        {
            if (s_videoLooping == value) return;
            s_videoLooping = value;
            _video?.SetLoop(value);
            OnPropertyChanged();
        }
    }

    /// <summary>再生速度。ドロップダウン（<see cref="VideoRateOptions"/>）から選ぶ。</summary>
    public double VideoRate
    {
        get => s_videoRate;
        set
        {
            if (Math.Abs(s_videoRate - value) < 0.0001) return;
            s_videoRate = value;
            _video?.SetRate(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(VideoRateIndex));
            SaveVideoPreferences();
        }
    }

    /// <summary>速度ドロップダウンの選択肢。ComboBox へ直接流せるよう表示文字列で持つ
    /// （数値のまま流すとコンパイル済みバインディングで項目テンプレートの型指定が要るため）。</summary>
    public IReadOnlyList<string> VideoRateOptions => s_videoRateOptions;

    private static readonly string[] s_videoRateOptions = [.. VideoRates.Select(FormatRate)];

    /// <summary>ドロップダウンで選択中の速度（<see cref="VideoRateOptions"/> の添字）。
    /// ComboBox とは SelectedIndex でつなぐ。SelectedItem（object 型）へ string の
    /// プロパティを双方向で結ぶと選択が書き戻らなかったため。</summary>
    public int VideoRateIndex
    {
        get
        {
            var index = Array.FindIndex(VideoRates, r => Math.Abs(r - VideoRate) < 0.0001);
            return index >= 0 ? index : Array.IndexOf(VideoRates, 1.0);
        }
        set
        {
            if (value >= 0 && value < VideoRates.Length)
            {
                VideoRate = VideoRates[value];
            }
        }
    }

    private static string FormatRate(double rate) => $"{rate:0.##}x";

    /// <summary>再生 / 一時停止の切り替え（Space とボタンの両方から呼ぶ）。</summary>
    [RelayCommand]
    private void ToggleVideoPlayback()
    {
        if (_video is null) return;
        if (_video.IsPlaying)
        {
            _video.Pause();
        }
        else
        {
            // 末尾で止まっているときは頭出ししてから再生する
            if (VideoDurationSeconds > 0 && VideoPositionSeconds >= VideoDurationSeconds - 0.05)
            {
                _video.Seek(0);
            }

            _video.Play();
        }

        IsVideoPlaying = _video.IsPlaying;
    }

    [RelayCommand]
    private void ToggleVideoMute() => IsVideoMuted = !IsVideoMuted;

    [RelayCommand]
    private void ToggleVideoLoop() => IsVideoLooping = !IsVideoLooping;

    /// <summary>現在位置を相対移動する（Shift+← / →）。</summary>
    public void SeekVideoBy(double deltaSeconds)
    {
        if (_video is null) return;
        _video.Seek(_video.Position + deltaSeconds);
        SyncVideoPosition();
    }

    /// <summary>早送り・巻き戻しの 1 回あたりの秒数（設定 &gt; 表示 で変更。全タブ共通）。</summary>
    public static double SeekStepSeconds { get; set; } = 1.0;

    /// <summary>
    /// 一時停止中のコマ送り幅（秒）。Media Engine には「1 フレーム進める」API が無いので、
    /// 一般的な 30fps 相当の時間だけ動かす（＝実フレーム境界には合わせない）。
    /// 一時停止中のシークは EventSeeked で強制的に絵を取り直すので、止まったまま絵だけが変わる。
    /// </summary>
    private const double FrameStepSeconds = 1.0 / 30.0;

    /// <summary>コントロールバーの「巻き戻し」。設定の秒数だけ戻す。</summary>
    [RelayCommand]
    private void SeekVideoBackward() => SeekVideoBy(-SeekStepSeconds);

    /// <summary>コントロールバーの「早送り」。設定の秒数だけ進める。</summary>
    [RelayCommand]
    private void SeekVideoForward() => SeekVideoBy(SeekStepSeconds);

    /// <summary>一時停止中のコマ送り。<paramref name="direction"/> は -1 で戻る、+1 で進む。</summary>
    public void StepVideoFrame(int direction) => SeekVideoBy(direction * FrameStepSeconds);

    /// <summary>
    /// ギャラリーで動画を見ているときの ← / → 。再生中は早送り・巻き戻し、
    /// 一時停止中はコマ送りへ割り当てる（画像送りは filmstrip のクリックとナビボタンで行う）。
    /// 扱ったら true を返す。
    /// </summary>
    public bool TryHandleVideoArrow(int direction)
    {
        if (!IsGalleryView || !IsVideoPreview || _video is null)
        {
            return false;
        }

        if (IsVideoPlaying)
        {
            SeekVideoBy(direction * SeekStepSeconds);
        }
        else
        {
            StepVideoFrame(direction);
        }

        return true;
    }

    /// <summary>ガンマ補正（1.0 で無変換）。全タブ・静止画・動画で共通。</summary>
    public double GalleryGamma
    {
        get => GammaAdjustService.Gamma;
        set
        {
            var clamped = Math.Clamp(value, GammaAdjustService.Minimum, GammaAdjustService.Maximum);
            if (Math.Abs(clamped - GammaAdjustService.Gamma) < 0.0005)
            {
                return;
            }

            GammaAdjustService.Gamma = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GalleryGammaText));
            OnPropertyChanged(nameof(CanResetGalleryGamma));
            // 動画は描画時のシェーダーが持つので、バインディング経由で即座に反映される。
            // 静止画は作り直しが要るので、スライダーのドラッグ中に何度も走らせないよう
            // まとめて 1 回だけ通す。
            ScheduleGalleryReload();
        }
    }

    /// <summary>コントロールバーに出すガンマ値。</summary>
    public string GalleryGammaText => $"γ {GalleryGamma:0.00}";

    /// <summary>ガンマが既定値から動いている（＝リセットに意味がある）。</summary>
    public bool CanResetGalleryGamma => !GammaAdjustService.IsNeutral;

    /// <summary>ガンマを 1.00 へ戻す。</summary>
    [RelayCommand]
    private void ResetGalleryGamma() => GalleryGamma = GammaAdjustService.Neutral;

    /// <summary>キー操作 1 回ぶんのガンマ変化量。スライダーの範囲（0.4〜2.5）を約 40 段で動かす。</summary>
    private const double GammaKeyStep = 0.05;

    /// <summary>ギャラリーの ↑ / ↓ からガンマを 1 段動かす。</summary>
    public void AdjustGalleryGamma(int direction)
    {
        if (!IsGalleryView)
        {
            return;
        }

        GalleryGamma += direction * GammaKeyStep;
    }

    /// <summary>スライダー操作での明示シーク。タイマー由来の更新では走らせない。</summary>
    partial void OnVideoPositionSecondsChanged(double value)
    {
        if (_suppressSeek || _video is null) return;
        _video.Seek(value);
        VideoPositionText = FormatDuration(value);
    }

    private void StartVideo(FileSystemEntry entry)
    {
        // セッション（＝Media Engine）は作り直さず、ソースだけ差し替える。
        // 作り直すと前の engine の解放と競合して映像が出ないことがある（VideoPlaybackSession.Open 参照）。

        var session = _video;
        if (session is not null)
        {
            ResetVideoUiState();
            IsVideoPreview = true;
            if (session.Open(entry.FullPath))
            {
                return;
            }

            // 開き直しに失敗したセッションは畳んで作り直す
            StopVideo();
        }

        session = VideoPlaybackSession.TryCreate(entry.FullPath);
        IsVideoPreview = true;
        if (session is null)
        {
            IsVideoUnavailable = true;
            return;
        }

        _video = session;
        IsVideoUnavailable = false;
        session.Changed += OnVideoSessionChanged;
        session.Ended += OnVideoSessionEnded;
        session.SetVolume(s_videoVolume);
        session.SetMuted(s_videoMuted);
        session.SetLoop(s_videoLooping);

        StartVideoPump();
    }

    private void StopVideo()
    {
        _videoPumpActive = false;

        if (_video is not null)
        {
            _video.Changed -= OnVideoSessionChanged;
            _video.Ended -= OnVideoSessionEnded;
            _video.Dispose();
            _video = null;
        }

        ResetVideoUiState();
        IsVideoPreview = false;
    }

    /// <summary>コントロールバーの表示値を初期状態へ戻す（セッション自体は畳まない）。</summary>
    private void ResetVideoUiState()
    {
        VideoFrame = null;
        IsVideoPlaying = false;
        IsVideoUnavailable = false;
        _videoStarted = false;
        VideoDurationSeconds = 0;
        VideoDurationText = FormatDuration(0);
        _suppressSeek = true;
        VideoPositionSeconds = 0;
        _suppressSeek = false;
        VideoPositionText = FormatDuration(0);
    }

    /// <summary>別のタブへ切り替わるときに呼ぶ。見えていないタブで音が鳴り続けないよう再生を畳む。</summary>
    public void SuspendGalleryVideo() => StopVideo();

    /// <summary>このタブへ戻ってきたときに呼ぶ。ギャラリーで動画を選んだままなら再生し直す。</summary>
    public void ResumeGalleryVideo()
    {
        if (_video is not null || !IsGalleryView || SelectedEntry is not { IsDirectory: false } entry)
        {
            return;
        }

        if (VideoPlaybackSession.IsPlayable(Path.GetExtension(entry.Name).ToLowerInvariant()))
        {
            UpdatePreview();
        }
    }

    /// <summary>
    /// フレームの取り出しをコンポジターの描画フレーム（＝垂直同期）に合わせて回す。
    ///
    /// 以前は 16ms 間隔の <see cref="DispatcherTimer"/> で回していたが、Win32 のディスパッチャーは
    /// タイマーを WM_TIMER で実装しているためシステムのタイマー分解能（約 15.6ms）へ丸められ、
    /// 実測で毎秒 35 回前後（約 28ms 間隔）しか回らなかった。30fps の動画を 28ms 間隔で取りに行くと、
    /// 1 枚を 1 回分だけ出したり 2 回分続けて出したりする（＝28ms と 57ms が混ざる）ため、
    /// 毎秒 30 枚を取れていても表示間隔がばらついてカクついて見える。
    /// 描画フレームへ同期させると毎秒 60 回まで上がり、30fps なら常に 2 フレーム保持で揃う。
    ///
    /// なお <see cref="VideoPlaybackSession.TryRenderNextFrame"/> は色変換と転送で 1 枚あたり
    /// 3ms 前後かかるため、描画パスの都合で毎秒 数フレームは 1 描画分ずれる。ここを詰めるには
    /// 転送を UI スレッド外へ出す必要があり、engine の生成スレッドと apartment の問題を伴う。
    /// </summary>
    private void StartVideoPump()
    {
        if (_videoPumpActive) return;
        _videoPumpActive = true;
        RequestVideoFrame();
    }

    private void RequestVideoFrame()
    {
        // 単一ウィンドウ構成なのでメインウィンドウをそのまま描画フレームの供給元にする
        var topLevel = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (topLevel is null)
        {
            _videoPumpActive = false;
            return;
        }

        topLevel.RequestAnimationFrame(OnVideoAnimationFrame);
    }

    private void OnVideoAnimationFrame(TimeSpan _)
    {
        if (!_videoPumpActive || _video is null)
        {
            _videoPumpActive = false;
            return;
        }

        if (_video.TryRenderNextFrame())
        {
            VideoFrame = _video.CurrentFrame;
        }

        // 再生位置は毎フレーム書き戻すとスライダーの再レイアウトが描画と競合するので間引く
        var now = Stopwatch.GetTimestamp();
        if (now - _lastVideoUiSync >= Stopwatch.Frequency / 10)
        {
            _lastVideoUiSync = now;
            SyncVideoPosition();
            IsVideoPlaying = _video.IsPlaying;
        }

        RequestVideoFrame();
    }

    private void SyncVideoPosition()
    {
        if (_video is null) return;

        // スライダーへ書き戻すだけなので、シーク扱いにしない
        _suppressSeek = true;
        VideoPositionSeconds = _video.Position;
        _suppressSeek = false;
        VideoPositionText = FormatDuration(_video.Position);
    }

    private void OnVideoSessionChanged(object? sender, EventArgs e)
    {
        if (_video is null || !ReferenceEquals(sender, _video)) return;

        if (_video.State == VideoPlaybackState.Failed)
        {
            IsVideoUnavailable = true;
            return;
        }

        if (Math.Abs(VideoDurationSeconds - _video.Duration) > 0.001)
        {
            VideoDurationSeconds = _video.Duration;
            VideoDurationText = FormatDuration(_video.Duration);
        }

        if (_video.State == VideoPlaybackState.Ready && !_videoStarted)
        {
            _videoStarted = true;
            _video.SetRate(s_videoRate);
            _video.Play();
        }

        IsVideoPlaying = _video.IsPlaying;
    }

    private bool _videoStarted;

    private void OnVideoSessionEnded(object? sender, EventArgs e)
    {
        if (_video is null || !ReferenceEquals(sender, _video)) return;
        IsVideoPlaying = _video.IsPlaying;
    }

    /// <summary>秒数を m:ss / h:mm:ss へ整形する。</summary>
    internal static string FormatDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes}:{span.Seconds:00}";
    }

    private async void UpdatePreview()
    {
        _previewCts?.Cancel();
        var cts = new CancellationTokenSource();
        _previewCts = cts;

        var entry = SelectedEntry;

        // 次も動画なら engine を残してソースだけ差し替える。動画以外へ移るときだけ完全に畳む。
        var nextIsVideo = IsGalleryView
            && entry is { IsDirectory: false }
            && VideoPlaybackSession.IsPlayable(Path.GetExtension(entry.Name).ToLowerInvariant());
        if (!nextIsVideo)
        {
            StopVideo();
        }

        if (entry is null || entry.IsDirectory)
        {
            ClearPrefetched();
            PreviewBitmap?.Dispose();
            PreviewBitmap = null;
            PreviewText = "";
            if (entry is null)
            {
                PreviewInfo = _selection.Count > 1
                    ? LocalizationService.Text("Text.Status.ItemsSelected", _selection.Count)
                    : "";
            }
            else
            {
                PreviewInfo = $"{entry.Name}\n" + LocalizationService.Text("Text.Type.FileFolder");
                _ = LoadFolderPreviewInfoAsync(entry, cts.Token);
            }

            return;
        }

        PreviewInfo = $"{entry.Name}\n{entry.TypeText}  {entry.SizeText}\n" + LocalizationService.Text("Text.Tooltip.Modified", entry.ModifiedText);
        var ext = Path.GetExtension(entry.Name).ToLowerInvariant();

        // ギャラリー表示中の動画は静止画プレビューではなく再生セッションへ切り替える。
        // 通常のプレビューペインでは従来どおりシェルサムネイル任せにする（常時再生させない）。
        if (IsGalleryView && VideoPlaybackSession.IsPlayable(ext))
        {
            PreviewBitmap?.Dispose();
            PreviewBitmap = null;
            PreviewText = "";
            StartVideo(entry);
            // 動画の隣に静止画が並んでいることは珍しくないので、ここでも先読みは仕込む。
            PrefetchGalleryNeighbors();
            return;
        }

        try
        {
            // RAW も新世代フォーマットも「ギャラリーの静止画」としては通常の画像と同じ扱いにする。
            // 経路が違うのはデコード元（Skia かシェルのコーデックか）だけで、解像度・鮮鋭化・
            // ガンマ・先読みは共通に効かせる。
            var isShellImage = IsShellDecodedImage(ext);
            if (IsPreviewableImage(entry))
            {
                // 先読み済みならデコードを待たずにそのまま出す（ホイール送りの待ち時間が消える）。
                var image = TakePrefetched(entry.FullPath);
                if (image is null)
                {
                    // ギャラリーは表示サイズで作り込む経路、プレビューペインは従来どおり幅指定だけ。
                    image = IsGalleryView
                        ? await Task.Run(() => DecodeGalleryBitmap(entry.FullPath, cts.Token), cts.Token)
                        : await Task.Run(
                            () => isShellImage
                                ? ShellThumbnailService.TryGetThumbnail(entry.FullPath, PreviewPaneDecodeWidth)
                                : ImageDecodeService.TryDecodeToWidth(entry.FullPath, PreviewPaneDecodeWidth, cts.Token),
                            cts.Token) is { } plain
                            ? new GalleryImage(plain, DisplaySized: false)
                            : null;
                    if (cts.IsCancellationRequested)
                    {
                        image?.Bitmap.Dispose();
                        return;
                    }
                }

                if (image is { } shown)
                {
                    var bmp = shown.Bitmap;
                    PreviewBitmap?.Dispose();
                    ApplyPreviewDisplaySize(shown);
                    PreviewBitmap = bmp;
                    PreviewText = "";
                    // 画像は寸法も表示する
                    PreviewInfo = $"{entry.Name}\n{entry.TypeText}  {entry.SizeText}  {bmp.PixelSize.Width}×{bmp.PixelSize.Height}\n" + LocalizationService.Text("Text.Tooltip.Modified", entry.ModifiedText);
                    // 表示が済んでから隣を仕込む（今出す 1 枚とデコードを取り合わせない）。
                    PrefetchGalleryNeighbors();
                    return;
                }

                // 読み取り自体に失敗した場合（コーデック未導入、クラウドドライブの瞬断など）は
                // 情報表示のみへフォールスルー
            }

            if (TextExtensions.Contains(ext) && entry.Size is < 512 * 1024)
            {
                var text = await Task.Run(() =>
                {
                    var lines = File.ReadLines(entry.FullPath).Take(300);
                    return string.Join(Environment.NewLine, lines);
                }, cts.Token);
                if (!cts.IsCancellationRequested)
                {
                    PreviewBitmap?.Dispose();
                    PreviewBitmap = null;
                    PreviewText = text;
                }

                return;
            }
        }
        catch (Exception ex)
        {
            // プレビュー失敗は情報表示のみにフォールバック（キャンセルは正常系なのでログ不要）
            if (ex is not OperationCanceledException)
            {
                Logger.LogException($"プレビューを生成できませんでした: {entry.FullPath}", ex);
            }
        }

        // このコールが既に新しい選択に置き換わっている（stale）なら、末尾のリセットで
        // 最新プレビューを消さない。Task.Run が実行前キャンセルで例外化して catch に落ちた場合に
        // ここへフォールスルーするため、リセット前に必ず自分が最新かを確認する。
        if (!ReferenceEquals(cts, _previewCts))
        {
            return;
        }

        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
        PreviewText = "";
    }

    /// <summary>フォルダー選択時のプレビュー情報（項目数と合計サイズを非同期計算、上限あり）。</summary>
    private async Task LoadFolderPreviewInfoAsync(FileSystemEntry entry, CancellationToken token)
    {
        try
        {
            var (count, size, capped) = await Task.Run(() =>
            {
                // 選択サイズの集計と同じ走査定義（EnumerateFileSizes）を使う。
                // ジャンクション先へは潜らない・クラウドプレースホルダーは数える、の意図もそちら参照。
                var files = EnumerateFileSizes(entry.FullPath, token);

                long total = 0;
                var n = 0;
                foreach (var fileSize in files)
                {
                    if (token.IsCancellationRequested || n >= 20000)
                    {
                        return (n, total, true);
                    }

                    n++;
                    total += fileSize;
                }

                return (n, total, false);
            }, token);

            if (!token.IsCancellationRequested && SelectedEntry == entry)
            {
                PreviewInfo = $"{entry.Name}\n" + LocalizationService.Text("Text.Type.FileFolder") + "\n"
                + LocalizationService.Text("Text.Preview.FolderSummary", $"{count}{(capped ? "+" : "")}", FileSystemEntry.FormatSize(size))
                + (capped ? LocalizationService.Text("Text.Preview.OrMore") : "");
            }
        }
        catch (Exception ex)
        {
            // 計算失敗時は基本情報のまま（キャンセルは正常系なのでログ不要）
            if (ex is not OperationCanceledException)
            {
                Logger.LogException($"フォルダー情報を計算できませんでした: {entry.FullPath}", ex);
            }
        }
    }

    // ===== フォルダー変更の自動検知（エクスプローラーと同じ自動更新） =====

    private IDisposable? _watcherSubscription;

    private void SetupWatcher(string path)
    {
        _watcherSubscription?.Dispose();
        _watcherSubscription = null;
        if (_isDetached || path == FileSystemService.ComputerPath)
        {
            return;
        }

        // 購読の確立は監視ハンドルを開く同期 I/O を伴う。切断中のネットワークフォルダーでは
        // SMB のタイムアウトまで返らないため、UI スレッドで待つとウィンドウごと固まる
        // （一覧の列挙を Task.Run へ逃がしているのと同じ理由）。確立だけ別スレッドで行い、
        // 出来上がった購読を UI スレッドへ戻して受け取る。
        // 受け取るまでの間は NeedsShellRefreshBackup が「監視なし」と見なすが、
        // 余分な保険リフレッシュが 1 回走るだけなので安全側に倒れる。
        var generation = _navigationGeneration;
        _ = Task.Run(() =>
        {
            var subscription = DirectoryObservationService.Subscribe(path, OnObservedDirectoryChanged);
            if (subscription is null)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                // 待っている間に別フォルダーへ移動した／タブが閉じたなら、この購読はもう要らない。
                if (_isDetached || generation != _navigationGeneration)
                {
                    subscription.Dispose();
                    return;
                }

                _watcherSubscription?.Dispose();
                _watcherSubscription = subscription;
            });
        });
    }

    /// <summary>現在パスの一覧列挙を最後に開始した UTC 時刻。多重リフレッシュ抑止の判定に使う。</summary>
    internal DateTime LastListLoadStartUtc { get; private set; }

    /// <summary>
    /// シェル verb / ドラッグ移動後の「時限の保険リフレッシュ」が必要かどうか。
    /// フォルダー監視が生きていれば変更はイベント経由で反映されるため保険は不要。
    /// 監視を開始できなかった場合（PC ビュー・監視失敗）だけ true。
    /// 検索結果の表示中は NavigateTo が検索を打ち切ってしまうため常に false（F5 は別経路）。
    /// </summary>
    internal bool NeedsShellRefreshBackup
        => _watcherSubscription is null && SearchText.Length == 0;

    private void OnObservedDirectoryChanged(DirectoryChangeBatch batch)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_isDetached || SearchText.Length > 0)
            {
                return;
            }

            // 差分で追随できない通知（監視の復帰・大量変更）だけ、従来どおり全体を読み直す。
            // 最後のファイルシステムイベントより後に列挙を開始済みなら、その読み込みが
            // 変更を反映済みなので読み直さない（操作直後の明示 Refresh との二重走行防止）。
            if (batch.NeedsFullReload)
            {
                // Error 復帰や監視バッファ超過は、通知時刻にかかわらず停止中の取りこぼしを含み得る。
                // 通常差分の重複抑止用時刻を流用せず、必ず全体を再列挙する。
                ReloadForExternalChange();
                return;
            }

            _ = ApplyDirectoryChangesAsync(batch);
        });
    }

    /// <summary>
    /// フォルダー監視が知らせてきた変更を、変わった項目だけに適用する。
    ///
    /// 以前はどんな変更でもフォルダー全体を読み直していたため、1 ファイル消えただけでも
    /// 全行の再構築（ItemsSource の差し替え）が起きて、進行中のクリック・ダブルクリックが
    /// 巻き添えで落ちていた。ここでは変化した項目の情報だけを取り直し、増減した行だけを
    /// 一覧へ足し引きするので、他の行のコンテナには一切触れない。
    /// </summary>
    private async Task ApplyDirectoryChangesAsync(DirectoryChangeBatch batch)
    {
        _pendingChangeBatches.Enqueue(batch);
        if (_isApplyingChangeBatches)
        {
            return;
        }

        _isApplyingChangeBatches = true;
        try
        {
            while (_pendingChangeBatches.Count > 0)
            {
                await ApplyDirectoryChangeBatchAsync(_pendingChangeBatches.Dequeue());
            }
        }
        finally
        {
            _isApplyingChangeBatches = false;
        }
    }

    /// <summary>適用待ちの監視バッチ。enqueue も dequeue も UI スレッドからしか起きない
    /// （<see cref="OnObservedDirectoryChanged"/> の Post 内で開始し、await の再開も UI スレッド）ため、
    /// ロックは要らない。</summary>
    private readonly Queue<DirectoryChangeBatch> _pendingChangeBatches = new();

    private bool _isApplyingChangeBatches;

    /// <summary>1 バッチぶんの変更を適用する。呼び出しは
    /// <see cref="ApplyDirectoryChangesAsync"/> が到着順に直列化する。</summary>
    internal async Task ApplyDirectoryChangeBatchAsync(DirectoryChangeBatch batch)
    {
        var path = CurrentPath;
        if (path == FileSystemService.ComputerPath)
        {
            // ドライブ一覧はファイル単位の変更と対応しないため、従来どおり読み直す
            NavigateTo(path, record: false);
            return;
        }

        var generation = _navigationGeneration;
        var options = _options;
        var targets = batch.Changes
            .Where(change => IsDirectChild(path, change.FullPath))
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }

        List<(DirectoryChange Change, FileSystemEntry? Fresh)> resolved;
        try
        {
            // 属性・サイズの取得は同期 I/O（切断中のネットワークパスではブロックする）なので背景で行う。
            //
            // 削除通知でも Kind を信じずに実状を見る。イベントが届いてからここへ来るまでに
            // 同名で作り直されていることがあり（上書き保存・ビルド出力）、Kind を信じて
            // 無条件に「消えた」とすると、ディスク上に在る行を一覧から落としてしまう。
            // 存在しなければ TryCreateEntry が null を返すので、結果は従来と同じ。
            resolved = await Task.Run(
                () => targets
                    .Select(change => (change, FileSystemService.TryCreateEntry(change.FullPath, options)))
                    .ToList(),
                _lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_isDetached || generation != _navigationGeneration || !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            return;
        }

        ApplyResolvedChanges(resolved);
    }

    /// <summary>取得し直した内容を母集合へ反映し、変化があれば並べ替え・絞り込みを通して一覧へ出す。</summary>
    private void ApplyResolvedChanges(List<(DirectoryChange Change, FileSystemEntry? Fresh)> resolved)
    {
        var removed = new HashSet<FileSystemEntry>();
        var replacements = new Dictionary<FileSystemEntry, FileSystemEntry>();
        var additions = new List<FileSystemEntry>();
        var changed = false;

        foreach (var (change, fresh) in resolved)
        {
            var existing = _entryByPath.GetValueOrDefault(change.FullPath);
            if (fresh is null)
            {
                // 消えた、あるいは隠し属性が付いて表示対象外になった
                if (existing is null || !removed.Add(existing))
                {
                    continue;
                }

                DisposeRetainedThumbnail(existing);
                existing.DisposeWindowsIcon();
                changed = true;
                continue;
            }

            if (existing is null)
            {
                additions.Add(fresh);
                changed = true;
                continue;
            }

            if (!existing.IsSameRowAs(fresh))
            {
                // 表示名や種別が変わった行は作り直す（同名で上書きされた場合など）
                replacements[existing] = fresh;
                DisposeRetainedThumbnail(existing);
                existing.DisposeWindowsIcon();
                changed = true;
                continue;
            }

            if (!existing.UpdateFrom(fresh))
            {
                continue;
            }

            // 中身が変わったのでサムネイルを読み直す。行は作り直さないためビューからの
            // 再要求が起きず、ここから明示的に走らせる（いま出ている画像は差し替わるまで残る）。
            changed = true;
            if (UsesThumbnails && existing.HasThumbnail)
            {
                existing.InvalidateThumbnail();
                _ = EnsureThumbnailAsync(existing);
            }
        }

        if (!changed)
        {
            return;
        }

        // 各変更ごとの List.Remove / IndexOf を避け、母集合は一度だけ走査して再構築する。
        // FileSystemWatcher の1バッチ（最大512件）でも O(n*k) にならない。
        var all = new List<FileSystemEntry>(_allEntries.Count - removed.Count + additions.Count);
        foreach (var existing in _allEntries)
        {
            if (removed.Contains(existing))
            {
                continue;
            }

            all.Add(replacements.GetValueOrDefault(existing) ?? existing);
        }
        all.AddRange(additions);

        SetAllEntries(ApplySort(all).ToList());
        ApplyFilter(keepOperationError: true);
        ReconcileSelectionWithEntries();
    }

    /// <summary>
    /// 監視差分で消えた行を、選択の側からも取り除く。
    ///
    /// 選択の実体は ListBox が持ち、通常は行が消えた時点で SelectionChanged →
    /// <see cref="SetSelection"/> と伝わる。ところが選択中でないタブには ListBox 自体が無く
    /// （タブの中身は SelectedTab の DataTemplate で作られるため）、裏で監視だけが進む。
    /// その間に選択中のファイルが外部から消されると、タブへ戻ってきたときに一覧からは消えているのに
    /// 「1 個の項目を選択」だけが残り、切り取り / 削除 / 名前変更が存在しないパスへ向く（実測で再現）。
    /// </summary>
    private void ReconcileSelectionWithEntries()
    {
        // 選択が無ければ照合する対象も無い。
        if (SelectedEntry is null && _selection.Count == 0) return;

        var alive = new HashSet<FileSystemEntry>(_allEntries);
        if (SelectedEntry is { } anchor && !alive.Contains(anchor))
        {
            SelectedEntry = null;
        }

        if (_selection.Count > 0 && _selection.Exists(e => !alive.Contains(e)))
        {
            SetSelection(_selection.Where(alive.Contains).ToList());
        }
    }

    /// <summary>path が parent の直下の項目か（監視は非再帰なので通常は真だが、念のため確かめる）。</summary>
    private static bool IsDirectChild(string parent, string path)
    {
        try
        {
            return Path.GetDirectoryName(path) is { Length: > 0 } directory
                   && WindowsPathIdentity.Instance.Equals(directory, parent);
        }
        catch
        {
            return false;
        }
    }

    // ===== 再帰検索（アドレスバーに検索語を入力して Enter） =====

    private CancellationTokenSource? _searchCts;

    /// <summary>
    /// サブフォルダーを含む検索を実行する（最大 1000 件）。走査は複数のワーカーで並列に行い、
    /// 結果は全件が揃うのを待たず、見つかった順に少しずつ一覧へ出す。
    /// </summary>
    public async Task SearchRecursiveAsync()
    {
        var query = SearchText.Trim();
        if (_isDetached || query.Length == 0 || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        // Enter からの即時実行時、保留中の絞り込みデバウンスが後から発火して
        // 検索結果を上書きしないようにキャンセルしておく（デバウンス経由の呼び出しでは無害）。
        _filterDebounceCts?.Cancel();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _searchCts = cts;
        var token = cts.Token;
        var generation = Interlocked.Increment(ref _searchGeneration);
        SetStatus("Text.Search.Searching");

        var root = CurrentPath;
        var showExt = _options.ShowExtensions;
        var showHidden = _options.ShowHidden;
        var useMaterialIcons = _options.IconSet == FileIconSet.Material;
        var preferLight = useMaterialIcons && MaterialIconService.IsLightTheme();

        var run = RecursiveSearchWalker.Start(
            root,
            query,
            showHidden,
            (ref SysEntry e) =>
            {
                var name = e.FileName.ToString();
                var isDir = e.IsDirectory;
                var fullPath = e.ToFullPath();
                return new FileSystemEntry
                {
                    Name = name,
                    DisplayName = isDir
                        ? ShellDisplayService.GetFolderDisplayName(fullPath, name, e.Attributes)
                        : !showExt && Path.GetFileNameWithoutExtension(name) is { Length: > 0 } stem ? stem : name,
                    FullPath = fullPath,
                    IsDirectory = isDir,
                    Size = isDir ? null : e.Length,
                    Modified = e.LastWriteTimeUtc.LocalDateTime,
                    Created = e.CreationTimeUtc.LocalDateTime,
                    IsHidden = (e.Attributes & FileAttributes.Hidden) != 0,
                    // 検索結果だけが持つ「場所」列用の親フォルダーパス。通常のフォルダー表示では
                    // FileSystemService.GetEntries 側が Location を指定しないので空文字列のまま。
                    Location = e.Directory.ToString(),
                    MaterialIconKey = useMaterialIcons
                        ? MaterialIconService.ResolveIconKey(name, isDir, preferLight)
                        : "",
                };
            },
            RecursiveSearchWalker.DefaultWorkerCount(root),
            token);

        var shown = new List<FileSystemEntry>();
        var pending = new List<FileSystemEntry>();
        var started = false;
        var truncated = false;

        // 検索語・場所・世代が変わっていたら、古い検索の結果は捨てる。
        bool IsCurrent()
            => !cts.IsCancellationRequested && !_isDetached && generation == _searchGeneration
               && string.Equals(root, CurrentPath, StringComparison.OrdinalIgnoreCase)
               && string.Equals(query, SearchText.Trim(), StringComparison.Ordinal);

        // 溜めた結果を一覧へ足す。最初の 1 回で「検索結果を表示している」区間が始まる
        // （詳細表示の「場所」列はこのフラグで出す）。0 件でも最後に 1 回は呼び、空の結果を表示する。
        void Flush()
        {
            if (!started)
            {
                started = true;
                if (UsesThumbnails) ResetThumbnailScope();
                ClearSearchEntries();
                IsSearchResults = true;
            }

            foreach (var entry in pending)
            {
                // 切り取り状態は UI スレッドでここで反映する（通常行の FileSystemService.GetEntries と同じ判定）。
                // バックグラウンドの生成時に読むと、走査中に切り取りが変わった場合に OnCutStateChanged の
                // 反映対象（_searchEntryByPath）へ入る前の行が古い状態のまま残るため。
                entry.IsCut = ClipboardFileService.IsCutPath(entry.FullPath);
                _searchEntryByPath[entry.FullPath] = entry;
            }

            shown.AddRange(pending);
            pending.Clear();
            ReplaceEntries(ApplySort(shown));
        }

        try
        {
            var reader = run.Results;
            var lastFlush = Stopwatch.GetTimestamp();
            while (true)
            {
                var canRead = reader.WaitToReadAsync(token).AsTask();
                if (pending.Count > 0 && !canRead.IsCompleted
                    && await Task.WhenAny(canRead, Task.Delay(SearchFlushIntervalMs, token)) != canRead)
                {
                    // 新しい結果が来ない間も、溜めた分を取りこぼさず出す。
                    if (!IsCurrent())
                    {
                        cts.Cancel();
                        return;
                    }

                    Flush();
                    lastFlush = Stopwatch.GetTimestamp();
                }

                if (!await canRead)
                {
                    break;
                }

                while (pending.Count < SearchBatchSize && reader.TryRead(out var item))
                {
                    pending.Add(item);
                }

                if (!IsCurrent())
                {
                    cts.Cancel();
                    return;
                }

                // 最初の結果はすぐ出す。以降は件数か時間でまとめる（1 回の増分は一覧の差分更新に収まる件数にする）。
                if (!started
                    || pending.Count >= SearchBatchSize
                    || Stopwatch.GetElapsedTime(lastFlush).TotalMilliseconds >= SearchFlushIntervalMs)
                {
                    Flush();
                    lastFlush = Stopwatch.GetTimestamp();
                }
            }

            truncated = await run.Completion;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // ルート消失やドライブ切断など。無言のまま「検索中...」表示で止めない（NavigateToAsync と同じ規約）。
            cts.Cancel();
            Logger.LogException($"再帰検索に失敗しました: {root}", ex);
            if (!_isDetached && generation == _searchGeneration)
            {
                SetStatus("Text.Search.Failed", ex.Message);
            }

            return;
        }

        if (!IsCurrent())
        {
            return;
        }

        Flush();
        SetStatus(truncated ? "Text.Search.Truncated" : "Text.Search.Found", shown.Count);
    }

    /// <summary>検索結果を一覧へ足すときの 1 回あたりの最大件数。一覧の差分更新（MaxPatchedEntryChanges）に収める。</summary>
    private const int SearchBatchSize = 128;

    /// <summary>検索結果を一覧へ足す最短の間隔（ミリ秒）。</summary>
    private const int SearchFlushIntervalMs = 60;

    // ===== アイコンビューの画像・動画・PDFサムネイル =====

    private ThumbnailScope? _thumbnailScope;
    // 表示中・選択中の作業セットは保護し、それ以外の古い画像をこの保持予算で回収する。
    private const long ThumbnailRetentionBudgetBytes = 128L * 1024 * 1024;
    private long _thumbnailRetainedBytes;
    private readonly LinkedList<FileSystemEntry> _thumbnailRecency = new();
    private readonly Dictionary<FileSystemEntry, (long Bytes, LinkedListNode<FileSystemEntry> Node)> _thumbnailRetention = new();
    private readonly Dictionary<object, FileSystemEntry> _thumbnailViewportOwners = new(ReferenceEqualityComparer.Instance);
    // 所有者数の更新は UI スレッドのみ。読み込みワーカーは可視集合の有無だけを参照する。
    private readonly ConcurrentDictionary<FileSystemEntry, int> _thumbnailVisibleEntries = new();
    private bool _thumbnailTrimPending;

    /// <summary>表示世代の切替後、残っている行のビューポート通知を View から再登録する。</summary>
    public event EventHandler? ThumbnailViewportResetRequested;

    /// <summary>行コントロールをキーに実際の可視状態を登録する。再利用時は旧 entry の登録を外す。</summary>
    public void SetThumbnailViewport(object owner, FileSystemEntry? entry, bool visible)
    {
        if (_isDetached || !visible || entry is null || !ReferenceEquals(GetImageEntry(entry.FullPath), entry))
        {
            ClearThumbnailViewport(owner);
            return;
        }

        if (_thumbnailViewportOwners.TryGetValue(owner, out var previous) && ReferenceEquals(previous, entry))
        {
            TouchRetainedThumbnail(entry);
            return;
        }

        RemoveThumbnailViewportOwner(owner);
        _thumbnailViewportOwners[owner] = entry;
        _thumbnailVisibleEntries[entry] = _thumbnailVisibleEntries.TryGetValue(entry, out var count) ? count + 1 : 1;
        TouchRetainedThumbnail(entry);
        RequestThumbnailTrim();
    }

    public void ClearThumbnailViewport(object owner)
    {
        RemoveThumbnailViewportOwner(owner);
        RequestThumbnailTrim();
    }

    private void RemoveThumbnailViewportOwner(object owner)
    {
        if (!_thumbnailViewportOwners.Remove(owner, out var previous)) return;

        var count = _thumbnailVisibleEntries[previous];
        if (count == 1)
            _thumbnailVisibleEntries.TryRemove(previous, out _);
        else
            _thumbnailVisibleEntries[previous] = count - 1;
    }

    private void ResetThumbnailViewports()
    {
        _thumbnailViewportOwners.Clear();
        _thumbnailVisibleEntries.Clear();
        if (!_isDetached) ThumbnailViewportResetRequested?.Invoke(this, EventArgs.Empty);
        RequestThumbnailTrim();
    }

    private void RequestThumbnailTrim()
    {
        if (_thumbnailTrimPending || _isDetached) return;
        _thumbnailTrimPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _thumbnailTrimPending = false;
            TrimRetainedThumbnails();
        }, DispatcherPriority.Background);
    }

    private void TouchRetainedThumbnail(FileSystemEntry entry)
    {
        if (!_thumbnailRetention.TryGetValue(entry, out var retained)) return;
        _thumbnailRecency.Remove(retained.Node);
        _thumbnailRecency.AddLast(retained.Node);
    }

    private void ForgetRetainedThumbnail(FileSystemEntry entry)
    {
        if (!_thumbnailRetention.Remove(entry, out var retained)) return;
        _thumbnailRecency.Remove(retained.Node);
        _thumbnailRetainedBytes -= retained.Bytes;
    }

    private void RetainThumbnail(FileSystemEntry entry, Bitmap bitmap)
    {
        ForgetRetainedThumbnail(entry);
        var pixels = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height;
        var bytes = Math.Min(pixels, long.MaxValue / 4) * 4;
        _thumbnailRetention[entry] = (bytes, _thumbnailRecency.AddLast(entry));
        _thumbnailRetainedBytes += bytes;
        TrimRetainedThumbnails();
    }

    private void TrimRetainedThumbnails()
    {
        if (_thumbnailRetainedBytes <= ThumbnailRetentionBudgetBytes) return;
        var protectedEntries = new HashSet<FileSystemEntry>(_selection);
        if (SelectedEntry is { } selected) protectedEntries.Add(selected);
        for (var node = _thumbnailRecency.First; node is not null && _thumbnailRetainedBytes > ThumbnailRetentionBudgetBytes;)
        {
            var next = node.Next;
            var entry = node.Value;
            if (!_thumbnailVisibleEntries.ContainsKey(entry) && !protectedEntries.Contains(entry))
            {
                ForgetRetainedThumbnail(entry);
                // entry が所有する画像だけを解放し、再訪時の読み込み完了フラグも戻す。
                entry.DisposeThumbnail();
            }
            node = next;
        }
    }

    private void DisposeRetainedThumbnail(FileSystemEntry entry)
    {
        ForgetRetainedThumbnail(entry);
        entry.DisposeThumbnail();
        if (_thumbnailVisibleEntries.ContainsKey(entry)) RemoveViewportOwnersOf(entry);
    }

    // ラムダのキャプチャ用の割り当てを表示中の項目に限るため、別メソッドに分けている。
    private void RemoveViewportOwnersOf(FileSystemEntry entry)
    {
        foreach (var owner in _thumbnailViewportOwners.Where(pair => ReferenceEquals(pair.Value, entry)).Select(pair => pair.Key).ToArray())
            RemoveThumbnailViewportOwner(owner);
    }

    // 最大160論理pxを200% DPIでも等倍表示できる解像度。画質と一覧のメモリ使用量を両立する。
    private const int ThumbnailPixelSize = 320;
    // 1段目に出す低解像度。Exif 埋め込みサムネイルや Windows のサムネイルキャッシュがそのまま返る大きさ。
    private const int ThumbnailPreviewPixelSize = 96;
    private const int WindowsIconPixelSize = 256;
    private ThumbnailScope? _windowsIconScope;

    /// <summary>サムネイル読み込みの世代。フォルダー移動のたびに作り直して旧フォルダー分を打ち切る。
    /// 同時実行枠と読み込み中セットも世代ごとに分けることで、応答の遅い項目（クラウド同期フォルダー等）が
    /// 移動先フォルダーの読み込みを塞がないようにする。</summary>
    private sealed class ThumbnailScope
    {
        private readonly CancellationTokenSource _cts;

        public ThumbnailScope(CancellationToken lifetime)
            => _cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);

        public CancellationToken Token => _cts.Token;

        public SemaphoreSlim Gate { get; } = new(4, 4);

        public ConcurrentDictionary<string, byte> Loading { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>この世代を打ち切る。linked CTS は _lifetimeCts へコールバック登録が残るため必ず破棄し、
        /// Gate は実行中のタスクが Release するので破棄せず GC に任せる。</summary>
        public void Cancel()
        {
            _cts.Cancel();
            _cts.Dispose();
        }
    }

    /// <summary>サムネイル読み込みを新しい世代へ切り替える（旧世代は即座に打ち切る）。</summary>
    private void ResetThumbnailScope()
    {
        var previous = _thumbnailScope;
        _thumbnailScope = new ThumbnailScope(_lifetimeCts.Token);
        previous?.Cancel();
        ResetThumbnailViewports();
    }

    private void CancelThumbnailScope()
    {
        _thumbnailScope?.Cancel();
        _thumbnailScope = null;
        ResetThumbnailViewports();
    }

    partial void OnViewModeChanged(ViewMode value)
    {
        RunGalleryMlCommand.NotifyCanExecuteChanged();
        // 表示モードごとに別の ListBox が選択の実体を持つため、切り替え前の集合を
        // 新しく表示される一覧へ渡す。SelectedItem バインディングだけでは複数選択を復元できない。
        if (_selection.Count > 1)
        {
            SelectionRestoreRequested?.Invoke(this, _selection.ToList());
        }

        // 表示メニューのプリセットをスライダー値に反映
        IconSize = value switch
        {
            ViewMode.ExtraLargeIcons => 96,
            ViewMode.LargeIcons => 56,
            ViewMode.MediumIcons => 32,
            _ => IconSize,
        };

        if (UsesThumbnails)
        {
            ResetThumbnailScope();
        }
        else
        {
            CancelThumbnailScope();
        }

        HandleGalleryTransition();
        SaveFolderViewSettings();
    }

    partial void OnIconSizeChanged(double value)
    {
        // サイズスライダーはギャラリーの出入りに関与しない（2026-08-06 以降は ViewMode が唯一の切り替え）。
        SaveFolderViewSettings();
    }

    /// <summary>直前のギャラリー状態。遷移（入る / 出る）を 1 回だけ処理するために保持する。</summary>
    private bool _wasGalleryView;

    private void HandleGalleryTransition()
    {
        if (IsGalleryView == _wasGalleryView)
        {
            return;
        }

        _wasGalleryView = IsGalleryView;
        ResetGalleryZoom();
        GalleryTransitioned?.Invoke(this, IsGalleryView);
        if (IsGalleryView)
        {
            // 選択がなければ先頭から閲覧を始め、ギャラリー解像度で読み直す
            SelectedEntry ??= Entries.FirstOrDefault();
            UpdatePreview();
            UpdateGalleryMetadata();
        }
        else if (_previewEnabled)
        {
            UpdatePreview(); // プレビューペイン解像度に戻す
            ClearGalleryMetadata();
        }
        else
        {
            ClearPreview();
            ClearGalleryMetadata();
        }
    }

    partial void OnSortKeyChanged(string value)
        => SaveFolderViewSettings();

    partial void OnSortAscendingFlagChanged(bool value)
        => SaveFolderViewSettings();

    // 列幅もフォルダーごとに覚える。ヘッダーの Thumb ドラッグ中は高頻度で届くが、
    // FolderViewSettingsService 側が 750ms の遅延保存でまとめるのでここでは素直に呼ぶ。
    partial void OnColNameWidthChanged(double value) => SaveFolderViewSettings();

    partial void OnColModifiedWidthChanged(double value) => SaveFolderViewSettings();

    partial void OnColCreatedWidthChanged(double value) => SaveFolderViewSettings();

    partial void OnColTypeWidthChanged(double value) => SaveFolderViewSettings();

    partial void OnColSizeWidthChanged(double value) => SaveFolderViewSettings();

    partial void OnColLocationWidthChanged(double value) => SaveFolderViewSettings();

    public async Task EnsureThumbnailAsync(FileSystemEntry entry)
    {
        TouchRetainedThumbnail(entry);
        // 安価な判定を先に済ませる。このメソッドは EffectiveViewportChanged から
        // 1 項目あたりレイアウト中に何度も呼ばれるため、対象外のときに拡張子判定まで
        // 走らせると（詳細・一覧表示では毎回まるごと無駄になる）無視できない回数になる。
        if (!UsesThumbnails || _isDetached || entry.IsDirectory || entry.IsThumbnailFinal
            || !_thumbnailVisibleEntries.ContainsKey(entry)
            || !ReferenceEquals(GetImageEntry(entry.FullPath), entry)
            || _thumbnailScope is not { } scope)
        {
            return;
        }

        var extension = Path.GetExtension(entry.Name).ToLowerInvariant();
        var isImage = ImageExtensions.Contains(extension);
        var isPdf = extension == ".pdf";
        // 動画は再生対象と同じ範囲をサムネイル対象にする（定義を 2 箇所に持たない）
        var useShellThumbnail = VideoPlaybackSession.IsPlayable(extension)
            || RawThumbnailExtensions.Contains(extension)
            || ShellImageThumbnailExtensions.Contains(extension);
        if ((!isImage && !isPdf && !useShellThumbnail)
            || (isImage && entry.Size is null or > 32 * 1024 * 1024)
            // PDF は pdfium へ渡す前に全体をメモリへ載せるので、画像と同じくサイズで先に弾く
            // （ここを抜くと巨大なスキャン PDF が並んだフォルダーで同時実行ぶんの巨大配列が積み上がる）。
            || (isPdf && entry.Size is null or > PdfThumbnailService.MaxFileBytes)
            || !scope.Loading.TryAdd(entry.FullPath, 0))
        {
            return;
        }

        var token = scope.Token;
        var skippedOutsideViewport = false;
        var finalQueued = false;
        void RequireVisible()
        {
            if (_thumbnailVisibleEntries.ContainsKey(entry)) return;
            skippedOutsideViewport = true;
            throw new OperationCanceledException();
        }
        try
        {
            // 1段目: ファイルが持つ低解像度サムネイル（Exif 埋め込み / Windows のサムネイルキャッシュ）。
            // 2段目よりずっと速く返るので、まず絵を出して体感速度を上げる。
            // PDF は Shell からサムネイルを取れないため飛ばす。
            if (!isPdf && entry.Thumbnail is null)
            {
                var preview = await LoadThumbnailAsync(
                    scope,
                    token,
                    () =>
                    {
                        RequireVisible();
                        return ShellThumbnailService.TryGetThumbnail(entry.FullPath, ThumbnailPreviewPixelSize);
                    })
                    .ConfigureAwait(false);
                PostThumbnail(entry, preview, token, isFinal: false);
            }

            // 2段目: 表示解像度。同時実行枠を握り直すため、画面内の各項目へ1段目が行き渡ってから走る。
            var full = await LoadThumbnailAsync(scope, token, () =>
            {
                // スクロールで画面外へ出た待機要求は、デコードせず終える。
                RequireVisible();
                if (isPdf)
                {
                    return PdfThumbnailService.TryGetThumbnail(entry.FullPath, ThumbnailPixelSize);
                }

                if (useShellThumbnail)
                {
                    return ShellThumbnailService.TryGetThumbnail(entry.FullPath, ThumbnailPixelSize);
                }

                return ImageDecodeService.TryDecodeToWidth(entry.FullPath, ThumbnailPixelSize, token);
            }).ConfigureAwait(false);
            PostThumbnail(entry, full, token, isFinal: true, completedScope: scope);
            finalQueued = true;
        }
        catch (OperationCanceledException) { }
        // 世代交代で linked CTS を破棄した直後に待機へ入った場合。打ち切りと同じ扱いにする。
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Logger.LogException($"サムネイルを読み込めませんでした: {entry.FullPath}", ex);
        }
        finally
        {
            if (!finalQueued) Dispatcher.UIThread.Post(() =>
            {
                // 中断した要求だけ解放し、再訪した現行行へ引き継ぐ。
                scope.Loading.TryRemove(entry.FullPath, out _);
                // 旧要求の待機中に再訪した場合だけ、新たに読み込む。
                if (skippedOutsideViewport && ReferenceEquals(scope, _thumbnailScope) && !token.IsCancellationRequested
                    && GetImageEntry(entry.FullPath) is { } current && _thumbnailVisibleEntries.ContainsKey(current))
                    _ = EnsureThumbnailAsync(current);
            }, DispatcherPriority.Background);
        }
    }

    /// <summary>同時実行枠を確保してサムネイル生成（または Windows 標準アイコン取得）を1段だけ実行する。
    /// 枠は段ごとに解放し、高解像度読み込みが他項目の低解像度読み込みを追い越さないようにする。</summary>
    private static async Task<Bitmap?> LoadThumbnailAsync(
        ThumbnailScope scope,
        CancellationToken token,
        Func<Bitmap?> load)
    {
        await scope.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return load();
            }, token).ConfigureAwait(false);
        }
        finally
        {
            scope.Gate.Release();
        }
    }

    /// <summary>読み込み済みサムネイルを UI スレッドへ渡す。読み込み自体は ConfigureAwait(false) で
    /// UI スレッドを経由させず、反映だけを入力より低い優先度で流すことで、画像が大量にあるフォルダーでも
    /// ダブルクリックやスクロールがサムネイル処理に待たされないようにする。</summary>
    private void PostThumbnail(FileSystemEntry entry, Bitmap? bitmap, CancellationToken token, bool isFinal,
        ThumbnailScope? completedScope = null)
        => Dispatcher.UIThread.Post(() =>
        {
            try
            {
                PublishThumbnail(entry, bitmap, token, isFinal);
            }
            finally
            {
                // 最終画像の反映と占有解除の間に、再訪の読込要求を挟ませない。
                completedScope?.Loading.TryRemove(entry.FullPath, out _);
            }
        }, DispatcherPriority.Background);

    /// <summary>読み込んだサムネイルを現行 entry へ渡す。アイコンと同様、リフレッシュで entry が
    /// 置き換わっていたら同一パスの現行 entry を探して引き渡す。</summary>
    private void PublishThumbnail(FileSystemEntry entry, Bitmap? bitmap, CancellationToken token, bool isFinal)
    {
        var target = token.IsCancellationRequested || _isDetached || !UsesThumbnails
            ? null
            : GetImageEntry(entry.FullPath);
        if (target is null || target.IsThumbnailFinal)
        {
            bitmap?.Dispose();
            return;
        }

        if (bitmap is not null)
        {
            target.SetThumbnail(bitmap, isFinal);
            RetainThumbnail(target, bitmap);
        }
        else if (isFinal && _thumbnailVisibleEntries.ContainsKey(target))
        {
            // 高解像度が得られなかった項目は、スクロールのたびに再試行しないよう完了扱いにする。
            target.MarkThumbnailFinal();
        }
    }

    [RelayCommand]
    private void ToggleCompactView() => IsCompactView = !IsCompactView;

    /// <summary>フィルタ前の全エントリ（検索の母集合）。</summary>
    private List<FileSystemEntry> _allEntries = new();

    /// <summary>通常フォルダーのパス→現行エントリの対応表。監視差分と画像反映の線形探索を避ける
    /// （数万件フォルダーでは全件スクロールで累積 O(n²) になるため）。</summary>
    private Dictionary<string, FileSystemEntry> _entryByPath = new(WindowsPathIdentity.Instance);

    /// <summary>再帰検索の行は通常フォルダーの監視対象とは別に所有する。</summary>
    private readonly Dictionary<string, FileSystemEntry> _searchEntryByPath = new(WindowsPathIdentity.Instance);

    private FileSystemEntry? GetImageEntry(string path)
        => (IsSearchResults ? _searchEntryByPath : _entryByPath).GetValueOrDefault(path);

    private void ClearSearchEntries()
    {
        DisposeEntryImages(_searchEntryByPath.Values);
        _searchEntryByPath.Clear();
    }

    /// <summary>_allEntries と _entryByPath を常に同時に差し替える。</summary>
    private void SetAllEntries(List<FileSystemEntry> entries)
    {
        _allEntries = entries;
        var map = new Dictionary<string, FileSystemEntry>(entries.Count, WindowsPathIdentity.Instance);
        foreach (var entry in entries)
        {
            map[entry.FullPath] = entry;
        }
        _entryByPath = map;
    }

    private bool _isLoadingEntries = true;
    private bool _lastListLoadFailed;

    /// <summary>実際に読み込みが完了した空フォルダーだけを空表示にする。
    /// 読み込み中・失敗・検索0件は StatusText が状態を説明するため重ねて表示しない。</summary>
    public bool HasNoEntries
        => _allEntries.Count == 0
           && !_isLoadingEntries
           && !_lastListLoadFailed
           && SearchText.Trim().Length == 0;

    private void SetListLoadState(bool loading, bool failed)
    {
        _isLoadingEntries = loading;
        _lastListLoadFailed = failed;
        OnPropertyChanged(nameof(HasNoEntries));
        OnPropertyChanged(nameof(CanCreateNew));
        NotifySelectionCommandsChanged();
        PasteCommand.NotifyCanExecuteChanged();
    }

    /// <summary>選択と一覧の状態に依存する操作コマンド（切り取り・コピー・削除・完全削除・名前の変更）の
    /// 実行可否の再評価を通知する。貼り付けは選択に依存しないので含めない。</summary>
    private void NotifySelectionCommandsChanged()
    {
        CutCommand.NotifyCanExecuteChanged();
        CopyCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        DeletePermanentCommand.NotifyCanExecuteChanged();
        RenameCommand.NotifyCanExecuteChanged();
    }

    /// <summary>選択中フォルダーのサイズ集計を中止し、解除トークンを破棄する。
    /// 集計中の結果が後から届いて、消した・変わった選択情報を書き戻さないようにする。</summary>
    private void CancelSelectionSizeWalk()
    {
        _selectionSizeCts?.Cancel();
        _selectionSizeCts?.Dispose();
        _selectionSizeCts = null;
    }

    /// <summary>アドレス欄に出すパス表記。ドライブ一覧（空文字パス）は "PC" と表示する。</summary>
    private static string ToPathText(string path)
        => path == FileSystemService.ComputerPath ? "PC" : path;

    /// <summary>利用不能になった固定先の古い行と選択を破棄し、同名パスへの誤操作を防ぐ。</summary>
    private void ClearEntriesForUnavailablePath()
    {
        ClearSearchEntries();
        IsSearchResults = false;
        DisposeEntryImages(_allEntries);
        SelectedEntry = null;
        if (_selection.Count > 0)
        {
            SetSelection([]);
        }

        SetAllEntries([]);
        ReplaceEntries([]);
    }

    private string SortGlyph(string key)
        => SortKey == key ? (SortAscendingFlag ? "\uE70E" : "\uE70D") : "";

    public string NameSortGlyph => SortGlyph(SortKeys.Name);
    public string ModifiedSortGlyph => SortGlyph(SortKeys.Modified);
    public string TypeSortGlyph => SortGlyph(SortKeys.Type);
    public string SizeSortGlyph => SortGlyph(SortKeys.Size);
    public string CreatedSortGlyph => SortGlyph(SortKeys.Created);
    public string LocationSortGlyph => SortGlyph(SortKeys.Location);

    public bool IsSortByName => SortKey == SortKeys.Name;
    public bool IsSortByModified => SortKey == SortKeys.Modified;
    public bool IsSortByCreated => SortKey == SortKeys.Created;
    public bool IsSortByType => SortKey == SortKeys.Type;
    public bool IsSortBySize => SortKey == SortKeys.Size;
    public bool IsSortByLocation => SortKey == SortKeys.Location;
    public bool IsSortAscending => SortAscendingFlag;
    public bool IsSortDescending => !SortAscendingFlag;

    private string _currentPath = FileSystemService.ComputerPath;

    /// <summary>現在表示中のパス。FileSystemService.ComputerPath ならドライブ一覧。
    /// 変更通知はサイドバーのツリー同期（MainWindowViewModel）が購読する。</summary>
    public string CurrentPath
    {
        get => _currentPath;
        private set
        {
            if (SetProperty(ref _currentPath, value))
            {
                OnPropertyChanged(nameof(IsComputerRoot));
                OnPropertyChanged(nameof(CanChangeViewMode));
                OnPropertyChanged(nameof(CanCopyPath));
                OnPropertyChanged(nameof(CanCopyFolderPath));
            }
        }
    }

    /// <summary>「PC」（ドライブ一覧）を表示中か。</summary>
    public bool IsComputerRoot => CurrentPath == FileSystemService.ComputerPath;

    /// <summary>
    /// 表示方法を切り替えられるか。「PC」はドライブの名前・空き容量・使用率バーを見る場所なので
    /// 並べて表示に固定し、メニュー・Ctrl+ホイールのどちらからも変えられないようにする。
    /// </summary>
    public bool CanChangeViewMode => !IsComputerRoot && !IsSettingsTab;

    private readonly FileEntryCollection _entries = new();

    /// <summary>表示中の一覧。増減は差分で通知されるので、1 件の変化で全行が作り直されることはない
    /// （<see cref="ReplaceEntries"/> と <see cref="FileEntryCollection"/> を参照）。</summary>
    public FileEntryCollection Entries => _entries;

    /// <summary>Entries を差し替えた回数。非同期処理が「自分が見ていた一覧のままか」を確かめるのに使う。</summary>
    private int _entriesRevision;

    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; } = new();

    public bool IsDetailsView => ViewMode == ViewMode.Details;

    public bool IsListView => ViewMode is ViewMode.List or ViewMode.SmallIcons;

    public bool IsIconsView => ViewMode is ViewMode.ExtraLargeIcons or ViewMode.LargeIcons or ViewMode.MediumIcons;

    /// <summary>エクスプローラーの「並べて表示」。サイズはスライダーに追従せず固定（本家と同じ）。</summary>
    public bool IsTilesView => ViewMode == ViewMode.Tiles;

    /// <summary>サムネイルを読み込む表示か。並べて表示も 48px のサムネイルを出す（エクスプローラーと同じ）。
    /// ギャラリーは下部フィルムストリップがサムネイルそのものなので、当然ここに含める。</summary>
    public bool UsesThumbnails => IsIconsView || IsTilesView || IsGalleryView;

    /// <summary>小アイコンは横方向へ折り返し、一覧は縦方向を埋めてから次の列へ進む。</summary>
    public Avalonia.Layout.Orientation ListOrientation
        => ViewMode == ViewMode.SmallIcons
            ? Avalonia.Layout.Orientation.Horizontal
            : Avalonia.Layout.Orientation.Vertical;

    /// <summary>
    /// アイコン表示のサイズ（Finder のスライダーと同じ無段階ズーム）。
    /// 表示メニューの 特大 / 大 / 中 はこの値のプリセット。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IconFontSize), nameof(IconItemWidth), nameof(IconCellWidth), nameof(IconCellHeight))]
    private double _iconSize = 28;

    public double IconFontSize => IconSize;

    /// <summary>ギャラリー表示か。ナビゲーション / プレビューを隠し、1 枚を大きく表示して
    /// 下部フィルムストリップで送る。
    ///
    /// 以前は「アイコン表示 かつ サイズスライダーが最大」という派生状態だったが、
    /// スライダーを一番右まで動かしただけで意図せず入ってしまうため、
    /// ステータスバー / 表示メニューから選ぶ独立した <see cref="ViewMode"/> にした（2026-08-06）。
    /// スライダーは <see cref="IsIconsView"/> のときだけ出るので、ギャラリー中は表示されない。</summary>
    public bool IsGalleryView => ViewMode == ViewMode.Gallery;

    /// <summary>アイコンビューのセル幅（アイコンサイズに追従）。</summary>
    public double IconItemWidth => Math.Max(96, IconSize * 1.7);

    /// <summary>ListBoxItem の余白を含む、仮想化パネル上のセル幅。
    /// 内訳は 中身(IconItemWidth) + Padding 4×2 + Margin 6×2 で、
    /// Margin ぶんがタイル同士の隙間（範囲ドラッグの掴みしろ）になる。</summary>
    public double IconCellWidth => IconItemWidth + 20;

    /// <summary>アイコン・2 行の名前・ListBoxItem の余白を含む、仮想化パネル上のセル高。
    /// AutoItemHeight により実際の行高はこの値を下限として内容に合わせて伸びる。</summary>
    public double IconCellHeight => IconSize + 50;

    public bool IsViewExtraLarge => ViewMode == ViewMode.ExtraLargeIcons;
    public bool IsViewLarge => ViewMode == ViewMode.LargeIcons;
    public bool IsViewMedium => ViewMode == ViewMode.MediumIcons;
    public bool IsViewSmall => ViewMode == ViewMode.SmallIcons;
    public bool IsViewList => ViewMode == ViewMode.List;
    public bool IsViewDetails => ViewMode == ViewMode.Details;
    public bool IsViewTiles => ViewMode == ViewMode.Tiles;
    public bool IsViewGallery => ViewMode == ViewMode.Gallery;

    public bool ShowHidden => _options.ShowHidden;

    public bool ShowExtensions => _options.ShowExtensions;

    /// <summary>Chrome の設定タブに相当（ファイル UI の代わりにオプション画面を表示）。</summary>
    public bool IsSettingsTab { get; }

    public bool IsNormalTab => !IsSettingsTab;

    /// <summary>「戻る」履歴（先頭 = 直前）。ナビゲーションボタンの右クリックメニュー用。</summary>
    public IReadOnlyList<string> BackHistory => _back.ToArray();

    /// <summary>「進む」履歴（先頭 = 直後）。</summary>
    public IReadOnlyList<string> ForwardHistory => _forward.ToArray();

    /// <summary>同じ場所のタブへの統合、または固定タブからの移動で履歴を引き継ぐ。</summary>
    internal void RestoreNavigationHistory(IReadOnlyList<string> back, IReadOnlyList<string> forward)
    {
        _back.Clear();
        for (var i = back.Count - 1; i >= 0; i--)
        {
            _back.Push(back[i]);
        }

        _forward.Clear();
        for (var i = forward.Count - 1; i >= 0; i--)
        {
            _forward.Push(forward[i]);
        }

        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    /// <summary>履歴メニューから N 段まとめて戻る / 進む。</summary>
    public void GoHistorySteps(int steps, bool back)
        => _ = NavigateHistoryAsync(steps, back);

    public TabViewModel(string initialPath, ShellOptions options, bool isSettingsTab = false)
        : this(initialPath, options, folderViewSettings: null, initialViewSettings: null, isSettingsTab)
    {
    }

    /// <summary>表示範囲に入った項目の Windows Shell アイコンをバックグラウンドで取得する。</summary>
    public async Task EnsureWindowsIconAsync(FileSystemEntry entry)
    {
        if (_options.IconSet != FileIconSet.Windows || _isDetached || entry.WindowsIcon is not null
            || !ReferenceEquals(GetImageEntry(entry.FullPath), entry))
        {
            return;
        }

        var scope = _windowsIconScope ??= new ThumbnailScope(_lifetimeCts.Token);
        if (!scope.Loading.TryAdd(entry.FullPath, 0)) return;
        var token = scope.Token;
        try
        {
            // 同時実行枠の確保・解放はサムネイルと同じ規約（LoadThumbnailAsync）に任せる。
            var bitmap = await LoadThumbnailAsync(
                scope,
                token,
                () => ShellThumbnailService.TryGetIcon(entry.FullPath, WindowsIconPixelSize)).ConfigureAwait(false);

            // 反映だけを UI スレッドへ、入力より低い優先度で流す（サムネイルと同じ理由）。
            Dispatcher.UIThread.Post(
                () => PublishWindowsIcon(entry, bitmap, token),
                DispatcherPriority.Background);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.LogException($"Windows標準アイコンを読み込めませんでした: {entry.FullPath}", ex);
        }
        finally
        {
            scope.Loading.TryRemove(entry.FullPath, out _);
        }
    }

    /// <summary>取得した Windows 標準アイコンを現行 entry へ渡す（UI スレッド）。
    /// 一覧のリフレッシュで entry インスタンスが置き換わっていた場合、旧 entry ごと捨てると
    /// 新 entry 側の読み込みは重複ガードで弾かれた後なので誰もアイコンを持てなくなる。
    /// 同一世代の現行 entry へ引き渡す。手動更新で取り消した世代の結果は破棄する。</summary>
    private void PublishWindowsIcon(FileSystemEntry entry, Bitmap? bitmap, CancellationToken token)
    {
        var target = bitmap is null || token.IsCancellationRequested || _isDetached || _options.IconSet != FileIconSet.Windows
            ? null
            : GetImageEntry(entry.FullPath);
        if (bitmap is not null && target is { WindowsIcon: null })
        {
            target.WindowsIcon = bitmap;
        }
        else
        {
            bitmap?.Dispose();
        }
    }

    private static string FallbackTitle(string path)
        => path == FileSystemService.ComputerPath
            ? "PC"
            : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } name
                ? name
                : path;

    /// <summary>現在パスとアイコン設定からタブの表示アイコンを更新する。</summary>
    private void RefreshTabIcon()
    {
        var path = CurrentPath;
        var iconSet = _options.IconSet;
        if (_tabIconSet == iconSet
            && _tabIconPath is not null
            && WindowsPathIdentity.Instance.Equals(_tabIconPath, path))
        {
            return;
        }

        _tabIconPath = path;
        _tabIconSet = iconSet;
        var generation = Interlocked.Increment(ref _tabIconGeneration);

        if (IsSettingsTab)
        {
            SetTabIcon("⚙", null, ownsImage: false);
            return;
        }

        if (path == FileSystemService.ComputerPath)
        {
            SetTabIcon("🖥", null, ownsImage: false);
            return;
        }

        var name = FallbackTitle(path);
        var icon = FileSystemEntry.ResolveEmojiIcon(name, isDirectory: true);
        if (iconSet == FileIconSet.Material)
        {
            var key = MaterialIconService.ResolveIconKey(name, isDirectory: true, MaterialIconService.IsLightTheme());
            SetTabIcon(icon, key.Length > 0 ? MaterialIconService.GetImage(key) : null, ownsImage: false);
            return;
        }

        SetTabIcon(icon, null, ownsImage: false);
        if (iconSet == FileIconSet.Windows)
        {
            _ = LoadWindowsTabIconAsync(path, icon, generation);
        }
    }

    private async Task LoadWindowsTabIconAsync(string path, string fallbackIcon, long generation)
    {
        var token = _lifetimeCts.Token;
        try
        {
            var bitmap = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return ShellThumbnailService.TryGetIcon(path, WindowsIconPixelSize);
            }, token).ConfigureAwait(false);

            Dispatcher.UIThread.Post(
                () => PublishWindowsTabIcon(path, fallbackIcon, generation, bitmap, token),
                DispatcherPriority.Background);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.LogException($"タブのWindows標準アイコンを読み込めませんでした: {path}", ex);
        }
    }

    private void PublishWindowsTabIcon(
        string path,
        string fallbackIcon,
        long generation,
        Bitmap? bitmap,
        CancellationToken token)
    {
        if (bitmap is not null
            && !token.IsCancellationRequested
            && !_isDetached
            && generation == _tabIconGeneration
            && _options.IconSet == FileIconSet.Windows
            && WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            SetTabIcon(fallbackIcon, bitmap, ownsImage: true);
            return;
        }

        bitmap?.Dispose();
    }

    private void SetTabIcon(string icon, IImage? image, bool ownsImage)
    {
        var previous = TabIconImage;
        var ownedPrevious = _ownsTabIconImage;
        TabIcon = icon;
        TabIconImage = image;
        _ownsTabIconImage = ownsImage && image is not null;
        if (ownedPrevious && previous is Bitmap bitmap && !ReferenceEquals(previous, image))
        {
            bitmap.Dispose();
        }
    }

    /// <summary>タブバーへのフォルダードロップ中に挿入位置を示す、表示専用の半透明プレビュータブか。</summary>
    public bool IsDropPreview { get; }

    /// <summary>タブ行の不透明度（プレビュータブは半透明で仮配置される）。</summary>
    public double TabRowOpacity => IsDropPreview ? 0.45 : 1.0;

    /// <summary>ドロップ位置プレビュー用のタブを作る。フォルダー列挙・監視は行わない表示専用。</summary>
    internal static TabViewModel CreateDropPreview(string path, ShellOptions options)
        => new(path, options, folderViewSettings: null, initialViewSettings: null,
            isSettingsTab: false, isDropPreview: true);

    internal TabViewModel(
        string initialPath,
        ShellOptions options,
        FolderViewSettingsService? folderViewSettings,
        FolderViewSettings? initialViewSettings,
        bool isSettingsTab = false,
        bool isDropPreview = false,
        Func<FolderViewSettings>? defaultViewSettings = null,
        bool initiallyPinned = false,
        TabNavigationRequest? navigationRequest = null,
        bool openedByUser = false)
    {
        // 起動引数・ショートカット・セッション復元などから `C:/Users` のような表記が渡ることがある。
        // エクスプローラーのアドレスバーは常に `\` で表示するので、入口で正規形へ直しておく。
        initialPath = WindowsPathIdentity.Normalize(initialPath);
        _options = options;
        _folderViewSettings = folderViewSettings;
        _defaultViewSettings = defaultViewSettings;
        GalleryImageTransform = new TransformGroup
        {
            Children = { _galleryCenter, _galleryRotate, _galleryScale, _galleryPan },
        };
        DetailHeaderTransform = _detailHeaderTranslate;
        DetailColumns =
        [
            new(this, SortKeys.Name, "Text.Column.Name"),
            new(this, SortKeys.Modified, "Text.Column.Modified"),
            new(this, SortKeys.Created, "Text.Column.Created"),
            new(this, SortKeys.Type, "Text.Column.Type"),
            new(this, SortKeys.Size, "Text.Column.Size"),
            new(this, SortKeys.Location, "Text.Column.Location"),
        ];
        IsSettingsTab = isSettingsTab;
        IsDropPreview = isDropPreview;
        // 初期パスの非同期読み込みより先に固定状態を確定する。後から設定すると、存在しない
        // ネットワーク / クラウドパスの判定が先に完了して PC へ移動する競合が起こりうる。
        IsPinned = initiallyPinned;
        if (!isSettingsTab && initialViewSettings is not null)
        {
            ApplyFolderViewSettings(initialViewSettings);
        }

        _options.Changed += OnOptionsChanged;
        ClipboardFileService.CutStateChanged += OnCutStateChanged;

        // 通常タブもタイトル以外に Kiriha の言語へ依存する表示名（OpenTerminalText）を持つので購読する。
        // 通常タブのタイトルは Windows Shell の表示名であり、Kiriha 側の言語切替では変わらない。
        // 解除は Detach が無条件に行う（ドロップ仮タブも含め、破棄時に必ず通る）。
        LocalizationService.Changed += OnLocalizationChanged;

        if (isSettingsTab)
        {
            // 設定タブのタイトルだけは固定文言なので、言語切り替え時に付け直す
            // （通常タブのタイトルはフォルダー名で、言語に依存しない）。
            ApplySettingsTabTitle();
        }
        else if (isDropPreview)
        {
            // 表示専用: フォルダー列挙も監視もせず、タイトルとパスだけ整えて仮配置に使う
            CurrentPath = initialPath;
            PathText = initialPath;
            Title = FallbackTitle(initialPath);
            RefreshTabIcon();
        }
        else
        {
            // NavigateToAsync が完了するまで CurrentPath が既定値のままだと、その間に発火する
            // SavePinned / SaveOpenTabsAndSettings がまだ空のパスを永続化してしまう。
            // 実際のフォルダー読み込みを待たず、ここで同期的に確定させておく。
            CurrentPath = initialPath;
            // 初回読み込みより先に引き継ぎ、固定タブへの再統合が即時に起きても履歴を失わない。
            if (!initiallyPinned && navigationRequest is not null)
            {
                RestoreNavigationHistory(navigationRequest.BackHistory, navigationRequest.ForwardHistory);
            }
            _initialNavigationTask = NavigateToCoreAsync(initialPath, record: false, allowPinnedPathUpdate: false,
                forceRefresh: false, userInitiated: openedByUser);
        }
    }

    /// <summary>タブを閉じるときに共有イベントの購読・リソースを解放する。</summary>
    public void Detach()
    {
        if (_isDetached) return;
        _isDetached = true;
        SetHistoryNavigationOwner(null);
        Interlocked.Increment(ref _tabIconGeneration);
        SetTabIcon(TabIcon, null, ownsImage: false);
        _lifetimeCts.Cancel();
        _options.Changed -= OnOptionsChanged;
        ClipboardFileService.CutStateChanged -= OnCutStateChanged;
        LocalizationService.Changed -= OnLocalizationChanged;
        _watcherSubscription?.Dispose();
        _watcherSubscription = null;
        _pendingChangeBatches.Clear();
        // 破棄後は null にしておく。OnSearchTextChanged は _isDetached の検査より前に _searchCts?.Cancel() を
        // 呼ぶため、破棄済みインスタンスを残すと Detach 後の入力で ObjectDisposedException になり得る（予防）。
        _filterDebounceCts?.Cancel();
        _filterDebounceCts?.Dispose();
        _filterDebounceCts = null;
        _addressSearchCts?.Cancel();
        _addressSearchCts?.Dispose();
        _addressSearchCts = null;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        _metadataCts?.Cancel();
        _metadataCts?.Dispose();
        _metadataCts = null;
        _viewportReloadTimer?.Stop();
        _viewportReloadTimer = null;
        CancelSelectionSizeWalk();
        CancelThumbnailScope();
        _windowsIconScope?.Cancel();
        _windowsIconScope = null;
        foreach (var column in DetailColumns) column.Detach();
        ClearSearchEntries();
        DisposeEntryImages(_allEntries);
        ClearPreview();
    }

    private void OnOptionsChanged(object? sender, ShellOptionChangedEventArgs e)
    {
        if (e.Kind == ShellOptionKind.IconSet)
        {
            RefreshTabIcon();
            var enabled = _options.IconSet == FileIconSet.Material;
            var preferLight = enabled && MaterialIconService.IsLightTheme();
            foreach (var entry in _allEntries.Concat(Entries).Distinct())
            {
                entry.UpdateMaterialIconKey(enabled, preferLight);
                if (_options.IconSet != FileIconSet.Windows)
                {
                    entry.DisposeWindowsIcon();
                }
            }

            OnPropertyChanged(nameof(ShowMaterialIcons));
            OnPropertyChanged(nameof(ShowWindowsIcons));
            OnPropertyChanged(nameof(ShowOriginalIcons));
            return;
        }

        OnPropertyChanged(nameof(ShowHidden));
        OnPropertyChanged(nameof(ShowExtensions));
        OnPropertyChanged(nameof(ShowCheckBoxes));
        OnPropertyChanged(nameof(ShowMaterialIcons));
        OnPropertyChanged(nameof(ShowWindowsIcons));
        OnPropertyChanged(nameof(ShowOriginalIcons));
        if (e.Kind != ShellOptionKind.ShowCheckBoxes)
        {
            ReloadAfterOperation();
        }
    }

    private void ApplySettingsTabTitle()
    {
        Title = LocalizationService.Text("Text.Nav.Settings");
        PathText = Title;
        RefreshTabIcon();
    }

    private void OnLocalizationChanged(object? sender, EventArgs e)
    {
        if (IsSettingsTab)
        {
            ApplySettingsTabTitle();
        }

        OnPropertyChanged(nameof(OpenTerminalText));
        RefreshStatusText();
    }

    /// <summary>切り取り状態の変化を全エントリの半透明表示へ反映する（エクスプローラーと同じ見た目）。
    /// 再帰検索の行は <see cref="_allEntries"/> とは別インスタンスとして <see cref="_searchEntryByPath"/> が
    /// 所有しているため、両方を走査する（片方だけだと検索結果の行で半透明表示が出ない）。</summary>
    private void OnCutStateChanged(object? sender, EventArgs e)
    {
        foreach (var entry in _allEntries)
        {
            entry.IsCut = ClipboardFileService.IsCutPath(entry.FullPath);
        }

        foreach (var entry in _searchEntryByPath.Values)
        {
            entry.IsCut = ClipboardFileService.IsCutPath(entry.FullPath);
        }
    }

    public bool ShowCheckBoxes => _options.ShowCheckBoxes;

    public bool ShowMaterialIcons => _options.IconSet == FileIconSet.Material;

    public bool ShowWindowsIcons => _options.IconSet == FileIconSet.Windows;

    public bool ShowOriginalIcons => _options.IconSet == FileIconSet.Original;

    /// <summary>指定パスへ移動する。失敗時は現状維持でステータスにエラーを出す。</summary>
    public void NavigateTo(string path, bool record = true)
        => _ = NavigateToAsync(path, record);

    /// <summary>フォルダー監視の全体読み直し・監視が無いときの保険の再読込など、外部変更による現在フォルダーの読み直し。
    /// 操作エラーの表示を件数で上書きしない（<see cref="ApplyFilter"/> の keepOperationError 参照）。</summary>
    internal void ReloadForExternalChange()
        => _ = NavigateToCoreAsync(CurrentPath, record: false, allowPinnedPathUpdate: false, forceRefresh: false,
            externalChange: true);

    /// <summary>「開けませんでした」のステータスに入れる理由。アクセス拒否は OS の英文でなくロケールの文言にする。</summary>
    private static string OpenFailedMessage(Exception ex)
        => ex is UnauthorizedAccessException
            ? LocalizationService.Text("Text.Error.AccessDenied")
            : ex.Message;

    /// <summary>権限の取得中に飛ばした <c>record: false</c> の要求を再現する引数。</summary>
    private sealed record SkippedNavigation(string Path, bool AllowPinnedPathUpdate, bool ForceRefresh, bool ExternalChange);

    /// <summary>権限の取得中に飛ばした最後の要求。取得の結果が出たら必ず下ろす。</summary>
    private SkippedNavigation? _skippedDuringFolderAccess;

    /// <summary>権限の取得が失敗に終わったあと、取得中に飛ばした要求を 1 回だけ再実行する。成功した読み直しは件数で
    /// ステータスを上書きするため、再実行が別の移動を挟まず、取得を試みた元のフォルダーに留まっている場合だけ
    /// 失敗表示を（ステータスだけ）出し直す。別のパスへ移ったときは「開けませんでした」を残さない。</summary>
    private async Task ReplaySkippedNavigationAsync(SkippedNavigation skipped, string origin, Exception ex)
    {
        var before = Volatile.Read(ref _navigationGeneration);
        await NavigateToCoreAsync(skipped.Path, record: false, skipped.AllowPinnedPathUpdate, skipped.ForceRefresh,
            externalChange: skipped.ExternalChange);
        if (!_isDetached
            && Volatile.Read(ref _navigationGeneration) == before + 1
            && WindowsPathIdentity.Instance.Equals(CurrentPath, origin))
        {
            SetStatus("Text.Nav.OpenFailed", OpenFailedMessage(ex));
        }
    }

    /// <summary>タブが選択された時点で、表示中の実フォルダーが引き続き存在するか確認する。</summary>
    public void EnsureCurrentPathAvailable()
        => _ = EnsureCurrentPathAvailableAsync();

    private async Task EnsureCurrentPathAvailableAsync()
    {
        if (_isDetached || IsSettingsTab || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        var path = CurrentPath;
        var generation = _navigationGeneration;
        try
        {
            var exists = await Task.Run(() => Directory.Exists(path), _lifetimeCts.Token);
            if ((!exists || _lastListLoadFailed)
                && !_isDetached
                && generation == _navigationGeneration
                && string.Equals(path, CurrentPath, StringComparison.OrdinalIgnoreCase))
            {
                // Exists はアクセス不能時にも false になるため実際の列挙で確定する。前回失敗後に
                // 再接続されて true へ戻った場合も、タブ選択時に一覧を復旧する。
                await NavigateToAsync(path, record: false);
            }
        }
        catch (OperationCanceledException)
        {
            // タブ破棄時のキャンセルは正常終了として扱う。
        }
    }

    public Task NavigateToAsync(
        string path,
        bool record = true,
        bool allowPinnedPathUpdate = false,
        bool forceRefresh = false)
        => NavigateToCoreAsync(path, record, allowPinnedPathUpdate, forceRefresh);

    private static bool IsFolderAccessPending(string path)
    {
        lock (FolderAccessPending)
        {
            return FolderAccessPending.Contains(path);
        }
    }

    private enum FolderAccessOutcome { NotApplicable, Denied, Granted }

    /// <summary>権限の取得中。確認から付与の完了までの間、確認を伴わない読み直しを飛ばすための印。</summary>
    private bool _folderAccessInProgress;

    /// <summary>アクセス拒否のフォルダーの権限取得。対象外（再解析ポイント・ネットワーク・ドライブ直下・
    /// UNC・ディレクトリでない）は <see cref="FolderAccessOutcome.NotApplicable"/>、確認の取消・UAC の取消・
    /// icacls の失敗・購読者なしは <see cref="FolderAccessOutcome.Denied"/>。どちらも呼び出し側が失敗として表示する。</summary>
    private async Task<FolderAccessOutcome> ObtainFolderAccessAsync(string path)
    {
        _folderAccessInProgress = true;
        // 前回の取得で想定外の例外が出ても、古い印を持ち越さない。
        _skippedDuringFolderAccess = null;
        try
        {
            // ファイルシステムへの問い合わせはネットワークパスでブロックしうるため背景で行う。
            var eligible = await Task.Run(() => FolderAccessGrant.IsGrantableDirectory(path), _lifetimeCts.Token);
            if (!eligible) return FolderAccessOutcome.NotApplicable;
            return await RequestFolderAccessAsync(path)
                ? FolderAccessOutcome.Granted
                : FolderAccessOutcome.Denied;
        }
        finally
        {
            _folderAccessInProgress = false;
        }
    }

    /// <summary>アクセス拒否のフォルダーについて、確認を出し、「続行」なら昇格した icacls で権限を付与する。
    /// 確認の取消・UAC の取消・icacls の失敗・購読者なしはすべて false（呼び出し側が失敗として表示する）。</summary>
    private async Task<bool> RequestFolderAccessAsync(string path)
    {
        var confirm = FolderAccessConfirm ?? FolderAccessRequested;
        if (confirm is null) return false;

        lock (FolderAccessPending)
        {
            // 別のタブが同じフォルダーを確認中なら重ねて出さない。
            if (!FolderAccessPending.Add(path)) return false;
        }

        try
        {
            if (!await confirm(path)) return false;
            if (_isDetached) return false;
            return await FolderAccessGranter(path) == FolderAccessGrantResult.Granted;
        }
        catch (Exception ex)
        {
            Logger.LogException($"フォルダーのアクセス権の取得に失敗しました: {path}", ex);
            return false;
        }
        finally
        {
            lock (FolderAccessPending)
            {
                FolderAccessPending.Remove(path);
            }
        }
    }

    private async Task NavigateToCoreAsync(
        string path,
        bool record,
        bool allowPinnedPathUpdate,
        bool forceRefresh,
        Action? onNavigationCommitted = null,
        object? historyNavigationOwner = null,
        bool externalChange = false,
        bool userInitiated = false)
    {
        if (_isDetached) return;

        // 区切りが `/` のままだとアドレスバー・パンくず・タイトルにそのまま出てしまう。
        // エクスプローラーと同じく `\` 表記へ揃えてから、以降の CurrentPath / 各種キーに使う。
        path = WindowsPathIdentity.Normalize(path);

        // 固定タブは現在の階層そのものを表す。更新（同一パスの再読み込み）だけはこのタブ内で行い、
        // フォルダー・パンくず・アドレス入力などからの別階層への移動は所有元へ新規タブとして委譲する。
        if (IsPinned && !allowPinnedPathUpdate && !IsSettingsTab
            && !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            IsEditingPath = false;
            PathText = ToPathText(CurrentPath);
            PinnedNavigationRequested?.Invoke(new TabNavigationRequest(path,
                record ? [CurrentPath, .. _back] : _back.ToArray(),
                record ? [] : _forward.ToArray()));
            return;
        }

        // 利用者が明示的に開こうとした移動（クリック・アドレス・パンくず・上へ・お気に入り・履歴メニュー、
        // および利用者が新しいタブで開いたときの初回読み込み）だけが、record: true・履歴移動・userInitiated。
        // 再読み込み・タブ切り替え時の確認・起動時の復元は record: false で、アクセス拒否の確認は出さない。
        var explicitOpen = record || historyNavigationOwner is not null || userInitiated;
        // 同じフォルダーの確認が表示中なら、重ねて移動せずその結果を待つ。
        if (explicitOpen && IsFolderAccessPending(path)) return;
        // 権限の取得中は、確認を伴わない読み直しが世代を進めて、付与後の移動を打ち消さないよう飛ばす。
        if (!explicitOpen && _folderAccessInProgress)
        {
            // 取得が失敗に終わったときだけ、失敗の表示のあとでやり直す（成功時は付与後の移動が読み直しを兼ねる）。
            // 読み直しとは限らない（移動後に移動先を開く要求など）ため、再現に要る引数を最後の 1 件だけ保持する。
            _skippedDuringFolderAccess = new SkippedNavigation(path, allowPinnedPathUpdate, forceRefresh, externalChange);
            return;
        }

        var generation = Interlocked.Increment(ref _navigationGeneration);
        // 通常移動が履歴移動を置き換えたら、古い列挙の完了を待たず履歴操作を戻す。
        if (!ReferenceEquals(_historyNavigationOwner, historyNavigationOwner))
        {
            SetHistoryNavigationOwner(null);
        }
        ResetThumbnailViewports();
        SetListLoadState(loading: true, failed: false);
        // 同一パスの再読み込み（更新）ではスクロール / 選択を維持する。
        // 選択の保持・復元自体は ReplaceEntries が全経路共通で行うため、ここでは
        // SelectedEntry（アンカー）だけを追加で復元する。
        var preserveSelection = WindowsPathIdentity.Instance.Equals(path, CurrentPath) ? SelectedEntry?.FullPath : null;

        List<FileSystemEntry> entries;
        string folderDisplayName;
        string? requestedSelectionPath = null;
        var folderAccessAsked = false;
        while (true)
        {
            try
            {
                LastListLoadStartUtc = DateTime.UtcNow;
                var loaded = await Task.Run(() =>
                {
                    // 起動引数などからファイルが渡された場合は、Explorer と同じく親フォルダーを
                    // 開いてそのファイルを選ぶ。存在確認はネットワークパスでブロックしうるため、
                    // フォルダー列挙と同じバックグラウンド処理の中で行う。
                    var navigationPath = path;
                    string? selectionPath = null;
                    if (File.Exists(navigationPath))
                    {
                        selectionPath = navigationPath;
                        navigationPath = Path.GetDirectoryName(navigationPath) ?? FileSystemService.ComputerPath;
                    }

                    var loadedEntries = FileSystemService.GetEntries(navigationPath, _options);
                    var displayName = navigationPath == FileSystemService.ComputerPath
                        ? "PC"
                        : ShellDisplayService.GetFolderDisplayName(navigationPath, FallbackTitle(navigationPath));
                    return (Entries: loadedEntries, DisplayName: displayName,
                        NavigationPath: navigationPath, SelectionPath: selectionPath);
                }, _lifetimeCts.Token);
                entries = loaded.Entries;
                folderDisplayName = loaded.DisplayName;
                path = loaded.NavigationPath;
                requestedSelectionPath = loaded.SelectionPath;
                break;
            }
            catch (OperationCanceledException) { return; }
            catch (DirectoryNotFoundException ex) when (path != FileSystemService.ComputerPath)
            {
                if (_isDetached || generation != _navigationGeneration) return;
                bool currentFolderExists;
                try
                {
                    currentFolderExists = await Task.Run(() => Directory.Exists(path), _lifetimeCts.Token);
                }
                catch (OperationCanceledException) { return; }

                if (_isDetached || generation != _navigationGeneration) return;

                // 列挙中に子項目だけが削除された場合は、表示中のフォルダー自体が消えたとは扱わない。
                if (currentFolderExists)
                {
                    Logger.LogException($"フォルダーを開けませんでした: {path}", ex);
                    FailNavigation(ex);
                    return;
                }

                if (IsPinned)
                {
                    // 固定タブは保存した場所そのものを表す。一時的に切断されたネットワークドライブや
                    // クラウドドライブを PC へ置き換えると、次の固定タブ保存で元パスを失うため留まる。
                    Logger.Log($"固定タブのフォルダーが利用できないためパスを保持します: {path}: {ex.GetType().Name}",
                        LogLevel.Warning);
                    ClearEntriesForUnavailablePath();
                    FailNavigation(ex);
                    return;
                }

                // 通常タブの想定内の代替処理（未マウントのクラウドドライブ等）。ERROR + スタックで
                // 残すと実害のある失敗と見分けが付かなくなるため、種別とメッセージだけを警告で残す。
                Logger.Log($"フォルダーが存在しないため PC に移動します: {path}: {ex.GetType().Name}", LogLevel.Warning);
                path = FileSystemService.ComputerPath;
                preserveSelection = null;
                requestedSelectionPath = null;
            }
            catch (UnauthorizedAccessException ex)
                when (explicitOpen && !folderAccessAsked && FolderAccessGrant.IsLocalDrivePath(path))
            {
                if (_isDetached || generation != _navigationGeneration) return;
                // Explorer と同じ方式: 確認のうえ、昇格した icacls で読み取り権限を足し、同じパスを開き直す。
                // 確認は 1 回の移動につき 1 回だけ。付与後も拒否される場合は繰り返さず失敗として表示する。
                folderAccessAsked = true;
                // 取得を試みる前に表示していたフォルダー（失敗後に留まる場所）。
                var origin = CurrentPath;
                FolderAccessOutcome outcome;
                try
                {
                    outcome = await ObtainFolderAccessAsync(path);
                }
                catch (OperationCanceledException)
                {
                    _skippedDuringFolderAccess = null;
                    return;
                }

                // 印は結果が出たら必ず下ろす（以降の分岐のどれでも残さない）。
                var skipped = _skippedDuringFolderAccess;
                _skippedDuringFolderAccess = null;
                if (_isDetached || generation != _navigationGeneration) return;
                if (outcome == FolderAccessOutcome.Granted) continue;
                FailOpenFolder(ex);
                // 失敗表示の通知から別の移動が再入していたら、古い要求で上書きしない。
                if (skipped is not null && generation == _navigationGeneration)
                {
                    await ReplaySkippedNavigationAsync(skipped, origin, ex);
                }
                return;
            }
            catch (Exception ex)
            {
                if (_isDetached || generation != _navigationGeneration) return;
                FailOpenFolder(ex);
                return;
            }
        }

        // 汎用の失敗（ログ・固定タブの一覧消去・ステータス表示）。
        void FailOpenFolder(Exception ex)
        {
            Logger.LogException($"フォルダーを開けませんでした: {path}", ex);
            if (IsPinned)
            {
                // 切断ドライブはプロバイダーによって DirectoryNotFoundException 以外の I/O 例外も返す。
                // 固定先を保持する場合は、例外種別にかかわらず切断前の一覧を操作対象から外す。
                ClearEntriesForUnavailablePath();
            }
            FailNavigation(ex);
        }

        // 一覧の読み込み失敗時に各 catch で共通する後処理（ステータス表示・アドレス欄の復元・失敗状態の反映）。
        // ログ種別・一覧の消去・先頭の世代ガードは catch ごとに異なるので、それぞれの側に残す。
        // 内側の世代検査は残す: SetStatus / PathText の同期の変更通知から再入して新しい移動が始まり、
        // 世代が進んでいる場合に、新しい移動の読み込み状態を失敗で上書きしないため。
        // PathText は従来どおり CurrentPath をそのまま入れる（"PC" への変換はしない）。
        void FailNavigation(Exception ex)
        {
            // アクセス拒否は OS の英文メッセージでなく、ロケールの「アクセスが拒否されました」で示す。
            SetStatus("Text.Nav.OpenFailed", OpenFailedMessage(ex));
            PathText = CurrentPath;
            if (generation == _navigationGeneration)
            {
                SetListLoadState(loading: false, failed: true);
            }
        }

        if (_isDetached || generation != _navigationGeneration)
        {
            DisposeEntryImages(entries);
            return;
        }

        // 同一フォルダーの読み直しかどうか。明示更新だけは表示資産も作り直す。
        // 移動と違って表示は基本そのままなので、一覧・パンくず・選択・サムネイルを作り直さない。
        var isReload = WindowsPathIdentity.Instance.Equals(path, CurrentPath);
        if (forceRefresh)
        {
            DisplayRefreshStarting?.Invoke(this);
            CancelThumbnailScope();
            if (UsesThumbnails) ResetThumbnailScope();
            _windowsIconScope?.Cancel();
            _windowsIconScope = null;
            ClearPreview();
            _tabIconPath = null;
            DriveLabelCache.Clear();
            MaterialIconService.ClearImageCache();
        }

        if (record && !WindowsPathIdentity.Instance.Equals(CurrentPath, path))
        {
            _back.Push(CurrentPath);
            _forward.Clear();
        }

        onNavigationCommitted?.Invoke();
        CurrentPath = path;
        ApplySavedFolderViewSettings(path);
        IsEditingPath = false;
        PathText = ToPathText(path);
        Title = folderDisplayName;
        RefreshTabIcon();

        if (isReload && !forceRefresh)
        {
            MergeReloadedEntries(entries);
        }
        else
        {
            DisposeEntryImages(_allEntries);
        }

        SetAllEntries(ApplySort(entries).ToList());
        // 移動で検索をリセット（エクスプローラーと同じ）。プロパティ経由だと OnSearchTextChanged
        // → ApplyFilter が二重に走るだけで害はないため素直にプロパティへ代入する。
        _suppressSearchFilter = true;
        SearchText = "";
        _suppressSearchFilter = false;
        // 別フォルダーへの移動は旧行が1件も残らないので、差分ではなく Reset 1 回で置き換える
        // （差分だと選択中の旧行コンテナーが残像として残ることがある）。
        ApplyFilter(forceReset: forceRefresh || !isReload, keepOperationError: externalChange && isReload && !forceRefresh);
        SetListLoadState(loading: false, failed: false);

        // 読み直しではパンくずも選択の内訳も変わらない。作り直すとパンくずが毎回組み直されて
        // ちらつき、選択が残っているのに「n 個の項目を選択」だけ消える。
        if (!isReload || forceRefresh || Breadcrumbs.Count == 0)
        {
            BuildBreadcrumbs(path);
        }

        if (!isReload)
        {
            // 集計中のフォルダーサイズが後から届いて、消したはずの選択情報を書き戻さないようにする
            CancelSelectionSizeWalk();
            SelectionText = "";
            SelectionModifiedText = "";
        }

        SetupWatcher(path);
        _searchCts?.Cancel();
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
        // PasteCommand と CanCreateNew の通知は直前の SetListLoadState が必ず出しているので重ねない。
        OpenTerminalCommand.NotifyCanExecuteChanged();

        if (requestedSelectionPath is not null)
        {
            var requestedEntry = Entries.FirstOrDefault(e =>
                WindowsPathIdentity.Instance.Equals(e.FullPath, requestedSelectionPath));
            if (requestedEntry is not null)
            {
                SetSelection([requestedEntry]);
                SelectedEntry = requestedEntry;
            }
        }
        else if (preserveSelection is not null)
        {
            SelectedEntry = Entries.FirstOrDefault(e =>
                string.Equals(e.FullPath, preserveSelection, StringComparison.OrdinalIgnoreCase));
        }

        // 移動したら前フォルダーのサムネイル読み込みはその場で打ち切る。クラウド同期フォルダー
        // （Google ドライブ等）は1件に数秒かかることがあり、打ち切らないと移動先のサムネイルが
        // 旧フォルダーの待ち行列の後ろに並んでいつまでも表示されない。
        // 逆に同一フォルダーの読み直しでは打ち切らない。一覧を作り直さなくなったぶん
        // ビューからの再要求も起きないため、打ち切ると読み込み中だった項目が空欄のまま残る。
        if (UsesThumbnails)
        {
            if (!isReload || _thumbnailScope is null)
            {
                ResetThumbnailScope();
            }
        }
        else
        {
            CancelThumbnailScope();
        }

        // ギャラリー表示（フォルダー別ビュー記憶で復元された場合を含む）は常に 1 枚を表示する
        if (IsGalleryView && SelectedEntry is null)
        {
            SelectedEntry = Entries.FirstOrDefault();
        }

        // 移動で一覧を作り直すと、フォーカスを持っていた行コンテナごと消えてフォーカスが宙に浮く。
        // 誰が拾うかは View 側の判断（ボタンやサイドバーで操作を続けている場合は奪わない）。
        NavigationCompleted?.Invoke(this);
        if (forceRefresh) DisplayRefreshCompleted?.Invoke(this);
    }

    /// <summary>直近でフォルダー別設定を適用したパス。初回ナビゲーション判定に使う。</summary>
    private string? _lastViewSettingsPath;

    private void ApplySavedFolderViewSettings(string path)
    {
        var isInitialNavigation = _lastViewSettingsPath is null;
        var pathChanged = !isInitialNavigation
            && !WindowsPathIdentity.Instance.Equals(_lastViewSettingsPath, path);
        _lastViewSettingsPath = path;

        // 「PC」は並べて表示に固定する。適用フラグを立てたまま書くので、
        // フォルダー別の記憶も既定表示も作られない（戻ったときは元のフォルダーの記憶が効く）。
        if (path == FileSystemService.ComputerPath)
        {
            _isApplyingFolderViewSettings = true;
            try
            {
                ViewMode = ViewMode.Tiles;
            }
            finally
            {
                _isApplyingFolderViewSettings = false;
            }

            return;
        }

        if (_folderViewSettings?.TryGet(path, out var settings) == true)
        {
            ApplyFolderViewSettings(settings);
            return;
        }

        // 表示設定を保存していないフォルダーは、設定画面で決めた既定（表示方法・並べ替え・列幅）に従う。
        // 直前のフォルダーの状態を持ち越すと「フォルダーごとに覚える」設定と区別が付かなくなるため、
        // ここで必ず既定へ戻す。初回ナビゲーション（新規タブ / 復元）ではコンストラクターで
        // 同じ既定を適用済みなので何もしない。
        if (!pathChanged)
        {
            return;
        }

        if (_defaultViewSettings?.Invoke() is { } defaults)
        {
            ApplyFolderViewSettings(defaults);
            return;
        }

        _isApplyingFolderViewSettings = true;
        try
        {
            SortKey = SortKeys.Name;
            SortAscendingFlag = true;
        }
        finally
        {
            _isApplyingFolderViewSettings = false;
        }
    }

    /// <summary>フォルダー別の記憶（または設定画面の既定）をこのタブへ流し込む。
    /// 適用中は保存を止めるので、既定を当てただけでフォルダーの記憶が作られることはない。</summary>
    internal void ApplyFolderViewSettings(FolderViewSettings settings)
    {
        _isApplyingFolderViewSettings = true;
        try
        {
            // Enum.TryParse は "999" のような数値文字列も成功扱いにする。
            // 未定義値を入れると全表示モードの判定が false になり、一覧全体が消えるため弾く。
            if (Enum.TryParse<ViewMode>(settings.ViewMode, out var mode) && Enum.IsDefined(mode))
            {
                ViewMode = mode;
            }

            if (settings.IconSize is >= 24 and <= 160)
            {
                IconSize = settings.IconSize;
            }

            if (settings.SortKey is SortKeys.Name or SortKeys.Modified or SortKeys.Created or SortKeys.Type or SortKeys.Size)
            {
                SortKey = settings.SortKey;
                SortAscendingFlag = settings.SortAscending;
            }

            ApplyColumnWidths(settings.ColumnWidths);
        }
        finally
        {
            _isApplyingFolderViewSettings = false;
        }
    }

    /// <summary>保存済みの列幅を反映する。持っていない列は今の幅のままにする
    /// （新しい列を追加したときに 0 幅で潰れないようにするため）。</summary>
    private void ApplyColumnWidths(Dictionary<string, double>? widths)
    {
        if (widths is null || widths.Count == 0)
        {
            return;
        }

        foreach (var column in DetailColumns)
        {
            if (widths.TryGetValue(column.Key, out var width) && width is > 0 and <= 2000)
            {
                column.Width = width;
            }
        }
    }

    private void SaveFolderViewSettings()
    {
        if (_isApplyingFolderViewSettings || _isDetached || IsSettingsTab
            || _folderViewSettings is null || CurrentPath.Length == 0)
        {
            return;
        }

        _folderViewSettings.Set(CurrentPath, new FolderViewSettings
        {
            ViewMode = ViewMode.ToString(),
            IconSize = IconSize,
            SortKey = SortKey,
            SortAscending = SortAscendingFlag,
            ColumnWidths = DetailColumns.ToDictionary(column => column.Key, column => column.Width),
        });
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasNoEntries));
        _searchCts?.Cancel();
        Interlocked.Increment(ref _searchGeneration);
        if (_suppressSearchFilter || _isDetached) return;

        _filterDebounceCts?.Cancel();
        _filterDebounceCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _filterDebounceCts = cts;
        _ = ApplyFilterDebouncedAsync(cts.Token);
    }

    /// <summary>アドレスバーの入力が止まってから、自動で検索を始めるまでの待ち時間（ミリ秒）。</summary>
    internal const int AddressSearchDebounceMs = 300;

    private CancellationTokenSource? _addressSearchCts;

    /// <summary>
    /// アドレスバーの編集中に語が打たれたら、入力が止まって <see cref="AddressSearchDebounceMs"/> 後に検索を始める。
    /// 検索語として扱うのは Enter 確定と同じ規則（<see cref="LooksLikeSearchWord"/>）で、
    /// いまのフォルダーに同名の項目がある語は、Enter で開く対象なので検索しない。
    /// 語を消して空にしたら、表示中の検索結果を解除して通常の一覧へ戻す。
    /// </summary>
    partial void OnPathTextChanged(string value)
    {
        _addressSearchCts?.Cancel();
        if (_isDetached || !IsEditingPath)
        {
            return;
        }

        var input = value.Trim();
        if (input.Length == 0)
        {
            if (SearchText.Length > 0)
            {
                SearchText = "";
            }

            return;
        }

        if (!LooksLikeSearchWord(input) || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        _addressSearchCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _addressSearchCts = cts;
        _ = SearchTypedWordDebouncedAsync(value, input, cts.Token);
    }

    private async Task SearchTypedWordDebouncedAsync(string typedText, string query, CancellationToken token)
    {
        try
        {
            await Task.Delay(AddressSearchDebounceMs, token);
            var path = CurrentPath;
            var exists = await Task.Run(
                () => File.Exists(Path.Combine(path, query)) || Directory.Exists(Path.Combine(path, query)),
                token);

            // 待っている間に入力・編集状態・場所が変わっていたら、古い入力の検索は始めない。
            if (token.IsCancellationRequested || _isDetached || !IsEditingPath || exists
                || !string.Equals(typedText, PathText, StringComparison.Ordinal)
                || !string.Equals(path, CurrentPath, StringComparison.Ordinal))
            {
                return;
            }

            // Enter 確定と同じく、画面の絞り込みを経由せず結果へ直接置き換える（入力欄の文字は変えない）。
            _suppressSearchFilter = true;
            SearchText = query;
            _suppressSearchFilter = false;
            await SearchRecursiveAsync();
        }
        catch (OperationCanceledException)
        {
            // さらに入力が続いた場合は、最後の語だけを検索する。
        }
    }

    private async Task ApplyFilterDebouncedAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(180, token);
            if (token.IsCancellationRequested || _isDetached)
            {
                return;
            }

            // まず現在のフォルダー内を即時絞り込みで表示し、続けてサブフォルダーを含む
            // 検索結果で置き換える（エクスプローラーの検索と同等の見え方）。
            ApplyFilter();
            if (SearchText.Trim().Length > 0)
            {
                await SearchRecursiveAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // 次の入力が来た場合は最後の検索語だけを反映する。
        }
    }

    private void DisposeEntryImages(IEnumerable<FileSystemEntry> entries)
    {
        foreach (var entry in entries)
        {
            DisposeRetainedThumbnail(entry);
            entry.DisposeWindowsIcon();
        }
    }

    /// <summary>同一フォルダーの読み直し結果を、表示中の項目へ合流させる（entries を直接書き換える）。
    ///
    /// 毎回すべて作り直すと、読み込み済みのサムネイル / シェルアイコンを捨てたうえで一覧を
    /// 丸ごと差し替えることになり、フォルダー監視が発火するたびに全ファイルのアイコンが
    /// 一斉に消えて読み直される（＝一覧が点滅する）。同じファイルを指す行は既存インスタンスを
    /// 使い回して値だけその場で更新し、増減した行だけを実際の差し替えにする。
    ///
    /// 使い回さなかった（消えた・作り直した）旧項目の画像だけをここで解放する。</summary>
    private void MergeReloadedEntries(List<FileSystemEntry> entries)
    {
        var previousByPath = _entryByPath;
        if (previousByPath.Count == 0)
        {
            return;
        }

        var reused = new HashSet<string>(previousByPath.Count, WindowsPathIdentity.Instance);
        for (var i = 0; i < entries.Count; i++)
        {
            var fresh = entries[i];
            if (!previousByPath.TryGetValue(fresh.FullPath, out var previous) || !previous.IsSameRowAs(fresh))
            {
                continue;
            }

            reused.Add(previous.FullPath);
            entries[i] = previous;
            if (!previous.UpdateFrom(fresh) || !UsesThumbnails || !previous.HasThumbnail)
            {
                continue;
            }

            // 中身が変わったので読み直す。行は作り直さないためビューからの再要求が起きず、
            // ここから明示的に走らせる。いま出ている画像は差し替わるまで残る。
            previous.InvalidateThumbnail();
            _ = EnsureThumbnailAsync(previous);
        }

        foreach (var previous in _allEntries)
        {
            if (!reused.Contains(previous.FullPath))
            {
                DisposeRetainedThumbnail(previous);
                previous.DisposeWindowsIcon();
            }
        }
    }

    /// <summary>検索テキストで現在のフォルダー内容を絞り込む。</summary>
    /// <param name="keepOperationError">フォルダー監視など外部変更による読み直しのとき true。
    /// 削除失敗などの操作エラーを表示中なら件数表示で上書きしない。大きなフォルダーの削除が途中で止まると、
    /// 監視の通知が失敗表示の直後にまとめて届き、エラーが一瞬で「N 個の項目」に置き換わって
    /// 利用者からは何も表示されずに終わったように見えていた。移動・F5・検索・次の操作では通常どおり置き換える。</param>
    internal void ApplyFilter(bool forceReset = false, bool keepOperationError = false)
    {
        // ApplyFilter が組み立てるのは常に現在のフォルダー直下（_allEntries）だけの一覧で、
        // サブフォルダーを含む再帰結果ではない。NavigateToAsync の移動・再読み込み、検索語を
        // 空へ戻したときの絞り込み解除、フォルダー監視の差分反映後の再絞り込みなど、
        // 「検索結果を離れる」経路はすべてここを通るため、ここを唯一の false 復帰点にする。
        if (IsSearchResults && UsesThumbnails) ResetThumbnailScope();
        ClearSearchEntries();
        IsSearchResults = false;

        var query = SearchText.Trim();
        IEnumerable<FileSystemEntry> filteredQuery = _allEntries;
        if (query.Length > 0)
        {
            filteredQuery = filteredQuery.Where(e => e.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        }
        var filtered = filteredQuery.ToList();

        ReplaceEntries(filtered, forceReset);

        if (keepOperationError && IsShowingLatestOperationError)
        {
            return;
        }

        ShowItemCountStatus(filtered.Count, query);
    }

    /// <summary>一覧をスナップショット単位で置換し、3 つの ListBox へ各 1 回だけ通知する。
    /// どの経路（更新・並べ替え・絞り込み・監視による自動更新）でも選択が飛ばないよう、
    /// 置換前の選択をパスで記憶し、置換後の新インスタンスへ復元する。別フォルダーへの移動では
    /// パスが一致しないため自然に復元なしとなる。</summary>
    private void ReplaceEntries(IEnumerable<FileSystemEntry> entries, bool forceReset = false)
    {
        var next = entries as List<FileSystemEntry> ?? entries.ToList();
        if (_thumbnailViewportOwners.Count > 0)
        {
            var present = new HashSet<FileSystemEntry>(next);
            foreach (var owner in _thumbnailViewportOwners.Where(pair => !present.Contains(pair.Value)).Select(pair => pair.Key).ToArray())
                RemoveThumbnailViewportOwner(owner);
            RequestThumbnailTrim();
        }

        // 並びも項目も 1 つも変わっていないなら何もしない。差し替えると ListBox が
        // 全行のコンテナを作り直し、選択とスクロール位置も一度失われるため、フォルダー監視に
        // よる自動更新のたびに一覧が点滅して見える。MergeReloadedEntries が変化のない行を
        // 使い回すので、実際に何も変わっていない読み直しはここで止まる。
        if (IsSameEntrySequence(_entries, next))
        {
            return;
        }

        // 増減だけで済むなら、その行だけを Add / Remove で通知する。ListBox は残りの行の
        // コンテナを作り直さないので、スクロール位置・選択・進行中のクリックが保たれる。
        if (!forceReset && TryPatchEntries(next))
        {
            OnPropertyChanged(nameof(HasNoEntries));
            return;
        }

        var previousSelection = _selection.Count > 0
            ? new HashSet<string>(_selection.Select(e => e.FullPath), WindowsPathIdentity.Instance)
            : null;

        SelectedEntry = null;
        if (_selection.Count > 0)
        {
            SetSelection([]);
        }

        _entries.Reset(next);
        _entriesRevision++;
        OnPropertyChanged(nameof(HasNoEntries));

        if (previousSelection is null)
        {
            return;
        }

        var restored = _entries.Where(e => previousSelection.Contains(e.FullPath)).ToList();
        if (restored.Count > 0)
        {
            SetSelection(restored);
            SelectedEntry = restored[0];
        }

        if (restored.Count > 1)
        {
            // 複数選択の適用は ListBox（View 側）が持つためイベントで依頼する。
            // ItemsSource バインディングの再構築が選択適用を上書きしないよう、
            // 反映後（次のディスパッチャフレーム）に実行する。
            var revision = _entriesRevision;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_isDetached && revision == _entriesRevision)
                {
                    SelectionRestoreRequested?.Invoke(this, restored);
                }
            });
        }
    }

    /// <summary>増減だけで現在の一覧を目的の並びへ持っていけるなら、その差分を適用して true を返す。
    /// 並べ替え（共通する行の前後関係が変わる）や差分が大きすぎる場合は、何も変更せず false を返して
    /// 呼び出し側の一括置換に任せる。</summary>
    private bool TryPatchEntries(List<FileSystemEntry> next)
    {
        // 初回表示（空 → 全件）は一括置換の方が安い
        if (_entries.Count == 0 || next.Count == 0)
        {
            return false;
        }

        var currentSet = new HashSet<FileSystemEntry>(_entries);
        var nextSet = new HashSet<FileSystemEntry>(next);
        var removed = _entries.Count(entry => !nextSet.Contains(entry));
        var added = next.Count(entry => !currentSet.Contains(entry));
        if (removed + added == 0 || removed + added > MaxPatchedEntryChanges)
        {
            return false;
        }

        // 共通する行が 1 件もなければ「差分」ではなく別の一覧への置換なので Reset に任せる
        if (removed == _entries.Count)
        {
            return false;
        }

        // 両方に残る行の並び順が一致していなければ「増減」では表せない（＝並べ替え）
        var keptCurrent = _entries.Where(nextSet.Contains).ToList();
        var keptNext = next.Where(currentSet.Contains).ToList();
        if (keptCurrent.Count != keptNext.Count)
        {
            return false;
        }

        for (var i = 0; i < keptCurrent.Count; i++)
        {
            if (!ReferenceEquals(keptCurrent[i], keptNext[i]))
            {
                return false;
            }
        }

        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (!nextSet.Contains(_entries[i]))
            {
                _entries.RemoveAt(i);
            }
        }

        for (var i = 0; i < next.Count; i++)
        {
            if (i >= _entries.Count || !ReferenceEquals(_entries[i], next[i]))
            {
                _entries.Insert(i, next[i]);
            }
        }

        return true;
    }

    /// <summary>増減で反映する上限。これを超えるなら一括置換（Reset 1 回）の方が速い。</summary>
    private const int MaxPatchedEntryChanges = 128;

    /// <summary>2 つの一覧が「同じ項目が同じ順に並んでいる」か。行の同一性はインスタンス参照で見る。
    /// MergeReloadedEntries が同じファイルの行を使い回すので、参照が違うのは増減・並べ替え・
    /// 作り直しが実際に起きたときだけになる。</summary>
    private static bool IsSameEntrySequence(IReadOnlyList<FileSystemEntry> current, IReadOnlyList<FileSystemEntry> next)
    {
        if (ReferenceEquals(current, next)) return true;
        if (current.Count != next.Count) return false;
        for (var i = 0; i < current.Count; i++)
        {
            if (!ReferenceEquals(current[i], next[i])) return false;
        }

        return true;
    }

    /// <summary>詳細表示のカラムヘッダークリック（同じ列なら昇順 / 降順をトグル、エクスプローラーと同じ）。</summary>
    [RelayCommand]
    private void SortByColumn(string key)
    {
        if (SortKey == key)
        {
            SortAscendingFlag = !SortAscendingFlag;
        }
        else
        {
            SortKey = key;
            SortAscendingFlag = true;
        }

        ResortEntries();
    }

    /// <summary>ディスクを再列挙せず、現在の母集合と表示中の結果だけを並べ替える。</summary>
    public void ResortEntries()
    {
        var selectedPath = SelectedEntry?.FullPath;
        SetAllEntries(ApplySort(_allEntries).ToList());
        // 検索・フィルターが効いていない通常表示は母集合と同一集合のため、2 回目のソートを省略する
        var sortedVisibleEntries = string.IsNullOrEmpty(SearchText) && Entries.Count == _allEntries.Count
            ? _allEntries
            : (IReadOnlyList<FileSystemEntry>)ApplySort(Entries.ToList()).ToList();
        ReplaceEntries(sortedVisibleEntries);

        if (selectedPath is not null)
        {
            SelectedEntry = Entries.FirstOrDefault(entry =>
                WindowsPathIdentity.Instance.Equals(entry.FullPath, selectedPath));
        }
    }

    /// <summary>並べ替え条件をまとめて変更し、一覧へ 1 回だけ反映する。</summary>
    public void SetSort(string key, bool ascending)
    {
        SortKey = key;
        SortAscendingFlag = ascending;
        ResortEntries();
    }

    private void BuildBreadcrumbs(string path)
    {
        Breadcrumbs.Clear();
        Breadcrumbs.Add(new BreadcrumbSegment { Name = "PC", Path = FileSystemService.ComputerPath });

        if (path == FileSystemService.ComputerPath)
        {
            return;
        }

        var root = Path.GetPathRoot(path);
        if (root is not { Length: > 0 })
        {
            return;
        }

        // ボリュームラベル取得（DriveInfo.VolumeLabel）は同期 P/Invoke で、切断ドライブでは
        // UI スレッドを長時間ブロックし得るため、キャッシュ表記で即時構築し背景で最新へ差し替える。
        var rootLabel = DriveLabelCache.TryGetValue(root, out var cachedLabel)
            ? cachedLabel
            : root.TrimEnd(Path.DirectorySeparatorChar);
        Breadcrumbs.Add(new BreadcrumbSegment { Name = rootLabel, Path = root });
        RefreshDriveLabelAsync(root);

        var rest = path[root.Length..].Trim(Path.DirectorySeparatorChar);
        if (rest.Length == 0)
        {
            return;
        }

        var current = root.TrimEnd(Path.DirectorySeparatorChar);
        foreach (var part in rest.Split(Path.DirectorySeparatorChar))
        {
            current = $"{current}{Path.DirectorySeparatorChar}{part}";
            Breadcrumbs.Add(new BreadcrumbSegment { Name = part, Path = current });
        }
    }

    /// <summary>ドライブ表記（例: "Windows (C:)"）のセッション内キャッシュ。UI スレッドからのみ触る。</summary>
    private static readonly Dictionary<string, string> DriveLabelCache = new(WindowsPathIdentity.Instance);

    /// <summary>ボリュームラベルを背景で取得し、パンくずのルート表記とキャッシュを最新化する。</summary>
    private void RefreshDriveLabelAsync(string root)
    {
        var generation = _navigationGeneration;
        _ = Task.Run(() =>
        {
            string label;
            try
            {
                label = FileSystemService.GetDriveLabel(new DriveInfo(root));
            }
            catch
            {
                // 切断ドライブなどはフォールバック表記のまま
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                DriveLabelCache[root] = label;
                if (!_isDetached && generation == _navigationGeneration
                    && Breadcrumbs.Count > 1 && Breadcrumbs[1].Path == root && Breadcrumbs[1].Name != label)
                {
                    Breadcrumbs[1] = new BreadcrumbSegment { Name = label, Path = root };
                }
            });
        });
    }

    /// <summary>ギャラリーへ入る直前の表示モード。閉じたときはここへ戻す
    /// （利用者が選んでいた表示を、ギャラリーを覗いただけで失わせないため）。</summary>
    private ViewMode _viewModeBeforeGallery = ViewMode.LargeIcons;

    /// <summary>ギャラリー表示へ入る。抜ける先を覚えるため、ここが唯一の入口。</summary>
    public void EnterGallery()
    {
        if (!CanChangeViewMode || IsGalleryView)
        {
            return;
        }

        _viewModeBeforeGallery = ViewMode;
        ViewMode = ViewMode.Gallery;
    }

    /// <summary>ギャラリー表示を終える（Esc / ✕ / フィルムストリップ上の Ctrl+ホイール）。
    /// 入る前の表示モードへ戻す。フォルダー別記憶からギャラリーで復元された場合は
    /// 覚えている直前値が無いので、大アイコンへ戻す。</summary>
    public void LeaveGallery()
    {
        if (!IsGalleryView)
        {
            return;
        }

        ViewMode = _viewModeBeforeGallery == ViewMode.Gallery
            ? ViewMode.LargeIcons
            : _viewModeBeforeGallery;
    }

    /// <summary>
    /// ギャラリーで画像として扱う拡張子か。通常の画像に加えて、シェルのコーデック任せで
    /// 表示する新世代フォーマットと各社の RAW も含める。
    /// </summary>
    public static bool IsGalleryImage(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ImageExtensions.Contains(ext) || IsShellDecodedImage(ext);
    }

    /// <summary>ギャラリーで再生できる動画か。</summary>
    public static bool IsGalleryVideo(string path)
        => VideoPlaybackSession.IsPlayable(Path.GetExtension(path));

    /// <summary>指定エントリを選んだ状態でギャラリー表示へ入る（全画面化は呼び出し側が行う）。</summary>
    public void OpenInGallery(FileSystemEntry entry)
    {
        SelectedEntry = entry;
        EnterGallery();
        // ViewMode の切り替えで選択が動くことはないが、フィルムストリップ側の初期選択を
        // 確実にこの 1 枚へ合わせるため、入ったあとにもう一度指定する。
        SelectedEntry = entry;
    }

    /// <summary>エントリを開く（フォルダーは移動、ファイルは関連付けで起動）。</summary>
    public void Open(FileSystemEntry entry)
    {
        if (entry.IsDirectory)
        {
            NavigateTo(entry.FullPath);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(entry.FullPath) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            SetStatus("Text.Launch.Failed", ex.Message);
        }
    }

    /// <summary>
    /// アドレスバーの入力を確定して移動する。
    /// %VAR% の環境変数展開・~ のホーム展開・ファイルパス（関連付けで起動）にも対応。
    /// </summary>
    public void NavigateToPathText()
        => _ = NavigateToPathTextAsync();

    internal async Task NavigateToPathTextAsync()
    {
        if (_isDetached) return;
        var request = ++_addressRequestGeneration;
        var navigation = _navigationGeneration;
        var typedText = PathText;
        var input = PathText.Trim();
        if (input.Length == 0 || string.Equals(input, "PC", StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo(FileSystemService.ComputerPath);
            return;
        }

        // パスの形をしていない入力は、カレントのフォルダー・ファイル名として実在しない限り検索語として扱う。
        // 「PC」の一覧にはサブフォルダーがなく検索できないため、従来どおり移動の失敗表示に任せる。
        var searchQuery = LooksLikeSearchWord(input) && CurrentPath != FileSystemService.ComputerPath
            ? input
            : null;

        input = Environment.ExpandEnvironmentVariables(input);
        // パスの記号判定なので序数比較にする（カルチャ依存比較は無視可能文字を読み飛ばすため不要）。
        if (input == "~"
            || input.StartsWith("~\\", StringComparison.Ordinal)
            || input.StartsWith("~/", StringComparison.Ordinal))
        {
            input = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                input.TrimStart('~', '\\', '/'));
        }

        input = ResolveTypedPath(input, CurrentPath);

        bool isFile;
        bool existsAsFolder;
        try
        {
            // UNC や切断ドライブの存在確認は、入力を処理する UI スレッドで待たない。
            (isFile, existsAsFolder) = await Task.Run(
                () => (File.Exists(input), searchQuery is not null && Directory.Exists(input)),
                _lifetimeCts.Token);
        }
        catch (OperationCanceledException) { return; }

        // 待っている間の再確定・移動・編集・タブ破棄を、古い要求で上書きしない。
        if (_isDetached || request != _addressRequestGeneration || navigation != _navigationGeneration
            || !string.Equals(typedText, PathText, StringComparison.Ordinal)) return;

        if (searchQuery is not null && !isFile && !existsAsFolder)
        {
            // 検索語の確定は、移動と同じく画面の絞り込みを経由せず結果へ直接置き換える。
            _suppressSearchFilter = true;
            SearchText = searchQuery;
            _suppressSearchFilter = false;
            PathText = searchQuery;
            await SearchRecursiveAsync();
            return;
        }

        if (isFile)
        {
            try
            {
                Process.Start(new ProcessStartInfo(input) { UseShellExecute = true })?.Dispose();
                PathText = ToPathText(CurrentPath);
            }
            catch (Exception ex)
            {
                SetStatus("Text.Launch.Failed", ex.Message);
            }

            return;
        }

        NavigateTo(input);
    }

    /// <summary>
    /// アドレスバーの入力が、パスではなく検索語に見えるか。
    /// ドライブ・区切り・環境変数・引用符・ホームの記号を含まない 1 語以上の文字列だけを検索語の候補にする
    /// （これらを含むものは、実在しなくても従来どおりパスとして開こうとし、失敗を表示する）。
    /// 候補でも、いま開いているフォルダーに同名の項目があれば検索せずそちらを開く（呼び出し側で確認する）。
    /// </summary>
    internal static bool LooksLikeSearchWord(string text)
        => text.Length > 0
           && text.IndexOfAny(['\\', '/', ':', '"', '%']) < 0
           && text[0] != '~';

    /// <summary>
    /// アドレスバーに打ち込まれた文字列を、実際に開くパスへ直す。
    ///
    /// <c>C:</c> のようなドライブ相対表記は、Windows では「ドライブ直下」ではなく
    /// 「そのプロセスにおける C: のカレントディレクトリ」を指す（実測: <c>Directory.Exists("C:")</c> は true、
    /// <c>new DirectoryInfo("C:").FullName</c> はカレントディレクトリ）。そのまま開くと、エクスプローラーが
    /// <c>C:\</c> を開くのに対して Kiriha は実行ファイルの場所を開いてしまい、しかも <c>CurrentPath</c> ・
    /// 監視キー・フォルダー別設定のキーに <c>C:</c> という相対表記が残る。
    ///
    /// 相対パスの基準はプロセスのカレントディレクトリ（＝インストール先）ではなく、
    /// いま表示しているフォルダーにする。エクスプローラーのアドレスバーと同じ解釈で、
    /// 利用者にとって意味のある基準はこちらしかないため。
    ///
    /// 解決できない文字列はそのまま返し、呼び出し側の「開けませんでした」に任せる。
    /// </summary>
    internal static string ResolveTypedPath(string input, string currentPath)
    {
        // 前後の引用符を落とす。エクスプローラーの「パスのコピー」も Kiriha の「フォルダーのパスをコピー」も
        // 引用符付きでクリップボードへ入れるため、貼り付けた文字列がそのまま来る。素通しすると
        // GetFullPath は例外にならず `C:\いま開いているフォルダー\"C:\work\sub"` のような別物を作り
        // （実測: Windows 11 / .NET 10）、存在しないパスとして「開けませんでした」になる。
        input = WindowsPathIdentity.TrimShellQuotes(input);
        if (input.Length == 0)
        {
            return input;
        }

        // "C:" → "C:\"（ドライブ直下）。判定と変換は WindowsPathIdentity に 1 つだけ置く
        // （起動引数やシェル経由の経路も同じ変換を通す必要があるため）。
        if (WindowsPathIdentity.ExpandDriveRelative(input) is var expanded && expanded != input)
        {
            return expanded;
        }

        try
        {
            var full = Path.IsPathFullyQualified(currentPath)
                ? Path.GetFullPath(input, currentPath)
                : Path.GetFullPath(input);
            // 末尾の区切りは落とす（ルートは TrimEndingDirectorySeparator が保つ）。
            // 列挙が返す FullName と同じ形にしておかないと、同じフォルダーがタブ・監視・
            // フォルダー別設定で別物として扱われる余地が残る。
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception ex)
        {
            Logger.Log($"アドレスバーの入力を解決できませんでした: {input}: {ex.GetType().Name}", LogLevel.Warning);
            return input;
        }
    }

    /// <summary>
    /// アドレス入力を確定せずに終える（Esc / フォーカス喪失）。
    /// 通常表示は PathText をそのまま出すため、入力途中のテキストを現在地の表記へ戻す。
    /// </summary>
    public void CancelPathEditing()
    {
        IsEditingPath = false;
        // 検索結果の表示中は、検索語を出し続けて「いま何を探した結果か」を示す。
        PathText = SearchText.Length > 0 ? SearchText : ToPathText(CurrentPath);
    }

    /// <summary>検索結果の表示を終え、いまのフォルダーの通常の一覧とパスの表記へ戻す。</summary>
    public void ClearSearch()
    {
        SearchText = "";
        PathText = ToPathText(CurrentPath);
    }

    /// <summary>エクスプローラーと同じ規則で並べ替える（フォルダー優先）。</summary>
    internal IEnumerable<FileSystemEntry> ApplySort(List<FileSystemEntry> entries)
    {
        var grouped = entries.OrderByDescending(e => e.IsDirectory);
        IOrderedEnumerable<FileSystemEntry> sorted = SortKey switch
        {
            SortKeys.Modified => SortAscendingFlag
                ? grouped.ThenBy(e => e.Modified)
                : grouped.ThenByDescending(e => e.Modified),
            SortKeys.Created => SortAscendingFlag
                ? grouped.ThenBy(e => e.Created)
                : grouped.ThenByDescending(e => e.Created),
            SortKeys.Type => SortAscendingFlag
                ? grouped.ThenBy(e => e.TypeText, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenByDescending(e => e.TypeText, StringComparer.CurrentCultureIgnoreCase),
            SortKeys.Size => SortAscendingFlag
                ? grouped.ThenBy(e => e.Size ?? -1)
                : grouped.ThenByDescending(e => e.Size ?? -1),
            SortKeys.Location => SortAscendingFlag
                ? grouped.ThenBy(e => e.Location, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenByDescending(e => e.Location, StringComparer.CurrentCultureIgnoreCase),
            _ => SortAscendingFlag
                ? grouped.ThenBy(e => e.SortName, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenByDescending(e => e.SortName, StringComparer.CurrentCultureIgnoreCase),
        };
        return sorted;
    }

    /// <summary>複数選択の変化を受けてステータスバー・コマンド活性を更新する。</summary>
    public void SetSelection(IReadOnlyList<FileSystemEntry> selection)
    {
        _selection = selection.ToList();
        TrimRetainedThumbnails();
        NotifySelectionCommandsChanged();
        OnPropertyChanged(nameof(CanCopyPath));
        OnPropertyChanged(nameof(CanCopySelectedPath));

        CancelSelectionSizeWalk();

        if (selection.Count == 0)
        {
            SelectionText = "";
            SelectionModifiedText = "";
            return;
        }

        // 更新日時は 1 件だけ選んでいるときの情報なので、複数選択では出さない（サイズは合計を出す）
        SelectionModifiedText = selection.Count == 1 && selection[0].ModifiedText is { Length: > 0 } modified
            ? LocalizationService.Text("Text.Status.Modified", modified)
            : "";

        long fileSize = 0;
        var hasSize = false;
        var folders = 0;
        // フォルダーは自身のサイズを持たないので、選択に含まれていれば中身を数えて合計に足す。
        // ドライブ一覧（PC）は 1 台まるごとの走査になってしまうので対象外。
        var includeFolderSizes = CurrentPath != FileSystemService.ComputerPath;
        var folderPaths = new List<string>();
        foreach (var entry in selection)
        {
            if (entry.Size is { } size)
            {
                fileSize = checked(fileSize + size);
                hasSize = true;
            }

            if (entry.IsDirectory)
            {
                folders++;
                if (includeFolderSizes)
                {
                    folderPaths.Add(entry.FullPath);
                }
            }
        }

        var files = selection.Count - folders;
        var breakdown = folders > 0 && files > 0 ? " " + LocalizationService.Text("Text.Status.Breakdown", folders, files) : "";

        SelectionText = BuildSelectionText(selection.Count, fileSize, hasSize || folderPaths.Count > 0, breakdown, computing: folderPaths.Count > 0);

        if (_previewEnabled && selection.Count > 1)
        {
            PreviewBitmap?.Dispose();
            PreviewBitmap = null;
            PreviewText = "";
            PreviewInfo = SelectionText;
        }

        if (folderPaths.Count > 0)
        {
            var cts = new CancellationTokenSource();
            _selectionSizeCts = cts;
            _ = SumFolderSizesAsync(folderPaths, selection.Count, fileSize, breakdown, selection.Count > 1, cts.Token);
        }
    }

    /// <summary>選択中フォルダーの中身を数え終えるまで、途中経過を書き換えるための解除トークン。</summary>
    private CancellationTokenSource? _selectionSizeCts;

    /// <summary>ステータスバーの「n 個の項目を選択 …」を組み立てる。集計中はサイズの後ろに … を付ける。</summary>
    private static string BuildSelectionText(int count, long size, bool hasSize, string breakdown, bool computing)
    {
        var sizeText = hasSize ? $" {FileSystemEntry.FormatSize(size)}{(computing ? "…" : "")}" : "";
        return LocalizationService.Text("Text.Status.ItemsSelected", count) + sizeText + breakdown;
    }

    /// <summary>
    /// フォルダー配下のファイルサイズを再帰的に列挙する（フォルダーサイズ走査の唯一の定義）。
    /// 選択サイズの集計（<see cref="SumFolderSizesAsync"/>）とフォルダープレビューの項目数・合計
    /// （<see cref="LoadFolderPreviewInfoAsync"/>）で共用する。件数上限や途中経過の通知は呼び出し側が持つ。
    /// <para>
    /// AttributesToSkip はフォルダーだけでなくファイルにも効くため、ここで ReparsePoint を
    /// 弾くと OneDrive のプレースホルダー（未ダウンロードのクラウドファイルは再解析ポイント）
    /// まで合計から丸ごと落ちる。除きたいのは「リンク先へ潜ること」だけなので、
    /// ファイルは数え、再帰の可否だけを ShouldRecursePredicate で止める。
    /// </para>
    /// 列挙は遅延評価で、キャンセル時は列挙中に <see cref="OperationCanceledException"/> を投げる。
    /// </summary>
    private static System.IO.Enumeration.FileSystemEnumerable<long> EnumerateFileSizes(string folder, CancellationToken token)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };

        return new System.IO.Enumeration.FileSystemEnumerable<long>(
            folder,
            (ref SysEntry entry) => entry.Length,
            options)
        {
            // フォルダー自身は数えず、ファイルだけを対象にする
            ShouldIncludePredicate = (ref SysEntry entry) =>
            {
                token.ThrowIfCancellationRequested();
                return !entry.IsDirectory;
            },
            // ジャンクション / シンボリックリンクの先へは潜らない（循環すると終わらないため）
            ShouldRecursePredicate = (ref SysEntry entry) =>
            {
                token.ThrowIfCancellationRequested();
                return (entry.Attributes & FileAttributes.ReparsePoint) == 0;
            },
        };
    }

    /// <summary>
    /// 選択されたフォルダーの中身を再帰的に足し合わせ、途中経過をステータスバーへ流す。
    ///
    /// 走査は当然ながら重い（数万ファイルのフォルダーなら秒単位）ので、UI スレッドでは絶対に行わず、
    /// 選択が変わったら即座に解除する。再解析ポイント（ジャンクション / シンボリックリンク）は
    /// たどらない ― 循環すると終わらなくなるうえ、エクスプローラーも実体の中身だけを数えるため。
    /// </summary>
    private async Task SumFolderSizesAsync(List<string> folders, int count, long fileSize, string breakdown, bool isMultiple, CancellationToken token)
    {
        await Task.Run(() =>
        {
            var total = 0L;
            var nextReport = Environment.TickCount64 + SelectionSizeReportIntervalMs;
            foreach (var folder in folders)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    var sizes = EnumerateFileSizes(folder, token);

                    foreach (var size in sizes)
                    {
                        if (token.IsCancellationRequested) { return; }
                        total += size;
                        if (Environment.TickCount64 >= nextReport)
                        {
                            nextReport = Environment.TickCount64 + SelectionSizeReportIntervalMs;
                            Post(total, computing: true);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    // 一覧の更新前に削除・移動されたフォルダーは集計対象から外す。
                    // 選択とバックグラウンド走査の競合なので、アプリのエラーにはしない。
                    Logger.Log($"サイズ集計の対象フォルダーが見つからなくなりました: {folder}", LogLevel.Debug);
                }
                catch (Exception ex)
                {
                    // それ以外の失敗は記録し、そこまでの合計で続ける。
                    Logger.LogException($"フォルダーのサイズを集計できませんでした: {folder}", ex);
                }
            }

            Post(total, computing: false);

            void Post(long folderTotal, bool computing)
            {
                var text = BuildSelectionText(count, fileSize + folderTotal, hasSize: true, breakdown, computing);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isDetached || token.IsCancellationRequested) { return; }
                    SelectionText = text;
                    if (_previewEnabled && isMultiple)
                    {
                        PreviewInfo = text;
                    }
                });
            }
        }, CancellationToken.None);
    }

    /// <summary>フォルダー集計の途中経過をステータスバーへ出す間隔（ミリ秒）。</summary>
    private const int SelectionSizeReportIntervalMs = 300;

    /// <summary>詳細表示の列の表示 / 非表示を切り替える（ヘッダー右クリック）。</summary>
    [RelayCommand]
    private void ToggleColumn(string key)
    {
        switch (key)
        {
            case SortKeys.Modified:
                ShowColModified = !ShowColModified;
                break;
            case SortKeys.Type:
                ShowColType = !ShowColType;
                break;
            case SortKeys.Size:
                ShowColSize = !ShowColSize;
                break;
            case SortKeys.Created:
                ShowColCreated = !ShowColCreated;
                break;
        }
    }

    public void MoveDetailColumn(DetailColumnViewModel source, DetailColumnViewModel target)
    {
        var sourceIndex = DetailColumns.IndexOf(source);
        var targetIndex = DetailColumns.IndexOf(target);
        if (sourceIndex >= 0 && targetIndex >= 0 && sourceIndex != targetIndex)
            DetailColumns.Move(sourceIndex, targetIndex);
    }

    private bool HasSelection => _selection.Count > 0;

    /// <summary>
    /// 「パスをコピー」（Ctrl+Shift+C）が使えるか。選択があればその選択、無ければ現在のフォルダーを
    /// コピーする（エクスプローラーの Ctrl+Shift+C と同じ）ので、選択なしでも有効。ドライブ一覧の
    /// 「PC」はコピーできる実体のパスが無いので除く。コピー自体はクリップボードを持つ View 側
    /// （<c>MainWindow.CopySelectedPaths</c>）が行うため、コマンドではなく活性判定だけを公開する。
    /// </summary>
    public bool CanCopyPath => !IsSettingsTab && (HasSelection || CanCopyFolderPath);

    /// <summary>
    /// アドレスバー隣の「リンクをコピー」が使えるか。こちらは選択に関係なく現在のフォルダー
    /// そのもののパスをコピーするボタンなので、選択の有無では変化しない。
    /// </summary>
    public bool CanCopyFolderPath => !IsSettingsTab && !IsComputerRoot && CurrentPath.Length > 0;

    /// <summary>
    /// コマンドバーの「パスのコピー」が使えるか。アドレスバー隣のボタンと役割を分けるため、
    /// こちらは選択した項目専用でフォルダーへのフォールバックを持たない。
    /// </summary>
    public bool CanCopySelectedPath => !IsSettingsTab && HasSelection;

    /// <summary>
    /// ドライブ・UNC 共有ルートは切り取り / コピー / 削除 / 名前変更の対象にしない（誤操作防止）。
    /// クリップボードへ載せた時点で、貼り付け先でドライブ・共有中身の移動・コピーになり得るため、
    /// 削除だけでなくコピーも同じ判定で塞ぐ。「ルートか」の判定は WindowsPathIdentity.IsRoot が
    /// 唯一の正本（統一メニュー・ドラッグと同じ）。IsDrive は PC ビューのドライブ行にしか立たず、
    /// ネットワーク一覧で選択した \\server\share 行を通してしまうため使わない。
    /// </summary>
    private bool HasModifiableSelection
        => !_lastListLoadFailed && _selection.Count > 0 && _selection.All(e => !WindowsPathIdentity.IsRoot(e.FullPath));

    /// <summary>クリップボード・削除に渡してよい選択（ドライブ・共有ルートを除いたもの）。</summary>
    private List<FileSystemEntry> ModifiableSelection
        => _lastListLoadFailed
            ? []
            : _selection.Where(e => !WindowsPathIdentity.IsRoot(e.FullPath)).ToList();

    private bool HasSingleSelection => _selection.Count == 1 && !WindowsPathIdentity.IsRoot(_selection[0].FullPath);

    /// <summary>新規作成が可能か（PC ビューでは不可）。</summary>
    public bool CanCreateNew
        => !_lastListLoadFailed && CurrentPath != FileSystemService.ComputerPath && !IsSettingsTab;

    [RelayCommand(CanExecute = nameof(HasModifiableSelection))]
    private void Cut() => SetClipboard(cut: true);

    [RelayCommand(CanExecute = nameof(HasModifiableSelection))]
    private void Copy() => SetClipboard(cut: false);

    /// <summary>
    /// 選択をクリップボードへ載せる。RelayCommand.Execute は CanExecute を見ずに走るので、
    /// ドライブの除外は活性判定だけに任せずここでも行う。
    /// </summary>
    private void SetClipboard(bool cut)
    {
        var targets = ModifiableSelection;
        if (targets.Count == 0)
        {
            return;
        }

        if (ClipboardFileService.SetFiles(targets.Select(e => e.FullPath).ToList(), cut))
        {
            SetStatus(cut ? "Text.Clipboard.Cut" : "Text.Clipboard.Copied", targets.Count);
            var message = StatusText;
            // ステータスバーは非表示にもできるうえ視線から遠いので、結果はトーストでも返す。
            ToastRequested?.Invoke(this, new ToastRequest(
                LocalizationService.Text(cut ? "Text.Command.Cut" : "Text.Common.Copy"), message));
            PasteCommand.NotifyCanExecuteChanged();
        }
        else
        {
            SetStatus("Text.Clipboard.WriteFailed");
        }
    }

    private bool CanPaste
        => !_lastListLoadFailed && CurrentPath != FileSystemService.ComputerPath && ClipboardFileService.HasFiles();

    /// <summary>ウィンドウのアクティブ化などでクリップボード状態を再評価する。</summary>
    public void NotifyClipboardChanged() => PasteCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(CanPaste))]
    private async Task PasteAsync()
    {
        if (_lastListLoadFailed || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        if (!ClipboardFileService.TryGetFiles(out var files, out var isCut, out var clipboardSequence))
        {
            return;
        }

        var hasVirtualFiles = files.Count == 0 && ClipboardFileService.HasVirtualFiles();
        if (files.Count == 0 && !hasVirtualFiles)
        {
            return;
        }

        var dest = CurrentPath;
        if (hasVirtualFiles)
        {
            // RDP の仮想ファイルはローカルパスを持たない。Explorer と同じフォルダー背景の
            // paste verb に IDataObject / FileContents の取得を任せる。
            var pasteInvokedAtUtc = DateTime.UtcNow;
            if (!ShellContextMenuService.InvokeDirectoryBackgroundVerb(0, dest, "paste"))
            {
                SetStatus("Text.Clipboard.VirtualPasteFailed");
                return;
            }

            // Shell の貼り付けは非同期で完了することがあるが、反映はフォルダー監視が正本。
            // 監視が使えないタブだけ、時限の再読み込みを保険として行う。
            foreach (var delayMs in (int[])[500, 2000])
            {
                await Task.Delay(delayMs);
                if (NeedsShellRefreshBackup && LastListLoadStartUtc <= pasteInvokedAtUtc)
                {
                    ReloadAfterOperation();
                }
            }

            return;
        }

        // 同一フォルダーへのコピー貼り付けはエクスプローラーと同じく自動リネーム（"- コピー"）
        var sameDir = !isCut && files.Any(f => WindowsPathIdentity.Instance.Equals(
            Path.GetDirectoryName(f), dest));

        // IFileOperation は同期ブロッキングだが独自の進捗ダイアログを出すため背景スレッドで実行
        var completed = new List<FileOperationTransfer>();
        var result = await Task.Run(() => FileOperationService.CopyOrMove(
            files,
            dest,
            move: isCut,
            renameOnCollision: sameDir,
            completed: completed));
        FileUndoService.RecordCompletedTransfers(completed, isCut);
        if (result.IsSuccess && isCut) ClipboardFileService.ClearIfUnchanged(clipboardSequence);
        if (result.IsSuccess)
        {
            ReloadAfterOperation();
        }
        else
        {
            // 競合ダイアログの取消や FOFX_EARLYFAILURE では、先に完了した項目だけ実体が変わり得る。
            // 履歴と一覧表示を同じ実績へ揃える。
            if (completed.Count > 0)
            {
                ReloadAfterOperation();
            }

            if (!result.IsCancelled)
            {
                SetStatusError("Text.Op.PasteFailed", result.NativeErrorCode);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(HasModifiableSelection))]
    private Task DeleteAsync() => DeleteCoreAsync(permanent: false);

    /// <summary>Shift+Delete の完全削除（ごみ箱を経由しない、システム確認あり）。</summary>
    [RelayCommand(CanExecute = nameof(HasModifiableSelection))]
    private Task DeletePermanent() => DeleteCoreAsync(permanent: true);

    /// <summary>ファイル操作エラーを「エラー 206: パスが長すぎます」の形式に整形する（説明が無いコードは生数値のみ）。</summary>
    internal static string FormatOpError(int code)
    {
        // HRESULT（負の値）は 10 進だと -2144927705 のようになり調べられないため 16 進で出す
        var shown = FileOperationService.FormatHResult(code);
        var desc = FileOperationService.DescribeError(code);
        return desc.Length > 0
            ? LocalizationService.Text("Text.Error.CodeWithDesc", shown, desc)
            : LocalizationService.Text("Text.Error.Code", shown);
    }

    /// <summary>削除が最終的に失敗し、シェルもエラー UI を出していないときだけ、失敗をダイアログで知らせる。
    /// 取消（Cancelled）・成功・シェルが理由を表示済みの失敗では出さない（Explorer と同じく二重に出さない）。
    /// 履歴のやり直し経由の削除は独自の失敗表示があるので呼ばない。</summary>
    internal static async Task ReportDeleteFailureAsync(IReadOnlyList<string> targets, FileOperationResult result)
    {
        if (result.IsSuccess || result.IsCancelled || result.ShellShowedErrorUi
            || DeleteFailureReported is not { } handler)
        {
            return;
        }

        // 対象名は、失敗したパス（項目別の失敗、無ければ FailedPath）から作る。選んだ対象の先頭とは限らないため。
        IReadOnlyList<string> failedPaths = result.ItemFailurePaths is { Count: > 0 } items
            ? items
            : result.FailedPath is { Length: > 0 } failedPath ? [failedPath] : targets;
        var subject = failedPaths.Count == 0 ? string.Empty : DescribeDeleteSubject(failedPaths);
        // 完全削除で消せなかった項目があるときは、残ったパスと項目別のエラーを出す。
        var message = result.FailureDetail is { Length: > 0 } detail
            ? LocalizationService.Text("Text.Op.PermanentDeleteFailedMessage", detail)
            : LocalizationService.Text("Text.Op.DeleteFailedMessage", subject, FormatOpError(result.NativeErrorCode));
        try
        {
            await handler(message);
        }
        catch (Exception ex)
        {
            Logger.LogException("削除失敗の通知ダイアログを表示できませんでした", ex);
        }
    }

    /// <summary>通知に書く対象。1 件なら項目名（ドライブ直下などで名前が空ならパス）、複数なら先頭の名前に残り件数を添える。</summary>
    private static string DisplayNameOf(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\', '/'));
        return name.Length == 0 ? path : name;
    }

    private static string DescribeDeleteSubject(IReadOnlyList<string> targets)
    {
        var name = DisplayNameOf(targets[0]);
        return targets.Count == 1
            ? name
            : LocalizationService.Text("Text.Op.DeleteSubjectWithMore", name, targets.Count - 1);
    }

    /// <summary>
    /// ごみ箱（または完全）削除の全体の流れ。
    /// (1) Shell へ渡す前に、選んだ対象それぞれを上限つき（全対象で共有）の <c>\\?\</c> 列挙で調べ、葉の名前が NUL の項目の
    /// パスをすべて集める（<see cref="ExtendedPathDeleter.FindNulLeaves"/>。Shell で失敗するのは葉が NUL の項目だけ）。
    /// (2) NUL が無ければ、従来の流れ（<see cref="DeleteConventionallyAsync"/>。ごみ箱への削除・ロック元を閉じる確認・
    /// 標準 UI での続行・失敗ダイアログ）をそのまま通し、完全削除は提案しない。上限を超えた先の NUL を見つけ損ねた場合も
    /// ここへ来て、Shell の失敗として扱う。
    /// (3) NUL が見つかったら、Shell へ渡す前に Kiriha の確認ダイアログ（既定はキャンセル）で NUL の項目の一覧を示す。
    /// NUL がディレクトリなら、中身も一緒に完全削除されるので、その旨と中身の件数（上限つき。超えたら「〜件以上」）も示す。
    /// 拒否なら全体を取消にして何も消さず、Shell にも渡さない。承認なら NUL の項目だけを <see cref="ExtendedPathDeleter"/> で
    /// 完全削除し（保護された場所の NUL は除いて失敗として扱う）、そのあと選んだ対象のうち残っているものを従来の流れへ渡す
    /// （完全削除できなかった NUL を含む対象は Shell へ渡さず失敗として報告する）。
    /// 完全削除は Undo の履歴に積まない（ごみ箱を経由しない。ごみ箱へ送れた分は <paramref name="recycled"/> に入る）。
    /// どの経路でも、利用者が Shell の確認か Kiriha の確認に答える前に、ごみ箱を通らない削除は起きない。
    /// 戻り値の Result は最終結果（拒否は Cancelled で失敗ダイアログを重ねない。NUL が残れば Failed で
    /// <see cref="FileOperationResult.FailureDetail"/> に項目別のエラー。承認後に Shell の確認が取消になっても、
    /// 保護された NUL などの失敗があれば取消ではなく Failed）。PermanentlyDeleted は完全削除した件数で、
    /// 結果が取消・失敗でも消えた分を数える（呼び出し側がステータスに出す）。
    /// 一覧の削除・統一メニューの削除の両方から呼ぶため static で共有する。
    /// <paramref name="confirm"/>（既定は <see cref="PermanentDeleteRequested"/>）、<paramref name="firstPass"/>・
    /// <paramref name="retryDelete"/>・<paramref name="isProtected"/> は、テストが Shell の UI を出さずに、
    /// また実在の重要な場所へ触れずに流れを検証するための差し替え口。
    /// </summary>
    internal static async Task<(FileOperationResult Result, int PermanentlyDeleted)> DeleteWithPermanentFallbackAsync(
        TabViewModel? owner,
        List<string> targets,
        bool permanent,
        List<RecycledItem> recycled,
        Func<string, Task<bool>>? confirm = null,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? firstPass = null,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete = null,
        Func<string, bool>? isProtected = null)
    {
        var scan = await Task.Run(() => ExtendedPathDeleter.FindNulLeaves(targets));
        if (scan.LimitReached)
        {
            // NUL の有無にかかわらず残す。NUL が見つかった場合も、上限より先の NUL は見つかっていない。
            Logger.Log("NUL の事前の列挙が上限に達しました。上限より先の NUL は Shell の失敗として扱います", LogLevel.Warning);
        }

        if (scan.Paths.Count == 0)
        {
            var plain = await DeleteConventionallyAsync(owner, targets, permanent, recycled, firstPass, retryDelete);
            return (PermanentDeleteFlow.Combine(plain, null), 0);
        }

        var guard = isProtected ?? ExtendedPathDeleter.IsProtected;
        var blocked = scan.Paths.Where(guard).ToList();
        var candidates = scan.Paths.Except(blocked).ToList();
        var failures = blocked
            .Select(path => new ExtendedDeleteFailure(path, ExtendedPathDeleter.ProtectedErrorCode))
            .ToList();
        var failedNuls = blocked;
        var deleted = 0;
        if (candidates.Count > 0)
        {
            var answer = await ConfirmNulDeletionAsync(candidates, confirm ?? PermanentDeleteRequested);
            if (answer == NulConfirmation.Declined)
            {
                return (new FileOperationResult(FileOperationOutcome.Cancelled, 0), 0);
            }

            if (answer == NulConfirmation.Unavailable)
            {
                // 確認先が無い・確認が失敗したときは、何も消さず（Shell にも渡さず）失敗として返す。
                return (new FileOperationResult(FileOperationOutcome.Failed, PermanentDeleteFlow.NulNotDeletedCode, candidates[0]), 0);
            }

            var outcome = await DeleteNulLeavesAsync(candidates, guard);
            deleted = outcome.Deleted;
            failures.AddRange(outcome.Failures);
            failedNuls = [.. blocked, .. outcome.StillThere];
        }

        // NUL を消した後、選んだ対象のうち残っているものを従来の流れ（ごみ箱・確認つき）へ渡す。
        var rest = await ExistingPathsAsync(PermanentDeleteFlow.TargetsForShell(targets, failedNuls));
        var conventional = rest.Count > 0
            ? await DeleteConventionallyAsync(owner, rest, permanent, recycled, firstPass, retryDelete)
            : null;
        FileOperationResult? nulFailure = failedNuls.Count == 0
            ? null
            : DescribeNulFailure(failures, failedNuls);
        return (PermanentDeleteFlow.Combine(conventional, nulFailure), deleted);
    }

    /// <summary>NUL の完全削除の失敗を、残ったパスと項目別のエラーを持つ失敗の結果にする。</summary>
    private static FileOperationResult DescribeNulFailure(List<ExtendedDeleteFailure> failures, List<string> failedNuls)
    {
        var detail = failures.Count == 0
            ? null
            : PermanentDeleteFlow.FormatFailureDetail(
                failures,
                FormatOpError,
                count => LocalizationService.Text("Text.Op.PermanentDeleteMore", count));
        var code = failures.Count > 0 ? failures[0].Win32Error : PermanentDeleteFlow.NulNotDeletedCode;
        return new FileOperationResult(FileOperationOutcome.Failed, code, failedNuls[0], FailureDetail: detail);
    }

    /// <summary>
    /// 従来の通常削除の流れ。Shell の 1 回目（確認つきのフラグ）の後、取消なら取消、全部消えていれば null（成功）、
    /// 残っていればロック元を閉じる確認と標準 UI での続行を通した結果を返す。
    /// </summary>
    private static async Task<FileOperationResult?> DeleteConventionallyAsync(
        TabViewModel? owner,
        IReadOnlyList<string> paths,
        bool permanent,
        List<RecycledItem> recycled,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? firstPass,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete)
    {
        var pass = await RunFirstPassAsync(paths, permanent, recycled, firstPass);
        if (pass.Kind == FirstPassKind.Finished)
        {
            return null;
        }

        var cancelled = new FileOperationResult(FileOperationOutcome.Cancelled, 0);
        if (pass.Kind == FirstPassKind.Cancelled)
        {
            return cancelled;
        }

        // 成功を返した結果は続行の対象にならないため、残ったことを失敗として渡す。
        var failure = pass.First.IsSuccess
            ? new FileOperationResult(FileOperationOutcome.Failed, PermanentDeleteFlow.RemainedAfterSuccessCode, pass.Remaining[0])
            : pass.First;
        var result = await ContinueConventionalDeleteAsync(owner, pass.Remaining, permanent, recycled, failure, retryDelete);
        return result.IsCancelled ? cancelled : result;
    }

    /// <summary>1 回の通常削除の結果。<paramref name="Remaining"/> は依頼した対象のうち残っているもの。</summary>
    private sealed record FirstPass(FileOperationResult First, List<string> Remaining, FirstPassKind Kind);

    /// <summary>従来の通常削除（確認つきのフラグ）を 1 回にまとめて行い、結果を分類する。</summary>
    private static async Task<FirstPass> RunFirstPassAsync(
        IReadOnlyList<string> paths,
        bool permanent,
        List<RecycledItem> recycled,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? firstPass)
    {
        var first = await Task.Run(() => firstPass is null
            ? FileOperationService.DeleteToRecycleBin(paths, permanent, recycled)
            : firstPass(paths, permanent, recycled));
        var remaining = await ExistingPathsAsync(paths);
        return new FirstPass(first, remaining, PermanentDeleteFlow.Classify(first, remaining));
    }

    /// <summary>従来の流れ: ロック元を閉じる確認（共有違反のとき）の後、まだ失敗なら標準 UI で続行する。</summary>
    private static async Task<FileOperationResult> ContinueConventionalDeleteAsync(
        TabViewModel? owner,
        List<string> targets,
        bool permanent,
        List<RecycledItem> recycled,
        FileOperationResult failure,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete)
    {
        var result = await RetryAfterClosingLockingProcessesAsync(owner, targets, permanent, recycled, failure, retryDelete);
        return await ContinueDeleteWithShellUiAsync(targets, permanent, recycled, result, retryDelete);
    }

    private static Task<List<string>> ExistingPathsAsync(IReadOnlyList<string> paths)
        => Task.Run(() => paths.Where(ExtendedPathDeleter.Exists).ToList());

    /// <summary>NUL の項目の完全削除の確認の答え。<see cref="Unavailable"/> は確認先が無い・確認が失敗した（拒否とは別）。</summary>
    private enum NulConfirmation
    {
        Approved,
        Declined,
        Unavailable,
    }

    /// <summary>NUL の項目の件数とパスを示して、完全削除してよいか確認する（Shell には何も渡していない時点）。</summary>
    private static async Task<NulConfirmation> ConfirmNulDeletionAsync(List<string> candidates, Func<string, Task<bool>>? confirm)
    {
        if (confirm is null)
        {
            Logger.Log($"NUL の完全削除の確認先が無いため、{candidates.Count}件は削除しません", LogLevel.Warning);
            return NulConfirmation.Unavailable;
        }

        Logger.Log($"名前が NUL の項目の完全削除を確認します: {candidates.Count}件", LogLevel.Info);
        var contents = await Task.Run(() => ExtendedPathDeleter.CountNulContents(candidates));
        var message = DescribeNulDeletion(candidates.Count, contents)
            + PermanentDeleteFlow.FormatCandidateList(
                candidates,
                count => LocalizationService.Text("Text.Op.PermanentDeleteMore", count));
        try
        {
            if (await confirm(message))
            {
                return NulConfirmation.Approved;
            }
        }
        catch (Exception ex)
        {
            Logger.LogException("完全削除の確認ダイアログを表示できませんでした", ex);
            return NulConfirmation.Unavailable;
        }

        Logger.Log("完全削除は利用者が取り消しました", LogLevel.Info);
        return NulConfirmation.Declined;
    }

    /// <summary>確認の本文。NUL のディレクトリがあるときは、フォルダーも中身も一緒に完全削除されること
    /// （上限を超えたときは「〜件以上」）を含む別の本文を使う。無ければ件数だけの本文。</summary>
    private static string DescribeNulDeletion(int count, NulContents contents)
        => contents.Directories == 0
            ? LocalizationService.Text("Text.Op.PermanentDeleteMessage", count)
            : LocalizationService.Text(
                contents.LimitReached ? "Text.Op.PermanentDeleteMessageFoldersAtLeast" : "Text.Op.PermanentDeleteMessageFolders",
                count,
                contents.Directories,
                contents.Items);

    /// <summary>NUL の項目だけを <see cref="ExtendedPathDeleter"/> で完全削除する。消えなかった項目と失敗を返す。</summary>
    private static async Task<(int Deleted, List<string> StillThere, IReadOnlyList<ExtendedDeleteFailure> Failures)> DeleteNulLeavesAsync(
        List<string> candidates,
        Func<string, bool> guard)
    {
        Logger.Log($"完全削除を開始します: {candidates.Count}件", LogLevel.Info);
        var deletion = await Task.Run(() => ExtendedPathDeleter.DeleteAll(candidates, guard));
        var stillThere = await ExistingPathsAsync(candidates);
        foreach (var failure in deletion.Failures)
        {
            Logger.Log($"完全削除できませんでした: {failure.Path}, win32={failure.Win32Error}", LogLevel.Warning);
        }

        var deleted = candidates.Count - stillThere.Count;
        Logger.Log(
            $"完全削除の結果: 削除={deleted}件, 残り={stillThere.Count}件, 失敗項目={deletion.Failures.Count}件",
            LogLevel.Info);
        return (deleted, stillThere, deletion.Failures);
    }

    private async Task DeleteCoreAsync(bool permanent)
    {
        // ドライブ（PC ビューの C: 等）は絶対に削除対象にしない。IFileOperation にドライブ直下を
        // 渡すと中身の一括削除が始まってしまうため、CanExecute（HasModifiableSelection）だけでなく
        // ここでも弾く。RelayCommand.Execute は CanExecute を見ずに走るので、保険が要る。
        var deletable = ModifiableSelection;
        if (deletable.Count == 0)
        {
            return;
        }

        var targets = deletable.Select(e => e.FullPath).ToList();
        // 削除後はエクスプローラーと同じく隣接項目を選択する
        var anchorIndex = _entries.IndexOf(deletable[0]);

        var recycled = new List<RecycledItem>();
        // NUL の事前の列挙 → NUL があれば Kiriha の確認と完全削除 → 残りを従来の流れ（Shell の通常削除・ロック元の確認・
        // 標準 UI での続行）へ（DeleteWithPermanentFallbackAsync を参照）。
        var (result, permanentlyDeleted) = await DeleteWithPermanentFallbackAsync(this, targets, permanent, recycled);

        // Ctrl+Z で戻せるようにごみ箱側の項目を控える（完全削除では空のまま）。
        // 失敗時にも積む: 複数選択の一部だけ消えて中断した場合、その分は実際にごみ箱へ入っているので
        // 戻せなければならない（PushDelete は 0 件なら何もしない）。
        FileUndoService.RecordDeleted(recycled);

        // 成否にかかわらず一覧を読み直す（失敗・取消でも一部が消えている可能性がある。
        // 完全削除はごみ箱の実績を持たないため、読み直さないと消えた行が残る）。
        await NavigateToAsync(CurrentPath, record: false);

        if (!result.IsSuccess)
        {
            // エラー表示は読み直しの後に出す（先に出すと再読み込みの件数表示で上書きされるため）。
            // 完全削除した分がある（元に戻せないので件数を残す）ときは、失敗と件数を 1 つのエラー文にまとめる。
            // 失敗の文のあとに件数の文で上書きすると、成功だけのように見え、操作エラーの扱いも消えるため。
            if (!result.IsCancelled)
            {
                if (permanentlyDeleted > 0)
                {
                    SetStatusError("Text.Op.PermanentDeletedPartial", permanentlyDeleted, result.NativeErrorCode);
                }
                else
                {
                    SetStatusError("Text.Op.DeleteFailed", result.NativeErrorCode);
                }
            }

            await ReportDeleteFailureAsync(targets, result);

            // 取消（失敗は上で報告済み）でも、承認して完全削除した分は消えている。
            if (result.IsCancelled && permanentlyDeleted > 0)
            {
                SetStatus("Text.Op.PermanentDeleted", permanentlyDeleted);
            }

            return;
        }

        if (permanentlyDeleted > 0)
        {
            SetStatus("Text.Op.PermanentDeleted", permanentlyDeleted);
        }

        if (anchorIndex >= 0 && Entries.Count > 0)
        {
            // 削除された行コンテナがフォーカスを持っていた場合、その破棄時にフォーカスが
            // ウィンドウ先頭のボタンへ落ちる。隣接項目の選択だけでなく、実体化後の行へ戻す。
            var adjacent = Entries[Math.Min(anchorIndex, Entries.Count - 1)];
            RevealEntry(adjacent.FullPath, center: false);
        }
    }

    /// <summary>共有違反（Win32 の ERROR_SHARING_VIOLATION=32 / ERROR_LOCK_VIOLATION=33、または
    /// FOF_NOERRORUI 指定時に IFileOperation が返す COPYENGINE 固有の共有違反 HRESULT）で
    /// 削除が失敗したときだけの追加処理。Restart Manager でロック中プロセスを調べ、見つかれば
    /// <see cref="DeleteLockedByProcessRequested"/> で確認したうえで終了し、削除を再試行する。
    /// 確認で拒否された場合は取消（Cancelled）を返す。それ以外のエラーコード・購読者なし・終了を提案できる
    /// ロック中プロセスなし（ウィンドウを持たない子プロセス等は Restart Manager の分類で対象外になる）の場合は
    /// <paramref name="failure"/> をそのまま返し、呼び出し側の <see cref="ContinueDeleteWithShellUiAsync"/> が
    /// エクスプローラーと同じシェル標準の「使用中」ダイアログで再試行 / キャンセルを利用者に委ねる。
    ///
    /// COPYENGINE_E_SHARING_VIOLATION_SRC / DEST (0x80270027 / 0x80270028) は
    /// FileOperationService が
    /// FOFX_EARLYFAILURE | FOF_NOERRORUI を指定しているため、シェル標準の「使用中のファイル」
    /// 再試行ダイアログは出ず、PerformOperations はこの HRESULT をそのまま返す
    /// （ToErrorCode は HRESULT_FROM_WIN32 形式 0x8007xxxx だけを Win32 番号へ戻すため、
    /// このコピーエンジン固有コードは変換されずそのまま NativeErrorCode に載る）。</summary>
    /// <summary>ファイル一覧の <see cref="DeleteCoreAsync"/> だけでなく、統一メニュー経由（ツリー /
    /// お気に入り / 一覧の右クリック削除）の <c>MainWindow.PathOperations.DeletePathsAsync</c> からも
    /// 呼ばれる共通処理。削除の入口が増えてもロック解除フローが漏れないよう static で共有する。
    /// <paramref name="owner"/> はイベント購読側の互換のためだけに残しており、ツリー / お気に入り
    /// 経由では選択中のタブが無いこともあるため null を渡してよい。</summary>
    internal static async Task<FileOperationResult> RetryAfterClosingLockingProcessesAsync(
        TabViewModel? owner,
        List<string> targets,
        bool permanent,
        List<RecycledItem> recycled,
        FileOperationResult failure,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete = null)
    {
        if (!FileOperationService.IsSharingViolation(failure.NativeErrorCode))
        {
            return failure;
        }

        // 選択したパスに加え、実際に使用中で失敗した項目でも問い合わせる。フォルダーを削除したときは
        // 配下の実行中 exe などが失敗元になるが、Restart Manager はフォルダーのパスでは使用元を 0 件で返す。
        var lookupPaths = targets.ToList();
        if (failure.FailedPath is { Length: > 0 } failedPath
            && !lookupPaths.Contains(failedPath, WindowsPathIdentity.Instance))
        {
            lookupPaths.Add(failedPath);
        }

        var lockingProcesses = await Task.Run(() => ProcessLockService.GetLockingProcesses(lookupPaths));
        if (lockingProcesses.Count == 0 || DeleteLockedByProcessRequested is not { } handler)
        {
            return failure;
        }

        if (!await handler(owner, lockingProcesses))
        {
            // ロック元を名指しした確認で利用者が「閉じない」を選んだ。エクスプローラーの「使用中」ダイアログで
            // キャンセルした場合と同じく取消として扱い、続けてシェルの使用中ダイアログを重ねて出さない。
            return new FileOperationResult(FileOperationOutcome.Cancelled, 0);
        }

        await ProcessLockService.TerminateLockingProcessesAsync(lockingProcesses);

        // 再試行は「まだ残っているパス」だけにする。FOFX_EARLYFAILURE の中断までに消えた項目を
        // そのまま渡すと、FileOperationService が IShellItem を作る時点で ERROR_FILE_NOT_FOUND を投げ、
        // キューを積み切る前に失敗する ―― つまりロックを解除した本命のファイルへ到達しないまま
        // 再試行全体が無駄になる（消えた項目が先頭に並んでいるケースで必ず起きる）。
        // 終了通知後も Windows がファイルハンドルを数百 ms 保持する場合がある。
        // 固定待ちにせず、共有違反が実際に続く間だけ、残存パスを再評価して有限再試行する。
        var retryWindow = Stopwatch.StartNew();
        var retryLimit = TimeSpan.FromSeconds(1);
        while (true)
        {
            var remaining = await Task.Run(() =>
                targets.Where(path => File.Exists(path) || Directory.Exists(path)).ToList());
            if (remaining.Count == 0)
            {
                // 結果的に全部消えている。呼び出し側が部分成功分の後始末（Undo 登録・一覧更新）へ
                // 進めるよう成功として返す。
                return new FileOperationResult(FileOperationOutcome.Success, 0);
            }

            try
            {
                // 通常経路は Shell の IFileOperation を使う。テストでは確認ダイアログやごみ箱を開かず、
                // ロック解除後に再試行へ到達した契約だけを実ファイルで検証できるよう処理を差し替える。
                var retryResult = await Task.Run(() => retryDelete is null
                    ? FileOperationService.DeleteToRecycleBin(remaining, permanent, recycled)
                    : retryDelete(remaining, permanent, recycled));
                if (!FileOperationService.IsSharingViolation(retryResult.NativeErrorCode)
                    || retryWindow.Elapsed >= retryLimit)
                {
                    return retryResult;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 例外のまま上げると呼び出し側の削除処理ごと落ち、部分的にごみ箱へ入った分の Undo 登録と
                // 一覧の再読み込みも飛ぶ。共有違反が上限内なら待って再試行し、それ以外（残存確認の後に対象が
                // 消えた等）や上限到達では失敗として返し、ContinueDeleteWithShellUiAsync が残存を再評価して
                // シェル標準のダイアログへ判断を委ねる。
                // HRESULT_FROM_WIN32 形式だけを Win32 番号へ戻す（汎用 IOException の 0x80131620 等を
                // 下位16ビットだけ切り出すと無意味な番号を表示してしまうため）。
                var code = FileOperationService.ToErrorCode(ex.HResult);
                if (!FileOperationService.IsSharingViolation(code) || retryWindow.Elapsed >= retryLimit)
                {
                    return new FileOperationResult(FileOperationOutcome.Failed, code);
                }
            }

            await Task.Delay(25);
        }
    }

    /// <summary>
    /// 黙って試した削除（とロック解除の再試行）が失敗で止まったとき、まだ残っている対象だけを
    /// シェル標準 UI 付きで削除し直す。管理者権限が必要な項目・途中で消えたパス・独自フローで扱えなかった
    /// 使用中ファイルなどで、何も表示されないまま最初の 1 件で全体が打ち切られるのを防ぎ、
    /// エクスプローラーと同じダイアログ（使用中なら「再試行 / キャンセル」）で続行可否を利用者に委ねる。
    /// 一覧の削除・統一メニューの削除・履歴（やり直し）の削除の全入口から呼ぶため static で共有する。
    /// <paramref name="retryDelete"/> はテストでシェル UI を開かずに続行経路を検証するための差し替え口。
    /// </summary>
    internal static async Task<FileOperationResult> ContinueDeleteWithShellUiAsync(
        List<string> targets,
        bool permanent,
        List<RecycledItem> recycled,
        FileOperationResult failure,
        Func<IReadOnlyList<string>, bool, List<RecycledItem>, FileOperationResult>? retryDelete = null)
    {
        if (!FileOperationService.ShouldContinueDeleteWithShellUi(failure))
        {
            return failure;
        }

        // 1 回目で消えた項目を渡すと IShellItem の生成で ERROR_FILE_NOT_FOUND になり、残りへ到達できない。
        // リンク切れのジャンクションも Directory.Exists は true を返すため、残ったリンク自体は対象に残る。
        var remaining = await Task.Run(() =>
            targets.Where(path => File.Exists(path) || Directory.Exists(path)).ToList());
        if (remaining.Count == 0)
        {
            // 選択した項目はすべて消えている。止まった原因は配下の既に無いパス等で、結果的に削除は完了している。
            return new FileOperationResult(FileOperationOutcome.Success, 0);
        }

        Logger.Log(
            $"削除を標準UIで続行します: 1回目code={failure.NativeErrorCode}（{FileOperationService.DescribeError(failure.NativeErrorCode)}）, 残り={remaining.Count}件",
            LogLevel.Info);
        try
        {
            return await Task.Run(() => retryDelete is null
                ? FileOperationService.DeleteToRecycleBin(remaining, permanent, recycled, showErrorUi: true)
                : retryDelete(remaining, permanent, recycled));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 列挙後に消えた等で IShellItem を作れない場合も、1 回目の失敗を表示へ戻す。
            Logger.LogException("削除の続行を開始できませんでした", ex);
            return failure;
        }
    }

    /// <summary>Ctrl+Z。アプリ全体の直近ファイル操作を、実際に完了した項目だけ元に戻す。</summary>
    public Task UndoLastOperationAsync() => ExecuteHistoryAsync(undo: true);

    /// <summary>Ctrl+Y。Ctrl+Z で戻した直近のファイル操作を、実際の出力パスへやり直す。</summary>
    public Task RedoLastOperationAsync() => ExecuteHistoryAsync(undo: false);

    private sealed record HistoryExecutionResult(
        FileHistoryEntry? Remaining,
        FileHistoryEntry? Counterpart,
        FileOperationResult OperationResult,
        int CompletedCount);

    private async Task ExecuteHistoryAsync(bool undo)
    {
        await FileHistoryGate.WaitAsync();
        try
        {
            var entry = undo ? FileUndoService.TakeUndo() : FileUndoService.TakeRedo();
            if (entry is null)
            {
                return;
            }

            var execution = await ExecuteHistoryEntryAsync(entry.Entry, undo);
            if (undo)
            {
                FileUndoService.CompleteUndo(entry, execution.Remaining, execution.Counterpart);
            }
            else
            {
                FileUndoService.CompleteRedo(entry, execution.Remaining, execution.Counterpart);
            }

            if (execution.CompletedCount > 0)
            {
                await NavigateToAsync(CurrentPath, record: false);
                SetStatus(
                    undo ? "Text.Op.Undone" : "Text.Op.Redone",
                    execution.CompletedCount);
            }

            if (!execution.OperationResult.IsSuccess && !execution.OperationResult.IsCancelled)
            {
                SetStatusError(
                    undo ? "Text.Op.UndoFailed" : "Text.Op.RedoFailed",
                    execution.OperationResult.NativeErrorCode);
            }
        }
        finally
        {
            FileHistoryGate.Release();
        }
    }

    private async Task<HistoryExecutionResult> ExecuteHistoryEntryAsync(FileHistoryEntry entry, bool undo)
        => entry.Kind switch
        {
            FileHistoryOperationKind.Deleted => await RestoreHistoryEntryAsync(entry),
            FileHistoryOperationKind.Created => await DeleteHistoryEntryAsync(entry),
            FileHistoryOperationKind.Moved => await MoveHistoryEntryAsync(entry, undo),
            _ => new HistoryExecutionResult(entry, null, new FileOperationResult(FileOperationOutcome.Failed, 0), 0),
        };

    private async Task<HistoryExecutionResult> RestoreHistoryEntryAsync(FileHistoryEntry entry)
    {
        var restored = new List<FileOperationTransfer>();
        var existingBeforeRestore = new HashSet<string>(WindowsPathIdentity.Instance);
        var result = await Task.Run(() =>
        {
            foreach (var item in entry.RecycledItems)
            {
                if (File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath))
                {
                    existingBeforeRestore.Add(item.OriginalPath);
                }
            }

            return FileOperationService.RestoreFromRecycleBin(entry.RecycledItems, restored);
        });
        var restoredPaths = new List<string>();
        var remaining = new List<RecycledItem>();
        var restoredCount = 0;
        var restoredBySource = new Dictionary<string, FileOperationTransfer>(WindowsPathIdentity.Instance);
        foreach (var transfer in restored)
        {
            restoredBySource.TryAdd(transfer.SourcePath, transfer);
        }

        foreach (var item in entry.RecycledItems)
        {
            if (!restoredBySource.TryGetValue(item.RecycledParsingName, out var transfer))
            {
                remaining.Add(item);
            }
            else
            {
                restoredCount++;
                // 復元先に別項目が既にあり、ユーザーが置換を選んだ場合は、その別項目の
                // 内容をスナップショットしていない。Redo で復元済み項目を消すと置換前を戻せないため、
                // 自動リネームされた別パスだけを安全に Redo へ残す。
                if (IsSafeToRedoRestore(item, transfer, existingBeforeRestore))
                {
                    restoredPaths.Add(transfer.DestinationPath);
                }
            }
        }

        result = RequireTrackedCompletion(result, remaining.Count, entry.ItemCount);
        return new HistoryExecutionResult(
            remaining.Count > 0 ? FileHistoryEntry.Deleted(remaining) : null,
            restoredPaths.Count > 0 ? FileHistoryEntry.Created(restoredPaths) : null,
            result,
            restoredCount);
    }

    internal static bool IsSafeToRedoRestore(
        RecycledItem item,
        FileOperationTransfer transfer,
        IReadOnlySet<string> existingBeforeRestore)
        => !existingBeforeRestore.Contains(item.OriginalPath)
           || !WindowsPathIdentity.Instance.Equals(transfer.DestinationPath, item.OriginalPath);

    private async Task<HistoryExecutionResult> DeleteHistoryEntryAsync(FileHistoryEntry entry)
    {
        var targets = entry.CreatedPaths.ToList();
        var recycled = new List<RecycledItem>();
        var result = await Task.Run(() => FileOperationService.DeleteToRecycleBin(targets, permanent: false, recycled));
        if (!result.IsSuccess)
        {
            result = await RetryAfterClosingLockingProcessesAsync(this, targets, permanent: false, recycled, result);
            result = await ContinueDeleteWithShellUiAsync(targets, permanent: false, recycled, result);
        }

        var remaining = await Task.Run(() => ResolveUndoneCreationRemaining(
            entry.CreatedPaths,
            recycled,
            IsConfirmedAbsent));
        result = RequireTrackedCompletion(result, remaining.Length, entry.ItemCount);
        return new HistoryExecutionResult(
            remaining.Length > 0 ? FileHistoryEntry.Created(remaining) : null,
            // やり直し（Ctrl+Y）でごみ箱から戻せるのは、実際にごみ箱へ入った項目だけ。
            recycled.Count > 0 ? FileHistoryEntry.Deleted(recycled) : null,
            result,
            entry.CreatedPaths.Count - remaining.Length);
    }

    /// <summary>
    /// 作成の取り消し（コピー・新規作成の Ctrl+Z）で、まだ取り消せていない作成パスを求める。
    ///
    /// ごみ箱へ入った項目は進捗シンクが元パスを報告するので完了とする。ごみ箱が使えないボリューム
    /// （ごみ箱を使わない設定のドライブ等）では Windows が完全削除するため、シンクにごみ箱側の項目が
    /// 届かず、従来はこれを未完了と見なして「元に戻せませんでした（エラー 0）」と誤って表示し、
    /// 消えた項目を取り消し履歴に残していた。取り消しの目的は「作成した項目を無くすこと」なので、
    /// 削除後にそのパスが確実に無いと確認できれば完了として扱う。再試行・シェル標準 UI での続行を経ても
    /// 判定がずれないよう、通知の記録ではなく削除後の実在で判断する。
    /// 「確認できない」（ネットワーク切断・メディア未挿入・アクセス拒否など）は完了にしない。
    /// 実体が残っているのに履歴から消し、成功と表示してしまうのを防ぐため。
    /// </summary>
    internal static string[] ResolveUndoneCreationRemaining(
        IReadOnlyList<string> createdPaths,
        IReadOnlyList<RecycledItem> recycled,
        Func<string, bool> isConfirmedAbsent)
    {
        var recycledPaths = new HashSet<string>(
            recycled.Select(item => item.OriginalPath), WindowsPathIdentity.Instance);
        return createdPaths
            .Where(path => !recycledPaths.Contains(path) && !isConfirmedAbsent(path))
            .ToArray();
    }

    /// <summary>
    /// パスが「確実に存在しない」と言えるときだけ true。File.Exists / Directory.Exists は到達できない
    /// パスでも false を返すため使わない。属性取得が「ファイル / パスが見つからない」で失敗し、かつ
    /// ボリュームのルート自体には到達できる場合だけを不在とみなす（ドライブごと外れている、ネットワーク
    /// 共有に届かない、準備ができていない、アクセス拒否などは「確認できない」として false）。
    /// </summary>
    internal static bool IsConfirmedAbsent(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return false; // 実在する（ファイルでもフォルダーでも）
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // 親フォルダーが無い場合も DirectoryNotFoundException になる。ドライブ文字ごと外れた場合も
            // 同じ例外になり得るので、ルートへ到達できることを確かめてから不在と判断する。
            var root = Path.GetPathRoot(path);
            return !string.IsNullOrEmpty(root) && Directory.Exists(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false; // 確認できない
        }
    }

    private async Task<HistoryExecutionResult> MoveHistoryEntryAsync(FileHistoryEntry entry, bool undo)
    {
        var requested = entry.Transfers
            .Select(transfer => undo
                ? new FileOperationTransfer(transfer.DestinationPath, transfer.SourcePath)
                : transfer)
            .ToArray();
        var completed = new List<FileOperationTransfer>();
        var result = await Task.Run(() => FileOperationService.MoveToPaths(requested, completed));
        var remaining = new List<FileOperationTransfer>();
        var counterpart = new List<FileOperationTransfer>();
        var completedBySource = new Dictionary<string, FileOperationTransfer>(WindowsPathIdentity.Instance);
        foreach (var transfer in completed)
        {
            completedBySource.TryAdd(transfer.SourcePath, transfer);
        }

        foreach (var transfer in entry.Transfers)
        {
            var requestedSource = undo ? transfer.DestinationPath : transfer.SourcePath;
            if (!completedBySource.TryGetValue(requestedSource, out var actual))
            {
                remaining.Add(transfer);
                continue;
            }

            // 競合ダイアログでユーザーが選んだ実際の出力名を次の反対操作の入力にする。
            counterpart.Add(undo
                ? new FileOperationTransfer(actual.DestinationPath, transfer.DestinationPath)
                : new FileOperationTransfer(transfer.SourcePath, actual.DestinationPath));
        }

        result = RequireTrackedCompletion(result, remaining.Count, entry.ItemCount);
        return new HistoryExecutionResult(
            remaining.Count > 0 ? FileHistoryEntry.Moved(remaining) : null,
            counterpart.Count > 0 ? FileHistoryEntry.Moved(counterpart) : null,
            result,
            counterpart.Count);
    }

    private static FileOperationResult RequireTrackedCompletion(
        FileOperationResult result,
        int remainingCount,
        int requestedCount)
    {
        // 成功結果なのに項目別完了通知が揃わない場合は、推測で履歴状態を進めない。
        // 0 は「追跡すべき項目がない」ため成功のままにする。
        return result.IsSuccess && requestedCount > 0 && remainingCount > 0
            ? new FileOperationResult(FileOperationOutcome.Failed, 0)
            : result;
    }

    [RelayCommand(CanExecute = nameof(HasSingleSelection))]
    private void Rename()
    {
        if (_selection.Count == 1)
        {
            RenameRequested?.Invoke(this, _selection[0]);
        }
    }

    /// <summary>名前の変更を確定する（View のダイアログから呼ばれる）。バリデーション付き。</summary>
    /// <returns>
    /// 実際に改名できたときは新しいパス、そうでなければ null。
    /// 呼び出し側はこれを見てお気に入りのパスを追従させる（お気に入りは名前を持たず実体名を出すため）。
    /// </returns>
    public async Task<string?> CommitRenameAsync(FileSystemEntry entry, string newName)
    {
        if (_isDetached) return null;
        // OK でダイアログを閉じた時点で新規作成の保留状態は終了する。
        // 入力不備で改名できなかった場合も、後の通常リネームのキャンセルで削除されないようにする。
        _pendingNewFolderPaths.Remove(entry.FullPath);

        newName = newName.Trim();
        if (newName.Length == 0 || newName == entry.Name)
        {
            return null;
        }

        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            SetStatus("Text.Rename.InvalidChars");
            return null;
        }

        var dir = Path.GetDirectoryName(entry.FullPath);
        if (dir is null)
        {
            return null;
        }

        var newPath = Path.Combine(dir, newName);
        var isCaseOnlyRename = string.Equals(entry.FullPath, newPath, StringComparison.OrdinalIgnoreCase);
        if (!isCaseOnlyRename)
        {
            var originalPath = entry.FullPath;
            var navigation = _navigationGeneration;
            bool exists;
            try
            {
                exists = await Task.Run(() => File.Exists(newPath) || Directory.Exists(newPath), _lifetimeCts.Token);
            }
            catch (OperationCanceledException) { return null; }
            if (_isDetached || navigation != _navigationGeneration
                || !string.Equals(originalPath, entry.FullPath, StringComparison.Ordinal)) return null;
            if (exists)
            {
                SetStatus("Text.Rename.AlreadyExists", newName);
                return null;
            }
        }

        if (isCaseOnlyRename)
        {
            // Windows の大文字・小文字だけの変更は同一パス扱いになるため、一時名を経由する。
            var temporary = Path.Combine(dir, $".kiriha-rename-{Guid.NewGuid():N}");
            // コピー・削除と同じ理由で背景スレッドへ出す。IFileOperation は同期ブロッキングで、
            // FileOperationService.Execute は専用 STA スレッドを Join するため、UI スレッドから
            // 直接呼ぶと確認ダイアログや低速パスの間ウィンドウ全体が固まる。
            var first = await Task.Run(() => FileOperationService.Rename(entry.FullPath, temporary));
            if (!first.IsSuccess)
            {
                if (!first.IsCancelled) SetStatusError("Text.Op.RenameFailed", first.NativeErrorCode);
                return null;
            }

            // 一時名への改名は既に成功しているため、ここで失敗したら一時名のまま残ってしまう。必ず元へ戻す。
            var completedRename = new List<FileOperationTransfer>();
            var second = await Task.Run(() => FileOperationService.Rename(temporary, newPath, completedRename));
            if (!second.IsSuccess)
            {
                var rollback = await Task.Run(() => FileOperationService.Rename(temporary, entry.FullPath));
                if (rollback.IsSuccess)
                {
                    SetStatus("Text.Rename.RevertedToOriginal");
                }
                else
                {
                    SetStatus("Text.Rename.StuckAsTemporary", Path.GetFileName(temporary));
                }
                await NavigateToAsync(CurrentPath, record: false);
                return null;
            }

            // 一時名への中間操作は利用者の 1 回の改名に含めず、元名から最終的な実パスへの
            // 1 履歴としてまとめる。
            if (completedRename.FirstOrDefault() is { } completed)
            {
                FileUndoService.RecordMoved([new FileOperationTransfer(entry.FullPath, completed.DestinationPath)]);
            }
        }
        else
        {
            var completedRename = new List<FileOperationTransfer>();
            var result = await Task.Run(() => FileOperationService.Rename(entry.FullPath, newPath, completedRename));
            if (!result.IsSuccess)
            {
                if (!result.IsCancelled) SetStatusError("Text.Op.RenameFailed", result.NativeErrorCode);
                return null;
            }

            FileUndoService.RecordMoved(completedRename);
        }
        await NavigateToAsync(CurrentPath, record: false);

        // 変更後の項目を選択し直し、その行へフォーカスも戻す。
        // 選択の代入だけでは足りない: 改名はダイアログ経由なので、閉じた時点のフォーカスは
        // 呼び出し元（コマンドバーのボタン等）へ戻ってしまい、続けて押した Enter がその操作を
        // もう一度実行してしまう。削除（DeleteCoreAsync）と同じく RevealEntry で一覧へ返す。
        RevealEntry(newPath, center: false);

        return newPath;
    }

    [RelayCommand]
    private void ShowProperties()
    {
        // 複数選択は全件を渡してまとめて表示する。「PC」で未選択のときは対象が無く何もしない。
        IReadOnlyList<string> targets = _selection.Count > 0
            ? [.. _selection.Select(entry => entry.FullPath)]
            : [CurrentPath];
        ShellContextMenuService.ShowProperties(0, targets);
    }

    [RelayCommand]
    private void SetSortKey(string key)
    {
        SetSort(key, SortAscendingFlag);
    }

    [RelayCommand]
    private void SetSortAscending(string ascending)
    {
        SetSort(SortKey, ascending == "True");
    }

    /// <summary>ドロップ / DnD 移動のファイル操作（背景スレッド実行 + 完了後更新）。</summary>
    public async Task DropFilesAsync(IReadOnlyList<string> files, string destDir, bool move)
    {
        if (files.Count == 0 || destDir.Length == 0)
        {
            return;
        }

        var (effective, renameOnCollision) = PrepareDropOperation(files, destDir, move);
        if (effective.Count == 0)
        {
            return;
        }

        var currentPathAtStart = CurrentPath;
        var movedCurrentPath = ResolveMovedCurrentPath(effective, currentPathAtStart, destDir, move);
        var completed = new List<FileOperationTransfer>();
        var result = await Task.Run(() => FileOperationService.CopyOrMove(
            effective, destDir, move, renameOnCollision, completed));
        FileUndoService.RecordCompletedTransfers(completed, move);
        if (result.IsSuccess)
        {
            if (movedCurrentPath is not null
                && WindowsPathIdentity.Instance.Equals(CurrentPath, currentPathAtStart))
            {
                var navigationTarget = await Task.Run(() => ResolveMovedFolderNavigationTarget(
                    movedCurrentPath, destDir, currentPathAtStart, Directory.Exists));
                await NavigateToAsync(
                    navigationTarget,
                    record: false,
                    allowPinnedPathUpdate: true);
            }
            else
            {
                ReloadAfterOperation();
            }

            SetStatus(move ? "Text.Op.Moved" : "Text.Op.Copied", effective.Count);
        }
        else
        {
            if (completed.Count > 0)
            {
                ReloadAfterOperation();
            }

            if (!result.IsCancelled)
            {
                SetStatusError("Text.Op.Failed", result.NativeErrorCode);
            }
        }
    }

    /// <summary>ドロップ元を実行対象へ正規化する。同一フォルダー内の移動だけを除外し、
    /// コピーは Explorer と同じく自動リネームで複製する。</summary>
    internal static (List<string> Effective, bool RenameOnCollision) PrepareDropOperation(
        IReadOnlyList<string> files,
        string destDir,
        bool move)
    {
        var sameDirectory = files
            .Where(file => WindowsPathIdentity.Instance.Equals(Path.GetDirectoryName(file), destDir))
            .ToHashSet(WindowsPathIdentity.Instance);
        var effective = move
            ? files.Where(file => !sameDirectory.Contains(file)).ToList()
            : files.ToList();
        return (effective, !move && sameDirectory.Count > 0);
    }

    internal static string? ResolveMovedCurrentPath(
        IReadOnlyList<string> sources,
        string currentPath,
        string destDir,
        bool move)
    {
        if (!move || currentPath == FileSystemService.ComputerPath)
        {
            return null;
        }

        foreach (var source in sources)
        {
            if (!WindowsPathIdentity.IsSelfOrDescendant(source, currentPath))
            {
                continue;
            }

            var sourceName = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar));
            if (sourceName.Length == 0)
            {
                return null;
            }

            var movedRoot = Path.Combine(destDir, sourceName);
            var relative = Path.GetRelativePath(source, currentPath);
            return relative == "." ? movedRoot : Path.Combine(movedRoot, relative);
        }

        return null;
    }

    internal static string ResolveMovedFolderNavigationTarget(
        string expectedPath,
        string destDir,
        string previousPath,
        Func<string, bool> directoryExists)
    {
        if (directoryExists(expectedPath))
        {
            return expectedPath;
        }

        if (directoryExists(destDir))
        {
            return destDir;
        }

        var parent = Path.GetDirectoryName(previousPath.TrimEnd(Path.DirectorySeparatorChar));
        return parent is { Length: > 0 } && directoryExists(parent)
            ? parent
            : FileSystemService.ComputerPath;
    }

    /// <summary>Link ドロップと右ドラッグメニューのショートカット作成。既存 .lnk は内容を保って複製する。</summary>
    public async Task DropShortcutsAsync(IReadOnlyList<string> files, string destDir)
        => await DropShortcutsCoreAsync(files.Count, destDir,
            created => ShellLinkService.Create(files, destDir, created));

    internal async Task DropShellShortcutsAsync(IReadOnlyList<byte[]> idLists, string destDir)
        => await DropShortcutsCoreAsync(idLists.Count, destDir,
            created => ShellLinkService.CreateShellItems(idLists, destDir, created));

    private async Task DropShortcutsCoreAsync(
        int count, string destDir, Func<List<string>, FileOperationResult> create)
    {
        if (count == 0 || destDir.Length == 0)
        {
            return;
        }

        var created = new List<string>();
        var result = await Task.Run(() => create(created));
        FileUndoService.RecordCreated(created);
        if (result.IsSuccess)
        {
            ReloadAfterOperation();
            SetStatus("Text.Op.ShortcutsCreated", created.Count);
        }
        else
        {
            if (created.Count > 0)
            {
                ReloadAfterOperation();
            }

            if (!result.IsCancelled)
            {
                SetStatusError("Text.Op.Failed", result.NativeErrorCode);
            }
        }
    }

    /// <summary>新規フォルダーを作成し、選択して即リネーム入力へ（エクスプローラーと同じ）。</summary>
    public void CreateNewFolder()
    {
        if (!CanCreateNew)
        {
            return;
        }

        _ = CreateNewFolderAsync();
    }

    private async Task CreateNewFolderAsync()
    {
        if (CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        var entered = false;
        try
        {
            await _newItemGate.WaitAsync(_lifetimeCts.Token);
            entered = true;
            var currentPath = CurrentPath;
            var baseName = LocalizationService.Text("Text.New.FolderName");
            var path = await Task.Run(
                () => CreateUniqueDirectory(currentPath, baseName),
                _lifetimeCts.Token);
            FileUndoService.RecordCreated([path]);
            if (_isDetached || !WindowsPathIdentity.Instance.Equals(CurrentPath, currentPath))
            {
                return;
            }

            _pendingNewFolderPaths.Add(path);
            await NavigateToAsync(currentPath, record: false);

            var created = Entries.FirstOrDefault(e => string.Equals(e.FullPath, path, StringComparison.OrdinalIgnoreCase));
            if (created is not null)
            {
                SelectedEntry = created;
                RenameRequested?.Invoke(this, created);
            }
        }
        catch (OperationCanceledException)
        {
            // タブ破棄時は正常終了。
        }
        catch (Exception ex)
        {
            SetStatus("Text.New.CreateFailed", ex.Message);
        }
        finally
        {
            if (entered)
            {
                _newItemGate.Release();
            }
        }
    }

    /// <summary>
    /// 空き名の確認後に別タブや外部プロセスが同名フォルダーを作っても、その項目を自分の
    /// 作成履歴へ入れない。排他作成に失敗したときだけ名前を取り直す。
    /// </summary>
    internal static string CreateUniqueDirectory(string directory, string baseName)
    {
        const int maxAttempts = 16;
        for (var attempt = 1; ; attempt++)
        {
            var path = GetUniquePath(directory, baseName);
            try
            {
                if (FileSystemService.TryCreateDirectory(path))
                {
                    return path;
                }
            }
            catch (Win32Exception ex) when (FileSystemService.IsAlreadyExistsError(ex))
            {
                // 空き名を調べた直後に同名ファイルが現れた場合も、新しい候補へ進む。
            }

            if (attempt >= maxAttempts)
            {
                throw new IOException("同名フォルダーとの競合が続いたため作成できませんでした");
            }
        }
    }

    /// <summary>新規フォルダーの名前入力をキャンセルした場合だけ、作成済みの空フォルダーを取り消す。</summary>
    public async Task CancelPendingNewFolderAsync(FileSystemEntry entry)
    {
        if (!_pendingNewFolderPaths.Remove(entry.FullPath))
        {
            return;
        }

        try
        {
            // ダイアログ表示中に内容が追加されていた場合は IOException になり、誤削除しない。
            var deleted = await Task.Run(() =>
            {
                if (!Directory.Exists(entry.FullPath))
                {
                    return false;
                }

                Directory.Delete(entry.FullPath);
                return true;
            }, _lifetimeCts.Token);
            if (!deleted)
            {
                return;
            }

            FileUndoService.ForgetCreatedPath(entry.FullPath);
            await NavigateToAsync(CurrentPath, record: false);
        }
        catch (OperationCanceledException)
        {
            // タブ破棄時は正常終了。
        }
        catch (Exception ex)
        {
            SetStatus("Text.New.UndoFailed", ex.Message);
        }
    }

    /// <summary>「PC」と設定タブにはカレントディレクトリが無いのでターミナルを開けない。</summary>
    public bool CanOpenTerminal => !IsSettingsTab && !IsComputerRoot && CurrentPath.Length > 0;

    /// <summary>
    /// ターミナルを開くコマンドの表示名。設定「ターミナルを管理者として開く」が ON なら
    /// 昇格することが分かる文言に差し替える（UAC が出る操作なので、押す前に見えている必要がある）。
    /// </summary>
    public string OpenTerminalText => LocalizationService.Text(
        TerminalLauncher.RunAsAdmin ? "Text.Common.OpenInTerminalAsAdmin" : "Text.Common.OpenInTerminal");

    /// <summary>設定「ターミナルを管理者として開く」が切り替わったときに表示名を取り直す。</summary>
    public void NotifyTerminalOptionChanged() => OnPropertyChanged(nameof(OpenTerminalText));

    /// <summary>ターミナル（Windows Terminal、無ければ cmd）を現在のフォルダーで開く。</summary>
    [RelayCommand(CanExecute = nameof(CanOpenTerminal))]
    private void OpenTerminal() => OpenTerminalAt(CurrentPath);

    /// <summary>指定フォルダーをターミナルで開く。
    /// コンテキストメニューの「ターミナルで開く」も、選択したフォルダーを渡してここを通る。</summary>
    public void OpenTerminalAt(string path)
    {
        if (TerminalLauncher.TryOpen(path) is { } error)
        {
            SetStatus("Text.Launch.TerminalFailed", error);
        }
    }

    /// <summary>現在のフォルダーをエクスプローラーで開く。</summary>
    [RelayCommand]
    private void OpenInExplorer()
        => OpenFolderInExplorer(CurrentPath == FileSystemService.ComputerPath ? null : CurrentPath);

    /// <summary>指定フォルダー（null なら PC）をエクスプローラーで開く。
    /// コンテキストメニューの「エクスプローラーで開く」もここを通る。</summary>
    public void OpenFolderInExplorer(string? path)
    {
        try
        {
            TrustedProcessLauncher.Start(
                "explorer.exe",
                path is null ? [] : [path],
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }
        catch (Exception ex)
        {
            SetStatus("Text.Launch.ExplorerFailed", ex.Message);
        }
    }

    private static string GetUniquePath(string directory, string baseName)
    {
        var candidate = Path.Combine(directory, baseName);
        var i = 2;
        while (File.Exists(candidate) || Directory.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{baseName} ({i})");
            i++;
        }

        return candidate;
    }

    private void SetHistoryNavigationOwner(object? owner)
    {
        if (ReferenceEquals(_historyNavigationOwner, owner)) return;
        _historyNavigationOwner = owner;
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    private bool CanGoBack => !_isDetached && _historyNavigationOwner is null && _back.Count > 0;

    private bool CanGoForward => !_isDetached && _historyNavigationOwner is null && _forward.Count > 0;

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void GoBack() => _ = NavigateHistoryAsync(1, back: true);

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private void GoForward() => _ = NavigateHistoryAsync(1, back: false);

    private async Task NavigateHistoryAsync(int steps, bool back)
    {
        var history = back ? _back : _forward;
        if (_isDetached || _historyNavigationOwner is not null || steps <= 0 || history.Count == 0)
        {
            return;
        }

        var destinations = history.Take(Math.Min(steps, history.Count)).ToArray();
        var opposite = back ? _forward : _back;
        var origin = CurrentPath;
        var remaining = history.Skip(destinations.Length).ToArray();
        var oppositeHistory = destinations.Take(destinations.Length - 1).Reverse()
            .Append(origin).Concat(opposite).ToArray();
        var request = new TabNavigationRequest(destinations[^1],
            back ? remaining : oppositeHistory,
            back ? oppositeHistory : remaining);

        // 固定タブの場所は保ち、移動後の履歴を持つ通常タブへ委譲する。
        // 移動先が開けなくても、この固定タブの履歴は消費しない。
        if (IsPinned)
        {
            PinnedNavigationRequested?.Invoke(request);
            return;
        }

        var owner = new object();
        SetHistoryNavigationOwner(owner);
        try
        {
            // 履歴メニューは目的地へ一度だけ移動する。列挙中は履歴を消費せず、
            // 成功が確定した時点で途中の階層も含めて反対側の履歴へ移す。
            await NavigateToCoreAsync(request.Path, record: false, allowPinnedPathUpdate: false,
                forceRefresh: false, onNavigationCommitted: () =>
                    RestoreNavigationHistory(request.BackHistory, request.ForwardHistory),
                historyNavigationOwner: owner);
        }
        finally
        {
            // 置き換えられた要求の終了処理で、新しい履歴移動のガードを外さない。
            if (ReferenceEquals(_historyNavigationOwner, owner))
            {
                SetHistoryNavigationOwner(null);
            }
        }
    }

    /// <summary>
    /// 一つ上の階層へ移動する。移動後は「いま出てきたフォルダー」を選択し、一覧の中央へスクロールする
    /// （エクスプローラーと同じで、どこから上がってきたのかを見失わないため）。
    /// </summary>
    [RelayCommand]
    private async Task GoUpAsync()
    {
        // ファイル指定で起動した直後は、初回列挙がファイルを親フォルダーへ解決するまで
        // CurrentPath にファイル自身が入っている。この間に押された「上へ」は解決完了後の
        // 表示フォルダーを基準にしないと、同じフォルダーを再度開くだけになってしまう。
        await _initialNavigationTask;

        if (_isDetached || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        var from = CurrentPath;
        var parent = Directory.GetParent(CurrentPath);
        await NavigateToAsync(parent?.FullName ?? FileSystemService.ComputerPath);
        RevealEntry(from, center: true);
    }

    /// <summary>指定パスの行を選択し、View へスクロール（表示）を依頼する。
    /// 固定タブが移動を別タブへ委譲した場合など、一覧に無いパスは何もしない。</summary>
    private void RevealEntry(string path, bool center)
    {
        if (_isDetached || _entryByPath.GetValueOrDefault(path) is not { } entry || !_entries.Contains(entry))
        {
            return;
        }

        SelectedEntry = entry;
        RevealEntryRequested?.Invoke(this, new RevealRequest(entry, center));
    }

    // ===== 先頭一致ジャンプ（一覧で文字を打つと該当ファイルへ移動する。エクスプローラーと同じ） =====

    /// <summary>打ち込み途中の文字列。最後の入力から一定時間が空くと捨てる。</summary>
    private string _typeAheadPrefix = "";
    private DateTime _typeAheadAtUtc;

    /// <summary>この間隔が空いたら打ち直しとみなす（エクスプローラーの体感に合わせた 1 秒）。</summary>
    private static readonly TimeSpan TypeAheadResetDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 一覧へ文字が入力されたときの移動先を決めて選択する。移動したら true。
    /// 「S → O」と続けて打てば SoftwareDistribution のように、打った文字列の先頭一致で移動する。
    /// </summary>
    public bool TypeAheadSelect(string text)
    {
        if (IsSettingsTab || text.Length == 0 || char.IsControl(text[0]))
        {
            return false;
        }

        var now = DateTime.UtcNow;
        var expired = now - _typeAheadAtUtc > TypeAheadResetDelay;
        // 先頭の空白は打ち始めとして意味を持たない（一覧では選択トグルのキーでもある）。
        if (text[0] == ' ' && (expired || _typeAheadPrefix.Length == 0))
        {
            return false;
        }

        _typeAheadPrefix = expired ? text : _typeAheadPrefix + text;
        _typeAheadAtUtc = now;

        var index = FindTypeAheadIndex(_entries, _typeAheadPrefix, _entries.IndexOf(SelectedEntry!));
        if (index < 0)
        {
            return false;
        }

        var entry = _entries[index];
        SelectedEntry = entry;
        // 中央寄せはしない。エクスプローラーと同じく、見えていれば動かさず最小限だけスクロールする。
        RevealEntryRequested?.Invoke(this, new RevealRequest(entry, Center: false));
        return true;
    }

    /// <summary>
    /// 先頭一致ジャンプの移動先を求める（該当なしは -1）。エクスプローラーと同じ 2 つの規則に従う。
    /// 1 文字だけのとき、および同じ文字を続けて打ったときは「次の候補へ送る」ので現在位置の次から探す。
    /// 2 文字以上の打ち込みは現在位置を含めて探す（打ち足して絞り込む操作なので、今の行が該当なら留まる）。
    /// どちらも末尾まで行ったら先頭へ回り込む。
    /// </summary>
    internal static int FindTypeAheadIndex(IReadOnlyList<FileSystemEntry> entries, string prefix, int currentIndex)
    {
        if (entries.Count == 0 || prefix.Length == 0)
        {
            return -1;
        }

        // サロゲートペアや結合文字も、入力された一文字として候補を巡回する。
        var boundaries = StringInfo.ParseCombiningCharacters(prefix);
        var first = prefix[..(boundaries.Length > 1 ? boundaries[1] : prefix.Length)];
        var repeating = boundaries.Length > 1;
        for (var i = 1; repeating && i < boundaries.Length; i++)
        {
            var end = i + 1 < boundaries.Length ? boundaries[i + 1] : prefix.Length;
            repeating = prefix.AsSpan(boundaries[i], end - boundaries[i]).SequenceEqual(first.AsSpan());
        }
        var needle = repeating ? first : prefix;
        var advance = repeating || boundaries.Length == 1;
        var start = Math.Max(0, (advance ? currentIndex + 1 : currentIndex) % entries.Count);

        for (var i = 0; i < entries.Count; i++)
        {
            var index = (start + i) % entries.Count;
            if (entries[index].DisplayName.StartsWith(needle, StringComparison.CurrentCultureIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    [RelayCommand]
    private Task RefreshAsync() => NavigateToAsync(CurrentPath, record: false, forceRefresh: true);

    private void ReloadAfterOperation() => NavigateTo(CurrentPath, record: false);

    /// <summary>パンくずのセグメントクリックで移動する。</summary>
    [RelayCommand]
    private void NavigateToPath(string path)
    {
        NavigateTo(path);
    }

    [RelayCommand]
    private void SetViewMode(string mode)
    {
        if (!CanChangeViewMode || !Enum.TryParse<ViewMode>(mode, out var value))
        {
            return;
        }

        // ギャラリーへ入るときだけは、抜ける先を覚えるため専用の入口を通す。
        if (value == ViewMode.Gallery)
        {
            EnterGallery();
            return;
        }

        ViewMode = value;
    }

    [RelayCommand]
    private void ToggleShowHidden() => _options.ShowHidden = !_options.ShowHidden;

    [RelayCommand]
    private void ToggleShowExtensions() => _options.ShowExtensions = !_options.ShowExtensions;

    [RelayCommand]
    private void ToggleShowCheckBoxes() => _options.ShowCheckBoxes = !_options.ShowCheckBoxes;

    [RelayCommand]
    private void TogglePin() => IsPinned = !IsPinned;

    partial void OnIsPinnedChanged(bool value)
    {
        if (!value)
        {
            return;
        }

        // 固定時点より前の履歴から別階層へ抜けられないよう、履歴も階層と一緒に固定する。
        if (_historyNavigationOwner is not null)
        {
            Interlocked.Increment(ref _navigationGeneration);
            SetHistoryNavigationOwner(null);
            SetListLoadState(loading: false, failed: false);
        }
        _back.Clear();
        _forward.Clear();
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void CloseSelf() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
