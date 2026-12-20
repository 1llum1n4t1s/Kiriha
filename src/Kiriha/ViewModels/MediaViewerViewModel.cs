using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

/// <summary>
/// 画像・動画を別ウィンドウで見るビューアー（<see cref="Views.MediaViewerWindow"/>）の ViewModel。
/// 操作と機能は Windows のフォトに合わせてある（前後送り・カーソル位置を基点にした拡大縮小・
/// 実寸表示・無劣化回転・削除・コピー・画像情報パネル・フィルムストリップ・スライドショー・動画再生）。
///
/// ギャラリー（<see cref="TabViewModel"/>）の流用はしない。ギャラリーの XAML は MainWindow の
/// ViewModel に依存し、動画の描画フレームも常にメインウィンドウから取るため、別ウィンドウへ
/// 持ち出すと壊れる。ガンマ・ML 超解像・先読みは持たない。
/// </summary>
internal sealed partial class MediaViewerViewModel : ObservableObject, IDisposable
{
    /// <summary>スライドショーで画像を 1 枚見せる秒数。</summary>
    public const double SlideshowIntervalSeconds = 5;

    /// <summary>ボタン・キーでの 1 段階の拡大縮小の倍率。</summary>
    private const double ZoomStepRatio = 1.25;

    /// <summary>通知（コピーした・回転できなかったなど）を出しておく時間。</summary>
    private static readonly TimeSpan NoticeDuration = TimeSpan.FromSeconds(3);

    /// <summary>拡大率の下限。</summary>
    public const double ZoomMinimum = TabViewModel.GalleryZoomMinimum;

    /// <summary>拡大率の上限。</summary>
    public const double ZoomMaximum = TabViewModel.GalleryZoomMaximum;

    /// <summary>シェルのコーデックへ頼む現像サイズ（ギャラリーと同じ外接矩形）。</summary>
    private const int ShellDecodeSize = 2560;

    private readonly Action<Action<TimeSpan>> _requestAnimationFrame;

    private List<FileSystemEntry> _items = [];
    private int _index = -1;
    private bool _disposed;

    /// <summary>読み込みの世代。ファイルを切り替えるたびに作り直し、古い結果を捨てる。</summary>
    private CancellationTokenSource? _loadCts;

    // 「中心へ寄せる → 拡大 → 戻す＋パン」の順に組む（TabViewModel.ApplyGalleryTransform と同じ形）
    // 動画の表示だけの回転は「中心へ寄せる」の直後に挟む（中心まわりに回してから拡大する）
    private readonly TranslateTransform _center = new();
    private readonly RotateTransform _rotate = new();
    private readonly ScaleTransform _scale = new();
    private readonly TranslateTransform _pan = new();
    private Size _viewport;
    private double _scaling = 1.0;
    private double _panX;
    private double _panY;

    /// <param name="requestAnimationFrame">
    /// 描画フレームごとに 1 回だけ呼ばれるコールバックの登録。ビューアー自身のウィンドウ
    /// （<c>TopLevel.RequestAnimationFrame</c>）を渡す。動画のフレーム取り出しはこの描画に同期させる。
    /// </param>
    public MediaViewerViewModel(Action<Action<TimeSpan>> requestAnimationFrame)
    {
        _requestAnimationFrame = requestAnimationFrame;
        ImageTransform = new TransformGroup { Children = { _center, _rotate, _scale, _pan } };
    }

    // ===== 表示対象と前後送り =====

