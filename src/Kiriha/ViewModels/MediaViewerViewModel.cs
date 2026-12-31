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
/// 持ち出すと壊れる。ガンマはギャラリーと別の値を持つ。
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


    private List<FileSystemEntry> _items = [];
    private int _index = -1;
    private bool _disposed;

    /// <summary>読み込みの世代。ファイルを切り替えるたびに作り直し、古い結果を捨てる。</summary>
    private CancellationTokenSource? _loadCts;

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
        Video = new VideoPlayerViewModel(callback =>
        {
            requestAnimationFrame(callback);
            return true;
        });
        Video.Ended += OnVideoEnded;
        Video.FrameSizeChanged += OnVideoFrameSizeChanged;
        Video.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VideoPlayerViewModel.VideoDurationSeconds))
            {
                PrefetchBesideVideo();
            }
        };
        ImageTransform = new TransformGroup { Children = { _center, _rotate, _scale, _pan } };
        LocalizationService.Changed += OnLocalizationChanged;
    }

    /// <summary>画像情報は項目名も値も組み立て済みの文字なので、表示中なら新しい言語で取り直す。</summary>
    private void OnLocalizationChanged(object? sender, EventArgs e)
    {
        if (IsInfoVisible)
        {
            _ = LoadMetadataAsync();
        }
    }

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

        _removed.Clear();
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

    /// <summary>
    /// 自動で次へ進めてよいかを確かめる。共有の認証が拒否されていたら理由を知らせて false を返す
    /// （一巡するたびに試行を重ねると、アカウントがロックされるため）。
    /// </summary>
    public async Task<bool> CanAutoAdvanceAsync()
    {
        if (Current is not { } entry)
        {
            return false;
        }

        try
        {
            await Task.Run(() => NetworkAuthenticationError.ThrowIfDenied(
                Path.GetDirectoryName(entry.FullPath) ?? entry.FullPath, automatic: true));
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"共有を読めないためスライドショーを止めます: {entry.FullPath} ({ex.Message})", LogLevel.Warning);
            if (!_disposed)
            {
                ShowNotice(ex.Message);
            }

            return false;
        }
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
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(Index));
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(CanMovePrevious));
        OnPropertyChanged(nameof(CanMoveNext));

        ResetZoom();
        IsCannotDisplay = false;

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        _prefetchCts?.Cancel();
        NotifyMlState();

        var isVideo = TabViewModel.IsGalleryVideo(entry.FullPath);
        CanRotate = isVideo || ImageRotationService.CanRotate(Path.GetExtension(entry.FullPath), entry.Size);

        if (isVideo)
        {
            ClearImage();
            _videoPrefetchPending = true;
            Video.Start(entry.FullPath);
        }
        else
        {
            _videoPrefetchPending = false;
            Video.Stop();
            _ = LoadImageAsync(entry, cts);
        }

        if (IsInfoVisible)
        {
            _ = LoadMetadataAsync();
        }

        Navigated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>表示中の項目を、ファイルを読まずに「表示できない」状態にする（共有の認証が拒否され、もう試さないとき）。</summary>
    private void ShowCurrentUnavailable(FileSystemEntry entry)
    {
        Title = entry.Name;
        OnPropertyChanged(nameof(Current));
        _loadCts?.Cancel();
        _prefetchCts?.Cancel();
        _videoPrefetchPending = false;
        Video.Stop();
        ClearImage();
        _shown = null;
        CanRotate = false;
        IsCannotDisplay = true;
        NotifyMlState();
        Navigated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>表示中の静止画と、読んだ時点のファイルの状態。</summary>
    private (FileSystemEntry Entry, DateTime ModifiedUtc, long Length)? _shown;

    /// <summary>シェルの機能が、メニューを閉じた後に書き込みを終えるのを待つ時間。</summary>
    internal TimeSpan ShellWriteGrace { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>シェルのメニューなどで <paramref name="entry"/> の中身が変わっていたら、表示とコマを読み直す。</summary>
    public async Task ReloadIfChangedAsync(FileSystemEntry entry)
    {
        if (_shown is not { } shown || !ReferenceEquals(shown.Entry, entry)) return;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) await Task.Delay(ShellWriteGrace);
            if (_shown is { } latest && ReferenceEquals(latest.Entry, entry)) shown = latest;
            var position = _items.IndexOf(entry);
            if (_disposed || IsFileBusy || position < 0) return;

            var denied = _thumbsDenied;
            var changed = await Task.Run(() =>
            {
                try
                {
                    if (NetworkAuthenticationError.IsItemDenied(entry.FullPath, denied)) return false;
                    var file = new FileInfo(entry.FullPath);
                    return file.Exists && (file.LastWriteTimeUtc != shown.ModifiedUtc || file.Length != shown.Length);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    NetworkAuthenticationError.RecordAccessDenial(entry.FullPath, ex);
                    return false;
                }
            });
            position = _items.IndexOf(entry);
            if (_disposed || position < 0) return;
            if (!changed) continue;

            Thumbs[position].Reset();
            if (ReferenceEquals(Current, entry)) ReloadCurrent();
        }
    }

    /// <summary>表示中の静止画。デコードできなかったら null。</summary>
    [ObservableProperty]
    private Bitmap? _previewBitmap;

    /// <summary>画像をデコードできなかった（<c>Text.Viewer.CannotDisplay</c> を出す）。</summary>
    [ObservableProperty]
    private bool _isCannotDisplay;

    partial void OnPreviewBitmapChanged(Bitmap? value)
    {
        ApplyTransform();
        OnPropertyChanged(nameof(ZoomText));
    }

    /// <summary>ガンマを掛ける前の静止画。無変換のときは <see cref="PreviewBitmap"/> と同じものを指す。</summary>
    private Bitmap? _sourceBitmap;

    /// <summary>いま <see cref="PreviewBitmap"/> に掛かっているガンマ値。</summary>
    private double _appliedGamma = GammaAdjustService.Neutral;

    /// <summary>背景で補正の元に使っている画像。読み終わるまで破棄しないための印。</summary>
    private Bitmap? _gammaInput;

    private void ClearImage() => SetImage(null, null, GammaAdjustService.Neutral);

    /// <summary>表示する静止画を差し替え、使わなくなった画像を破棄する。</summary>
    /// <param name="adjusted">補正済みの複製。無ければ <paramref name="source"/> をそのまま出す。</param>
    private void SetImage(Bitmap? source, Bitmap? adjusted, double gamma)
    {
        var oldPreview = PreviewBitmap;
        var oldSource = _sourceBitmap;
        _sourceBitmap = source;
        _appliedGamma = gamma;
        PreviewBitmap = adjusted ?? source;

        if (!ReferenceEquals(oldPreview, oldSource))
        {
            oldPreview?.Dispose();
        }

        if (!ReferenceEquals(oldSource, source) && !ReferenceEquals(oldSource, _gammaInput))
        {
            oldSource?.Dispose();
        }
    }

    /// <summary>ビューアー専用のガンマ値。ギャラリーの値とは別で、アプリを終えるまで開き直しても保つ。</summary>
    private static double s_gamma = GammaAdjustService.Neutral;

    /// <summary>キー操作 1 回ぶんのガンマ変化量（ギャラリーと同じ）。</summary>
    private const double GammaKeyStep = TabViewModel.GammaKeyStep;

    /// <summary>ガンマ補正（1.0 で無変換）。静止画・動画で共通。表示だけで、ファイルは書き換えない。</summary>
    public double Gamma
    {
        get => s_gamma;
        set
        {
            var clamped = Math.Clamp(value, GammaAdjustService.Minimum, GammaAdjustService.Maximum);
            if (Math.Abs(clamped - s_gamma) < 0.0005)
            {
                return;
            }

            s_gamma = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GammaText));
            OnPropertyChanged(nameof(CanResetGamma));
            _ = RenderGammaAsync();
        }
    }

    public string GammaText => $"γ {Gamma:0.00}";

    /// <summary>無変換から動いている（＝「1.00 に戻す」に意味がある）。</summary>
    public bool CanResetGamma => !GammaAdjustService.IsNeutralValue(Gamma);

    [RelayCommand]
    private void ResetGamma() => Gamma = GammaAdjustService.Neutral;

    /// <summary>↑ / ↓ からガンマを 1 段動かす。</summary>
    public void AdjustGamma(int direction) => Gamma += direction * GammaKeyStep;

    /// <summary>
    /// 表示中の静止画へ、いまのガンマ値を掛け直す。スライダーのドラッグ中は値が続けて変わるので、
    /// 同時に 1 本だけ走らせ、終わった時点の最新値で続ける（途中の値は飛ばす）。
    /// </summary>
    private async Task RenderGammaAsync()
    {
        if (_gammaInput is not null)
        {
            return;
        }

        while (_sourceBitmap is { } source && Math.Abs(_appliedGamma - s_gamma) >= 0.0005)
        {
            var gamma = s_gamma;
            _gammaInput = source;
            var adjusted = await Task.Run(() => GammaAdjustService.CreateAdjusted(source, gamma));
            _gammaInput = null;

            if (!ReferenceEquals(_sourceBitmap, source))
            {
                adjusted?.Dispose();
                source.Dispose();
                continue;
            }

            SetImage(source, adjusted, gamma);
        }
    }

    private async Task LoadImageAsync(FileSystemEntry entry, CancellationTokenSource cts)
    {
        var token = cts.Token;
        Bitmap? bitmap;
        Bitmap? adjusted = null;
        var gamma = s_gamma;
        (DateTime ModifiedUtc, long Length)? stamp = null;
        _prefetched.Remove(entry.FullPath, out var prefetched);
        try
        {
            (bitmap, adjusted) = await Task.Run(() =>
            {
                var decoded = ReadImage(prefetched, entry, token, out stamp);
                return (decoded, decoded is null ? null : GammaAdjustService.CreateAdjusted(decoded, gamma));
            });
        }
        catch (Exception ex)
        {
            Logger.Log($"ビューアーの画像読み込みに失敗しました: {entry.FullPath} ({ex.GetType().Name}: {ex.Message})", LogLevel.Debug);
            bitmap = null;
        }

        if (_disposed || token.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
        {
            adjusted?.Dispose();
            bitmap?.Dispose();
            return;
        }

        SetImage(bitmap, adjusted, gamma);
        _shown = stamp is var (modified, length) ? (entry, modified, length) : null;
        IsCannotDisplay = bitmap is null;

        _ = RenderGammaAsync();

        if (bitmap is not null)
        {
            RetryDeniedThumbs(entry.FullPath);
            _ = PrefetchNeighborsAsync();
        }
    }

    /// <summary>先読みした 1 枚（鮮鋭化まで済み、ガンマは未適用）と、読んだ時点のファイルの状態。</summary>
    private sealed record PrefetchedImage(Bitmap Bitmap, DateTime ModifiedUtc, long Length);

    /// <summary>先読み済みの前後の画像（キーは絶対パス）。取り出した時点で破棄の責任も渡す。</summary>
    private readonly Dictionary<string, PrefetchedImage> _prefetched = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _prefetchCts;

    /// <summary>動画を開けたら前後を先読みする。</summary>
    private bool _videoPrefetchPending;

    /// <summary>動画を開けたと分かってから前後を読む（共有の認証が拒否されているとき、試行を重ねないため）。</summary>
    private void PrefetchBesideVideo()
    {
        if (_videoPrefetchPending && !_disposed && Video.VideoDurationSeconds > 0)
        {
            _videoPrefetchPending = false;
            _ = PrefetchNeighborsAsync();
        }
    }

    /// <summary>
    /// 前後 1 枚ずつを裏で読んでおく。隣でなくなった分はここで捨てる。
    /// 1 枚ずつ順に読み、読めないものがあればそこでやめる。
    /// </summary>
    private async Task PrefetchNeighborsAsync()
    {
        _prefetchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _prefetchCts = cts;
        var token = cts.Token;

        var targets = new[] { _index + 1, _index - 1 }
            .Where(i => i >= 0 && i < _items.Count)
            .Select(i => _items[i])
            .Where(TabViewModel.IsPreviewableImage)
            .ToList();
        foreach (var path in _prefetched.Keys
                     .Where(path => !targets.Any(e => string.Equals(e.FullPath, path, StringComparison.OrdinalIgnoreCase)))
                     .ToList())
        {
            _prefetched.Remove(path, out var stale);
            stale?.Bitmap.Dispose();
        }

        foreach (var entry in targets.Where(e => !_prefetched.ContainsKey(e.FullPath)))
        {
            PrefetchedImage? image;
            try
            {
                image = await Task.Run(() =>
                {
                    var file = new FileInfo(entry.FullPath);
                    var (modified, length) = (file.LastWriteTimeUtc, file.Length);
                    return DecodeImage(entry, token) is { } decoded ? new PrefetchedImage(decoded, modified, length) : null;
                });
            }
            catch (Exception ex)
            {
                Logger.Log($"ビューアーの先読みに失敗しました: {entry.FullPath} ({ex.GetType().Name}: {ex.Message})", LogLevel.Debug);
                return;
            }

            if (_disposed || token.IsCancellationRequested)
            {
                image?.Bitmap.Dispose();
                return;
            }

            if (image is null)
            {
                return;
            }

            _prefetched[entry.FullPath] = image;
        }
    }

    /// <summary>画像を読み、読む前のファイルの状態も返す。先読みした画像は、そのあとで書き換えられていなければ使う。</summary>
    private static Bitmap? ReadImage(PrefetchedImage? prefetched, FileSystemEntry entry, CancellationToken token,
        out (DateTime ModifiedUtc, long Length)? stamp)
    {
        try
        {
            var file = new FileInfo(entry.FullPath);
            stamp = (file.LastWriteTimeUtc, file.Length);
            if (prefetched is not null && stamp == (prefetched.ModifiedUtc, prefetched.Length))
            {
                return prefetched.Bitmap;
            }
        }
        catch
        {
            prefetched?.Bitmap.Dispose();
            throw;
        }

        prefetched?.Bitmap.Dispose();
        return DecodeImage(entry, token);
    }

    /// <summary>先読みを打ち切り、抱えている画像を破棄する。</summary>
    private void ClearPrefetched()
    {
        _prefetchCts?.Cancel();
        foreach (var image in _prefetched.Values)
        {
            image.Bitmap.Dispose();
        }

        _prefetched.Clear();
    }

    /// <summary>描画の設定が変わったことを動画の描画へ伝える番号（一時停止中でも描き直させる）。</summary>
    [ObservableProperty]
    private int _videoRenderRevision;

    /// <summary>鮮鋭化の設定が変わったときに、表示中のものへ反映する。倍率と位置、動画の再生位置は動かさない。</summary>
    public void RefreshRendering()
    {
        ClearPrefetched();
        if (_disposed || Current is not { } entry)
        {
            return;
        }

        if (Video.IsVideoPreview)
        {
            VideoRenderRevision++;
            _videoPrefetchPending = true;
            PrefetchBesideVideo();
            return;
        }

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        _ = LoadImageAsync(entry, cts);
    }

    /// <summary>
    /// 1 枚を元の解像度でデコードする（画素数の上限は 16M まで。Exif の向きは内部で反映）。
    /// RAW・新世代フォーマットはシェルのコーデックに現像してもらう。鮮鋭化が ON なら元解像度のまま掛ける。
    /// ガンマは値を変えるたびに掛け直すため、ここでは掛けない。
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
            bitmap = ShellThumbnailService.WaitForThumbnail(path, ShellDecodeSize, token);
            if (token.IsCancellationRequested)
            {
                bitmap?.Dispose();
                return null;
            }
        }
        else
        {
            bitmap = ImageDecodeService.TryDecodeToWidth(path, int.MaxValue, token, fitToPixelLimit: true);
        }

        if (bitmap is null || token.IsCancellationRequested)
        {
            bitmap?.Dispose();
            return null;
        }

        return ContrastAdaptiveSharpenService.Enabled ? ContrastAdaptiveSharpenService.Apply(bitmap) : bitmap;
    }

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
        if (!Video.IsVideoPreview || !IsQuarterTurned
            || content.Width <= 0 || content.Height <= 0 || _viewport.Width <= 0 || _viewport.Height <= 0)
        {
            return 1.0;
        }

        var fit = Math.Min(_viewport.Width / content.Width, _viewport.Height / content.Height);
        return Math.Min(_viewport.Width / (content.Height * fit), _viewport.Height / (content.Width * fit));
    }

    /// <summary>収めた状態より拡大されている（ドラッグでの移動を受け付ける）。</summary>
    public bool IsZoomed => Zoom > 1.0;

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
        => Video.VideoFrame is { } frame && Video.IsVideoPreview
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
        return Video.IsVideoPreview ? fit * RotationFitScale() : Math.Min(fit, 1.0);
    }

    private void ApplyTransform()
    {
        var centerX = _viewport.Width / 2;
        var centerY = _viewport.Height / 2;

        var content = ContentSize;
        if (content.Width > 0 && content.Height > 0)
        {
            var fit = FitScale();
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

    /// <summary>全画面表示中（ボタンの表示切替用。実際の切替はウィンドウが行う）。</summary>
    [ObservableProperty]
    private bool _isFullScreen;

    /// <summary>オーバーレイ（下のバー・左右ボタン）を出している間だけ true。
    /// マウスを動かしたときに起こし、止まったら引っ込める（タイマーはウィンドウが持つ）。</summary>
    [ObservableProperty]
    private bool _isOverlayVisible;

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

    /// <summary>表示中の静止画を無劣化で回転できるか（回転ボタンの活性制御）。</summary>
    [ObservableProperty]
    private bool _canRotate;

    /// <summary>ファイル操作の最中か。確認や進行状況の画面はビューアーを所有者にするので、終わるまで閉じずに待つ。</summary>
    [ObservableProperty]
    private bool _isFileBusy;

    /// <summary>操作が終わりしだい閉じる（利用者はもう閉じたつもりでいる）。順番待ちの操作は始めない。</summary>
    public bool IsClosePending { get; private set; }

    /// <summary>閉じるよう求められた回数。順番待ちの間に閉じて開き直されたことも見分ける。</summary>
    private int _closeRequests;

    public void RequestClose()
    {
        IsClosePending = true;
        _closeRequests++;
    }

    public void CancelPendingClose() => IsClosePending = false;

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
        if (!CanRotate || IsFileBusy || Current is not { } entry)
        {
            return;
        }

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

        IsFileBusy = true;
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
            IsFileBusy = false;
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

        Thumbs.FirstOrDefault(t => ReferenceEquals(t.Entry, entry))?.Reset();
        if (ReferenceEquals(Current, entry))
        {
            ShowCurrent();
        }
        else
        {
            ClearPrefetched();
            _ = PrefetchNeighborsAsync();
        }
    }

    /// <summary>
    /// 表示中のファイルをごみ箱へ送り（Ctrl+Z で戻せるよう履歴に積む）、次のファイルを出す。
    /// 流れはファイル一覧の削除と同じ <see cref="DeleteWorkflow.DeleteWithPermanentFallbackAsync"/>。
    /// 再生中の動画はファイルを掴んでいるので、先に止める（消せなかったら読み直して再生へ戻す）。
    /// </summary>
    [RelayCommand]
    private Task DeleteCurrent() => DeleteCurrentAsync(permanent: false);

    /// <param name="permanent">ごみ箱を経由せずに完全に削除する（Shift+Delete。Windows の確認が出る）。</param>
    public async Task DeleteCurrentAsync(bool permanent)
    {
        if (IsFileBusy || Current is not { } entry)
        {
            return;
        }

        IsFileBusy = true;
        try
        {
            var path = entry.FullPath;
            var wasVideo = Video.IsVideoPreview;
            if (wasVideo)
            {
                Video.Stop();
            }

            var recycled = new List<RecycledItem>();
            var (result, _) = await DeleteWorkflow.DeleteWithPermanentFallbackAsync([path], permanent, recycled);
            FileUndoService.RecordDeleted(recycled);
            if (_disposed)
            {
                return;
            }

            var gone = result.IsSuccess || await Task.Run(() => FileHistoryExecutor.IsConfirmedAbsent(path));
            if (_disposed)
            {
                return;
            }

            if (gone)
            {
                if (recycled.Count > 0)
                {
                    RememberRemoved(entry);
                }

                RemoveEntry(entry);
                return;
            }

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
            IsFileBusy = false;
        }
    }

    /// <summary>シェルのメニューなど、外部の操作の前に動画を止めてファイルの掴みを解く（止めたら true）。</summary>
    public bool ReleaseVideoForExternalOperation()
    {
        if (!Video.IsVideoPreview)
        {
            return false;
        }

        Video.Stop();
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

    /// <summary>シェルのメニューなどで、<paramref name="entry"/> が消えていたら送り先から外す。</summary>
    public async Task RemoveIfMissingAsync(FileSystemEntry entry)
    {
        if (await Task.Run(() => FileHistoryExecutor.IsConfirmedAbsent(entry.FullPath)) && !_disposed)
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

        var beforeCurrent = position < _index;
        _items.RemoveAt(position);
        if (beforeCurrent)
        {
            _index--;
        }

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
            Video.Stop();
            ClearImage();
            BecameEmpty?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (position != _index || beforeCurrent)
        {
            OnPropertyChanged(nameof(Index));
            OnPropertyChanged(nameof(PositionText));
            OnPropertyChanged(nameof(CanMovePrevious));
            OnPropertyChanged(nameof(CanMoveNext));
            return;
        }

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

    /// <summary>下に並べるサムネイル（<see cref="Index"/> と同じ並び）。</summary>
    public ObservableCollection<ViewerThumb> Thumbs { get; } = [];

    /// <summary>フィルムストリップを出している間 true。</summary>
    [ObservableProperty]
    private bool _isFilmstripVisible;

    /// <summary>フィルムストリップの高さ。アプリを終えるまで、開き直しても保つ。</summary>
    private static double s_filmstripHeight = 88;

    /// <summary>フィルムストリップの高さ（境界のドラッグで変える）。上限はサムネイルの解像度に合わせる。</summary>
    public double FilmstripHeight
    {
        get => s_filmstripHeight;
        set
        {
            var clamped = Math.Round(Math.Clamp(value, 54, ViewerThumb.ThumbSize + FilmstripPadding));
            if (clamped == s_filmstripHeight)
            {
                return;
            }

            s_filmstripHeight = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FilmstripThumbSize));
        }
    }

    private const double FilmstripPadding = 12;

    /// <summary>コマの一辺。</summary>
    public double FilmstripThumbSize => FilmstripHeight - FilmstripPadding;

    /// <summary>画面の外へ出た後も画像を残しておくコマの数。画像 1 枚は 100 KB ほど。</summary>
    internal const int MaxOffscreenThumbs = 1000;

    private readonly Queue<ViewerThumb> _offscreenThumbs = new();

    /// <summary>コマが画面の外へ出たことを記録し、残す数を超えた古いコマの画像を手放す。</summary>
    internal void NoteThumbOffscreen(ViewerThumb thumb)
    {
        thumb.MarkOffscreen();
        _offscreenThumbs.Enqueue(thumb);
        while (_offscreenThumbs.Count > MaxOffscreenThumbs)
        {
            _offscreenThumbs.Dequeue().ReleaseIfOffscreen();
        }
    }

    private void RebuildThumbs()
    {
        _offscreenThumbs.Clear();
        foreach (var thumb in Thumbs)
        {
            thumb.Dispose();
        }

        Thumbs.Clear();
        _thumbsDenied = new DeniedShares();
        foreach (var entry in _items)
        {
            Thumbs.Add(new ViewerThumb(entry, _thumbsDenied));
        }
    }

    /// <summary>コマで共有する、認証を拒否した範囲。</summary>
    private DeniedShares _thumbsDenied = new();

    /// <summary>画像を読めて認証が通ったと分かったら、拒否で止めたコマを取り直す。</summary>
    private void RetryDeniedThumbs(string path)
    {
        if (_thumbsDenied.IsEmpty) return;
        NetworkAuthenticationError.ClearDenial(path);
        if (!_thumbsDenied.Remove(path)) return;
        foreach (var thumb in Thumbs)
        {
            thumb.RetryAfterDenial();
        }
    }

    /// <summary>スライドショー中（待ち時間のタイマーと全画面はウィンドウが持つ）。</summary>
    [ObservableProperty]
    private bool _isSlideshow;

    /// <summary>ビューアーで使う動画再生。</summary>
    public VideoPlayerViewModel Video { get; }

    /// <summary>
    /// 動画を見ているときの ← / → 。再生中は設定の秒数だけ早送り・巻き戻し、止まっているときはコマ送りをする。
    /// <paramref name="direction"/> は -1 で戻る、+1 で進む。
    /// 再生が始まった動画の位置を動かしたときだけ true を返す
    /// （呼び出し側は true のとき画像送りをしない）。
    /// </summary>
    public bool TryHandleVideoArrow(int direction)
    {
        if (!Video.IsVideoPreview || !Video.IsPlaybackReady)
        {
            return false;
        }

        if (Video.IsSessionPaused)
        {
            Video.StepVideoFrame(direction);
        }
        else
        {
            Video.SeekVideoBy(direction * VideoPlayerViewModel.SeekStepSeconds);
        }

        return true;
    }

    private void OnVideoEnded(object? sender, EventArgs e) => VideoEnded?.Invoke(this, EventArgs.Empty);

    private void OnVideoFrameSizeChanged(object? sender, EventArgs e)
    {
        ApplyTransform();
        OnPropertyChanged(nameof(ZoomText));
    }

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
        LocalizationService.Changed -= OnLocalizationChanged;

        Video.Dispose();

        _loadCts?.Cancel();
        _loadCts = null;
        _metadataCts?.Cancel();
        _noticeCts?.Cancel();
        UnwatchEnhance();
        ClearPrefetched();

        foreach (var thumb in Thumbs)
        {
            thumb.Dispose();
        }

        Thumbs.Clear();
        ClearImage();
    }
}

