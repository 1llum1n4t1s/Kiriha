using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Kiriha.Services;

/// <summary>Windows Shell のサムネイルハンドラーから動画・RAW画像などのプレビュー画像を取得する。</summary>
internal static partial class ShellThumbnailService
{
    private const uint SiigbfIconOnly = 0x00000004;
    private const uint SiigbfThumbnailOnly = 0x00000008;
    private const uint ShgfiUseFileAttributes = 0x00000010;
    private const uint ShgfiAttributes = 0x00000800;
    private const uint ShgfiSysIconIndex = 0x00004000;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint SfgaoStream = 0x00400000;
    private const uint SfgaoFolder = 0x20000000;
    private const uint IldTransparent = 0x00000001;
    private const uint DiMask = 0x00000001;
    private const uint DiNormal = 0x00000003;
    private const uint DibRgbColors = 0;
    private const uint BiRgb = 0;
    private const int ShilLarge = 0;
    private const int ShilSmall = 1;
    private const int ShilExtraLarge = 2;
    private const int ShilJumbo = 4;

    /// <summary>SHFILEINFOW 全体の大きさ。先頭 3 フィールドだけを読み、文字列領域は Shell の書き込み先として確保する。</summary>
    private static readonly int ShellFileInfoSize = nint.Size + 4 + 4 + (260 * 2) + (80 * 2);

    /// <summary>登録がまず存在しない拡張子。実パスから返った番号が汎用ファイルアイコンかを判別する。</summary>
    private const string UnregisteredFileExtension = ".kiriha-unregistered-file-type-57d3e86b";

    /// <summary>GetImage が「その画像はまだ用意できていない」ことを示す HRESULT。抽出はシェル側で
    /// 進んでいるため、少し待って取り直せば取れる一時的な失敗（恒久的な失敗と区別する）。</summary>
    private const int EPending = unchecked((int)0x8000000A);

    /// <summary>E_PENDING の取り直し回数と間隔。呼び出し元は 1 項目につき 1 回しか要求しないため、
    /// ここで取り切らないとアイコンが空欄のまま残る（実測: 起動直後に一覧の項目を一斉要求すると
    /// フォルダーがランダムに 0x8000000A を返し、1 回目の取り直しでほぼ埋まる）。
    /// 待つのはバックグラウンドスレッドで、上限も短いため一覧表示の応答には影響しない。</summary>
    private const int PendingRetryCount = 3;
    private static readonly TimeSpan PendingRetryDelay = TimeSpan.FromMilliseconds(120);

    /// <summary>GetImage が「サムネイルを取り寄せている途中」を示す HRESULT（WTS_E_EXTRACTIONPENDING）。
    /// OneDrive の同期フォルダーでは、実体がローカルにあるファイルでも、初めて要求したサイズごとに
    /// まずこの値が返り、1～2 秒後に同じ要求を出し直すと取れる（実測）。</summary>
    private const int ExtractionPending = unchecked((int)0x8004B205);

    /// <summary>準備中のサムネイルを取り直す間隔。最初の 1 秒は細かく、その後は 1 秒おきに、合計約 12 秒待つ。</summary>
    private const int ShortPendingThumbnailRetries = 4;
    private const int MaxPendingThumbnailRetries = 15;

    /// <summary>中身を読むと原本のダウンロードが始まるファイルの属性
    /// （FILE_ATTRIBUTE_RECALL_ON_OPEN / FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS）。</summary>
    private const FileAttributes RecallAttributes = (FileAttributes)(0x00040000 | 0x00400000);

    private static readonly Guid IidIShellItemImageFactory =
        new("bcc18b79-ba16-442f-80c4-8a59c30c463b");
    private static readonly Guid IidIImageList =
        new("46eb5926-582e-4017-9fdf-e8998daa0950");