    /// <summary>
    /// 開いた時点の一覧から、ビューアーで送れる項目（フォルダーを除く画像・動画）を表示順のまま作る。
    /// </summary>
    /// <returns>項目と、<paramref name="current"/> の位置（一覧に無ければ末尾へ足して指す）。</returns>
    public static (List<FileSystemEntry> Items, int Index) BuildItems(
        IEnumerable<FileSystemEntry> entries, FileSystemEntry current)
    {
        var items = entries
            .Where(e => !e.IsDirectory
                        && (TabViewModel.IsGalleryImage(e.FullPath) || TabViewModel.IsGalleryVideo(e.FullPath)))
            .ToList();
        var index = items.FindIndex(e => string.Equals(e.FullPath, current.FullPath, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            items.Add(current);
            index = items.Count - 1;
        }

        return (items, index);
    }

    /// <summary>送り先の一覧と、いま表示する位置を差し替える（ウィンドウの使い回し）。</summary>
    public void Load(IReadOnlyList<FileSystemEntry> items, int index)
    {
        _items = [.. items];
        if (_items.Count == 0)
        {
            return;
        }

        RebuildThumbs();
        _index = Math.Clamp(index, 0, _items.Count - 1);
        OnPropertyChanged(nameof(Count));
        ShowCurrent();
    }

    /// <summary>送り先の件数。</summary>
    public int Count => _items.Count;

    /// <summary>
    /// いま表示している位置（0 始まり。何も開いていなければ -1）。
    /// 代入するとその位置へ移る（フィルムストリップの選択と双方向に結ぶため。範囲外・現在位置は無視する）。
    /// </summary>
    public int Index
    {
        get => _index;
        set
        {
            if (value < 0 || value >= _items.Count || value == _index)
            {
                return;
            }

            _index = value;
            ShowCurrent();
        }
    }

    /// <summary>いま表示しているファイル。</summary>
    public FileSystemEntry? Current => _index >= 0 && _index < _items.Count ? _items[_index] : null;

    /// <summary>前へ送れるか。</summary>
    public bool CanMovePrevious => _index > 0;

    /// <summary>次へ送れるか。</summary>
    public bool CanMoveNext => _index >= 0 && _index < _items.Count - 1;

    /// <summary>ツールバーに出す「3 / 25」形式の位置表示。</summary>
    public string PositionText => _index < 0 ? "" : $"{_index + 1} / {_items.Count}";

    /// <summary>ウィンドウタイトル（ファイル名のみ）。</summary>
    [ObservableProperty]
    private string _title = "";

    /// <summary>表示するファイルが切り替わった（スライドショーの待ち時間の数え直しなどに使う）。</summary>
    public event EventHandler? Navigated;

    /// <summary>ファイルを回転・削除した（メイン側の一覧を読み直してもらうための通知）。</summary>
    public event EventHandler? FilesChanged;

    /// <summary>送り先が 1 件も無くなった（最後の 1 件を削除した）。ウィンドウは閉じる。</summary>
    public event EventHandler? BecameEmpty;

    /// <summary>動画を最後まで再生した（スライドショーが次へ進む合図）。</summary>
    public event EventHandler? VideoEnded;

    /// <summary>前後へ <paramref name="delta"/> 件ぶん送る。端で止まり、動かなかったら false。</summary>
    public bool Move(int delta)
    {
        if (_items.Count == 0 || delta == 0)
        {
            return false;
        }

        var next = Math.Clamp(_index + delta, 0, _items.Count - 1);
        if (next == _index)
        {
            return false;
        }

        _index = next;
        ShowCurrent();
        return true;
    }

    /// <summary>先頭（<paramref name="last"/> が true なら末尾）へ移る。</summary>
    public bool MoveToEdge(bool last) => Move(last ? _items.Count : -_items.Count);

    /// <summary>スライドショー用。末尾の次は先頭へ戻る。</summary>
    public void MoveWrapped()
    {
        if (_items.Count <= 1)
        {
            return;
        }

        _index = (_index + 1) % _items.Count;
        ShowCurrent();
    }

    [RelayCommand]
    private void MovePrevious() => Move(-1);

    [RelayCommand]
    private void MoveNext() => Move(1);

    private void ShowCurrent()
    {
        if (Current is not { } entry)
        {
            return;
        }

        Title = entry.Name;
        OnPropertyChanged(nameof(Index));
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(CanMovePrevious));
        OnPropertyChanged(nameof(CanMoveNext));

        // ファイルが変わったらズーム・パン・動画の表示状態を初期化する
        ResetZoom();
        IsCannotDisplay = false;

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        var isVideo = TabViewModel.IsGalleryVideo(entry.FullPath);
        // 静止画は無劣化回転（保存あり）、動画は表示だけの回転。どちらもボタンは同じ。
        CanRotate = isVideo || ImageRotationService.CanRotate(Path.GetExtension(entry.FullPath), entry.Size);

        if (isVideo)
        {
            ClearImage();
            StartVideo(entry);
        }
        else
        {
            StopVideo();
            _ = LoadImageAsync(entry, cts);
        }

        if (IsInfoVisible)
        {
            _ = LoadMetadataAsync();
        }

        Navigated?.Invoke(this, EventArgs.Empty);
    }

    // ===== 静止画 =====

    /// <summary>表示中の静止画。デコードできなかったら null。</summary>
    [ObservableProperty]
    private Bitmap? _previewBitmap;

    /// <summary>画像をデコードできなかった（<c>Text.Viewer.CannotDisplay</c> を出す）。</summary>
    [ObservableProperty]
    private bool _isCannotDisplay;

    partial void OnPreviewBitmapChanged(Bitmap? value)
    {
        // 実寸に対する割合は画像の大きさで決まる。はみ出し量の上限も変わるので変換を掛け直す
        ApplyTransform();
        OnPropertyChanged(nameof(ZoomText));
    }

    private void ClearImage()
    {
        var old = PreviewBitmap;
        PreviewBitmap = null;
        old?.Dispose();
    }