/// <summary>フィルムストリップの 1 コマ。画面に出たときに 1 度だけ、シェルからサムネイルを取る。</summary>
internal sealed partial class ViewerThumb : ObservableObject, IDisposable
{
    /// <summary>サムネイルの外接矩形（画素）。</summary>
    internal const int ThumbSize = 160;

    /// <summary>同時に取りに行く数。画面にコマが一気に出ても、シェルを占有しないための上限。</summary>
    private static readonly SemaphoreSlim Gate = new(3);

    private bool _requested;
    private bool _disposed;

    /// <summary>コマが画面の外へ出た（コンテナーが別のコマへ使い回された）印。取得の順番待ちを終えた時点で
    /// 立っていれば取得を行わず、次に出たときに取り直す。</summary>
    private bool _offscreen;

    /// <summary>取り直しの世代。古い取得が後から終わっても、新しい結果を上書きしないための印。</summary>
    private int _generation;

    /// <summary>同じ一覧のコマで共有する、認証を拒否した範囲。一覧を作り直すまで、その範囲の残りを試さない。</summary>
    private readonly DeniedShares _denied;

    internal ViewerThumb(FileSystemEntry entry, DeniedShares? denied = null)
    {
        Entry = entry;
        _denied = denied ?? new DeniedShares();
    }

