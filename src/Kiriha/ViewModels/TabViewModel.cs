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

    /// <summary>表示する場所を変え得る操作の世代。いまのフォルダーの背景の読み直しでは進めない。</summary>
    private long _destinationGeneration;

    /// <summary>非同期の確認を待った要求が、後から始まった移動を上書きしないための読み取り口。</summary>
    internal long DestinationGeneration => _destinationGeneration;

    /// <summary>読み込み中の移動先。読み込んでいないときの値は意味を持たない（<see cref="_isLoadingEntries"/> と組で見る）。</summary>
    private string? _loadingPath;
    private long _addressRequestGeneration;

    /// <summary>アドレスバーの確定で実在を確かめている要求の番号。無ければ 0。
    /// 確定すると編集は終わるが、入力はまだ使うので、背景の読み直しで書き戻さない。</summary>
    private long _resolvingAddressRequest;

    /// <summary>アドレスバーの確定でファイルの実在を確かめる処理。テストでは応答の遅い場所の代わりに差し替える。</summary>
    internal Func<string, bool> AddressFileExists { get; set; } = File.Exists;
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

    /// <summary>状態欄の引数に入れる翻訳キー。表示のたびにいまの言語で解決する。</summary>
    private sealed record StatusResource(string Key);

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
                StatusText = LocalizationService.Text(key, _statusArguments.Select(argument => argument switch
                {
                    StatusOperationError error => DeleteWorkflow.FormatOpError(error.Code),
                    StatusResource resource => LocalizationService.Text(resource.Key),
                    _ => argument,
                }).ToArray());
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
    [NotifyPropertyChangedFor(nameof(IsBreadcrumbVisible), nameof(IsPathTextVisible))]
    private bool _isEditingPath;

    /// <summary>アドレスバーにパンくずを出すか。検索結果の表示中は検索語を見せるため出さない。
    /// 固定タブの保存先が使えない場合など、まだ一度もフォルダーを開けていないタブも空欄になるので出さない。</summary>
    public bool IsBreadcrumbVisible => !IsEditingPath && SearchText.Length == 0 && Breadcrumbs.Count > 0;

    /// <summary>編集中でないアドレスバーに、パンくずの代わりに <see cref="PathText"/> を文字で出すか。</summary>
    public bool IsPathTextVisible => !IsEditingPath && !IsBreadcrumbVisible;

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
    private readonly HashSet<string> _pendingNewItemPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _newItemGate = new(1, 1);
    /// <summary>アプリ全体の Ctrl+Z / Ctrl+Y を直列化し、キー連打で履歴を飛ばさない。</summary>
    internal static readonly SemaphoreSlim FileHistoryGate = new(1, 1);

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
    [NotifyPropertyChangedFor(nameof(IsBreadcrumbVisible), nameof(IsPathTextVisible))]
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
        // ギャラリーの主画像と動画はペインの設定に依らないので触らない。抜けるときにこの印で決まる。
        if (IsGalleryView)
        {
            return;
        }

        if (!enabled)
        {
            ClearPreview();
        }
        else if (SelectedEntry is null)
        {
            // 選択中の項目が無い複数選択は、件数だけの表示を保つ。
            UpdatePreview();
        }
        else
        {
            UpdatePreviewOrSummary();
        }
    }

    /// <summary>ギャラリーの読み直しが自動で選んだ項目。別の項目を選ぶと消え、利用者の選択と区別する。</summary>
    private FileSystemEntry? _autoSelectedEntry;

    /// <summary>利用者が選択を外したままか。行が消えて選択が無くなった場合は立てない。</summary>
    private bool _userClearedSelection;

    /// <summary>利用者が一覧の項目を押したことを View から知らせる。自動で選ばれた項目を押すと選択の変更は
    /// 通知されないが、以後は利用者の選択として扱う。</summary>
    internal void NoteUserPicked(FileSystemEntry entry)
    {
        if (IsAutoSelected(entry))
        {
            _autoSelectedEntry = null;
        }
    }

    /// <summary>利用者が選択をすべて外したことを View から知らせる。行の消滅による解除とは区別できないため。</summary>
    internal void NoteUserClearedSelection() => _userClearedSelection = true;

    partial void OnSelectedEntryChanged(FileSystemEntry? value)
    {
        _autoSelectedEntry = null;
        if (value is not null)
        {
            _userClearedSelection = false;
        }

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
        var shell = ShellThumbnailService.WaitForThumbnail(path, GalleryDecodeWidth, token);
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

        var source = Video.VideoFrame?.Size ?? PreviewBitmap?.PixelSize;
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
        if (Video.IsVideoPreview)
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
        if (_prefetched.Remove(path, out var stale))
        {
            stale.Image.Bitmap.Dispose();
        }

        var current = GetImageEntry(path) ?? entry;
        var selected = ReferenceEquals(SelectedEntry, current);
        if (selected)
        {
            ResetGalleryZoom();
        }

        // 行は残るため可視登録を保ち、次の要求で回転後の画像を読み直す。
        ForgetRetainedThumbnail(current);
        current.InvalidateThumbnail();
        current.DisposeThumbnail();
        if (selected)
        {
            UpdatePreview();
            UpdateGalleryMetadata();
        }

        _ = EnsureThumbnailAsync(current);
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
        _showingSelectionSummary = false;
        ClearPrefetched();
        Video.Stop();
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
    private readonly Dictionary<string, PrefetchedGalleryImage> _prefetched = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>先読みした 1 枚と、読んだ時点のファイルの状態・掛けたガンマ。</summary>
    private sealed record PrefetchedGalleryImage(GalleryImage Image, DateTime ModifiedUtc, long Length, double Gamma);

    /// <summary>表示中の静止画に掛けたガンマ。他のタブで変えられたかの判断に使う。</summary>
    private double _appliedGamma = GammaAdjustService.Neutral;

    private static bool IsCurrentGamma(double gamma) => Math.Abs(gamma - GammaAdjustService.Gamma) < 0.0005;

    /// <summary>ギャラリーへ出す 1 枚と、それが表示サイズちょうどで作られたかどうか。</summary>
    /// <param name="Bitmap">表示するビットマップ。</param>
    /// <param name="DisplaySized">画面に出る画素数で作ってあり、Width / Height 指定で 1:1 に描けるか。</param>
    private readonly record struct GalleryImage(Bitmap Bitmap, bool DisplaySized);

    private CancellationTokenSource? _prefetchCts;

    /// <summary>先読み済みなら取り出す。取り出したものはキャッシュから外れ、破棄責任は呼び出し側へ移る。</summary>
    private PrefetchedGalleryImage? TakePrefetched(string path)
    {
        if (!IsGalleryView)
        {
            // プレビューペインはデコード幅が違うので、ギャラリー用の 1 枚は使わない。
            return null;
        }

        if (!_prefetched.Remove(path, out var prefetched))
        {
            return null;
        }

        if (!IsCurrentGamma(prefetched.Gamma))
        {
            prefetched.Image.Bitmap.Dispose();
            return null;
        }

        return prefetched;
    }

    /// <summary>ギャラリーの 1 枚を用意する。先読みのあとでファイルが書き換えられていたら捨てて読み直す。</summary>
    private GalleryImage? UsePrefetched(PrefetchedGalleryImage? prefetched, string path, CancellationToken token)
    {
        if (prefetched is not null)
        {
            var reused = false;
            try
            {
                var file = new FileInfo(path);
                reused = file.LastWriteTimeUtc == prefetched.ModifiedUtc && file.Length == prefetched.Length;
                if (reused)
                {
                    return prefetched.Image;
                }
            }
            finally
            {
                if (!reused)
                {
                    prefetched.Image.Bitmap.Dispose();
                }
            }
        }

        return token.IsCancellationRequested ? null : DecodeGalleryBitmap(path, token);
    }

    /// <summary>先読みを打ち切り、抱えているビットマップを破棄する。</summary>
    private void ClearPrefetched()
    {
        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        _prefetchCts = null;

        foreach (var prefetched in _prefetched.Values)
        {
            prefetched.Image.Bitmap.Dispose();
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
        if (Video.IsVideoPreview)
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
            if (!IsCurrentGamma(_prefetched[path].Gamma)
                || !targets.Any(entry => string.Equals(entry.FullPath, path, StringComparison.OrdinalIgnoreCase)))
            {
                _prefetched[path].Image.Bitmap.Dispose();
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
            var thumbnails = _thumbnailScope;
            var gamma = GammaAdjustService.Gamma;
            var image = await Task.Run(() =>
                {
                    if (IsAccessDenied(thumbnails, path))
                    {
                        return null;
                    }

                    var file = new FileInfo(path);
                    var (modified, length) = (file.LastWriteTimeUtc, file.Length);
                    if (DecodeGalleryBitmap(path, token) is { } bitmap)
                    {
                        return new PrefetchedGalleryImage(bitmap, modified, length, gamma);
                    }

                    // 拒否で読めなかったのなら、残りの項目を止める。
                    _ = IsAccessDeniedAfterFailure(thumbnails, path);
                    return null;
                }, token)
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
                        decoded.Image.Bitmap.Dispose();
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
    // 再生と操作部の状態は VideoPlayerViewModel が持つ。ここにはギャラリー固有の扱いだけを置く。

    /// <summary>このタブのギャラリーで使う動画再生。</summary>
    public VideoPlayerViewModel Video { get; }

    /// <summary>ギャラリーはメインウィンドウの中に描くので、メインウィンドウを描画フレームの供給元にする。</summary>
    private static bool RequestMainWindowFrame(Action<TimeSpan> callback)
    {
        var topLevel = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (topLevel is null)
        {
            return false;
        }

        topLevel.RequestAnimationFrame(callback);
        return true;
    }

    /// <summary>メイン画像に重ねるオーバーレイ（＝ギャラリーを閉じるボタン）を今出しているか。
    /// 常時出しっぱなしだと鑑賞の邪魔になるので、プレビュー領域でマウスを動かしている間だけ
    /// true にして、止まったら自動で引っ込める
    /// （表示の起点と自動非表示のタイマーは MainWindow 側が持つ）。</summary>
    [ObservableProperty]
    private bool _isGalleryOverlayVisible;

    /// <summary>
    /// 鮮鋭化設定のように、フレームが変わらなくても描き直したいときに増やす値。
    /// <see cref="Controls.VideoFrameView"/> がこれを見て再描画する
    /// （一時停止中は新しいフレームが来ないので、これが無いと設定変更が反映されない）。
    /// </summary>
    [ObservableProperty]
    private int _videoRenderRevision;

    /// <summary>
    /// ギャラリーで動画を見ているときの ← / → 。再生中は早送り・巻き戻し、
    /// 一時停止中はコマ送りへ割り当てる（画像送りは filmstrip のクリックとナビボタンで行う）。
    /// 扱ったら true を返す。
    /// </summary>
    public bool TryHandleVideoArrow(int direction)
    {
        if (!IsGalleryView || !Video.IsVideoPreview || !Video.IsPlaybackReady)
        {
            return false;
        }

        if (Video.IsVideoPlaying)
        {
            Video.SeekVideoBy(direction * VideoPlayerViewModel.SeekStepSeconds);
        }
        else
        {
            Video.StepVideoFrame(direction);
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
    internal const double GammaKeyStep = 0.05;

    /// <summary>ギャラリーの ↑ / ↓ からガンマを 1 段動かす。</summary>
    public void AdjustGalleryGamma(int direction)
    {
        if (!IsGalleryView)
        {
            return;
        }

        GalleryGamma += direction * GammaKeyStep;
    }

    /// <summary>別のタブへ切り替わるときに呼ぶ。見えていないタブで音が鳴り続けないよう再生を畳む。</summary>
    public void SuspendGalleryVideo()
    {
        _isForeground = false;
        Video.Stop();
    }

    /// <summary>前面のタブか。通知を受けずに使う単独のタブは前面として扱う。</summary>
    private bool _isForeground = true;

    /// <summary>このタブへ戻ってきたときに呼ぶ。ギャラリーで動画を選んだままなら再生し直す。</summary>
    public void ResumeGalleryVideo()
    {
        _isForeground = true;
        if (IsGalleryView && PreviewBitmap is not null && !IsCurrentGamma(_appliedGamma))
        {
            ReloadGalleryPreview();
            return;
        }

        if (Video.HasSession || !IsGalleryView || SelectedEntry is not { IsDirectory: false } entry)
        {
            return;
        }

        if (VideoPlaybackSession.IsPlayable(Path.GetExtension(entry.Name).ToLowerInvariant()))
        {
            UpdatePreview();
        }
    }

    private async void UpdatePreview()
    {
        _previewCts?.Cancel();
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        _showingSelectionSummary = false;

        var entry = SelectedEntry;

        // 次も動画なら engine を残してソースだけ差し替える。動画以外へ移るときだけ完全に畳む。
        var nextIsVideo = _isForeground
            && IsGalleryView
            && entry is { IsDirectory: false }
            && VideoPlaybackSession.IsPlayable(Path.GetExtension(entry.Name).ToLowerInvariant());
        if (!nextIsVideo)
        {
            Video.Stop();
        }

        if (entry is null || entry.IsDirectory)
        {
            ClearPrefetched();
            PreviewBitmap?.Dispose();
            PreviewBitmap = null;
            PreviewText = "";
            if (entry is null)
            {
                ShowPreviewInfo(() => _selection.Count > 1
                    ? LocalizationService.Text("Text.Status.ItemsSelected", _selection.Count)
                    : "");
            }
            else
            {
                ShowPreviewInfo(() => $"{entry.Name}\n" + LocalizationService.Text("Text.Type.FileFolder"));
                _ =LoadFolderPreviewInfoAsync(entry, cts.Token);
            }

            return;
        }

        ShowPreviewInfo(() => $"{entry.Name}\n{entry.TypeText}  {entry.SizeText}\n" + LocalizationService.Text("Text.Tooltip.Modified", entry.ModifiedText));
        var ext = Path.GetExtension(entry.Name).ToLowerInvariant();

        // ギャラリー表示中の動画は静止画プレビューではなく再生セッションへ切り替える。
        // 通常のプレビューペインでは従来どおりシェルサムネイル任せにする（常時再生させない）。
        if (IsGalleryView && VideoPlaybackSession.IsPlayable(ext))
        {
            PreviewBitmap?.Dispose();
            PreviewBitmap = null;
            PreviewText = "";
            if (_isForeground)
            {
                Video.Start(entry.FullPath);
            }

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
                var displaySized = IsDisplaySizedPreview;
                var prefetched = TakePrefetched(entry.FullPath);
                var gamma = GammaAdjustService.Gamma;
                // ギャラリーは表示サイズで作り込む経路、プレビューペインは従来どおり幅指定だけ。
                // 先読みがあるときは、破棄の責任を持つ処理を必ず走らせるためにトークンを渡さない。
                var image = IsGalleryView
                    ? await Task.Run(
                        () => UsePrefetched(prefetched, entry.FullPath, cts.Token),
                        prefetched is null ? cts.Token : CancellationToken.None)
                    : await Task.Run(
                        () => isShellImage
                            ? ShellThumbnailService.WaitForThumbnail(entry.FullPath, PreviewPaneDecodeWidth, cts.Token)
                            : ImageDecodeService.TryDecodeToWidth(entry.FullPath, PreviewPaneDecodeWidth, cts.Token),
                        cts.Token) is { } plain
                        ? new GalleryImage(plain, DisplaySized: false)
                        : null;
                if (cts.IsCancellationRequested)
                {
                    image?.Bitmap.Dispose();
                    return;
                }

                if (image is { } shown)
                {
                    var bmp = shown.Bitmap;
                    PreviewBitmap?.Dispose();
                    ApplyPreviewDisplaySize(shown);
                    PreviewBitmap = bmp;
                    _appliedGamma = gamma;
                    // 読み込み中に拡大の出入りがあったら作り直す。出来上がりの大きさでは判断しない
                    // （縮小版にならない画像で読み直しが続くため）。
                    if (displaySized != IsDisplaySizedPreview)
                    {
                        ScheduleGalleryReload();
                    }

                    PreviewText = "";
                    // 画像は寸法も表示する
                    var dimensions = $"{bmp.PixelSize.Width}×{bmp.PixelSize.Height}";
                    ShowPreviewInfo(() => $"{entry.Name}\n{entry.TypeText}  {entry.SizeText}  {dimensions}\n" + LocalizationService.Text("Text.Tooltip.Modified", entry.ModifiedText));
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
                NetworkAuthenticationError.ThrowIfDenied(entry.FullPath, automatic: true);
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
                ShowPreviewInfo(() => $"{entry.Name}\n" + LocalizationService.Text("Text.Type.FileFolder") + "\n"
                + LocalizationService.Text("Text.Preview.FolderSummary", $"{count}{(capped ? "+" : "")}", FileSystemEntry.FormatSize(size))
                + (capped ? LocalizationService.Text("Text.Preview.OrMore") : ""));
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

    /// <summary><see cref="_watcherSubscription"/> が見ているフォルダー。</summary>
    private string? _watcherPath;

    private void SetupWatcher(string path)
    {
        // 同じフォルダーの読み直しでは購読を続ける。張り直すと、配信待ちの変更と張り直す間の変更が失われ、
        // 列挙に間に合わなかった変更が F5 まで一覧に出ない。
        if (_watcherSubscription is not null && WindowsPathIdentity.Instance.Equals(_watcherPath, path))
        {
            return;
        }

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
        _ = SubscribeWatcherAsync(path, previous: null);
    }

    /// <summary><paramref name="previous"/> を閉じて購読を確立し、呼び出し元のスレッド（UI スレッド）で受け取る。</summary>
    private async Task SubscribeWatcherAsync(string path, IDisposable? previous)
    {
        var subscription = await Task.Run(() =>
        {
            previous?.Dispose();
            return DirectoryObservationService.Subscribe(path, OnObservedDirectoryChanged);
        });
        if (subscription is null)
        {
            return;
        }

        // 待っている間に別フォルダーへ移った／タブが閉じた／先の購読が届いたなら、この購読はもう要らない。
        // 移動の読み込み中はまだ元のフォルダーにいるので受け取る（移動が失敗すると監視が無いまま残るため）。
        if (_isDetached || _watcherSubscription is not null || !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            subscription.Dispose();
            return;
        }

        _watcherSubscription = subscription;
        _watcherPath = path;
    }

    /// <summary>
    /// 利用者の「最新の情報に更新」で一覧を取り直せた後に、監視も作り直す。購読先は最初に解決した実体を
    /// 見続けるため、ジャンクションの参照先が変わっても気付かず、止まった後の再試行も間隔が空くため。
    /// 取り直せなかったときは呼ばない（フォルダーの復帰を待っている購読を捨てると、自動で戻らなくなる）。
    /// 参照先が変わったか監視が止まっていた場合は、列挙より後の変更が通知されないので差分だけを拾う。
    /// 全体を読み直すと、直後の選択や次の更新を打ち消すので行わない。
    /// </summary>
    private async Task RestartWatcherAsync(string path)
    {
        // 監視元は同じパスのタブ間で共有するので、自分の購読は残したまま監視元を作り直す。
        if (_watcherSubscription is not { } own) return;
        var missed = await Task.Run(() => DirectoryObservationService.Rebuild(own));
        if (missed && _watcherSubscription is not null)
        {
            await CatchUpWithFolderAsync(path);
        }
    }

    /// <summary>
    /// 移動先の購読を列挙の前に始め、一覧を差し替えるまで通知を溜める。差し替えずに終われば閉じる。
    /// </summary>
    private sealed class ArrivalWatch(TabViewModel tab, string? watchedPath) : IDisposable
    {
        /// <summary>購読の確立を列挙の前に待つ上限。手元のドライブはすぐ確立し、遅い共有は待たずに後で差を拾う。</summary>
        private const int EstablishWaitMilliseconds = 200;

        private readonly List<DirectoryChangeBatch> _batches = [];
        private Task<IDisposable?>? _subscription;
        private string? _path;
        private bool _late;
        private bool _committed;
        private bool _closed;

        /// <summary>列挙の直前に背景スレッドで呼ぶ。</summary>
        public void Start(string path)
        {
            if (path == FileSystemService.ComputerPath || WindowsPathIdentity.Instance.Equals(path, watchedPath)) return;
            if (WindowsPathIdentity.Instance.Equals(path, _path)
                && _subscription is { } current && (!current.IsCompleted || current.Result is not null)) return;

            Close();
            _path = path;
            _subscription = null;
            // リンクの参照先の認証は、列挙と重ならないようここで 1 回だけ確かめる。拒否なら列挙へ進まない。
            try
            {
                if (!NetworkAuthenticationError.DirectoryExists(path)) return;
            }
            catch (Exception ex) when (NetworkAuthenticationError.RecordDenial(path, ex))
            {
                throw;
            }

            _subscription = Task.Run(() => DirectoryObservationService.Subscribe(path, OnChanged));
            _late = !_subscription.Wait(EstablishWaitMilliseconds);
        }

        private void OnChanged(DirectoryChangeBatch batch)
            => Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                if (_committed) tab.HandleObservedBatch(batch);
                else _batches.Add(batch);
            });

        /// <summary>移動が確定したので、監視を移動先へ切り替える。扱えなければ false。</summary>
        public bool TryCommit(string path)
        {
            if (_subscription is not { } pending || !WindowsPathIdentity.Instance.Equals(path, _path)
                || (pending.IsCompleted && pending.Result is null)) return false;

            _committed = true;
            tab._watcherSubscription?.Dispose();
            tab._watcherSubscription = null;
            _ = AdoptAsync(pending, path);
            return true;
        }

        private async Task AdoptAsync(Task<IDisposable?> pending, string path)
        {
            if (await pending is not { } subscription) return;
            if (tab._isDetached || tab._watcherSubscription is not null
                || !WindowsPathIdentity.Instance.Equals(path, tab.CurrentPath))
            {
                subscription.Dispose();
                return;
            }

            tab._watcherSubscription = subscription;
            tab._watcherPath = path;
            if (_late) await tab.CatchUpWithFolderAsync(path);
        }

        public DirectoryChangeBatch[] TakeBatches()
        {
            if (!_committed) return [];
            DirectoryChangeBatch[] taken = [.. _batches];
            _batches.Clear();
            return taken;
        }

        private void Close()
            => _subscription?.ContinueWith(
                done => done.Result?.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

        public void Dispose()
        {
            if (_committed) return;
            _closed = true;
            Close();
        }
    }

    /// <summary>フォルダーを背景で列挙し、いまの一覧との差だけを監視の通知と同じ経路で反映する。</summary>
    private async Task CatchUpWithFolderAsync(string path)
    {
        List<FileSystemEntry> found;
        try
        {
            found = await Task.Run(() => FileSystemService.GetEntries(path, _options), _lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // 補助の列挙なので一覧はそのまま残す。以後の変更は監視が知らせる。
            Logger.Log($"監視の張り直し後の列挙に失敗しました: {path}: {ex.GetType().Name}", LogLevel.Warning);
            return;
        }

        if (_isDetached || !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            DisposeEntryImages(found);
            return;
        }

        var foundPaths = found.Select(entry => entry.FullPath).ToHashSet(WindowsPathIdentity.Instance);
        var changes = _allEntries
            .Where(entry => !foundPaths.Contains(entry.FullPath))
            .Select(entry => new DirectoryChange(DirectoryChangeKind.Deleted, entry.FullPath))
            .Concat(found
                .Where(entry => _entryByPath.GetValueOrDefault(entry.FullPath) is not { } shown
                                || !shown.IsSameRowAs(entry)
                                || shown.Size != entry.Size
                                || shown.Modified != entry.Modified
                                || shown.Created != entry.Created
                                || shown.IsHidden != entry.IsHidden
                                || shown.IsReadOnly != entry.IsReadOnly)
                .Select(entry => new DirectoryChange(DirectoryChangeKind.Updated, entry.FullPath)))
            .ToList();
        DisposeEntryImages(found);
        if (changes.Count == 0)
        {
            return;
        }

        if (SearchText.Length > 0)
        {
            HasSkippedChanges = true;
            return;
        }

        await ApplyDirectoryChangesAsync(new DirectoryChangeBatch
        {
            LastEventUtc = DateTime.UtcNow,
            NeedsFullReload = false,
            Changes = changes,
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
        Dispatcher.UIThread.Post(() => HandleObservedBatch(batch));
    }

    private void HandleObservedBatch(DirectoryChangeBatch batch)
    {
        if (_isDetached)
        {
            return;
        }

        // 検索中は結果を差し替えず、解除したときに読み直せるよう印だけ残す。
        if (SearchText.Length > 0)
        {
            HasSkippedChanges = true;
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
    }

    /// <summary>
    /// フォルダー監視が知らせてきた変更を、変わった項目だけに適用する。
    ///
    /// 以前はどんな変更でもフォルダー全体を読み直していたため、1 ファイル消えただけでも
    /// 全行の再構築（ItemsSource の差し替え）が起きて、進行中のクリック・ダブルクリックが
    /// 巻き添えで落ちていた。ここでは変化した項目の情報だけを取り直し、増減した行だけを
    /// 一覧へ足し引きするので、他の行のコンテナには一切触れない。
    /// </summary>
    internal async Task ApplyDirectoryChangesAsync(DirectoryChangeBatch batch)
    {
        // 列挙と前後した変更は列挙結果に含まれないことがあり、読み直しが古い内容で上書きする。
        // いまの一覧へすぐ反映したうえで、差し替えた後の一覧へも反映し直す。
        if (_isLoadingEntries)
        {
            _batchesDuringLoad.Add(batch);
        }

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

    /// <summary>一覧の読み込み中に届いた監視バッチ。同じフォルダーの読み直しなら、差し替えた後に反映し直す。</summary>
    private readonly List<DirectoryChangeBatch> _batchesDuringLoad = [];

    /// <summary>検索中・別フォルダーの読み込み中に反映を見送ったフォルダー変更があるか。一覧を読み直したら下ろす。</summary>
    internal bool HasSkippedChanges { get; set; }

    /// <summary>操作の結果をまだ一覧へ反映していないか。移動に譲った後でその移動に失敗したときなどに、検索結果を探し直すのに使う。</summary>
    private bool _operationReloadPending;

    /// <summary>読み込みを始めるときに下ろした印の控え。一覧を差し替えずに終わったら戻す。</summary>
    private bool _changesSkippedBeforeLoad;

    /// <summary>1 バッチぶんの変更を適用する。呼び出しは
    /// <see cref="ApplyDirectoryChangesAsync"/> が到着順に直列化する。</summary>
    internal async Task ApplyDirectoryChangeBatchAsync(DirectoryChangeBatch batch)
    {
        while (true)
        {
            // 順番待ちや取得の間に始まった検索の結果は、通常の絞り込みで上書きしない。
            if (SearchText.Length > 0)
            {
                HasSkippedChanges = true;
                return;
            }

            var path = CurrentPath;
            if (path == FileSystemService.ComputerPath)
            {
                // ドライブ一覧はファイル単位の変更と対応しないため、従来どおり読み直す
                ReloadForExternalChange();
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

            (List<(DirectoryChange Change, FileSystemEntry? Fresh)> Items, bool Incomplete) resolved;
            try
            {
                // 属性・サイズの取得は同期 I/O（切断中のネットワークパスではブロックする）なので背景で行う。
                //
                // 削除通知でも Kind を信じずに実状を見る。イベントが届いてからここへ来るまでに
                // 同名で作り直されていることがあり（上書き保存・ビルド出力）、Kind を信じて
                // 無条件に「消えた」とすると、ディスク上に在る行を一覧から落としてしまう。
                // 存在しなければ TryCreateEntry が null を返すので、結果は従来と同じ。
                resolved = await Task.Run(
                    () =>
                    {
                        var items = ResolveChanges(path, targets, options, out var incomplete);
                        return (items, incomplete);
                    },
                    _lifetimeCts.Token);
            }
            catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is { } code)
            {
                // 項目ごとに試すと認証を繰り返す。拒否は「消えた」ではないので、一覧は残して後の読み直しに任せる。
                Logger.Log($"共有への認証が拒否されたため、フォルダーの変更を反映しませんでした: {path}: code={code}", LogLevel.Warning);
                HasSkippedChanges = true;
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var fresh = resolved.Items.Select(item => item.Fresh).OfType<FileSystemEntry>();
            if (_isDetached || !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
            {
                DisposeEntryImages(fresh);
                return;
            }

            if (SearchText.Length == 0 && generation == _navigationGeneration)
            {
                // 途中で読めなくなった束は、確かめられた分だけを反映して残りの行を残す。
                HasSkippedChanges |= resolved.Incomplete;
                ApplyResolvedChanges(resolved.Items);
                return;
            }

            // 取得中に読み込みが始まった。その読み込みが失敗して一覧が残ることもあるので、捨てずに取り直す。
            // 検索が始まっていた場合は、先頭の判定で見送る。
            DisposeEntryImages(fresh);
        }
    }

    /// <summary>変更のあった項目の現在の内容を取り直す。途中で認証が拒否されたら、残りを試さず例外にする。</summary>
    /// <param name="incomplete">消えたと確かめられない失敗があり、その項目以降を返さなかった。</param>
    internal static List<(DirectoryChange Change, FileSystemEntry? Fresh)> ResolveChanges(
        string folder, List<DirectoryChange> targets, ShellOptions options, out bool incomplete)
    {
        incomplete = false;
        var resolved = new List<(DirectoryChange Change, FileSystemEntry? Fresh)>(targets.Count);
        try
        {
            _ = NetworkAuthenticationError.DirectoryExists(folder);
            foreach (var change in targets)
            {
                var fresh = FileSystemService.TryCreateEntry(change.FullPath, options);
                // TryCreateEntry は認証の拒否も「無い」にするため、無かったときだけ理由を確かめる。
                if (fresh is null)
                {
                    try
                    {
                        // 読めれば隠し項目などの表示対象外。無いと分かる場合も含め、行を消す。
                        _ = NetworkAuthenticationError.ReadAttributes(change.FullPath);
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                    }
                    catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is null)
                    {
                        // 実在するかもしれない行は消さない。切断なら残りも同じように失敗するので打ち切り、
                        // 項目固有の失敗はその項目だけ飛ばす。
                        Logger.Log($"項目の状態を確かめられませんでした: {change.FullPath}: {ex.GetType().Name}", LogLevel.Warning);
                        if (!IsDisconnection(ex)) continue;
                        incomplete = true;
                        break;
                    }
                }

                resolved.Add((change, fresh));
            }

            return resolved;
        }
        catch
        {
            // 取り直したばかりの行はサムネイルを持たない。
            foreach (var (_, fresh) in resolved) fresh?.DisposeWindowsIcon();
            throw;
        }
    }

    /// <summary>ドライブや共有へ届かなくなった失敗か。</summary>
    private static bool IsDisconnection(Exception exception)
        => FileOperationService.ToErrorCode(exception.HResult) is
            21 // ERROR_NOT_READY
            or 51 // ERROR_REM_NOT_LIST
            or 53 // ERROR_BAD_NETPATH
            or 54 // ERROR_NETWORK_BUSY
            or 55 // ERROR_DEV_NOT_EXIST
            or 59 // ERROR_UNEXP_NET_ERR
            or 64 // ERROR_NETNAME_DELETED
            or 67 // ERROR_BAD_NET_NAME
            or 121 // ERROR_SEM_TIMEOUT
            or 1167 // ERROR_DEVICE_NOT_CONNECTED
            or 1231 // ERROR_NETWORK_UNREACHABLE
            or 1232 // ERROR_HOST_UNREACHABLE
            or 1236; // ERROR_CONNECTION_ABORTED

    /// <summary>取得し直した内容を母集合へ反映し、変化があれば並べ替え・絞り込みを通して一覧へ出す。</summary>
    private void ApplyResolvedChanges(List<(DirectoryChange Change, FileSystemEntry? Fresh)> resolved)
    {
        var removed = new HashSet<FileSystemEntry>();
        var replacements = new Dictionary<FileSystemEntry, FileSystemEntry>();
        var additions = new List<FileSystemEntry>();
        var changed = false;
        var orderChanged = false;
        var selectionChanged = false;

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

            var (size, modified, created) = (existing.Size, existing.Modified, existing.Created);
            var contentChanged = existing.UpdateFrom(fresh);
            selectionChanged |= contentChanged && _selection.Contains(existing);
            // 並べ替えに使っている値が変わったときだけ並べ直す。作成日時は中身が変わらなくても並びを変える。
            var keyChanged = SortKey switch
            {
                SortKeys.Size => size != existing.Size,
                SortKeys.Modified => modified != existing.Modified,
                SortKeys.Created => created != existing.Created,
                _ => false,
            };
            orderChanged |= keyChanged;
            changed |= keyChanged;
            if (!contentChanged)
            {
                continue;
            }

            // 中身が変わったのでサムネイルを読み直す。行は作り直さないためビューからの
            // 再要求が起きず、ここから明示的に走らせる（いま出ている画像は差し替わるまで残る）。
            // 読み込み中や確定済みの行、サムネイルを出していない表示中の行も、古いと分かるようにする。
            changed = true;
            existing.InvalidateThumbnail();
            _ = EnsureThumbnailAsync(existing);
        }

        if (!changed)
        {
            return;
        }

        // 並びに影響しない内容更新だけなら、母集合はそのままでよい。
        var needsSort = additions.Count > 0 || replacements.Count > 0 || orderChanged;
        if (needsSort || removed.Count > 0)
        {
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

            // 削除だけなら順序は変わらないので並べ直さない。
            SetAllEntries(needsSort ? ApplySort(all).ToList() : all);
        }

        ApplyFilter(keepOperationError: true);
        ReconcileSelectionWithEntries();
        if (selectionChanged) RefreshSelectionTexts();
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
    /// <param name="redoAfterOperation">ファイル操作の後の探し直しなら true。操作の結果や移動の失敗の表示を
    /// 検索の件数で消さず、項目を選んでいるときは選択が外れないよう、全件が揃ってから 1 回で差し替える。</param>
    public async Task SearchRecursiveAsync(bool redoAfterOperation = false)
    {
        var query = SearchText.Trim();
        if (_isDetached || query.Length == 0 || CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        // 操作が終わった後に始める検索は、操作の結果を含む。
        _operationReloadPending = false;

        // Enter からの即時実行時、保留中の絞り込みデバウンスが後から発火して
        // 検索結果を上書きしないようにキャンセルしておく（デバウンス経由の呼び出しでは無害）。
        _filterDebounceCts?.Cancel();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _searchCts = cts;
        var token = cts.Token;
        var generation = Interlocked.Increment(ref _searchGeneration);
        if (!redoAfterOperation) SetStatus("Text.Search.Searching");
        var statusBefore = (_statusKey, _statusArguments);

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
            workerCount: null,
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

        // 操作後の探し直しで項目を選んでいるときは、途中の結果で差し替えると、まだ届いていない項目の選択が外れる。
        bool HoldsPartialResults() => redoAfterOperation && !started && HasSelection;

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
                if (!HoldsPartialResults() && pending.Count > 0 && !canRead.IsCompleted
                    && await Task.WhenAny(canRead, Task.Delay(SearchFlushIntervalMs, token)) != canRead)
                {
                    // 新しい結果が来ない間も、溜めた分を取りこぼさず出す。
                    if (!IsCurrent())
                    {
                        cts.Cancel();
                        return;
                    }

                    if (!HoldsPartialResults())
                    {
                        Flush();
                        lastFlush = Stopwatch.GetTimestamp();
                    }
                }

                if (!await canRead)
                {
                    break;
                }

                var holdsPartialResults = HoldsPartialResults();
                while ((holdsPartialResults || pending.Count < SearchBatchSize) && reader.TryRead(out var item))
                {
                    pending.Add(item);
                }

                if (!IsCurrent())
                {
                    cts.Cancel();
                    return;
                }

                if (holdsPartialResults) continue;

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
        if (redoAfterOperation && (_statusKey == "Text.Nav.OpenFailed" || statusBefore != (_statusKey, _statusArguments))) return;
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

    /// <summary>利用者の操作で読めると分かったら、認証の拒否で止めた世代だけを作り直し、見えている行を要求し直す。</summary>
    private void RetryDeniedImages(string path)
    {
        var thumbnails = _thumbnailScope?.Denied.Covers(path) == true;
        var icons = _windowsIconScope?.Denied.Covers(path) == true;
        if (!thumbnails && !icons) return;

        if (icons)
        {
            _windowsIconScope?.Cancel();
            _windowsIconScope = null;
        }

        // どちらも可視登録を作り直し、画面に見えている行を登録・要求し直させる。
        if (thumbnails) ResetThumbnailScope();
        else ResetThumbnailViewports();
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

        /// <summary>Windows アイコンの世代で、システムイメージ一覧の番号ごとに共有する画像。
        /// 行が参照している間は使うので解放せず、参照が無くなったら GC に任せる。</summary>
        public Dictionary<int, Bitmap> SharedIcons { get; } = [];

        /// <summary>認証を拒否した範囲。世代が替わるまで、その範囲の残りを試さない。</summary>
        public DeniedShares Denied { get; } = new();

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
            SelectFirstForGallery();
            UpdatePreview();
            UpdateGalleryMetadata();
        }
        else if (_previewEnabled)
        {
            UpdatePreviewOrSummary(); // プレビューペイン解像度に戻す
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
        var version = entry.ThumbnailVersion;
        var skippedOutsideViewport = false;
        var finalQueued = false;
        var shellPending = false;
        void RequireAccess()
        {
            if (IsAccessDenied(scope, entry.FullPath)) throw new OperationCanceledException();
        }
        void RequireVisible()
        {
            if (!_thumbnailVisibleEntries.ContainsKey(entry))
            {
                skippedOutsideViewport = true;
                throw new OperationCanceledException();
            }

            RequireAccess();
        }
        Task<Bitmap?> LoadShellThumbnailAsync(int size) => LoadThumbnailAsync(scope, token, () =>
        {
            RequireVisible();
            return ShellThumbnailService.TryGetThumbnail(entry.FullPath, size, out shellPending);
        });
        // OneDrive などが取り寄せている間は、同時実行枠を空けて待ってから取り直す。
        async Task<Bitmap?> WaitForShellThumbnailAsync(int size)
        {
            for (var attempt = 0; ; attempt++)
            {
                var bitmap = await LoadShellThumbnailAsync(size).ConfigureAwait(false);
                if (!shellPending || ShellThumbnailService.GetPendingThumbnailRetryDelay(attempt) is not { } delay)
                {
                    return bitmap;
                }

                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
        try
        {
            // 自前のデコードはファイル全体を読むため、クラウドのみのファイルでは一覧を見ただけで原本が
            // ダウンロードされる。Explorer と同じく、提供元が返すサムネイルだけを使う（PDF も取れる）。
            if (!useShellThumbnail)
            {
                useShellThumbnail = await Task.Run(() =>
                    {
                        RequireAccess();
                        return ShellThumbnailService.IsCloudOnly(entry.FullPath);
                    }, token)
                    .ConfigureAwait(false);
            }

            // 1段目: ファイルが持つ低解像度サムネイル（Exif 埋め込み / Windows のサムネイルキャッシュ）。
            // 2段目よりずっと速く返るので、まず絵を出して体感速度を上げる。
            // 手元にある PDF は Shell からサムネイルを取れないため飛ばす。
            if ((!isPdf || useShellThumbnail) && entry.Thumbnail is null)
            {
                // 準備中でも待たない（2段目の表示を遅らせないため）。
                var preview = await LoadShellThumbnailAsync(ThumbnailPreviewPixelSize).ConfigureAwait(false);
                PostThumbnail(entry, preview, token, isFinal: false);
            }

            // 2段目: 表示解像度。同時実行枠を握り直すため、画面内の各項目へ1段目が行き渡ってから走る。
            var full = useShellThumbnail
                ? await WaitForShellThumbnailAsync(ThumbnailPixelSize).ConfigureAwait(false)
                : await LoadThumbnailAsync(scope, token, () =>
                {
                    // スクロールで画面外へ出た待機要求は、デコードせず終える。
                    RequireVisible();
                    if (isPdf)
                    {
                        return PdfThumbnailService.TryGetThumbnail(entry.FullPath, ThumbnailPixelSize);
                    }

                    return ImageDecodeService.TryDecodeToWidth(entry.FullPath, ThumbnailPixelSize, token);
                }).ConfigureAwait(false);
            if (full is null && shellPending)
            {
                // デコードできない画像は1段目の絵が頼りなので、準備中だったなら待って取り直す。
                if (!useShellThumbnail)
                {
                    full = await WaitForShellThumbnailAsync(ThumbnailPreviewPixelSize).ConfigureAwait(false);
                }

                // 待っても準備中のままなら完了扱いにせず、次に表示領域の通知が来たときに取り直す。
                if (full is null && shellPending)
                {
                    return;
                }
            }

            // Shell の経路は失敗の理由を返さないので、拒否で取れなかったのかを確かめてから確定する。
            if (full is null && await Task.Run(() => IsAccessDeniedAfterFailure(scope, entry.FullPath), token).ConfigureAwait(false))
            {
                return;
            }

            PostThumbnail(entry, full, token, isFinal: true, completedScope: scope, version);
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
                if ((skippedOutsideViewport || entry.ThumbnailVersion != version) && ReferenceEquals(scope, _thumbnailScope) && !token.IsCancellationRequested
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

    /// <summary>共有の読み込みの直前に背景スレッドで呼ぶ。認証が拒否されるなら世代へ印を付けて true。</summary>
    private static bool IsAccessDenied(ThumbnailScope? scope, string path)
        => NetworkAuthenticationError.IsItemDenied(path, scope?.Denied);

    /// <summary>読めなかった後の確認。項目そのものが共有へのリンクなら、ここで覚えて確かめる。</summary>
    private static bool IsAccessDeniedAfterFailure(ThumbnailScope? scope, string path)
        => NetworkAuthenticationError.IsItemDeniedAfterFailure(path, scope?.Denied);

    /// <summary>読み込み済みサムネイルを UI スレッドへ渡す。読み込み自体は ConfigureAwait(false) で
    /// UI スレッドを経由させず、反映だけを入力より低い優先度で流すことで、画像が大量にあるフォルダーでも
    /// ダブルクリックやスクロールがサムネイル処理に待たされないようにする。</summary>
    private void PostThumbnail(FileSystemEntry entry, Bitmap? bitmap, CancellationToken token, bool isFinal,
        ThumbnailScope? completedScope = null, int version = 0)
        => Dispatcher.UIThread.Post(() =>
        {
            FileSystemEntry? outdated = null;
            try
            {
                // 読み込み中に中身が変わった結果は確定せず、占有を解いてから読み直す。
                if (isFinal && entry.ThumbnailVersion != version && !token.IsCancellationRequested
                    && ReferenceEquals(GetImageEntry(entry.FullPath), entry))
                {
                    outdated = entry;
                    bitmap?.Dispose();
                }
                else
                {
                    PublishThumbnail(entry, bitmap, token, isFinal);
                }
            }
            finally
            {
                // 最終画像の反映と占有解除の間に、再訪の読込要求を挟ませない。
                completedScope?.Loading.TryRemove(entry.FullPath, out _);
            }

            if (outdated is not null) _ = EnsureThumbnailAsync(outdated);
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
        UpdateLastBreadcrumbSubfolders();
    }

    /// <summary>現在フォルダーの「›」の有無を、いまの一覧にフォルダーがあるかに合わせる。</summary>
    private void UpdateLastBreadcrumbSubfolders()
    {
        if (Breadcrumbs.Count > 0)
        {
            Breadcrumbs[^1].HasSubfolders = _allEntries.Exists(entry => entry.IsDirectory);
        }
    }

    private bool _isLoadingEntries = true;

    /// <summary>いまのフォルダーの一覧を取得できていないか。別のフォルダーを開けなかっただけでは立てない。</summary>
    private bool _lastListLoadFailed;

    /// <summary>一覧を一度でも取得できたか。</summary>
    private bool _hasLoadedEntries;

    /// <summary>いまのフォルダーとは別のフォルダーを読み込んでいる最中か。</summary>
    private bool IsLoadingAnotherFolder
        => _isLoadingEntries && _loadingPath is not null
           && !WindowsPathIdentity.Instance.Equals(_loadingPath, CurrentPath);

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
            var isShared = false;
            var bitmap = await LoadThumbnailAsync(
                scope,
                token,
                () =>
                {
                    if (IsAccessDenied(scope, entry.FullPath)) return null;
                    var icon = ShellThumbnailService.TryGetIcon(
                        entry.FullPath, WindowsIconPixelSize, scope.SharedIcons, out isShared,
                        isDirectory: entry.IsDirectory || entry.IsDrive);
                    if (icon is null) _ = IsAccessDeniedAfterFailure(scope, entry.FullPath);
                    return icon;
                }).ConfigureAwait(false);
            // 反映だけを UI スレッドへ、入力より低い優先度で流す（サムネイルと同じ理由）。
            Dispatcher.UIThread.Post(
                () => PublishWindowsIcon(entry, bitmap, isShared, token),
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
    private void PublishWindowsIcon(FileSystemEntry entry, Bitmap? bitmap, bool isShared, CancellationToken token)
    {
        var target = bitmap is null || token.IsCancellationRequested || _isDetached || _options.IconSet != FileIconSet.Windows
            ? null
            : GetImageEntry(entry.FullPath);
        if (bitmap is not null && target is { WindowsIcon: null })
        {
            target.SetWindowsIcon(bitmap, isShared);
        }
        else if (!isShared)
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

    /// <summary>明暗で絵が違う Material アイコンを、タブと一覧に付け直す。</summary>
    internal void RefreshThemeIcons()
    {
        if (_options.IconSet != FileIconSet.Material) return;
        _tabIconSet = null;
        RefreshTabIcon();
        var preferLight = MaterialIconService.IsLightTheme();
        foreach (var entry in _allEntries.Concat(Entries).Distinct())
        {
            entry.UpdateMaterialIconKey(true, preferLight);
        }
    }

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
            var denied = false;
            var bitmap = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                denied = IsAccessDenied(null, path);
                if (denied) return null;
                var icon = ShellThumbnailService.TryGetIcon(path, WindowsIconPixelSize);
                if (icon is null) denied = IsAccessDeniedAfterFailure(null, path);
                return icon;
            }, token).ConfigureAwait(false);

            Dispatcher.UIThread.Post(
                () =>
                {
                    // 拒否で取れなかった絵は、次の読み直しで取り直せるようにする。
                    if (denied && generation == _tabIconGeneration) _tabIconPath = null;
                    PublishWindowsTabIcon(path, fallbackIcon, generation, bitmap, token);
                },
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
        Video = new VideoPlayerViewModel(RequestMainWindowFrame);
        // 回転中の収め倍率は映像の大きさで決まるので、最初の 1 枚が届いたら掛け直す
        Video.FrameSizeChanged += (_, _) => ApplyGalleryTransform();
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
            if (_options.IconSet != FileIconSet.Windows)
            {
                _windowsIconScope?.Cancel();
                _windowsIconScope = null;
            }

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
        // 設定タブとドロップ用の仮タブは一覧を持たない。移動すると名前が「PC」に変わる。
        if (e.Kind != ShellOptionKind.ShowCheckBoxes && !IsSettingsTab && !IsDropPreview)
        {
            // 読み込み中の移動は古い設定で列挙しているので、譲らずに打ち切る。
            NavigateTo(CurrentPath, record: false);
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
        // 組み立て済みの文字だけを作り直す。画像の読み込みや動画の再生はやり直さない。
        RefreshSelectionTexts();
        if (GalleryMetadata.Count > 0) UpdateGalleryMetadata();

        // 行の種類とツールチップは読むたびに組み立てるので、知らせるだけでよい（並びは変えない）。
        // 検索結果の行は別インスタンスなので OnCutStateChanged と同じく両方へ知らせる。
        foreach (var entry in _allEntries.Concat(_searchEntryByPath.Values))
        {
            entry.RefreshLocalizedText();
        }

        if (!IsSettingsTab && CurrentPath == FileSystemService.ComputerPath)
        {
            RebuildDriveTexts();
        }
    }

    /// <summary>「PC」の空き容量の文言は一覧を作るときに組み立てるので、読み直して作り直す。</summary>
    private void RebuildDriveTexts()
    {
        if (SearchText.Length > 0)
        {
            // 検索結果は差し替えず、解除したときに読み直す。
            HasSkippedChanges = true;
        }
        else if (_isLoadingEntries)
        {
            // 読み込みを打ち消さず、同じ場所の読み込みの完了後か、別の場所への移動の失敗後に読み直す。
            HasSkippedChanges = true;
        }
        else
        {
            ReloadForExternalChange();
        }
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
        => _ = ReloadForExternalChangeAsync();

    private Task ReloadForExternalChangeAsync()
        => NavigateToCoreAsync(CurrentPath, record: false, allowPinnedPathUpdate: false, forceRefresh: false,
            externalChange: true);

    /// <summary>「開けませんでした」のステータスに入れる理由。アクセス拒否は OS の英文でなくロケールの文言にする。</summary>
    private static object OpenFailedMessage(Exception ex)
        => ex is UnauthorizedAccessException
            ? new StatusResource("Text.Error.AccessDenied")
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
            var exists = await Task.Run(() =>
            {
                // タブを選ぶたびに、認証を拒否した共有へ試さない。
                NetworkAuthenticationError.ThrowIfDenied(path, automatic: true);
                return NetworkAuthenticationError.DirectoryExists(path);
            }, _lifetimeCts.Token);
            if (exists)
            {
                DirectoryObservationService.ResumeAfterAuthentication(path);
                RetryDeniedImages(path);
            }
            if ((!exists || _lastListLoadFailed)
                && !_isDetached
                && generation == _navigationGeneration
                && string.Equals(path, CurrentPath, StringComparison.OrdinalIgnoreCase))
            {
                // Exists はアクセス不能時にも false になるため実際の列挙で確定する。前回失敗後に
                // 再接続されて true へ戻った場合も、タブ選択時に一覧を復旧する。
                await ReloadForExternalChangeAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // タブ破棄時のキャンセルは正常終了として扱う。
        }
        catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
        {
            NetworkAuthenticationError.RecordDenial(path, ex);
            if (_isDetached || _isLoadingEntries || _lastListLoadFailed || generation != _navigationGeneration
                || !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
            {
                return;
            }

            Logger.LogException($"共有への認証が拒否されました: {path}", ex);
            if (IsPinned) ClearEntriesForUnavailablePath();
            SetStatus("Text.Nav.OpenFailed", OpenFailedMessage(ex));
            SetListLoadState(loading: false, failed: true);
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

    /// <summary>権限の取得中。確認から付与の完了までの間、確認を伴わない読み直しを飛ばすための印。
    /// 確認が重なったり、残したまま別の移動が終わったりするので、真偽ではなく始めた移動の世代で持つ。</summary>
    private long? _folderAccessGeneration;

    /// <summary>アクセス拒否のフォルダーの権限取得。対象外（再解析ポイント・ネットワーク・ドライブ直下・
    /// UNC・ディレクトリでない）は <see cref="FolderAccessOutcome.NotApplicable"/>、確認の取消・UAC の取消・
    /// icacls の失敗・購読者なしは <see cref="FolderAccessOutcome.Denied"/>。どちらも呼び出し側が失敗として表示する。</summary>
    private async Task<FolderAccessOutcome> ObtainFolderAccessAsync(string path, long generation)
    {
        _folderAccessGeneration = generation;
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
            if (_folderAccessGeneration == generation)
            {
                _folderAccessGeneration = null;
            }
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
        bool userInitiated = false,
        bool afterOperation = false,
        bool keepTypedSearch = false)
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
        // 利用者が移動先として頼んでいない読み直しは、進行中の移動・アドレスバーの入力を打ち切らない。
        var isUnrequestedReload = (externalChange || afterOperation) && !forceRefresh
            && WindowsPathIdentity.Instance.Equals(path, CurrentPath);
        // 見送りでも、後の移動による打ち切りでも残るよう、始める前に立てる。一覧を差し替えたら下ろす。
        _operationReloadPending |= afterOperation;
        if (isUnrequestedReload && IsLoadingAnotherFolder)
        {
            // 別のフォルダーへ移動している最中。移動が成功すれば要らず、失敗したらそのときに読み直す。
            HasSkippedChanges = true;
            return;
        }

        // 権限の取得中は、確認を伴わない読み直しが世代を進めて、付与後の移動を打ち消さないよう飛ばす。
        if (!explicitOpen && _folderAccessGeneration == _navigationGeneration)
        {
            // 別の移動に置き換わって下の要求が捨てられても、いまのフォルダーの読み直しは失わない。
            HasSkippedChanges |= WindowsPathIdentity.Instance.Equals(path, CurrentPath);
            // 取得が失敗に終わったときだけ、失敗の表示のあとでやり直す（成功時は付与後の移動が読み直しを兼ねる）。
            // 読み直しとは限らない（移動後に移動先を開く要求など）ため、再現に要る引数を最後の 1 件だけ保持する。
            _skippedDuringFolderAccess = new SkippedNavigation(path, allowPinnedPathUpdate, forceRefresh, externalChange);
            return;
        }

        if (_isLoadingEntries && _loadingPath is not null
            && WindowsPathIdentity.Instance.Equals(_loadingPath, CurrentPath)
            && !WindowsPathIdentity.Instance.Equals(path, CurrentPath))
        {
            // 読み直しの途中で別のフォルダーへ移る。移動に失敗してとどまったら、やめた読み直しをやり直す。
            HasSkippedChanges = true;
        }

        // 移動先が消えて別の場所へ切り替わることがあるので、いまの場所との一致は使う場所で見直す。
        var keepsAddressInput = externalChange || afterOperation;
        var generation = Interlocked.Increment(ref _navigationGeneration);
        if (!isUnrequestedReload)
        {
            _destinationGeneration++;
            // 確定の確認待ちは無効になったので、その入力はもう守らない。
            _resolvingAddressRequest = 0;
        }

        _loadingPath = path;
        _batchesDuringLoad.Clear();
        // 通常移動が履歴移動を置き換えたら、古い列挙の完了を待たず履歴操作を戻す。
        if (!ReferenceEquals(_historyNavigationOwner, historyNavigationOwner))
        {
            SetHistoryNavigationOwner(null);
        }
        ResetThumbnailViewports();
        SetListLoadState(loading: true, failed: _lastListLoadFailed);
        // 列挙の後・一覧の差し替え前に届いた変更は列挙結果に含まれないので、印は列挙を始める前に下ろす。
        _changesSkippedBeforeLoad |= HasSkippedChanges;
        HasSkippedChanges = false;

        using var arrival = new ArrivalWatch(this, _watcherSubscription is null ? null : _watcherPath);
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
                    NetworkAuthenticationError.ThrowIfDenied(navigationPath, automatic: !explicitOpen && !forceRefresh && !afterOperation);
                    if (File.Exists(navigationPath))
                    {
                        selectionPath = navigationPath;
                        navigationPath = Path.GetDirectoryName(navigationPath) ?? FileSystemService.ComputerPath;
                    }

                    // 列挙中の変更を落とさないよう、先に監視を始める。
                    arrival.Start(navigationPath);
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
                    await ReloadSkippedChangesAfterFailureAsync(ex);
                    return;
                }

                if (IsPinned)
                {
                    // 固定タブは保存した場所そのものを表す。一時的に切断されたネットワークドライブや
                    // クラウドドライブを PC へ置き換えると、次の固定タブ保存で元パスを失うため留まる。
                    Logger.Log($"固定タブのフォルダーが利用できないためパスを保持します: {path}: {ex.GetType().Name}",
                        LogLevel.Warning);
                    if (LosesPinnedList()) ClearEntriesForUnavailablePath();
                    FailNavigation(ex);
                    await ReloadSkippedChangesAfterFailureAsync(ex);
                    return;
                }

                // 通常タブの想定内の代替処理（未マウントのクラウドドライブ等）。ERROR + スタックで
                // 残すと実害のある失敗と見分けが付かなくなるため、種別とメッセージだけを警告で残す。
                Logger.Log($"フォルダーが存在しないため PC に移動します: {path}: {ex.GetType().Name}", LogLevel.Warning);
                path = FileSystemService.ComputerPath;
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
                    outcome = await ObtainFolderAccessAsync(path, generation);
                }
                catch (OperationCanceledException)
                {
                    _skippedDuringFolderAccess = null;
                    return;
                }

                // 後から始まった移動が確認中かもしれないので、その分の要求は触らない。
                if (_isDetached || generation != _navigationGeneration) return;
                var skipped = _skippedDuringFolderAccess;
                _skippedDuringFolderAccess = null;
                if (outcome == FolderAccessOutcome.Granted) continue;
                FailOpenFolder(ex);
                // 失敗表示の通知から別の移動が再入していたら、古い要求で上書きしない。
                if (skipped is not null && generation == _navigationGeneration)
                {
                    await ReplaySkippedNavigationAsync(skipped, origin, ex);
                }
                else
                {
                    await ReloadSkippedChangesAfterFailureAsync(ex);
                }
                return;
            }
            catch (Exception ex)
            {
                if (_isDetached || generation != _navigationGeneration) return;
                FailOpenFolder(ex);
                await ReloadSkippedChangesAfterFailureAsync(ex);
                return;
            }
        }

        // 別のフォルダーを開けず元のフォルダーにとどまったとき、見送っていた変更をここで一覧へ出す。
        // 検索の解除は読み込み中だと読み直しを移動に任せるため、ここで拾わないと F5 まで出ない。
        // 読み直しそのものの失敗では繰り返さない。固定先を開けずに一覧を消したときは対象にしない。
        async Task ReloadSkippedChangesAfterFailureAsync(Exception ex)
        {
            if (_isDetached || generation != _navigationGeneration || LosesPinnedList()
                || WindowsPathIdentity.Instance.Equals(path, CurrentPath))
            {
                return;
            }

            if (SearchText.Length > 0)
            {
                SearchAgainAfterOperation();
            }
            else if (HasSkippedChanges)
            {
                await ReplaySkippedNavigationAsync(
                    new SkippedNavigation(CurrentPath, AllowPinnedPathUpdate: false, ForceRefresh: false, ExternalChange: true),
                    CurrentPath, ex);
            }
        }

        // 固定先そのものを開けず、いまの一覧が使えなくなったか。読み込み中に固定したタブが別のフォルダーを
        // 開けなかっただけなら、いまの一覧は正しい。
        bool LosesPinnedList()
            => IsPinned && (allowPinnedPathUpdate || WindowsPathIdentity.Instance.Equals(path, CurrentPath));

        // 汎用の失敗（ログ・固定タブの一覧消去・ステータス表示）。
        void FailOpenFolder(Exception ex)
        {
            Logger.LogException($"フォルダーを開けませんでした: {path}", ex);
            if (LosesPinnedList())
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
            if (!keepsAddressInput || !HasAddressInput)
            {
                PathText = CurrentPath;
            }

            // 同じフォルダーにとどまるので、読み込み前に見送っていた変更の印を戻す
            HasSkippedChanges |= _changesSkippedBeforeLoad;
            _changesSkippedBeforeLoad = false;
            if (generation == _navigationGeneration)
            {
                // 別のフォルダーを開けなかっただけなら、いまの一覧への操作は止めない。
                SetListLoadState(loading: false, failed: _lastListLoadFailed || !_hasLoadedEntries
                    || LosesPinnedList() || WindowsPathIdentity.Instance.Equals(path, CurrentPath));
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
        // 選択の保持・復元自体は ReplaceEntries が全経路共通で行うため、ここでは SelectedEntry（アンカー）だけを
        // 追加で復元する。列挙を待つ間に利用者が選び直せるので、読み込みの開始時ではなく差し替える直前の選択を控える。
        var preserveSelection = isReload ? SelectedEntry?.FullPath : null;
        var preservesAutoSelection = isReload && IsAutoSelected(SelectedEntry);
        // 移動先が消えて PC へ切り替わることがあるので、開始時の判定を使い回さず差し替える場所で見直す。
        var isBackgroundReload = externalChange && isReload && !forceRefresh;
        // アドレスバーへ打っている語の検索は、操作後の読み直しで解除しない（入力欄に語だけが残るため）。
        var keepsTypedSearch = keepTypedSearch && isReload && IsEditingPath;
        if ((isBackgroundReload || keepsTypedSearch) && SearchText.Length > 0)
        {
            // 列挙中に検索が始まっていたら結果を差し替えず、解除したときに読み直す。
            DisposeEntryImages(entries);
            _changesSkippedBeforeLoad = false;
            HasSkippedChanges = true;
            SetListLoadState(loading: false, failed: false);
            // 操作で消えた項目や変わった名前を結果に残さないよう、同じ語で探し直す。
            SearchAgainAfterOperation();
            return;
        }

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
        if (!keepsAddressInput || !isReload || !IsEditingPath)
        {
            IsEditingPath = false;
            // 確定した入力の実在を確かめている間は、頼まれていない読み直しで書き戻さない（書き戻すと移動が捨てられる）。
            if (!keepsAddressInput || !HasAddressInput)
            {
                PathText = ToPathText(path);
            }
        }

        Title = folderDisplayName;
        RefreshTabIcon();

        if (isReload && !forceRefresh)
        {
            MergeReloadedEntries(entries);
        }
        else
        {
            // 前の一覧の Windows アイコンの要求を打ち切り、新しい項目を待たせない。
            _windowsIconScope?.Cancel();
            _windowsIconScope = null;
            DisposeEntryImages(_allEntries);
        }

        SetAllEntries(ApplySort(entries).ToList());
        // 別フォルダーへ移ったら、移動前のフォルダーの通知で立った印は捨てる。
        // 読み直しで列挙中に立った印は残し、完了後にもう一度読み直す。
        if (!isReload)
        {
            HasSkippedChanges = false;
        }

        _changesSkippedBeforeLoad = false;
        _operationReloadPending = false;
        // 移動で検索をリセット（エクスプローラーと同じ）。プロパティ経由だと OnSearchTextChanged
        // → ApplyFilter が二重に走るだけで害はないため素直にプロパティへ代入する。
        _suppressSearchFilter = true;
        SearchText = "";
        _suppressSearchFilter = false;
        // 別フォルダーへの移動は旧行が1件も残らないので、差分ではなく Reset 1 回で置き換える
        // （差分だと選択中の旧行コンテナーが残像として残ることがある）。
        ApplyFilter(forceReset: forceRefresh || !isReload, keepOperationError: externalChange && isReload && !forceRefresh);
        _hasLoadedEntries = true;
        SetListLoadState(loading: false, failed: false);

        // 読み直しではパンくずも選択の内訳も変わらない。作り直すとパンくずが毎回組み直されて
        // ちらつき、選択が残っているのに「n 個の項目を選択」だけ消える。
        if (!isReload || forceRefresh || Breadcrumbs.Count == 0)
        {
            BuildBreadcrumbs(path);
            UpdateLastBreadcrumbSubfolders();
        }

        if (!isReload)
        {
            // 集計中のフォルダーサイズが後から届いて、消したはずの選択情報を書き戻さないようにする
            CancelSelectionSizeWalk();
            SelectionText = "";
            SelectionModifiedText = "";
        }

        // 一覧を読めたので認証は通っている。認証の拒否で止めた監視があれば、ここで再開する。
        // 監視による自動の読み直しでは再開しない（利用者の操作なしで認証を繰り返さないため）。
        if (!externalChange && path != FileSystemService.ComputerPath)
        {
            DirectoryObservationService.ResumeAfterAuthentication(path);
            RetryDeniedImages(path);
        }

        if (isReload && forceRefresh && _watcherSubscription is not null
            && WindowsPathIdentity.Instance.Equals(_watcherPath, path))
        {
            _ = RestartWatcherAsync(path);
        }
        else if (!arrival.TryCommit(path))
        {
            SetupWatcher(path);
        }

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
            // アンカーが消えた複数選択では、残った項目へ移っているアンカーを保つ。代入し直すと ListBox が残りの選択を外す。
            SelectedEntry = Entries.FirstOrDefault(e =>
                                string.Equals(e.FullPath, preserveSelection, StringComparison.OrdinalIgnoreCase))
                            ?? (SelectedEntry is { } anchor && Entries.Contains(anchor) ? anchor : null);
            if (preservesAutoSelection && SelectedEntry is { } kept
                && WindowsPathIdentity.Instance.Equals(kept.FullPath, preserveSelection))
            {
                _autoSelectedEntry = kept;
            }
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
        if (IsGalleryView)
        {
            SelectFirstForGallery();
        }

        // 移動で一覧を作り直すと、フォーカスを持っていた行コンテナごと消えてフォーカスが宙に浮く。
        // 誰が拾うかは View 側の判断（ボタンやサイドバーで操作を続けている場合は奪わない）。
        NavigationCompleted?.Invoke(this);
        if (forceRefresh) DisplayRefreshCompleted?.Invoke(this);

        // 検索中の読み直しは検索を解除して終わる。列挙中に届いて見送った変更は、ここで拾い直す。
        // 印は新しく見送りが起きたときだけ立つので、読み直しは繰り返さない。
        if (_isDetached || generation != _navigationGeneration)
        {
            return;
        }

        var arrived = arrival.TakeBatches();
        HasSkippedChanges |= arrived.Any(batch => batch.NeedsFullReload);
        DirectoryChangeBatch[] lateBatches = isReload ? [.. _batchesDuringLoad, .. arrived] : arrived;
        _batchesDuringLoad.Clear();
        if (HasSkippedChanges && SearchText.Length == 0)
        {
            // 全体を読み直すので、読み込み中に届いた差分も含まれる。
            ReloadForExternalChange();
            return;
        }

        foreach (var batch in lateBatches)
        {
            _ = ApplyDirectoryChangesAsync(batch);
        }
    }

    /// <summary>アドレスバーに、まだ使う利用者の入力があるか（編集中、または確定して実在を確かめている間）。</summary>
    private bool HasAddressInput => IsEditingPath || _resolvingAddressRequest != 0;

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
        var statusBefore = _statusArguments;
        try
        {
            await Task.Delay(180, token);
            if (token.IsCancellationRequested || _isDetached)
            {
                return;
            }

            // まず現在のフォルダー内を即時絞り込みで表示し、続けてサブフォルダーを含む
            // 検索結果で置き換える（エクスプローラーの検索と同等の見え方）。
            // 解除を待つ間に出た失敗の表示は、件数で消さない（引数の配列は表示のたびに作り直される）。
            var keepStatus = SearchText.Trim().Length == 0
                && !ReferenceEquals(statusBefore, _statusArguments)
                && (_statusKey == "Text.Nav.OpenFailed" || IsShowingLatestOperationError);
            ApplyFilter(keepStatus: keepStatus);
            if (SearchText.Trim().Length > 0)
            {
                await SearchRecursiveAsync();
            }
            else if (SearchText.Length == 0 && HasSkippedChanges && !_isLoadingEntries)
            {
                // 移動の読み込み中はここで読み直さない（移動を打ち消すため）。移動が一覧を差し替える。
                // 印は読み直しが列挙の前に下ろし、失敗したときは戻す。
                ReloadForExternalChange();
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
        var selectionChanged = false;
        for (var i = 0; i < entries.Count; i++)
        {
            var fresh = entries[i];
            if (!previousByPath.TryGetValue(fresh.FullPath, out var previous) || !previous.IsSameRowAs(fresh))
            {
                continue;
            }

            reused.Add(previous.FullPath);
            entries[i] = previous;
            var contentChanged = previous.UpdateFrom(fresh);
            selectionChanged |= contentChanged && _selection.Contains(previous);
            if (!contentChanged)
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

        if (selectionChanged) RefreshSelectionTexts();
    }

    /// <summary>検索テキストで現在のフォルダー内容を絞り込む。</summary>
    /// <param name="keepOperationError">フォルダー監視など外部変更による読み直しのとき true。
    /// 削除失敗などの操作エラーを表示中なら件数表示で上書きしない。大きなフォルダーの削除が途中で止まると、
    /// 監視の通知が失敗表示の直後にまとめて届き、エラーが一瞬で「N 個の項目」に置き換わって
    /// 利用者からは何も表示されずに終わったように見えていた。移動・F5・検索・次の操作では通常どおり置き換える。</param>
    /// <param name="keepStatus">いまの表示を種類によらず残すとき true。</param>
    internal void ApplyFilter(bool forceReset = false, bool keepOperationError = false, bool keepStatus = false)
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
            var matcher = new SearchNameMatcher(query);
            filteredQuery = filteredQuery.Where(e => matcher.IsMatch(e.Name));
        }
        var filtered = filteredQuery.ToList();

        ReplaceEntries(filtered, forceReset);

        if (keepStatus || (keepOperationError && IsShowingLatestOperationError))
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
        var selectionBeforePatch = _selection;
        var anchorBeforePatch = SelectedEntry;
        if (!forceReset && TryPatchEntries(next))
        {
            OnPropertyChanged(nameof(HasNoEntries));
            KeepSelectionAfterPatch(next, selectionBeforePatch, anchorBeforePatch);
            return;
        }

        var previousSelection = _selection.Count > 0
            ? new HashSet<string>(_selection.Select(e => e.FullPath), WindowsPathIdentity.Instance)
            : null;

        var autoSelectedPath = _autoSelectedEntry?.FullPath;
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
            if (WindowsPathIdentity.Instance.Equals(restored[0].FullPath, autoSelectedPath))
            {
                _autoSelectedEntry = restored[0];
            }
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

    /// <summary>差分適用で消えた行だけを選択から外す。ListBox は行が消えるたびに選択を選び直し、
    /// アンカーの行では残りの複数選択も失う。裏のタブには ListBox が無く、消えた行が選択に残る。</summary>
    private void KeepSelectionAfterPatch(
        List<FileSystemEntry> next, IReadOnlyList<FileSystemEntry> selection, FileSystemEntry? anchor)
    {
        if (selection.Count == 0 && anchor is null)
        {
            return;
        }

        var present = new HashSet<FileSystemEntry>(next);
        var remaining = selection.Where(present.Contains).ToList();
        var anchorRemoved = anchor is not null && !present.Contains(anchor);
        if (remaining.Count == selection.Count && !anchorRemoved)
        {
            return;
        }

        SetSelection(remaining);
        if (!anchorRemoved)
        {
            return;
        }

        SelectedEntry = remaining.FirstOrDefault();
        if (remaining.Count > 1)
        {
            SelectionRestoreRequested?.Invoke(this, remaining);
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
        var wasAutoSelected = IsAutoSelected(SelectedEntry);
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
            if (wasAutoSelected)
            {
                _autoSelectedEntry = SelectedEntry;
            }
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
        OnPropertyChanged(nameof(IsBreadcrumbVisible));
        OnPropertyChanged(nameof(IsPathTextVisible));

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
                // 同じフォルダーの読み直しはパンくずを作り直さないので、世代ではなく今のルートと照合する。
                if (!_isDetached && Breadcrumbs.Count > 1 && Breadcrumbs[1].Path == root && Breadcrumbs[1].Name != label)
                {
                    Breadcrumbs[1] = new BreadcrumbSegment
                    {
                        Name = label,
                        Path = root,
                        HasSubfolders = Breadcrumbs[1].HasSubfolders,
                    };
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
            FileLauncher.Open(entry.FullPath);
        }
        catch (Exception ex)
        {
            Logger.LogException($"ファイルを開けませんでした: {entry.FullPath}", ex);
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
        // 背景の読み直しは移動先を変えないので、待っている間に走っても要求を捨てない。
        var destination = _destinationGeneration;
        var origin = CurrentPath;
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
        _resolvingAddressRequest = request;
        try
        {
            // UNC や切断ドライブの存在確認は、入力を処理する UI スレッドで待たない。
            (isFile, existsAsFolder) = await Task.Run(
                () => (AddressFileExists(input), searchQuery is not null && Directory.Exists(input)),
                _lifetimeCts.Token);
        }
        catch (OperationCanceledException) { return; }
        finally
        {
            // 後から確定した要求の番号は消さない。
            if (_resolvingAddressRequest == request)
            {
                _resolvingAddressRequest = 0;
            }
        }

        // 待っている間の再確定・移動・編集・タブ破棄を、古い要求で上書きしない。
        if (_isDetached || request != _addressRequestGeneration || destination != _destinationGeneration
            || !string.Equals(typedText, PathText, StringComparison.Ordinal)) return;

        if (searchQuery is not null && !WindowsPathIdentity.Instance.Equals(origin, CurrentPath))
        {
            // フォルダーが消えて背景の読み直しが PC へ切り替えた。元の場所での検索語は使えない。
            PathText = ToPathText(CurrentPath);
            return;
        }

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
                FileLauncher.Open(input);
                PathText = ToPathText(CurrentPath);
            }
            catch (Exception ex)
            {
                Logger.LogException($"アドレスバーのファイルを開けませんでした: {input}", ex);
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
    /// 次に編集を始めたときや検索結果の表示では PathText をそのまま出すため、入力途中のテキストを現在地の表記へ戻す。
    /// </summary>
    public void CancelPathEditing()
    {
        _resolvingAddressRequest = 0;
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
                ? grouped.ThenBy(e => NameSortKey.Create(e.Location))
                : grouped.ThenByDescending(e => NameSortKey.Create(e.Location)),
            _ => SortAscendingFlag
                ? grouped.ThenBy(e => NameSortKey.Create(e.SortName))
                : grouped.ThenByDescending(e => NameSortKey.Create(e.SortName)),
        };
        // 同じ値の並びは列挙や追加の順で変わらないよう、名前で決める。
        return SortKey is SortKeys.Modified or SortKeys.Created or SortKeys.Type or SortKeys.Size or SortKeys.Location
            ? sorted.ThenBy(e => NameSortKey.Create(e.SortName))
            : sorted;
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

        // 要約から同じ 1 件へ戻ると選択中の項目は変わらず、読み直しが起きない。
        if (_previewEnabled && _showingSelectionSummary && !IsGalleryView && selection.Count == 1
            && ReferenceEquals(selection[0], SelectedEntry))
        {
            UpdatePreview();
        }

        if (selection.Count == 0)
        {
            SelectionText = "";
            SelectionModifiedText = "";
            return;
        }

        // フォルダーは自身のサイズを持たないので、選択に含まれていれば中身を数えて合計に足す。
        // ドライブ一覧（PC）は 1 台まるごとの走査になってしまうので対象外。
        List<string> folderPaths = CurrentPath != FileSystemService.ComputerPath
            ? [.. selection.Where(e => e.IsDirectory).Select(e => e.FullPath)]
            : [];
        _selectionFolderTotal = 0;
        _selectionFolderCount = folderPaths.Count;
        _selectionFolderComputing = folderPaths.Count > 0;
        BuildSelectionTexts();

        if (_previewEnabled && !IsGalleryView && selection.Count > 1)
        {
            ShowSelectionSummary();
        }

        if (folderPaths.Count > 0)
        {
            var cts = new CancellationTokenSource();
            _selectionSizeCts = cts;
            _ = SumFolderSizesAsync(folderPaths, selection.Count > 1, cts.Token);
        }
    }

    private long _selectionFolderTotal;
    private int _selectionFolderCount;
    private bool _selectionFolderComputing;

    /// <summary>プレビューの情報欄をいまの内容と言語で組み立て直す処理。</summary>
    private Func<string>? _buildPreviewInfo;

    private void ShowPreviewInfo(Func<string> build)
    {
        _buildPreviewInfo = build;
        PreviewInfo = build();
    }

    /// <summary>出ている選択の要約と情報欄の文字だけを作り直す。集計や読み込みはやり直さない。</summary>
    private void RefreshSelectionTexts()
    {
        if (_selection.Count > 0 && SelectionText.Length > 0) BuildSelectionTexts();
        if (PreviewInfo.Length > 0 && _buildPreviewInfo is { } build) PreviewInfo = build();
    }

    private void BuildSelectionTexts()
    {
        // 更新日時は 1 件だけ選んでいるときの情報なので、複数選択では出さない（サイズは合計を出す）
        SelectionModifiedText = _selection.Count == 1 && _selection[0].ModifiedText is { Length: > 0 } modified
            ? LocalizationService.Text("Text.Status.Modified", modified)
            : "";

        long fileSize = 0;
        var hasSize = false;
        var folders = 0;
        foreach (var entry in _selection)
        {
            if (entry.Size is { } size)
            {
                fileSize = checked(fileSize + size);
                hasSize = true;
            }

            if (entry.IsDirectory) folders++;
        }

        var files = _selection.Count - folders;
        var breakdown = folders > 0 && files > 0 ? " " + LocalizationService.Text("Text.Status.Breakdown", folders, files) : "";

        SelectionText = BuildSelectionText(_selection.Count, fileSize + _selectionFolderTotal,
            hasSize || _selectionFolderCount > 0, breakdown, _selectionFolderComputing);
    }

    /// <summary>プレビューペインが複数選択の要約を出しているか。</summary>
    private bool _showingSelectionSummary;

    /// <summary>読み込み中のプレビューを打ち切り、選択の要約を出す。</summary>
    private void ShowSelectionSummary()
    {
        _previewCts?.Cancel();
        _previewCts = new CancellationTokenSource();
        _showingSelectionSummary = true;
        PreviewBitmap?.Dispose();
        PreviewBitmap = null;
        PreviewText = "";
        ShowPreviewInfo(() => SelectionText);
    }

    private void UpdatePreviewOrSummary()
    {
        if (_selection.Count > 1)
        {
            ShowSelectionSummary();
        }
        else
        {
            UpdatePreview();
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
    private async Task SumFolderSizesAsync(List<string> folders, bool isMultiple, CancellationToken token)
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
                    NetworkAuthenticationError.ThrowIfDenied(folder, automatic: true);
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
                catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
                {
                    // 残りのフォルダーでも認証を繰り返さないよう、そこまでの合計で打ち切る。
                    NetworkAuthenticationError.RecordDenial(folder, ex);
                    Logger.LogException($"共有への認証が拒否されたため、サイズの集計を止めました: {folder}", ex);
                    break;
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
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isDetached || token.IsCancellationRequested) { return; }
                    _selectionFolderTotal = folderTotal;
                    _selectionFolderComputing = computing;
                    BuildSelectionTexts();
                    if (_previewEnabled && !IsGalleryView && isMultiple)
                    {
                        ShowPreviewInfo(() => SelectionText);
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
            Logger.Log($"クリップボードへファイルを設定できませんでした: {targets.Count}件, 切り取り={cut}", LogLevel.Warning);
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
            Logger.Log("クリップボードのファイルを読み取れませんでした", LogLevel.Warning);
            SetStatus("Text.Clipboard.ReadFailed");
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
            // 完了した項目が 0 件でも、結合や複製の途中で止まると実体が変わっていることがある。
            // 失敗の表示は読み直しで消さないよう、後に出す。
            await ReloadAfterOperationAsync();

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
        var folder = CurrentPath;
        var knownPaths = CaptureSelectionPaths(targets);

        var recycled = new List<RecycledItem>();
        // NUL の事前の列挙 → NUL があれば Kiriha の確認と完全削除 → 残りを従来の流れ（Shell の通常削除・ロック元の確認・
        // 標準 UI での続行）へ（DeleteWorkflow.DeleteWithPermanentFallbackAsync を参照）。
        var (result, permanentlyDeleted) = await DeleteWorkflow.DeleteWithPermanentFallbackAsync(targets, permanent, recycled);

        // Ctrl+Z で戻せるようにごみ箱側の項目を控える（完全削除では空のまま）。
        // 失敗時にも積む: 複数選択の一部だけ消えて中断した場合、その分は実際にごみ箱へ入っているので
        // 戻せなければならない（PushDelete は 0 件なら何もしない）。
        FileUndoService.RecordDeleted(recycled);

        // 成否にかかわらず一覧を読み直す（失敗・取消でも一部が消えている可能性がある。
        // 完全削除はごみ箱の実績を持たないため、読み直さないと消えた行が残る）。
        var userMoved = HasSelectionOutside(knownPaths);
        await ReloadAfterOperationAsync();
        // 移動に譲ったときは消した行がまだ残っているので、隣の項目を選ばない。
        userMoved |= HasSelectionOutside(knownPaths)
                     || SearchText.Length > 0
                     || IsLoadingAnotherFolder
                     || !WindowsPathIdentity.Instance.Equals(CurrentPath, folder);

        // 削除された行コンテナがフォーカスを持っていた場合、その破棄時にフォーカスが
        // ウィンドウ先頭のボタンへ落ちる。隣接項目の選択だけでなく、実体化後の行へ戻す。
        void SelectAdjacent()
        {
            if (anchorIndex >= 0 && Entries.Count > 0)
            {
                RevealEntry(Entries[Math.Min(anchorIndex, Entries.Count - 1)].FullPath, center: false);
            }
        }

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

            // 一部が消えて選択が無くなったときは、確認画面を待つ前に隣を選ぶ。
            if (!userMoved && _selection.Count == 0 && SelectedEntry is null)
            {
                SelectAdjacent();
            }

            await DeleteWorkflow.ReportDeleteFailureAsync(targets, result);

            // 取消（失敗は上で報告済み）でも、承認して完全削除した分は消えている。
            if (result.IsCancelled && permanentlyDeleted > 0 && CanShowResultOver(folder))
            {
                SetStatus("Text.Op.PermanentDeleted", permanentlyDeleted);
            }

            return;
        }

        if (permanentlyDeleted > 0 && CanShowResultOver(folder))
        {
            SetStatus("Text.Op.PermanentDeleted", permanentlyDeleted);
        }

        // 処理中に別の項目を選んだりフォルダーを移ったりしていたら、続く操作が違う項目へ向かないよう選択を動かさない。
        if (!userMoved)
        {
            SelectAdjacent();
        }
    }

    /// <summary>Ctrl+Z。アプリ全体の直近ファイル操作を、実際に完了した項目だけ元に戻す。</summary>
    public Task UndoLastOperationAsync() => ExecuteHistoryAsync(undo: true);

    /// <summary>Ctrl+Y。Ctrl+Z で戻した直近のファイル操作を、実際の出力パスへやり直す。</summary>
    public Task RedoLastOperationAsync() => ExecuteHistoryAsync(undo: false);

    private async Task ExecuteHistoryAsync(bool undo)
    {
        await FileHistoryGate.WaitAsync();
        try
        {
            var folder = CurrentPath;
            if (await FileHistoryExecutor.RunLatestAsync(undo) is not { Execution: var execution })
            {
                return;
            }

            // 完了が 0 件でも、失敗や取消の途中で実体が変わっていることがある。
            if (execution.CompletedCount > 0 || !execution.OperationResult.IsSuccess)
            {
                await ReloadAfterOperationAsync();
            }

            if (execution.CompletedCount > 0 && CanShowResultOver(folder))
            {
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
        _pendingNewItemPaths.Remove(entry.FullPath);

        // 前後に空白を持つ実在の名前を、未編集の確定で改名しない。
        if (newName == entry.Name) return null;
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
        var knownPaths = CaptureSelectionPaths([entry.FullPath, newPath]);
        if (!RenameWorkflow.IsCaseOnly(entry.FullPath, newPath))
        {
            var originalPath = entry.FullPath;
            var folder = CurrentPath;
            var destination = _destinationGeneration;
            bool exists;
            try
            {
                exists = await Task.Run(() => File.Exists(newPath) || Directory.Exists(newPath), _lifetimeCts.Token);
            }
            catch (OperationCanceledException) { return null; }
            // 待つ間に別のフォルダーへ移り始めたときだけやめる。同じフォルダーの読み直しは変更を妨げない。
            var movedAway = destination != _destinationGeneration
                && (IsLoadingAnotherFolder || !WindowsPathIdentity.Instance.Equals(folder, CurrentPath));
            if (_isDetached || movedAway
                || !string.Equals(originalPath, entry.FullPath, StringComparison.Ordinal)) return null;
            if (exists)
            {
                SetStatus("Text.Rename.AlreadyExists", newName);
                return null;
            }
        }

        var outcome = await RenameWorkflow.RenameAsync(entry.FullPath, newPath);
        switch (outcome.Status)
        {
            case RenameStatus.Cancelled:
                return null;
            case RenameStatus.Failed:
                SetStatusError("Text.Op.RenameFailed", outcome.NativeErrorCode);
                return null;
            case RenameStatus.RevertedToOriginal:
                // 読み直しの件数で上書きされないよう、後に出す。
                await ReloadAfterOperationAsync();
                SetStatus("Text.Rename.RevertedToOriginal");
                return null;
            case RenameStatus.StuckAsTemporary:
                await ReloadAfterOperationAsync();
                SetStatus("Text.Rename.StuckAsTemporary", outcome.TemporaryName);
                return null;
        }

        // 実際の改名先は入力と違うことがある。自分の操作の結果を「選び直し」と扱わない。
        var actualPath = outcome.ActualPath;
        knownPaths.Add(actualPath);
        var userMoved = HasSelectionOutside(knownPaths);
        await ReloadAfterOperationAsync();
        if (userMoved || SearchText.Length > 0 || IsLoadingAnotherFolder || HasSelectionOutside(knownPaths))
        {
            // 処理中に選び直した項目や、始まった移動・検索を残す。
            return actualPath;
        }

        // 変更後の項目を選択し直し、その行へフォーカスも戻す。
        // 選択の代入だけでは足りない: 改名はダイアログ経由なので、閉じた時点のフォーカスは
        // 呼び出し元（コマンドバーのボタン等）へ戻ってしまい、続けて押した Enter がその操作を
        // もう一度実行してしまう。削除（DeleteCoreAsync）と同じく RevealEntry で一覧へ返す。
        RevealEntry(actualPath, center: false);

        return actualPath;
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
                if (!CanShowResultOver(navigationTarget)) return;
            }
            else
            {
                await ReloadAfterOperationAsync();
                if (!CanShowResultOver(currentPathAtStart)) return;
            }

            SetStatus(move ? "Text.Op.Moved" : "Text.Op.Copied", effective.Count);
        }
        else
        {
            // 完了した項目が 0 件でも、途中で止まると実体が変わっていることがある。
            await ReloadAfterOperationAsync();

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

        var folder = CurrentPath;
        var created = new List<string>();
        var result = await Task.Run(() => create(created));
        FileUndoService.RecordCreated(created);
        if (result.IsSuccess)
        {
            await ReloadAfterOperationAsync();
            if (CanShowResultOver(folder))
            {
                SetStatus("Text.Op.ShortcutsCreated", created.Count);
            }
        }
        else
        {
            // 控えに載る前の段階で止まった作成物が残ることもある。
            await ReloadAfterOperationAsync();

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

        var baseName = LocalizationService.Text("Text.New.FolderName");
        _ = CreateNewItemAsync(directory => CreateUniqueDirectory(directory, baseName));
    }

    /// <summary>
    /// 一覧で選んだ種類の新規ファイルを作成し、選択して即リネーム入力へ。
    /// 名前は組み込み項目なら言語ごとの完全名（例: 「新しいテキスト ドキュメント」）、
    /// それ以外は「新しい {表示名}」で、エクスプローラーの「新規作成」と同じく拡張子の前に番号を付けて重複を避ける。
    /// </summary>
    public void CreateNewFile(NewFileChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        if (!CanCreateNew)
        {
            return;
        }

        // 名前の組み立てはローカライズ辞書を読むので、UI スレッドのここで済ませてから背景へ渡す。
        var stem = NewFileItemRules.BuildStem(choice);
        var extension = choice.Extension;
        var content = choice.Content;
        _ = CreateNewItemAsync(directory => CreateUniqueFile(directory, stem, extension, content));
    }

    /// <summary>新規フォルダー・新規ファイルの共通処理。作成・Undo 登録・再読み込み・選択・名前入力を行う。</summary>
    /// <param name="create">現在のフォルダーを受け取り、排他作成した項目のパスを返す（バックグラウンドで実行）。</param>
    private async Task CreateNewItemAsync(Func<string, string> create)
    {
        if (CurrentPath == FileSystemService.ComputerPath)
        {
            return;
        }

        // 続けて作るときは順番を待つので、待つ間に始まった入力と区別できるよう、頼まれた時点で控える。
        var hadAddressInput = HasAddressInput;
        var entered = false;
        try
        {
            await _newItemGate.WaitAsync(_lifetimeCts.Token);
            entered = true;
            var currentPath = CurrentPath;
            var path = await Task.Run(() => create(currentPath), _lifetimeCts.Token);
            FileUndoService.RecordCreated([path]);
            Logger.Log($"新規作成しました: {path}");
            if (_isDetached || !WindowsPathIdentity.Instance.Equals(CurrentPath, currentPath))
            {
                return;
            }

            await ReloadAfterOperationAsync(keepTypedSearch: !hadAddressInput);
            if (_isDetached || SearchText.Length > 0 || IsLoadingAnotherFolder
                || !WindowsPathIdentity.Instance.Equals(CurrentPath, currentPath))
            {
                return;
            }

            var created = Entries.FirstOrDefault(e => string.Equals(e.FullPath, path, StringComparison.OrdinalIgnoreCase));
            if (created is not null)
            {
                SelectedEntry = created;
                if (HasAddressInput && !hadAddressInput)
                {
                    // 作成を待つ間に始めたアドレスバーの入力を、名前入力で遮らない。
                    return;
                }

                // 名前入力を始めるときだけ保留にする。始めずに残すと、後の通常の名前変更の取消で消してしまう。
                _pendingNewItemPaths.Add(path);
                RenameRequested?.Invoke(this, created);
            }
        }
        catch (OperationCanceledException)
        {
            // タブ破棄時は正常終了。
        }
        catch (Exception ex)
        {
            Logger.LogException($"新規作成に失敗しました: {CurrentPath}", ex);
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

    /// <summary>
    /// 新規ファイルを排他作成する（FileMode.CreateNew）。空き名の確認後に同名項目が現れたら、
    /// 上書きせずに名前を取り直す。名前は「stem (2).ext」の形で番号を付ける（エクスプローラーと同じ）。
    /// </summary>
    /// <param name="content">中身。省略時は空ファイル。テンプレートは更新日時・属性・代替データストリームを引き継がないよう、
    /// File.Copy ではなく内容だけを新しいファイルへ書く。</param>
    /// <remarks>
    /// 順序は「テンプレートを先に開く → 名前を決めて排他作成（競合時だけ再試行）→ 書き込み」。
    /// 書き込みの失敗を名前の競合と取り違えないよう、作成と書き込みは別の try にする
    /// （自分が作った直後のファイルは「同名項目が存在する」状態なので、同じ try だと書きかけを残して再試行してしまう）。
    /// 書き込みに失敗したときは、自分が作ったファイルだけを消して例外を再送出する。
    /// </remarks>
    internal static string CreateUniqueFile(string directory, string stem, string extension, NewFileContent? content = null)
    {
        const int maxAttempts = 16;
        FileStream? template = null;
        try
        {
            if (content is { Kind: NewFileContentKind.Template })
            {
                // 無ければここで例外にして、何も作らない。コピー中に消されないよう Delete 共有を許す。
                template = new FileStream(
                    content.TemplatePath ?? throw new ArgumentException("テンプレートのパスがありません", nameof(content)),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
            }

            for (var attempt = 1; ; attempt++)
            {
                var path = GetUniquePath(directory, stem, extension);
                FileStream output;
                try
                {
                    output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path))
                {
                    // 空き名を調べた直後に同名項目が現れた場合は、新しい候補へ進む。
                    if (attempt >= maxAttempts)
                    {
                        throw new IOException("同名ファイルとの競合が続いたため作成できませんでした");
                    }

                    continue;
                }

                try
                {
                    using (output)
                    {
                        if (template is not null)
                        {
                            template.CopyTo(output);
                        }
                        else if (content is { Kind: NewFileContentKind.Bytes, Data: { Length: > 0 } data })
                        {
                            output.Write(data);
                        }
                    }

                    return path;
                }
                catch
                {
                    // 書きかけのファイルを残さない。消すのは今作った自分のファイルだけ。
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException)
                    {
                        Logger.Log($"書き込みに失敗した新規ファイルを削除できませんでした: {path} ({deleteError.Message})", LogLevel.Warning);
                    }

                    throw;
                }
            }
        }
        finally
        {
            template?.Dispose();
        }
    }

    /// <summary>作った項目の名前入力を始めずに終える。保留を残すと、後の通常の名前変更の取消で消してしまう。</summary>
    public void KeepPendingNewItem(FileSystemEntry entry) => _pendingNewItemPaths.Remove(entry.FullPath);

    /// <summary>
    /// 新規フォルダー・新規ファイルの名前入力をキャンセルした場合だけ、作成済みの空の項目を取り消す。
    /// 入力中に中身が書き込まれていた場合は消さない。
    /// </summary>
    public async Task CancelPendingNewItemAsync(FileSystemEntry entry)
    {
        if (!_pendingNewItemPaths.Remove(entry.FullPath))
        {
            return;
        }

        var isDirectory = entry.IsDirectory;
        try
        {
            var deleted = await Task.Run(() =>
            {
                if (isDirectory)
                {
                    if (!Directory.Exists(entry.FullPath))
                    {
                        return false;
                    }

                    // ダイアログ表示中に内容が追加されていた場合は IOException になり、誤削除しない。
                    Directory.Delete(entry.FullPath);
                    return true;
                }

                var file = new FileInfo(entry.FullPath);
                if (!file.Exists || file.Length != 0)
                {
                    return false;
                }

                file.Delete();
                return true;
            }, _lifetimeCts.Token);
            if (!deleted)
            {
                return;
            }

            FileUndoService.ForgetCreatedPath(entry.FullPath);
            Logger.Log($"名前の入力が取り消されたため、新規作成した項目を削除しました: {entry.FullPath}");
            await ReloadAfterOperationAsync();
        }
        catch (OperationCanceledException)
        {
            // タブ破棄時は正常終了。
        }
        catch (Exception ex)
        {
            Logger.LogException($"新規作成を取り消せませんでした: {entry.FullPath}", ex);
            SetStatus(isDirectory ? "Text.New.UndoFailed" : "Text.New.FileUndoFailed", ex.Message);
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
    /// <returns>開けなかった理由。開けたら null。</returns>
    public string? OpenFolderInExplorer(string? path)
    {
        try
        {
            TrustedProcessLauncher.Start(
                "explorer.exe",
                path is null ? [] : [path],
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            return null;
        }
        catch (Exception ex)
        {
            Logger.LogException($"エクスプローラーを開けませんでした: {path ?? "PC"}", ex);
            SetStatus("Text.Launch.ExplorerFailed", ex.Message);
            return ex.Message;
        }
    }

    private static string GetUniquePath(string directory, string baseName, string extension = "")
    {
        var candidate = Path.Combine(directory, baseName + extension);
        var i = 2;
        while (File.Exists(candidate) || Directory.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{baseName} ({i}){extension}");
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

    /// <summary>操作を始めた時点の選択と操作対象のパス。処理中に利用者が別の項目を選んだかの判定に使う。</summary>
    private HashSet<string> CaptureSelectionPaths(IEnumerable<string> targets)
    {
        _userClearedSelection = false;
        var paths = new HashSet<string>(targets, WindowsPathIdentity.Instance);
        paths.UnionWith(_selection.Select(e => e.FullPath));
        if (SelectedEntry is { } anchor)
        {
            paths.Add(anchor.FullPath);
        }

        return paths;
    }

    /// <summary>利用者が、控えたパス以外の項目を選んでいるか、選択をすべて外したか。ギャラリーの読み直しが自動で選んだ項目は数えない。</summary>
    private bool HasSelectionOutside(HashSet<string> paths)
        => _selection.Exists(e => !paths.Contains(e.FullPath) && !IsAutoSelected(e))
           || (SelectedEntry is { } anchor && !paths.Contains(anchor.FullPath) && !IsAutoSelected(anchor))
           || (_userClearedSelection && _selection.Count == 0 && SelectedEntry is null);

    /// <summary>ギャラリーは常に 1 枚を表示するので、選択が無ければ先頭を選び、自動で選んだことを記録する。</summary>
    private void SelectFirstForGallery()
    {
        if (SelectedEntry is null)
        {
            SelectedEntry = Entries.FirstOrDefault();
            _autoSelectedEntry = SelectedEntry;
        }
    }

    private bool IsAutoSelected(FileSystemEntry? entry)
        => entry is not null && ReferenceEquals(entry, _autoSelectedEntry);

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

    /// <summary>
    /// ファイル操作の結果を一覧へ出す。場所は変えないので、利用者が始めた移動やアドレスバーの入力は打ち消さず、
    /// 別のフォルダーの読み込み中は譲る（移動に失敗したときに読み直す）。戻った時点で一覧が新しいとは限らない。
    /// </summary>
    /// <param name="keepTypedSearch">アドレスバーへ打っている語の検索を続けるか。続けたときは <see cref="SearchText"/> が
    /// 空にならず、一覧は検索結果のままなので、呼び出し側は項目を選ばない。</param>
    internal Task ReloadAfterOperationAsync(bool keepTypedSearch = true)
        => NavigateToCoreAsync(CurrentPath, record: false, allowPinnedPathUpdate: false, forceRefresh: false,
            afterOperation: true, keepTypedSearch: keepTypedSearch);

    private void ReloadAfterOperation() => _ = ReloadAfterOperationAsync();

    /// <summary>操作の結果をまだ反映していなければ、消えた項目や変わる前の名前を検索結果に残さないよう、同じ語で探し直す。</summary>
    private void SearchAgainAfterOperation()
    {
        if (!_operationReloadPending) return;
        _ = SearchRecursiveAsync(redoAfterOperation: true);
    }

    /// <summary>操作の後の読み直しを待ったあと、成功の表示を出してよいか。読み直しの失敗や、
    /// 待つ間に移った先のフォルダーの表示は消さない。</summary>
    private bool CanShowResultOver(string folder)
        => !_lastListLoadFailed && WindowsPathIdentity.Instance.Equals(CurrentPath, folder);

    /// <summary>
    /// パンくずのセグメントクリックで移動する。上の階層へ移ったときは「上へ」と同じく、
    /// 通ってきたフォルダーを選択して一覧の中央へ出す（エクスプローラーと同じ）。
    /// </summary>
    [RelayCommand]
    private void NavigateToPath(string path)
        => _ = NavigateToBreadcrumbAsync(path);

    internal async Task NavigateToBreadcrumbAsync(string path)
    {
        // 移動するとパンくずが作り直されるので、通ってきた子は先に控える。
        var child = Breadcrumbs.SkipWhile(segment => segment.Path != path).Skip(1).FirstOrDefault()?.Path;
        await NavigateToAsync(path);
        if (child is not null && WindowsPathIdentity.Instance.Equals(CurrentPath, path))
        {
            RevealEntry(child, center: true);
        }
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
            _destinationGeneration++;
            SetHistoryNavigationOwner(null);
            SetListLoadState(loading: false, failed: _lastListLoadFailed);
            // 打ち切った移動は失敗の処理を通らないので、見送っていた変更をここで一覧へ出す。
            HasSkippedChanges |= _changesSkippedBeforeLoad;
            _changesSkippedBeforeLoad = false;
            if (SearchText.Length > 0)
            {
                SearchAgainAfterOperation();
            }
            else if (HasSkippedChanges)
            {
                ReloadForExternalChange();
            }
        }
        _back.Clear();
        _forward.Clear();
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void CloseSelf() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