    /// <summary>
    /// Shell が生成したサムネイルを Avalonia の Bitmap へコピーする。
    /// サムネイルハンドラーやコーデックがない場合は null を返す。
    /// </summary>
    /// <param name="path">対象の絶対パス。</param>
    /// <param name="requestedSize">外接矩形の一辺（画素）。</param>
    /// <param name="isPending">取り寄せの途中で、<see cref="GetPendingThumbnailRetryDelay"/> だけ待って
    /// 同じ要求を出し直せば取れる見込みがあるか。恒久的な失敗では false。</param>
    public static Bitmap? TryGetThumbnail(string path, int requestedSize, out bool isPending)
    {
        var bitmap = TryGetShellImage(
            path, requestedSize, SiigbfThumbnailOnly, AlphaFormat.Opaque, pendingRetryCount: 0, out var result);
        isPending = bitmap is null && IsThumbnailPending(result);
        return bitmap;
    }

    /// <summary>準備中のサムネイルを、取れるまで呼び出しスレッドで待って取得する。1 枚だけを表示する
    /// プレビュー・ギャラリー・ビューアー用。多数を並べる一覧では、待つ間に同時実行枠を塞がないよう
    /// <see cref="TryGetThumbnail"/> を使って枠の外で待つ。</summary>
    public static Bitmap? WaitForThumbnail(string path, int requestedSize, CancellationToken token)
    {
        for (var attempt = 0; !token.IsCancellationRequested; attempt++)
        {
            var bitmap = TryGetThumbnail(path, requestedSize, out var isPending);
            if (!isPending || GetPendingThumbnailRetryDelay(attempt) is not { } delay)
            {
                return bitmap;
            }

            Thread.Sleep(delay);
        }

        return null;
    }

    /// <summary>原本が手元に無い、OneDrive などのクラウドのみのファイルか。属性だけを見るのでダウンロードは起きない。</summary>
    public static bool IsCloudOnly(string path)
    {
        try
        {
            return (File.GetAttributes(path) & RecallAttributes) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 読めない理由は、後に続く読み込み側が扱う。
            return false;
        }
    }

    internal static bool IsThumbnailPending(int result) => result is ExtractionPending or EPending;

    /// <summary>準備中だった <paramref name="attempt"/> 回目（0 始まり）の要求の後に待つ時間。打ち切るなら null。</summary>
    internal static TimeSpan? GetPendingThumbnailRetryDelay(int attempt)
        => attempt < ShortPendingThumbnailRetries ? TimeSpan.FromMilliseconds(250)
            : attempt < MaxPendingThumbnailRetries ? TimeSpan.FromSeconds(1)
            : null;

    /// <summary>Shell が項目に割り当てた Windows 標準アイコンを取得する。
    /// サムネイルと違って代わりに出せる絵が無く、取れなければ空欄になってしまうため、
    /// 一時的な失敗（E_PENDING）はここで取り切る。</summary>
    public static Bitmap? TryGetIcon(string path, int requestedSize)
    {
        // 実行ファイル・ショートカット・アイコン類は項目自身が絵を持つ。ImageFactory はその絵を
        // 要求サイズいっぱいで返す一方、jumbo system list では小さい絵が 256 px の中央に置かれる
        // 形式もあるため、この種類だけは従来経路を先にする。
        if (UsesPerItemIcon(Path.GetExtension(path)))
        {
            return TryGetShellImage(path, requestedSize, SiigbfIconOnly, AlphaFormat.Premul, PendingRetryCount, out _)
                ?? TryGetSystemImageListIcon(path, requestedSize);
        }

        return TryGetSystemImageListIcon(path, requestedSize)
            ?? TryGetShellImage(path, requestedSize, SiigbfIconOnly, AlphaFormat.Premul, PendingRetryCount, out _);
    }