    /// <summary>認証の拒否で取らずに終えた印。</summary>
    private bool _deniedSkipped;

    public void RetryAfterDenial()
    {
        if (!_deniedSkipped || _offscreen) return;
        _deniedSkipped = false;
        _ = EnsureLoadedAsync();
    }

    public FileSystemEntry Entry { get; }

    [ObservableProperty]
    private Bitmap? _thumbnail;

    /// <summary>まだ取っていなければ取りに行く（コマが実体化されたときに呼ぶ）。</summary>
    public async Task EnsureLoadedAsync()
    {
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
                        _requested = false;
                        return;
                    }

                    var denied = false;
                    bitmap = await Task.Run(() =>
                    {
                        denied = NetworkAuthenticationError.IsItemDenied(Entry.FullPath, _denied);
                        var loaded = denied ? null : ShellThumbnailService.TryGetThumbnail(Entry.FullPath, ThumbSize, out isPending);
                        if (!denied && loaded is null)
                        {
                            denied = NetworkAuthenticationError.IsItemDeniedAfterFailure(Entry.FullPath, _denied);
                        }

                        return loaded;
                    });
                    if (denied)
                    {
                        _deniedSkipped = true;
                        _requested = false;
                        return;
                    }
                }
                finally
                {
                    Gate.Release();
                }

                if (!isPending)
                {
                    break;
                }

                if (ShellThumbnailService.GetPendingThumbnailRetryDelay(attempt) is not { } delay)
                {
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

    /// <summary>画面の外にあるコマの画像を手放す。次に画面へ出たときに取り直す。</summary>
    public void ReleaseIfOffscreen()
    {
        if (!_offscreen || _disposed) return;
        var old = Thumbnail;
        Thumbnail = null;
        old?.Dispose();
        _generation++;
        _requested = false;
    }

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