    private async Task LoadImageAsync(FileSystemEntry entry, CancellationTokenSource cts)
    {
        var token = cts.Token;
        Bitmap? bitmap;
        try
        {
            bitmap = await Task.Run(() => DecodeImage(entry, token));
        }
        catch (Exception ex)
        {
            Logger.Log($"ビューアーの画像読み込みに失敗しました: {entry.FullPath} ({ex.GetType().Name}: {ex.Message})", LogLevel.Debug);
            bitmap = null;
        }

        // 待っている間にファイルが変わった・閉じられた場合は、古い結果を捨てる
        if (_disposed || token.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
        {
            bitmap?.Dispose();
            return;
        }

        var old = PreviewBitmap;
        PreviewBitmap = bitmap;
        IsCannotDisplay = bitmap is null;
        old?.Dispose();
    }

    /// <summary>
    /// 1 枚を元の解像度でデコードする（画素数の上限は 16M まで。Exif の向きは内部で反映）。
    /// RAW・新世代フォーマットはシェルのコーデックに現像してもらう。鮮鋭化が ON なら元解像度のまま掛け、
    /// ガンマは掛けない（ガンマはギャラリーと共有する設定で、ビューアーから動かすと干渉するため）。
    /// </summary>
    private static Bitmap? DecodeImage(FileSystemEntry entry, CancellationToken token)
    {
        if (!TabViewModel.IsPreviewableImage(entry))
        {
            return null;
        }

        var path = entry.FullPath;
        Bitmap? bitmap;
        if (TabViewModel.IsShellDecodedImage(Path.GetExtension(path).ToLowerInvariant()))
        {
            // シェル呼び出しはキャンセルを受け付けないので、戻ってから世代を確認して捨てる
            bitmap = ShellThumbnailService.WaitForThumbnail(path, ShellDecodeSize, token);
            if (token.IsCancellationRequested)
            {
                bitmap?.Dispose();
                return null;
            }
        }
        else
        {
            bitmap = ImageDecodeService.TryDecodeToWidth(path, int.MaxValue, token, sharpen: false, fitToPixelLimit: true);
        }

        if (bitmap is null || token.IsCancellationRequested)
        {
            bitmap?.Dispose();
            return null;
        }

        return ContrastAdaptiveSharpenService.Enabled ? ContrastAdaptiveSharpenService.Apply(bitmap) : bitmap;
    }

    // ===== 拡大縮小・パン =====

    /// <summary>画像へ掛ける拡大・平行移動。RenderTransform は DataContext を継承しないので、
    /// Transform をまるごと公開してバインドする。</summary>
    public Transform ImageTransform { get; }

    [ObservableProperty]
    private double _zoom = 1.0;

    partial void OnZoomChanged(double value)
    {
        var clamped = Math.Clamp(value, ZoomMinimum, ZoomMaximum);
        if (Math.Abs(clamped - value) > double.Epsilon)
        {
            Zoom = clamped;
            return;
        }

        // 縮小側へ戻したら、はみ出しを見るための移動量は意味を失うので戻す
        if (clamped <= 1.0)
        {
            _panX = 0;
            _panY = 0;
        }

        ApplyTransform();
        OnPropertyChanged(nameof(IsZoomed));
        OnPropertyChanged(nameof(ZoomText));
        OnPropertyChanged(nameof(CanResetZoom));
    }

    /// <summary>
    /// 表示中の倍率（実寸に対する割合。フォトと同じく、画像の 1 画素が画面の 1 画素のとき 100%）。
    /// 内部の <see cref="Zoom"/> は「ウィンドウに収めた状態」を 1.0 とする相対値なので、
    /// 収めたときの縮尺とモニターの拡大率を掛けて実寸の割合へ直す。
    /// </summary>
    public string ZoomText => $"{Zoom * FitScale() * _scaling * 100:0}%";

    /// <summary>ウィンドウに収めた状態（<see cref="Zoom"/> = 1.0）から動いている（＝「収める」に意味がある）。</summary>
    public bool CanResetZoom => Math.Abs(Zoom - 1.0) > 0.005 || _panX != 0 || _panY != 0 || DisplayRotation != 0;

    /// <summary>表示だけの回転角（0 / 90 / 180 / 270）。動画はファイルを書き換えず、ここだけを回す。</summary>
    [ObservableProperty]
    private double _displayRotation;

    partial void OnDisplayRotationChanged(double value)
    {
        ApplyTransform();
        OnPropertyChanged(nameof(ZoomText));
        OnPropertyChanged(nameof(CanResetZoom));
    }

    /// <summary>回した結果、縦横が入れ替わっている（90 度・270 度）。</summary>
    private bool IsQuarterTurned => DisplayRotation % 180 != 0;

    /// <summary>
    /// 90 度・270 度回転したときに、回った映像が表示領域へ収まるよう掛ける補正倍率（動画のみ）。
    /// 回転は表示領域と同じ大きさのパネルごと回すため、補正しないと横長の映像を縦にしたときに
    /// 左右がはみ出す。等倍時に実際に描かれている大きさ（Uniform で収めた結果）から算出する。
    /// </summary>
    private double RotationFitScale()
    {
        var content = ContentSize;
        if (!IsVideoPreview || !IsQuarterTurned
            || content.Width <= 0 || content.Height <= 0 || _viewport.Width <= 0 || _viewport.Height <= 0)
        {
            return 1.0;
        }

        var fit = Math.Min(_viewport.Width / content.Width, _viewport.Height / content.Height);
        return Math.Min(_viewport.Width / (content.Height * fit), _viewport.Height / (content.Width * fit));
    }

    /// <summary>収めた状態より拡大されている（ドラッグでの移動を受け付ける）。</summary>
    public bool IsZoomed => Zoom > 1.0;

    /// <summary>ホイールやスライダーからの相対ズーム（表示領域の中心を基点にする）。</summary>
    public void ZoomBy(double delta) => Zoom = Math.Clamp(Zoom + delta, ZoomMinimum, ZoomMaximum);

    /// <summary>
    /// <paramref name="anchor"/>（表示領域内の座標）の下にある画素を動かさずに、倍率を <paramref name="newZoom"/> にする。
    /// ホイール・ダブルクリックで、カーソルの指す所を拡大するための基点移動。
    /// </summary>
    public void ZoomAt(double newZoom, Point anchor)
    {
        newZoom = Math.Clamp(newZoom, ZoomMinimum, ZoomMaximum);
        var old = Zoom;
        if (Math.Abs(newZoom - old) < 1e-9)
        {
            return;
        }

        // 変換は p → (p - c) * z + c + pan。anchor の下の画素 u が新しい倍率でも anchor に残るよう pan を解く。
        var qx = anchor.X - _viewport.Width / 2;
        var qy = anchor.Y - _viewport.Height / 2;
        var ratio = newZoom / old;
        _panX = qx - (qx - _panX) * ratio;
        _panY = qy - (qy - _panY) * ratio;
        Zoom = newZoom;
    }

    /// <summary>ボタン・キーでの 1 段階の拡大縮小（表示領域の中心を基点にする）。</summary>
    public void ZoomStep(bool zoomIn)
        => ZoomAt(zoomIn ? Zoom * ZoomStepRatio : Zoom / ZoomStepRatio, new Point(_viewport.Width / 2, _viewport.Height / 2));

    [RelayCommand]
    private void ZoomIn() => ZoomStep(true);

    [RelayCommand]
    private void ZoomOut() => ZoomStep(false);

    /// <summary>実寸（画像の 1 画素＝画面の 1 画素）にしたときの <see cref="Zoom"/>。大きさが分からなければ 1.0。</summary>
    public double ActualSizeZoom()
    {
        var fit = FitScale();
        return fit <= 0 || _scaling <= 0 ? 1.0 : Math.Clamp(1.0 / _scaling / fit, ZoomMinimum, ZoomMaximum);
    }

    /// <summary>
    /// ダブルクリックでの切り替え。収めた状態なら <paramref name="anchor"/> を基点に実寸へ拡大し、
    /// それ以外なら収めた状態へ戻す。画像が小さく実寸でも収めた状態とほぼ同じ大きさになるときは 2 倍にする。
    /// </summary>
    public void ToggleActualSize(Point anchor)
    {
        if (CanResetZoom)
        {
            ResetZoom();
            return;
        }

        var target = ActualSizeZoom();
        ZoomAt(target > 1.05 ? target : 2.0, anchor);
    }

    /// <summary>実寸にする（Ctrl+1）。表示領域の中心を基点にする。</summary>
    public void ZoomToActualSize()
        => ZoomAt(ActualSizeZoom(), new Point(_viewport.Width / 2, _viewport.Height / 2));

    /// <summary>拡大中に画像をドラッグで動かす。</summary>
    public void PanBy(double deltaX, double deltaY)
    {
        if (!IsZoomed)
        {
            return;
        }

        _panX += deltaX;
        _panY += deltaY;
        ApplyTransform();
        OnPropertyChanged(nameof(CanResetZoom));
    }

    /// <summary>拡大率と移動量を初期状態（ウィンドウに収めた状態）へ戻す。</summary>
    [RelayCommand]
    public void ResetZoom()
    {
        _panX = 0;
        _panY = 0;
        DisplayRotation = 0;
        Zoom = 1.0;
        ApplyTransform();
        OnPropertyChanged(nameof(CanResetZoom));
    }

    /// <summary>画像領域の大きさとモニターの拡大率を流し込む（拡大の基準点を領域の中心に置くため）。</summary>
    public void SetViewport(Size size, double scaling)
    {
        _viewport = size;
        _scaling = scaling > 0 ? scaling : 1.0;
        ApplyTransform();
        OnPropertyChanged(nameof(ZoomText));
    }

    /// <summary>表示している画像・映像の画素数（未表示なら 0）。</summary>
    private Size ContentSize
        => VideoFrame is { } frame && IsVideoPreview
            ? new Size(frame.Size.Width, frame.Size.Height)
            : PreviewBitmap is { } bitmap ? new Size(bitmap.PixelSize.Width, bitmap.PixelSize.Height) : default;

    /// <summary>
    /// 収めた状態（<see cref="Zoom"/> = 1.0）で、画像の 1 画素が何 DIP に描かれているか。
    /// 静止画は <c>StretchDirection=DownOnly</c> なので等倍より大きくならない。動画は領域いっぱいに合わせる。
    /// </summary>
    private double FitScale()
    {
        var content = ContentSize;
        if (content.Width <= 0 || content.Height <= 0 || _viewport.Width <= 0 || _viewport.Height <= 0)
        {
            return 1.0;
        }

        var fit = Math.Min(_viewport.Width / content.Width, _viewport.Height / content.Height);
        return IsVideoPreview ? fit * RotationFitScale() : Math.Min(fit, 1.0);
    }

    private void ApplyTransform()
    {
        var centerX = _viewport.Width / 2;
        var centerY = _viewport.Height / 2;

        // 画像が領域からはみ出した分より遠くへは動かさない（画像を画面の外へ放り出さない）
        var content = ContentSize;
        if (content.Width > 0 && content.Height > 0)
        {
            var fit = FitScale();
            // 90 度・270 度回っているときは、画面上の縦横が入れ替わる
            var shownWidth = IsQuarterTurned ? content.Height : content.Width;
            var shownHeight = IsQuarterTurned ? content.Width : content.Height;
            var maxX = Math.Max(0, (shownWidth * fit * Zoom - _viewport.Width) / 2);
            var maxY = Math.Max(0, (shownHeight * fit * Zoom - _viewport.Height) / 2);
            _panX = Math.Clamp(_panX, -maxX, maxX);
            _panY = Math.Clamp(_panY, -maxY, maxY);
        }

        var scale = Zoom * RotationFitScale();
        _center.X = -centerX;
        _center.Y = -centerY;
        _rotate.Angle = DisplayRotation;
        _scale.ScaleX = scale;
        _scale.ScaleY = scale;
        _pan.X = centerX + _panX;
        _pan.Y = centerY + _panY;
    }

    // ===== ウィンドウ状態 =====

    /// <summary>全画面表示中（ボタンの表示切替用。実際の切替はウィンドウが行う）。</summary>
    [ObservableProperty]
    private bool _isFullScreen;

    /// <summary>オーバーレイ（下のバー・左右ボタン）を出している間だけ true。
    /// マウスを動かしたときに起こし、止まったら引っ込める（タイマーはウィンドウが持つ）。</summary>
    [ObservableProperty]
    private bool _isOverlayVisible;

    // ===== 通知 =====

    private CancellationTokenSource? _noticeCts;

    /// <summary>画面に短く出す通知（コピーした・回転できなかったなど）。無ければ空。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    private string _notice = "";

    /// <summary>通知を出している間だけ true。</summary>
    public bool HasNotice => Notice.Length > 0;

    /// <summary>通知を出し、<see cref="NoticeDuration"/> 経ったら引っ込める（後から出した通知は消さない）。</summary>
    public async void ShowNotice(string message)
    {
        _noticeCts?.Cancel();
        var cts = new CancellationTokenSource();
        _noticeCts = cts;
        Notice = message;
        try
        {
            await Task.Delay(NoticeDuration, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!_disposed && ReferenceEquals(_noticeCts, cts))
        {
            Notice = "";
        }
    }

    // ===== 回転・削除・コピー =====

    /// <summary>表示中の静止画を無劣化で回転できるか（回転ボタンの活性制御）。</summary>
    [ObservableProperty]
    private bool _canRotate;

    private bool _fileBusy;

    [RelayCommand]
    private Task RotateLeft() => RotateAsync(clockwise: false);

    [RelayCommand]
    private Task RotateRight() => RotateAsync(clockwise: true);

    /// <summary>
    /// 静止画を無劣化で回転して保存し、表示を読み直す（JPEG / TIFF は Exif の向きだけ、PNG は画素の並べ替えと再圧縮。
    /// ギャラリーと同じ <see cref="ImageRotationService"/>）。同じ画像をほかのタブ・ビューアーが回している間は何もしない。
    /// </summary>
    public async Task RotateAsync(bool clockwise)
    {
        if (!CanRotate || _fileBusy || Current is not { } entry)
        {
            return;
        }

        // 動画は無劣化での回転保存ができない（再エンコードになる）ので、見た目だけ回す。
        if (TabViewModel.IsGalleryVideo(entry.FullPath))
        {
            DisplayRotation = (DisplayRotation + (clockwise ? 90 : 270)) % 360;
            return;
        }

        var path = entry.FullPath;
        if (!TabViewModel.RotatingPaths.TryAdd(path, 0))
        {
            return;
        }

        _fileBusy = true;
        bool rotated;
        try
        {
            var work = Task.Run(() => ImageRotationService.TryRotate(path, clockwise));
            rotated = await TabViewModel.WaitForRotationCompletionAsync(
                work,
                TimeSpan.FromSeconds(60),
                () => Logger.Log($"画像の回転に時間がかかっています（ファイルがロックされている可能性）: {path}", LogLevel.Warning));
        }
        finally
        {
            TabViewModel.RotatingPaths.TryRemove(path, out _);
            _fileBusy = false;
        }

        if (_disposed)
        {
            return;
        }

        if (!rotated)
        {
            ShowNotice(LocalizationService.Text("Text.Gallery.RotateFailed"));
            return;
        }

        FilesChanged?.Invoke(this, EventArgs.Empty);

        // 回している間に別のファイルへ移っていたら、いま出ている画像は触らない
        // フィルムストリップの縮小画像は、移っていても古い向きのまま残さないよう取り直す
        Thumbs.FirstOrDefault(t => ReferenceEquals(t.Entry, entry))?.Reset();
        if (ReferenceEquals(Current, entry))
        {
            ShowCurrent();
        }
    }

    /// <summary>
    /// 表示中のファイルをごみ箱へ送り（Ctrl+Z で戻せるよう履歴に積む）、次のファイルを出す。
    /// 流れはファイル一覧の削除と同じ <see cref="DeleteWorkflow.DeleteWithPermanentFallbackAsync"/>。
    /// 再生中の動画はファイルを掴んでいるので、先に止める（消せなかったら読み直して再生へ戻す）。
    /// </summary>
    [RelayCommand]
    public async Task DeleteCurrentAsync()
    {
        if (_fileBusy || Current is not { } entry)
        {
            return;
        }

        _fileBusy = true;
        try
        {
            var path = entry.FullPath;
            var wasVideo = IsVideoPreview;
            if (wasVideo)
            {
                StopVideo();
            }

            var recycled = new List<RecycledItem>();
            var (result, _) = await DeleteWorkflow.DeleteWithPermanentFallbackAsync([path], false, recycled);
            FileUndoService.RecordDeleted(recycled);
            if (_disposed)
            {
                return;
            }

            if (result.IsSuccess || !File.Exists(path))
            {
                RemoveEntry(entry);
                return;
            }

            // 消せなかった・取り消した。止めた動画は頭から出し直す
            if (wasVideo && ReferenceEquals(Current, entry))
            {
                ShowCurrent();
            }

            if (!result.IsCancelled)
            {
                ShowNotice(LocalizationService.Text("Text.Op.DeleteFailed", DeleteWorkflow.FormatOpError(result.NativeErrorCode)));
            }
        }
        finally
        {
            _fileBusy = false;
        }
    }

    /// <summary>シェルのメニューなど、外部の操作の前に動画を止めてファイルの掴みを解く（止めたら true）。</summary>
    public bool ReleaseVideoForExternalOperation()
    {
        if (!IsVideoPreview)
        {
            return false;
        }

        StopVideo();
        return true;
    }

    /// <summary><see cref="ReleaseVideoForExternalOperation"/> で止めた動画を、頭から出し直す。</summary>
    public void ReloadCurrent()
    {
        if (!_disposed && Current is not null)
        {
            ShowCurrent();
        }
    }

    /// <summary>シェルのメニューなどで、表示中のファイルが消えていたら送り先から外す。</summary>
    public void RemoveCurrentIfMissing()
    {
        if (Current is { } entry && !File.Exists(entry.FullPath))
        {
            RemoveEntry(entry);
        }
    }

    private void RemoveEntry(FileSystemEntry entry)
    {
        var position = _items.IndexOf(entry);
        if (position < 0)
        {
            return;
        }

        _items.RemoveAt(position);
        if (position < Thumbs.Count)
        {
            Thumbs[position].Dispose();
            Thumbs.RemoveAt(position);
        }

        OnPropertyChanged(nameof(Count));
        FilesChanged?.Invoke(this, EventArgs.Empty);

        if (_items.Count == 0)
        {
            _index = -1;
            StopVideo();
            ClearImage();
            BecameEmpty?.Invoke(this, EventArgs.Empty);
            return;
        }

        // 待っている間に別のファイルへ移っていたら、いま見ているファイルは動かさない
        if (position < _index)
        {
            _index--;
            OnPropertyChanged(nameof(Index));
            OnPropertyChanged(nameof(PositionText));
            return;
        }

        if (position > _index)
        {
            OnPropertyChanged(nameof(PositionText));
            return;
        }

        // 消した位置にあとのファイルが繰り上がる。末尾を消したときは 1 つ前を出す
        _index = Math.Min(position, _items.Count - 1);
        ShowCurrent();
    }

    /// <summary>表示中のファイルをクリップボードへコピーする（エクスプローラーへ貼り付けられる）。</summary>
    [RelayCommand]
    public void CopyCurrent()
    {
        if (Current is not { } entry)
        {
            return;
        }

        ShowNotice(ClipboardFileService.SetFiles([entry.FullPath], cut: false)
            ? LocalizationService.Text("Text.Op.Copied", 1)
            : LocalizationService.Text("Text.Clipboard.WriteFailed"));
    }

    // ===== 画像情報 =====

    /// <summary>右側の画像情報パネルの項目（Exif・寸法・サイズなど。ギャラリーと同じ <see cref="ImageMetadataService"/>）。</summary>
    public ObservableCollection<GalleryMetadataItem> Metadata { get; } = [];

    /// <summary>パネルを出している間 true。</summary>
    [ObservableProperty]
    private bool _isInfoVisible;

    /// <summary>情報が 1 件も取れなかった（「情報なし」の案内を出す）。</summary>
    [ObservableProperty]
    private bool _metadataEmpty;

    private CancellationTokenSource? _metadataCts;

    partial void OnIsInfoVisibleChanged(bool value)
    {
        if (value)
        {
            _ = LoadMetadataAsync();
        }
        else
        {
            _metadataCts?.Cancel();
        }
    }

    private async Task LoadMetadataAsync()
    {
        _metadataCts?.Cancel();
        var cts = new CancellationTokenSource();
        _metadataCts = cts;
        Metadata.Clear();
        MetadataEmpty = false;

        if (Current is not { } entry)
        {
            return;
        }

        var path = entry.FullPath;
        List<(string Label, string Value)> items;
        try
        {
            items = await Task.Run(() => ImageMetadataService.Read(path), cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Log($"ビューアーの画像情報の取得に失敗しました: {ex.Message}", LogLevel.Debug);
            return;
        }

        // 取得中にファイルが変わった・閉じられた場合は捨てる
        if (_disposed || cts.IsCancellationRequested || !ReferenceEquals(_metadataCts, cts))
        {
            return;
        }

        foreach (var (label, value) in items)
        {
            Metadata.Add(new GalleryMetadataItem(label, value));
        }

        MetadataEmpty = Metadata.Count == 0;
    }

    // ===== フィルムストリップ =====

    /// <summary>下に並べるサムネイル（<see cref="Index"/> と同じ並び）。</summary>
    public ObservableCollection<ViewerThumb> Thumbs { get; } = [];

    /// <summary>フィルムストリップを出している間 true。</summary>
    [ObservableProperty]
    private bool _isFilmstripVisible;

    private void RebuildThumbs()
    {
        foreach (var thumb in Thumbs)
        {
            thumb.Dispose();
        }

        Thumbs.Clear();
        foreach (var entry in _items)
        {
            Thumbs.Add(new ViewerThumb(entry));
        }
    }

    // ===== スライドショー =====

    /// <summary>スライドショー中（待ち時間のタイマーと全画面はウィンドウが持つ）。</summary>
    [ObservableProperty]
    private bool _isSlideshow;

    // ===== 動画 =====
    //
    // 操作一式と作り方は TabViewModel の動画再生（StartVideo / OnVideoSessionChanged /
    // OnVideoAnimationFrame）と同じ。音量・ミュート・ループ・速度は全タブ共通の静的な値を共有する。

    private VideoPlaybackSession? _video;
    private bool _videoStarted;
    private bool _suppressSeek;
    private long _lastVideoUiSync;

    /// <summary>フレーム取り出しループの世代。止めて再開するときに古いループが残らないようにする。</summary>
    private int _pumpGeneration;

    private bool _pumpActive;

    [ObservableProperty]
    private bool _isVideoPreview;

    [ObservableProperty]
    private bool _isVideoUnavailable;

    [ObservableProperty]
    private VideoFrame? _videoFrame;

    partial void OnVideoFrameChanged(VideoFrame? oldValue, VideoFrame? newValue)
    {
        // 毎フレーム呼ばれるので、映像の大きさが変わった（最初の 1 枚を含む）ときだけ倍率の文字を更新する
        if ((oldValue?.Size ?? default) != (newValue?.Size ?? default))
        {
            ApplyTransform();
            OnPropertyChanged(nameof(ZoomText));
        }
    }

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
        get => TabViewModel.SharedVideoVolume;
        set
        {
            var clamped = Math.Clamp(value, 0, 1);
            if (Math.Abs(clamped - TabViewModel.SharedVideoVolume) < 0.0001) return;
            TabViewModel.SharedVideoVolume = clamped;
            _video?.SetVolume(clamped);
            OnPropertyChanged();
        }
    }

    public bool IsVideoMuted
    {
        get => TabViewModel.SharedVideoMuted;
        set
        {
            if (TabViewModel.SharedVideoMuted == value) return;
            TabViewModel.SharedVideoMuted = value;
            _video?.SetMuted(value);
            OnPropertyChanged();
        }
    }

    public bool IsVideoLooping
    {
        get => TabViewModel.SharedVideoLooping;
        set
        {
            if (TabViewModel.SharedVideoLooping == value) return;
            TabViewModel.SharedVideoLooping = value;
            _video?.SetLoop(value);
            OnPropertyChanged();
        }
    }

    public double VideoRate
    {
        get => TabViewModel.SharedVideoRate;
        set
        {
            if (Math.Abs(TabViewModel.SharedVideoRate - value) < 0.0001) return;
            TabViewModel.SharedVideoRate = value;
            _video?.SetRate(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(VideoRateIndex));
        }
    }

    /// <summary>速度ドロップダウンの選択肢（表示文字列）。</summary>
    public IReadOnlyList<string> VideoRateOptions => TabViewModel.SharedVideoRateOptions;

    /// <summary>ドロップダウンで選択中の速度（<see cref="VideoRateOptions"/> の添字）。</summary>
    public int VideoRateIndex
    {
        get
        {
            var rates = TabViewModel.SharedVideoRates;
            for (var i = 0; i < rates.Count; i++)
            {
                if (Math.Abs(rates[i] - VideoRate) < 0.0001) return i;
            }

            for (var i = 0; i < rates.Count; i++)
            {
                if (Math.Abs(rates[i] - 1.0) < 0.0001) return i;
            }

            return 0;
        }
        set
        {
            var rates = TabViewModel.SharedVideoRates;
            if (value >= 0 && value < rates.Count)
            {
                VideoRate = rates[value];
            }
        }
    }

    /// <summary>再生 / 一時停止の切り替え（Space とボタンの両方から呼ぶ）。</summary>
    [RelayCommand]
    public void ToggleVideoPlayback()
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

    /// <summary>
    /// 一時停止中のコマ送り。<paramref name="direction"/> は -1 で戻る、+1 で進む。
    /// 動画を一時停止していて、コマ送りを行ったときだけ true を返す
    /// （呼び出し側は true のとき画像送りをしない）。
    /// </summary>
    public bool TryStepPausedVideoFrame(int direction)
    {
        if (!IsVideoPreview || _video is null || _video.IsPlaying)
        {
            return false;
        }

        SeekVideoBy(direction * TabViewModel.FrameStepSeconds);
        return true;
    }

    [RelayCommand]
    private void SeekVideoBackward() => SeekVideoBy(-TabViewModel.SeekStepSeconds);

    [RelayCommand]
    private void SeekVideoForward() => SeekVideoBy(TabViewModel.SeekStepSeconds);

    /// <summary>スライダー操作での明示シーク。タイマー由来の書き戻しでは走らせない。</summary>
    partial void OnVideoPositionSecondsChanged(double value)
    {
        if (_suppressSeek || _video is null) return;
        _video.Seek(value);
        VideoPositionText = TabViewModel.FormatDuration(value);
    }

    private void StartVideo(FileSystemEntry entry)
    {
        // セッション（＝Media Engine）は作り直さず、ソースだけ差し替える
        // （作り直すと前の engine の解放と競合して映像が出ないことがある。VideoPlaybackSession.Open 参照）。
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
        session.SetVolume(TabViewModel.SharedVideoVolume);
        session.SetMuted(TabViewModel.SharedVideoMuted);
        session.SetLoop(TabViewModel.SharedVideoLooping);

        StartVideoPump();
    }

    private void StopVideo()
    {
        // 先にフレーム取得ループを止める（世代を進めて、予約済みのコールバックも無効にする）
        _pumpActive = false;
        _pumpGeneration++;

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

    private void ResetVideoUiState()
    {
        VideoFrame = null;
        IsVideoPlaying = false;
        IsVideoUnavailable = false;
        _videoStarted = false;
        VideoDurationSeconds = 0;
        VideoDurationText = TabViewModel.FormatDuration(0);
        _suppressSeek = true;
        VideoPositionSeconds = 0;
        _suppressSeek = false;
        VideoPositionText = TabViewModel.FormatDuration(0);
    }

    private void StartVideoPump()
    {
        if (_pumpActive) return;
        _pumpActive = true;
        RequestVideoFrame();
    }

    private void RequestVideoFrame()
    {
        var generation = _pumpGeneration;
        _requestAnimationFrame(_ => OnVideoAnimationFrame(generation));
    }

    private void OnVideoAnimationFrame(int generation)
    {
        if (generation != _pumpGeneration || !_pumpActive || _video is null)
        {
            return;
        }

        if (_video.TryRenderNextFrame())
        {
            VideoFrame = _video.CurrentFrame;
        }

        // 再生位置は毎フレーム書き戻すとスライダーの再レイアウトが描画と競合するので 10Hz に間引く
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
        VideoPositionText = TabViewModel.FormatDuration(_video.Position);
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
            VideoDurationText = TabViewModel.FormatDuration(_video.Duration);
        }

        if (_video.State == VideoPlaybackState.Ready && !_videoStarted)
        {
            _videoStarted = true;
            _video.SetRate(TabViewModel.SharedVideoRate);
            _video.Play();
        }

        IsVideoPlaying = _video.IsPlaying;
    }

    private void OnVideoSessionEnded(object? sender, EventArgs e)
    {
        if (_video is null || !ReferenceEquals(sender, _video)) return;
        IsVideoPlaying = _video.IsPlaying;
        VideoEnded?.Invoke(this, EventArgs.Empty);
    }

    // ===== 後始末 =====

    /// <summary>
    /// ウィンドウを閉じるときの後始末。順序は、フレーム取得ループの停止 → イベント解除 →
    /// 動画セッションの破棄 → 読み込みのキャンセル → 表示中ビットマップの破棄。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _pumpActive = false;
        _pumpGeneration++;

        if (_video is not null)
        {
            _video.Changed -= OnVideoSessionChanged;
            _video.Ended -= OnVideoSessionEnded;
            _video.Dispose();
            _video = null;
        }

        _loadCts?.Cancel();
        _loadCts = null;
        _metadataCts?.Cancel();
        _noticeCts?.Cancel();

        foreach (var thumb in Thumbs)
        {
            thumb.Dispose();
        }

        Thumbs.Clear();

        var old = PreviewBitmap;
        PreviewBitmap = null;
        old?.Dispose();
    }
}

/// <summary>フィルムストリップの 1 コマ。画面に出たときに 1 度だけ、シェルからサムネイルを取る。</summary>
internal sealed partial class ViewerThumb : ObservableObject, IDisposable
{
    /// <summary>サムネイルの外接矩形（画素）。</summary>
    private const int ThumbSize = 160;