    /// <summary>
    /// 一覧用の <see cref="TryGetIcon(string, int)"/>。システムイメージ一覧の番号が同じ項目には
    /// <paramref name="sharedByIndex"/> の画像を共有して返す。<paramref name="isShared"/> が true の画像は
    /// 呼び出し側で解放しないこと。項目固有のアイコンを持つ形式と一覧から取れない項目は、従来どおり
    /// 呼び出し側が所有する画像を返す。
    /// </summary>
    public static Bitmap? TryGetIcon(
        string path, int requestedSize, Dictionary<int, Bitmap> sharedByIndex, out bool isShared,
        bool? isDirectory = null)
    {
        isShared = false;
        if (UsesPerItemIcon(Path.GetExtension(path)))
        {
            return TryGetIcon(path, requestedSize);
        }

        if (TryGetSystemImageListIcon(path, requestedSize, sharedByIndex, isDirectory) is { } shared)
        {
            isShared = true;
            return shared;
        }

        return TryGetShellImage(path, requestedSize, SiigbfIconOnly, AlphaFormat.Premul, PendingRetryCount, out _);
    }

    /// <summary>
    /// 拡張子（".md" など）に登録された Windows のアイコンを取得する。ファイルの実在は要らない。
    /// 新規ファイルの一覧のように、まだファイルが無い種類の絵を出すために使う。
    /// 取得できなければ null（呼び出し側はグリフで代用する）。
    /// </summary>
    public static Bitmap? TryGetExtensionIcon(string extension, int size = 32)
    {
        if (string.IsNullOrEmpty(extension) || size <= 0)
        {
            return null;
        }

        var initializeResult = ComApartment.Initialize(ComApartment.Multithreaded, out var shouldUninitialize);
        if (ComApartment.IsFailure(initializeResult))
        {
            return null;
        }

        try
        {
            return TryGetSystemIconIndex(
                    extension,
                    FileAttributeNormal,
                    ShgfiUseFileAttributes,
                    out var index,
                    out _,
                    out var imageList)
                ? TryCopySystemIcon(index, size, imageList)
                : null;
        }
        catch (Exception ex)
        {
            Logger.LogException($"拡張子のアイコンを読み込めませんでした: {extension}", ex);
            return null;
        }
        finally
        {
            if (shouldUninitialize)
            {
                ComApartment.CoUninitialize();
            }
        }
    }

