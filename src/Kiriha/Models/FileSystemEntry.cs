using CommunityToolkit.Mvvm.ComponentModel;
using Kiriha.Services;

namespace Kiriha.Models;

/// <summary>ファイル一覧の 1 行分（ファイル / フォルダー / ドライブ）を表すモデル。</summary>
public partial class FileSystemEntry : ObservableObject
{
    public required string Name { get; init; }

    /// <summary>一覧に表示する名前（拡張子表示 OFF のときは拡張子なし）。</summary>
    public required string DisplayName { get; init; }

    public required string FullPath { get => _fullPath; init => _fullPath = value; }

    private string _fullPath = "";

    public required bool IsDirectory { get; init; }

    /// <summary>ドライブ一覧（PC 表示）での 1 行かどうか。</summary>
    public bool IsDrive { get; init; }

    /// <summary>再帰検索結果での親フォルダーパス（「場所」列用）。通常のフォルダー表示では空文字列のまま。
    /// 検索結果の行として生成されたときだけ SearchRecursiveAsync が設定する。</summary>
    public string Location { get => _location; init => _location = value; }

    private string _location = "";

    /// <summary>
    /// 上位のフォルダーが大文字・小文字だけ改名されたとき、パスの表記を <paramref name="folder"/> にそろえる。
    /// 配下でなければ何もしない。大文字・小文字を区別しない索引のキーは変わらない。
    /// </summary>
    public void AlignFolderCase(string folder)
    {
        var length = folder.TrimEnd(Path.DirectorySeparatorChar).Length;
        if (Align(ref _location, orSelf: true) | Align(ref _fullPath, orSelf: false))
        {
            OnPropertyChanged(nameof(FullPath));
            OnPropertyChanged(nameof(Location));
            OnPropertyChanged(nameof(RowTooltip));
        }

        bool Align(ref string path, bool orSelf)
        {
            if (length == 0 || !path.AsSpan().StartsWith(folder.AsSpan(0, length), StringComparison.OrdinalIgnoreCase)
                || (path.Length == length ? !orSelf : path[length] != Path.DirectorySeparatorChar)
                || path.AsSpan(0, length).SequenceEqual(folder.AsSpan(0, length)))
            {
                return false;
            }

            path = string.Concat(folder.AsSpan(0, length), path.AsSpan(length));
            return true;
        }
    }