    /// <summary>同時に取りに行く数。画面にコマが一気に出ても、シェルを占有しないための上限。</summary>
    private static readonly SemaphoreSlim Gate = new(3);

    private bool _requested;
    private bool _disposed;

    /// <summary>コマが画面の外へ出た（コンテナーが別のコマへ使い回された）印。取得の順番待ちを終えた時点で
    /// 立っていれば取得を行わず、次に出たときに取り直す。</summary>
    private bool _offscreen;

    /// <summary>取り直しの世代。古い取得が後から終わっても、新しい結果を上書きしないための印。</summary>
    private int _generation;

    public ViewerThumb(FileSystemEntry entry) => Entry = entry;

    public FileSystemEntry Entry { get; }

    [ObservableProperty]
    private Bitmap? _thumbnail;

    /// <summary>まだ取っていなければ取りに行く（コマが実体化されたときに呼ぶ）。</summary>
    public async Task EnsureLoadedAsync()
    {
        // 順番待ちの最中に再び出たときは、そのまま取得を続けさせる
        _offscreen = false;
        if (_requested || _disposed)
        {
            return;
        }

        _requested = true;
        var generation = _generation;
        Bitmap? bitmap;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var isPending = false;
                await Gate.WaitAsync();
                try
                {
                    if (_disposed || generation != _generation)
                    {
                        return;
                    }

                    if (_offscreen)
                    {
                        // 順番待ちの間に画面の外へ出た。通り過ぎたコマの取得で止まったコマを待たせないよう取らず、次に出たときに取り直す。
                        _requested = false;
                        return;
                    }

                    bitmap = await Task.Run(() => ShellThumbnailService.TryGetThumbnail(Entry.FullPath, ThumbSize, out isPending));
                }
                finally
                {
                    Gate.Release();
                }

                if (!isPending)
                {
                    break;
                }

                // OneDrive などが取り寄せている間は、同時に取りに行く枠を空けて待ってから取り直す。
                if (ShellThumbnailService.GetPendingThumbnailRetryDelay(attempt) is not { } delay)
                {
                    // 待っても準備中のままなら、次に出たときに取り直す。
                    if (generation == _generation)
                    {
                        _requested = false;
                    }

                    return;
                }

                await Task.Delay(delay);
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"ビューアーのサムネイル取得に失敗しました: {Entry.FullPath} ({ex.GetType().Name}: {ex.Message})", LogLevel.Debug);
            return;
        }

        if (_disposed || generation != _generation)
        {
            bitmap?.Dispose();
            return;
        }

        var old = Thumbnail;
        Thumbnail = bitmap;
        old?.Dispose();
    }

    /// <summary>コマが画面の外へ出たとき（コンテナーが別のコマへ使い回されたとき）に呼ぶ。</summary>
    public void MarkOffscreen() => _offscreen = true;

    /// <summary>画像が書き換わったとき（回転）に、次に出たときもう一度取り直せるようにする。</summary>
    public void Reset()
    {
        var old = Thumbnail;
        Thumbnail = null;
        old?.Dispose();
        _generation++;
        _requested = false;
        _ = EnsureLoadedAsync();
    }

    public void Dispose()
    {
        _disposed = true;
        var old = Thumbnail;
        Thumbnail = null;
        old?.Dispose();
    }
}