    /// <summary>
    /// フォルダーツリー用の <see cref="TryGetIcon"/>。システムイメージ一覧の番号が同じフォルダーには
    /// <paramref name="sharedByIndex"/> の画像を共有して返す（呼び出し側は解放しないこと）。
    /// desktop.ini などの固有アイコンは番号が異なるため、別の画像になる。
    /// 辞書の参照と追加は辞書自体を lock するので、1 つの辞書を並行する呼び出しで共有できる。
    /// </summary>
    public static Bitmap? TryGetFolderIcon(string path, int requestedSize, Dictionary<int, Bitmap> sharedByIndex)
    {
        // 「x.exe」のような名前のフォルダーは、一覧と同じ経路（項目ごとの画像）にそろえる。
        if (UsesPerItemIcon(Path.GetExtension(path)))
        {
            return TryGetIcon(path, requestedSize);
        }

        var initializeResult = ComApartment.Initialize(ComApartment.Multithreaded, out var shouldUninitialize);
        if (ComApartment.IsFailure(initializeResult))
        {
            return null;
        }

        try
        {
            // 対象はフォルダーと分かっているので属性を問い合わせない。SHGFI_ATTRIBUTES を付けると
            // 1 フォルダーあたり約 23ms かかり、番号だけなら約 2ms で済む（実測）。
            if (TryGetSystemIconIndex(path, 0, 0, out var index, out _, out var imageList))
            {
                if (GetOrAddSharedIcon(sharedByIndex, index, requestedSize, imageList) is { } shared)
                {
                    return shared;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogException($"フォルダーのアイコンを読み込めませんでした: {path}", ex);
        }
        finally
        {
            if (shouldUninitialize)
            {
                ComApartment.CoUninitialize();
            }
        }

        return TryGetIcon(path, requestedSize);
    }

    /// <summary>番号に対応する共有画像を返し、無ければ作って表へ加える。</summary>
    private static Bitmap? GetOrAddSharedIcon(
        Dictionary<int, Bitmap> sharedByIndex, int index, int requestedSize, nint imageList)
    {
        // 応答の遅い呼び出しで他の場所を待たせないよう、lock は表の参照と追加だけにする
        lock (sharedByIndex)
        {
            if (sharedByIndex.TryGetValue(index, out var existing))
            {
                return existing;
            }
        }

        if (TryCopySystemIcon(index, requestedSize, imageList) is not { } created)
        {
            return null;
        }

        lock (sharedByIndex)
        {
            if (sharedByIndex.TryAdd(index, created))
            {
                return created;
            }

            // 並行する呼び出しが先に追加した。作った画像は誰にも渡していないので解放する
            created.Dispose();
            return sharedByIndex[index];
        }
    }

    /// <summary>
    /// Explorer と同じシステムイメージ一覧からアイコンを取得する。クラウドプロバイダーが実パスに
    /// 汎用ファイルアイコンを返した場合だけ、拡張子に登録されたアイコンへ切り替える。
    /// <paramref name="sharedByIndex"/> を渡すと、同じ番号の画像を共有して返す。
    /// </summary>
    private static Bitmap? TryGetSystemImageListIcon(
        string path, int requestedSize, Dictionary<int, Bitmap>? sharedByIndex = null, bool? isDirectory = null)
    {
        if (string.IsNullOrEmpty(path) || requestedSize <= 0)
        {
            return null;
        }

        var initializeResult = ComApartment.Initialize(ComApartment.Multithreaded, out var shouldUninitialize);
        if (ComApartment.IsFailure(initializeResult))
        {
            return null;
        }

        try
        {
            var hasActualIndex = TryGetSystemIconIndex(
                path,
                0,
                ShgfiAttributes,
                out var actualIndex,
                out var shellAttributes,
                out var actualImageList);
            // ZIP などは Shell 上で FOLDER と STREAM を両方持つ。拡張子に関連付けられた
            // ファイルアイコンを使うべき項目なので、実ファイル属性が Directory の場合だけ加える。
            var isFolderOrDrive = (hasActualIndex && IsShellFolder(shellAttributes))
                || (isDirectory ?? IsDirectoryOrDrive(path));
            var extension = isFolderOrDrive ? string.Empty : Path.GetExtension(path);
            var prefersActualItemIcon = UsesPerItemIcon(extension);

            int? extensionIndex = null;
            int? genericIndex = null;
            if (!isFolderOrDrive && extension.Length > 0 && (!hasActualIndex || !prefersActualItemIcon))
            {
                if (TryGetSystemIconIndex(
                        extension,
                        FileAttributeNormal,
                        ShgfiUseFileAttributes,
                        out var resolvedExtensionIndex,
                        out _,
                        out var extensionImageList))
                {
                    extensionIndex = resolvedExtensionIndex;
                    if (actualImageList == 0)
                    {
                        actualImageList = extensionImageList;
                    }
                }

                if (hasActualIndex
                    && TryGetSystemIconIndex(
                        UnregisteredFileExtension,
                        FileAttributeNormal,
                        ShgfiUseFileAttributes,
                        out var resolvedGenericIndex,
                        out _,
                        out _))
                {
                    genericIndex = resolvedGenericIndex;
                }
            }

            var selectedIndex = SelectSystemIconIndex(
                hasActualIndex ? actualIndex : null,
                extensionIndex,
                genericIndex,
                isFolderOrDrive,
                prefersActualItemIcon);
            if (selectedIndex is not { } index)
            {
                return null;
            }

            return sharedByIndex is null
                ? TryCopySystemIcon(index, requestedSize, actualImageList)
                : GetOrAddSharedIcon(sharedByIndex, index, requestedSize, actualImageList);
        }
        catch (Exception ex)
        {
            // システムイメージ一覧が利用できない環境でも、従来の ImageFactory 経路を残す。
            Logger.LogException($"システムアイコン一覧から読み込めませんでした: {path}", ex);
            return null;
        }
        finally
        {
            if (shouldUninitialize)
            {
                ComApartment.CoUninitialize();
            }
        }
    }

    /// <summary>実パス・拡張子・汎用ファイルの各番号から使用する番号を決める。</summary>
    internal static int? SelectSystemIconIndex(
        int? actualIndex,
        int? extensionIndex,
        int? genericIndex,
        bool isFolderOrDrive,
        bool prefersActualItemIcon)
    {
        if (actualIndex is { } actual
            && (isFolderOrDrive
                || prefersActualItemIcon
                || genericIndex is null
                || actual != genericIndex.Value))
        {
            return actual;
        }

        return extensionIndex ?? actualIndex;
    }

    /// <summary>内容またはメタデータに項目固有のアイコンを持てる形式は実パスの結果を優先する。</summary>
    internal static bool UsesPerItemIcon(string extension)
        => extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ico", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".cur", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ani", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".scr", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".cpl", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".url", StringComparison.OrdinalIgnoreCase);

    internal static bool IsShellFolder(uint shellAttributes)
        => (shellAttributes & SfgaoFolder) != 0
            && (shellAttributes & SfgaoStream) == 0;

    private static bool IsDirectoryOrDrive(string path)
    {
        if (WindowsPathIdentity.IsRoot(path))
        {
            return true;
        }

        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) != 0;
        }
        catch
        {
            return Directory.Exists(path);
        }
    }

    internal static bool TryGetSystemIconIndex(
        string path,
        uint fileAttributes,
        uint additionalFlags,
        out int iconIndex,
        out uint shellAttributes,
        out nint imageList)
    {
        var buffer = Marshal.AllocHGlobal(ShellFileInfoSize);
        try
        {
            // 初回の型別アイコン照会を並行すると、Shell の初期化が終わるまで 0 が返ることがある。
            // 実ファイルへの照会は再試行せず、ファイルへ触れない拡張子照会だけ短時間取り直す。
            var retryCount = (additionalFlags & ShgfiUseFileAttributes) != 0 ? PendingRetryCount : 0;
            for (var attempt = 0; ; attempt++)
            {
                imageList = SHGetFileInfo(
                    path,
                    fileAttributes,
                    buffer,
                    (uint)ShellFileInfoSize,
                    ShgfiSysIconIndex | additionalFlags);
                if (imageList != 0 || attempt >= retryCount) break;
                Thread.Sleep(PendingRetryDelay * (attempt + 1));
            }
            if (imageList == 0)
            {
                iconIndex = 0;
                shellAttributes = 0;
                return false;
            }

            iconIndex = Marshal.ReadInt32(buffer, nint.Size);
            shellAttributes = unchecked((uint)Marshal.ReadInt32(buffer, nint.Size + 4));
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static Bitmap? TryCopySystemIcon(int iconIndex, int requestedSize, nint fallbackImageList)
    {
        if (SHGetImageList(SelectImageListSize(requestedSize), IidIImageList, out var imageListPointer) >= 0
            && imageListPointer != 0)
        {
            // 共有 RCW は FinalRelease の対象にならないため、呼び出しごとの COM 参照を確実に
            // 解放できる固有ラッパーを作る（Wrap は SHGetImageList が返した生ポインターの参照も落とす）。
            // システム一覧そのものの所有権は Windows 側にある。
            var imageList = ComRelease.Wrap<IImageList>(imageListPointer);

            try
            {
                if (imageList.GetIcon(iconIndex, IldTransparent, out var icon) >= 0 && icon != 0)
                {
                    try
                    {
                        if (DrawIconToBitmap(icon, requestedSize) is { } bitmap)
                        {
                            return bitmap;
                        }
                    }
                    finally
                    {
                        _ = DestroyIcon(icon);
                    }
                }
            }
            finally
            {
                ComRelease.Release(imageList);
            }
        }

        // Common Controls v6 の activation context がないホストでは、SHGetFileInfo と
        // SHGetImageList が別世代の一覧を返して番号が一致しない。SHGetFileInfo が返した
        // 読み取り専用 HIMAGELIST から同じ番号を取れば、少なくとも既定の大アイコンは表示できる。
        if (fallbackImageList == 0)
        {
            return null;
        }

        var fallbackIcon = ImageListGetIcon(fallbackImageList, iconIndex, IldTransparent);
        if (fallbackIcon == 0)
        {
            return null;
        }

        try
        {
            return DrawIconToBitmap(fallbackIcon, requestedSize);
        }
        finally
        {
            _ = DestroyIcon(fallbackIcon);
        }
    }

    internal static int SelectImageListSize(int requestedSize)
        => requestedSize <= 16
            ? ShilSmall
            : requestedSize <= 32
                ? ShilLarge
                : requestedSize <= 48
                    ? ShilExtraLarge
                    : ShilJumbo;

    private static Bitmap? DrawIconToBitmap(nint icon, int requestedSize)
    {
        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = requestedSize,
                Height = -requestedSize,
                Planes = 1,
                BitCount = 32,
                Compression = BiRgb,
                SizeImage = checked((uint)(requestedSize * requestedSize * 4)),
            },
        };
        var bitmap = CreateDIBSection(0, ref info, DibRgbColors, out var bits, 0, 0);
        if (bitmap == 0 || bits == 0)
        {
            if (bitmap != 0)
            {
                _ = DeleteObject(bitmap);
            }

            return null;
        }

        try
        {
            // DIB の初期内容は保証されないため 0 で埋める。以前は同サイズの managed 配列（320px で約 400KB、
            // LOH 行き）を毎回確保して Marshal.Copy していたが、アンマネージド領域を直接クリアすれば十分。
            FillUnmanaged(bits, checked(requestedSize * requestedSize * 4), 0);
            var deviceContext = CreateCompatibleDC(0);
            if (deviceContext == 0)
            {
                return null;
            }

            try
            {
                var previous = SelectObject(deviceContext, bitmap);
                if (previous == 0 || previous == -1)
                {
                    return null;
                }

                try
                {
                    if (!DrawIconEx(
                            deviceContext,
                            0,
                            0,
                            icon,
                            requestedSize,
                            requestedSize,
                            0,
                            0,
                            DiNormal))
                    {
                        return null;
                    }

                    if (!HasVisibleAlpha(bits, checked(requestedSize * requestedSize))
                        && !ApplyIconMask(icon, requestedSize, bits))
                    {
                        return null;
                    }
                }
                finally
                {
                    _ = SelectObject(deviceContext, previous);
                }
            }
            finally
            {
                _ = DeleteDC(deviceContext);
            }

            return CopyBitmap(bitmap, AlphaFormat.Premul);
        }
        finally
        {
            _ = DeleteObject(bitmap);
        }
    }

    /// <summary>CreateDIBSection が返したアンマネージドのピクセル領域を指定値で埋める。
    /// 呼び出し側が DIB を保持している間（DeleteObject 前）だけ使うこと。</summary>
    private static unsafe void FillUnmanaged(nint bits, int byteCount, byte value)
        => new Span<byte>((void*)bits, byteCount).Fill(value);

    private static bool HasVisibleAlpha(nint bits, int pixelCount)
    {
        for (var index = 3; index < checked(pixelCount * 4); index += 4)
        {
            if (Marshal.ReadByte(bits, index) != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 古い mask-only HICON は DrawIconEx 後も alpha が全て 0 のままになる。
    /// 同じ大きさへ AND mask を描画し、透明部分と不透明部分を alpha に戻す。
    /// </summary>
    private static bool ApplyIconMask(nint icon, int requestedSize, nint targetBits)
    {
        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = requestedSize,
                Height = -requestedSize,
                Planes = 1,
                BitCount = 32,
                Compression = BiRgb,
                SizeImage = checked((uint)(requestedSize * requestedSize * 4)),
            },
        };
        var maskBitmap = CreateDIBSection(0, ref info, DibRgbColors, out var maskBits, 0, 0);
        if (maskBitmap == 0 || maskBits == 0)
        {
            if (maskBitmap != 0)
            {
                _ = DeleteObject(maskBitmap);
            }

            return false;
        }

        try
        {
            // AND mask 描画前の白地。managed 配列を経由せず DIB を直接 0xFF で埋める。
            FillUnmanaged(maskBits, checked(requestedSize * requestedSize * 4), byte.MaxValue);

            var deviceContext = CreateCompatibleDC(0);
            if (deviceContext == 0)
            {
                return false;
            }

            try
            {
                var previous = SelectObject(deviceContext, maskBitmap);
                if (previous == 0 || previous == -1)
                {
                    return false;
                }

                try
                {
                    if (!DrawIconEx(
                            deviceContext,
                            0,
                            0,
                            icon,
                            requestedSize,
                            requestedSize,
                            0,
                            0,
                            DiMask))
                    {
                        return false;
                    }
                }
                finally
                {
                    _ = SelectObject(deviceContext, previous);
                }
            }
            finally
            {
                _ = DeleteDC(deviceContext);
            }

            var hasOpaquePixel = false;
            for (var pixel = 0; pixel < requestedSize * requestedSize; pixel++)
            {
                var offset = pixel * 4;
                var isOpaque = Marshal.ReadByte(maskBits, offset) < 128;
                Marshal.WriteByte(targetBits, offset + 3, isOpaque ? byte.MaxValue : byte.MinValue);
                hasOpaquePixel |= isOpaque;
            }

            return hasOpaquePixel;
        }
        finally
        {
            _ = DeleteObject(maskBitmap);
        }
    }

    private static Bitmap? TryGetShellImage(
        string path,
        int requestedSize,
        uint flags,
        AlphaFormat alphaFormat,
        int pendingRetryCount,
        out int imageResult)
    {
        imageResult = 0;
        var initializeResult = ComApartment.Initialize(ComApartment.Multithreaded, out var shouldUninitialize);
        if (ComApartment.IsFailure(initializeResult))
        {
            return null;
        }

        try
        {
            if (ComApartment.SHCreateItemFromParsingName(
                    path,
                    0,
                    IidIShellItemImageFactory,
                    out var factoryPointer) < 0
                || factoryPointer == 0)
            {
                return null;
            }

            // UniqueInstance で包まないと、下の ComRelease.Release が COM 参照を落とせない。
            var factory = ComRelease.Wrap<IShellItemImageFactory>(factoryPointer);

            try
            {
                if (!TryGetImageWithPendingRetry(
                        factory, requestedSize, flags, pendingRetryCount, out var hBitmap, out imageResult))
                {
                    return null;
                }

                try
                {
                    return CopyBitmap(hBitmap, alphaFormat);
                }
                finally
                {
                    _ = DeleteObject(hBitmap);
                }
            }
            finally
            {
                // 1 ファイルにつき 2 回（低解像度→高解像度）通る最頻経路。ここを放置すると
                // シェルのサムネイルハンドラーが GC まで生き残る。
                ComRelease.Release(factory);
            }
        }
        finally
        {
            if (shouldUninitialize)
            {
                ComApartment.CoUninitialize();
            }
        }
    }

    /// <summary>E_PENDING（まだ用意できていない）だけを取り直しながら画像を取得する。
    /// それ以外の失敗はハンドラーやコーデックが無いなど恒久的な理由なので即座に諦める。</summary>
    private static bool TryGetImageWithPendingRetry(
        IShellItemImageFactory factory,
        int requestedSize,
        uint flags,
        int retryCount,
        out nint hBitmap,
        out int imageResult)
    {
        for (var attempt = 0; ; attempt++)
        {
            imageResult = factory.GetImage(
                new NativeSize(requestedSize, requestedSize),
                flags,
                out hBitmap);
            if (imageResult >= 0 && hBitmap != 0)
            {
                return true;
            }

            if (imageResult != EPending || attempt >= retryCount)
            {
                hBitmap = 0;
                return false;
            }

            // 抽出が終わるのを待つ。呼び出し元は専用スレッド（Task.Run）なので UI は止まらない。
            // 間隔を伸ばしていくのは、初回生成に時間がかかる項目でも取り切れるようにするため。
            Thread.Sleep(PendingRetryDelay * (attempt + 1));
        }
    }

    private static Bitmap? CopyBitmap(nint hBitmap, AlphaFormat alphaFormat)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<NativeBitmap>(), out var source) == 0
            || source.Width <= 0
            || source.Height == 0)
        {
            return null;
        }

        var width = source.Width;
        var height = Math.Abs(source.Height);
        var bitmap = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            alphaFormat);

        var copied = false;
        using (var framebuffer = bitmap.Lock())
        {
            if (framebuffer.RowBytes == checked(width * 4))
            {
                var info = new BitmapInfo
                {
                    Header = new BitmapInfoHeader
                    {
                        Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                        Width = width,
                        Height = -height,
                        Planes = 1,
                        BitCount = 32,
                        Compression = BiRgb,
                        SizeImage = checked((uint)(framebuffer.RowBytes * height)),
                    },
                };

                var deviceContext = GetDC(0);
                if (deviceContext != 0)
                {
                    try
                    {
                        copied = GetDIBits(
                            deviceContext,
                            hBitmap,
                            0,
                            (uint)height,
                            framebuffer.Address,
                            ref info,
                            DibRgbColors) == height;
                    }
                    finally
                    {
                        _ = ReleaseDC(0, deviceContext);
                    }
                }
            }
        }

        if (!copied)
        {
            bitmap.Dispose();
            return null;
        }

        return bitmap;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfo(
        string path,
        uint fileAttributes,
        nint fileInfo,
        uint fileInfoSize,
        uint flags);

    [LibraryImport("shell32.dll")]
    private static partial int SHGetImageList(int imageList, in Guid interfaceId, out nint result);

    [LibraryImport("comctl32.dll", EntryPoint = "ImageList_GetIcon")]
    private static partial nint ImageListGetIcon(nint imageList, int index, uint flags);

    [LibraryImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static partial int GetObject(nint handle, int bufferSize, out NativeBitmap bitmap);

    [LibraryImport("gdi32.dll")]
    private static partial int GetDIBits(
        nint deviceContext,
        nint bitmap,
        uint startScan,
        uint scanLines,
        nint bits,
        ref BitmapInfo bitmapInfo,
        uint usage);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint handle);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint deviceContext);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint deviceContext);

    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint deviceContext, nint graphicsObject);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(
        nint deviceContext,
        ref BitmapInfo bitmapInfo,
        uint usage,
        out nint bits,
        nint section,
        uint offset);

    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint window);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint window, nint deviceContext);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DrawIconEx(
        nint deviceContext,
        int x,
        int y,
        nint icon,
        int width,
        int height,
        uint animationStep,
        nint flickerFreeBrush,
        uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct NativeSize
    {
        public readonly int Width;
        public readonly int Height;

        public NativeSize(int width, int height)
        {
            Width = width;
            Height = height;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public nint Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ColorsUsed;
        public uint ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }
}

[GeneratedComInterface]
[Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
internal partial interface IShellItemImageFactory
{
    [PreserveSig]
    int GetImage(
        ShellThumbnailService.NativeSize size,
        uint flags,
        out nint bitmap);
}

/// <summary>SHGetImageList が返すシステムイメージ一覧。GetIcon までの vtable 順を保つ。</summary>
[GeneratedComInterface]
[Guid("46eb5926-582e-4017-9fdf-e8998daa0950")]
internal partial interface IImageList
{
    [PreserveSig]
    int Add(nint image, nint mask, out int index);

    [PreserveSig]
    int ReplaceIcon(int index, nint icon, out int replacedIndex);

    [PreserveSig]
    int SetOverlayImage(int imageIndex, int overlayIndex);

    [PreserveSig]
    int Replace(int index, nint image, nint mask);

    [PreserveSig]
    int AddMasked(nint image, uint maskColor, out int index);

    [PreserveSig]
    int Draw(nint drawParameters);

    [PreserveSig]
    int Remove(int index);

    [PreserveSig]
    int GetIcon(int index, uint flags, out nint icon);
}