    /// <summary>ファイルサイズ（バイト）。フォルダー / ドライブは null。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText), nameof(HasSizeText), nameof(RowTooltip))]
    private long? _size;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModifiedText), nameof(RowTooltip))]
    private DateTime? _modified;

    /// <summary>作成日時（オプション列）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CreatedText))]
    private DateTime? _created;

    /// <summary>ドライブの使用率（0-100、ドライブ以外は 0）。</summary>
    [ObservableProperty]
    private double _driveUsedPercent;

    /// <summary>隠し属性（エクスプローラーと同じく薄く表示する）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowOpacity))]
    private bool _isHidden;

    /// <summary>切り取り済み（エクスプローラーと同じく半透明表示する）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RowOpacity))]
    private bool _isCut;

    /// <summary>アイコンビュー用の画像・動画・PDFサムネイル（非同期ロード）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail), nameof(HasNoThumbnail))]
    private Avalonia.Media.Imaging.Bitmap? _thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    public bool HasNoThumbnail => Thumbnail is null;

    /// <summary>表示解像度のサムネイルまで読み込み済みか。false の間は未読み込みか、
    /// ファイル内蔵の低解像度サムネイルを先読み表示している状態。</summary>
    public bool IsThumbnailFinal { get; private set; }

    /// <summary>サムネイルを差し替える（低画質→高画質の2段階表示）。旧ビットマップは解放する。</summary>
    public void SetThumbnail(Avalonia.Media.Imaging.Bitmap bitmap, bool isFinal)
    {
        var previous = Thumbnail;
        Thumbnail = bitmap;
        IsThumbnailFinal = isFinal;
        if (!ReferenceEquals(previous, bitmap))
        {
            previous?.Dispose();
        }
    }

    /// <summary>高解像度サムネイルが得られなかった項目を完了扱いにして、スクロールのたびの再試行を止める。</summary>
    public void MarkThumbnailFinal() => IsThumbnailFinal = true;

    /// <summary>この項目が所有するサムネイルを解放する。</summary>
    public void DisposeThumbnail()
    {
        Thumbnail?.Dispose();
        Thumbnail = null;
        IsThumbnailFinal = false;
    }

    /// <summary>Material Icon Theme のアイコンキー（拡張子/ファイル名/フォルダー名から解決済み）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaterialIcon))]
    private string _materialIconKey = "";

    /// <summary>Material Icon Theme の PNG（キャッシュ済み）。ドライブとキー未解決時は null。</summary>
    public Avalonia.Media.IImage? MaterialIcon
        => IsDrive || MaterialIconKey.Length == 0 ? null : Services.MaterialIconService.GetImage(MaterialIconKey);

    /// <summary>Windows Shell が項目へ割り当てた標準アイコン。</summary>
    [ObservableProperty]
    private Avalonia.Media.Imaging.Bitmap? _windowsIcon;

    /// <summary>WindowsIcon が他の行と共有する画像か。共有画像はこの行では解放しない。</summary>
    private bool _windowsIconIsShared;

    public void SetWindowsIcon(Avalonia.Media.Imaging.Bitmap bitmap, bool isShared)
    {
        _windowsIconIsShared = isShared;
        WindowsIcon = bitmap;
    }

    public void DisposeWindowsIcon()
    {
        if (!_windowsIconIsShared)
        {
            WindowsIcon?.Dispose();
        }

        WindowsIcon = null;
        _windowsIconIsShared = false;
    }

    /// <summary>読み直した項目が、この行と同じものとして扱えるか（パスは呼び出し側で突き合わせ済み）。
    /// ここで見るのは行を作り直さないと反映できない値だけ。サイズや日時のように後から変わる値は
    /// UpdateFrom がその場で更新するので、作り直す理由にはしない。</summary>
    public bool IsSameRowAs(FileSystemEntry other)
        => IsDirectory == other.IsDirectory
           && IsDrive == other.IsDrive
           && Name == other.Name
           && DisplayName == other.DisplayName;

    /// <summary>読み直した内容をこの行へ写す。行を作り直さないので、読み込み済みのサムネイル・
    /// シェルアイコン・選択状態がそのまま残り、変わった値だけが差し替わる（＝一覧が点滅しない）。
    /// 戻り値はファイルの中身が変わったか（＝サムネイルの読み直しが要るか）。</summary>
    public bool UpdateFrom(FileSystemEntry fresh)
    {
        var contentChanged = Size != fresh.Size || Modified != fresh.Modified;
        Size = fresh.Size;
        Modified = fresh.Modified;
        Created = fresh.Created;
        IsHidden = fresh.IsHidden;
        IsCut = fresh.IsCut;
        DriveUsedPercent = fresh.DriveUsedPercent;
        SizeTextOverride = fresh.SizeTextOverride;
        DriveFormat = fresh.DriveFormat;
        MaterialIconKey = fresh.MaterialIconKey;
        return contentChanged;
    }

    /// <summary>サムネイルを読み直させる。いま出ている画像は差し替わるまで残すので行が空欄にならない。</summary>
    public void InvalidateThumbnail()
    {
        ThumbnailVersion++;
        IsThumbnailFinal = false;
    }

    /// <summary>中身が変わるたびに増える番号。読み込み中の結果が古いかの判断に使う。</summary>
    public int ThumbnailVersion { get; private set; }

    /// <summary>設定切替時に、フォルダーを再列挙せず Material アイコンキーだけを更新する。</summary>
    public void UpdateMaterialIconKey(bool enabled, bool preferLight)
        => MaterialIconKey = enabled && !IsDrive
            ? Services.MaterialIconService.ResolveIconKey(Name, IsDirectory, preferLight)
            : "";

    /// <summary>切り取り / 隠し属性を反映した行の不透明度。</summary>
    public double RowOpacity => IsCut ? 0.45 : IsHidden ? 0.6 : 1.0;

    /// <summary>絵文字アイコン。Name・IsDirectory・IsDrive は初期化後に変わらないので、最初の参照で 1 回だけ計算して保持する。</summary>
    public string Icon => _icon ??= ResolveEmojiIcon(Name, IsDirectory, IsDrive);

    private string? _icon;

    /// <summary>絵文字アイコンセット（<see cref="Services.FileIconSet.Original"/>）での表示文字。
    /// お気に入りなど、ファイル一覧の行以外からも同じ見た目を出すために static で公開する。</summary>
    public static string ResolveEmojiIcon(string name, bool isDirectory, bool isDrive = false)
    {
        {
            if (isDrive) return "💾";
            if (isDirectory) return "📁";

            var extension = Path.GetExtension(name.AsSpan());
            if (extension.Length > 16) return "📄";
            Span<char> lower = stackalloc char[16];
            var length = extension.ToLowerInvariant(lower);
            return (ReadOnlySpan<char>)lower[..length] switch
            {
                ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".ico" or ".svg" => "🖼",
                ".3fr" or ".ari" or ".arw" or ".bay" or ".cap" or ".cr2" or ".cr3" or ".crw"
                    or ".dcr" or ".dcs" or ".dng" or ".drf" or ".eip" or ".erf" or ".fff" or ".gpr"
                    or ".iiq" or ".k25" or ".kdc" or ".mef" or ".mos" or ".mrw" or ".nef" or ".nrw"
                    or ".orf" or ".pef" or ".ptx" or ".pxn" or ".raf" or ".raw" or ".rw2" or ".rwl"
                    or ".rwz" or ".sr2" or ".srf" or ".srw" or ".x3f" => "📷",
                ".mp3" or ".wav" or ".flac" or ".m4a" or ".ogg" or ".aac" or ".wma" => "🎵",
                ".mp4" or ".m4v" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm"
                    or ".mpg" or ".mpeg" or ".mts" or ".m2ts" => "🎬",
                ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".xz" or ".cab" => "🗜",
                ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" => "⚙",
                ".pdf" => "📕",
                ".doc" or ".docx" => "📘",
                ".xls" or ".xlsx" or ".csv" => "📗",
                ".ppt" or ".pptx" => "📙",
                ".txt" or ".md" or ".log" or ".ini" or ".json" or ".xml" or ".yaml" or ".yml" => "📄",
                ".cs" or ".js" or ".ts" or ".py" or ".rs" or ".cpp" or ".c" or ".h" or ".java" or ".html" or ".css" => "📜",
                ".lnk" => "🔗",
                ".ttf" or ".otf" or ".woff" or ".woff2" => "🔤",
                _ => "📄",
            };
        }
    }

    /// <summary>サイズ列の表示を上書きする（ドライブの「空き / 合計」表示用）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText), nameof(HasSizeText), nameof(RowTooltip))]
    private string? _sizeTextOverride;

    public string SizeText => SizeTextOverride ?? (Size is not { } size ? "" : FormatSize(size));

    /// <summary>サイズ行を出すか（ファイルとドライブは出す、通常のフォルダーは出さない）。
    /// 並べて表示のタイルが、行数の決まった中で何を並べるかの判定に使う。</summary>
    public bool HasSizeText => SizeTextOverride is { } text ? text.Length > 0 : Size.HasValue;

    /// <summary>
    /// 名前順の並べ替えキー。ドライブだけは表示名ではなくルートパスを使う。
    /// 表示名はシェル由来で「ローカル ディスク (C:)」「Google Drive (G:)」のように
    /// 種別名や製品名で始まるため、そのまま並べるとドライブレター順にならない
    /// （エクスプローラーの「PC」は常に C: → D: … の順）。
    /// </summary>
    public string SortName => IsDrive ? FullPath : Name;

    /// <summary><see cref="SortName"/> の比較用のキー。作る手間が並べ替えの大半を占めるので、行ごとに 1 回だけ作る。</summary>
    internal NameSortKey? NameSortKey => _nameSortKey ??= Services.NameSortKey.Create(SortName);

    private NameSortKey? _nameSortKey;

    public string ModifiedText => Modified?.ToString("g", System.Globalization.CultureInfo.CurrentCulture) ?? "";

    public string CreatedText => Created?.ToString("g", System.Globalization.CultureInfo.CurrentCulture) ?? "";

    /// <summary>行のツールチップ（秒付き日時などの詳細）。</summary>
    public string RowTooltip
        => $"{Name}\n" + LocalizationService.Text("Text.Tooltip.Type", TypeText)
           + (Size is { } s ? "\n" + LocalizationService.Text("Text.Tooltip.Size", FormatSize(s)) : "")
           + (Modified is { } m
               ? "\n" + LocalizationService.Text(
                   "Text.Tooltip.Modified", m.ToString("G", System.Globalization.CultureInfo.CurrentCulture))
               : "")
           + (Location.Length > 0 ? "\n" + LocalizationService.Text("Text.Tooltip.Location", FullPath) : "");

    /// <summary>表示言語が切り替わったときに、文言を含む表示を読み直させる。</summary>
    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(TypeText));
        OnPropertyChanged(nameof(RowTooltip));
    }

    /// <summary>ドライブのファイルシステム（NTFS 等）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TypeText), nameof(RowTooltip))]
    private string? _driveFormat;

    public string TypeText
    {
        get
        {
            if (IsDrive)
            {
                return DriveFormat is { Length: > 0 } fmt
                    ? LocalizationService.Text("Text.Type.LocalDiskFormat", fmt)
                    : LocalizationService.Text("Text.Type.LocalDisk");
            }

            if (IsDirectory) return LocalizationService.Text("Text.Type.FileFolder");
            var ext = Path.GetExtension(Name);
            return string.IsNullOrEmpty(ext)
                ? LocalizationService.Text("Text.Type.File")
                : LocalizationService.Text("Text.Type.ExtFile", ext.TrimStart('.').ToUpperInvariant());
        }
    }

    /// <summary>サイズをエクスプローラー同様の単位付き表記にする。
    /// 数値部分は現在のカルチャの書式（小数点記号・桁区切り）に従う。テラバイト級で GB 値が
    /// 4 桁以上になるため、桁区切りを効かせる書式を使う。
    ///
    /// 端数はエクスプローラーと同じく切り捨てる。四捨五入すると 1048575 B（= 1023.999… KB）が
    /// 「1,024 KB」と表示され、次の単位の 1 MB と区別できなくなるため。</summary>
    public static string FormatSize(long size)
    {
        return size switch
        {
            < 1024 => $"{size:#,##0} B",
            < 1024 * 1024 => $"{TruncateTo(size / 1024.0, 1):#,##0.#} KB",
            < 1024L * 1024 * 1024 => $"{TruncateTo(size / (1024.0 * 1024), 1):#,##0.#} MB",
            _ => $"{TruncateTo(size / (1024.0 * 1024 * 1024), 2):#,##0.##} GB",
        };
    }

    /// <summary>指定桁数で切り捨てる（表示用。丸めで上位単位の値に見えるのを防ぐ）。</summary>
    private static double TruncateTo(double value, int decimals)
    {
        var scale = Math.Pow(10, decimals);
        return Math.Truncate(value * scale) / scale;
    }
}
