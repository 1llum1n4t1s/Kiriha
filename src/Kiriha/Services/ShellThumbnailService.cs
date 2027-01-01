using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Kiriha.Services;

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

    private static readonly int ShellFileInfoSize = nint.Size + 4 + 4 + (260 * 2) + (80 * 2);

    private const string UnregisteredFileExtension = ".kiriha-unregistered-file-type-57d3e86b";

    private const int EPending = unchecked((int)0x8000000A);

    private const int PendingRetryCount = 3;
    private static readonly TimeSpan PendingRetryDelay = TimeSpan.FromMilliseconds(120);

    private const int ExtractionPending = unchecked((int)0x8004B205);

    private const int ShortPendingThumbnailRetries = 4;
    private const int MaxPendingThumbnailRetries = 15;

    private const FileAttributes RecallAttributes = (FileAttributes)(0x00040000 | 0x00400000);

    private static readonly Guid IidIShellItemImageFactory =
        new("bcc18b79-ba16-442f-80c4-8a59c30c463b");
    private static readonly Guid IidIImageList =
        new("46eb5926-582e-4017-9fdf-e8998daa0950");

    public static Bitmap? TryGetThumbnail(string path, int requestedSize, out bool isPending)
    {
        var bitmap = TryGetShellImage(
            path, requestedSize, SiigbfThumbnailOnly, AlphaFormat.Opaque, pendingRetryCount: 0, out var result);
        isPending = bitmap is null && IsThumbnailPending(result);
        return bitmap;
    }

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

    public static bool IsCloudOnly(string path)
    {
        try
        {
            return (File.GetAttributes(path) & RecallAttributes) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool IsThumbnailPending(int result) => result is ExtractionPending or EPending;

    internal static TimeSpan? GetPendingThumbnailRetryDelay(int attempt)
        => attempt < ShortPendingThumbnailRetries ? TimeSpan.FromMilliseconds(250)
            : attempt < MaxPendingThumbnailRetries ? TimeSpan.FromSeconds(1)
            : null;

    public static Bitmap? TryGetIcon(string path, int requestedSize, bool? isDirectory = null)
    {
        if (UsesPerItemIcon(Path.GetExtension(path)))
        {
            return TryGetShellImage(path, requestedSize, SiigbfIconOnly, AlphaFormat.Premul, PendingRetryCount, out _)
                ?? TryGetSystemImageListIcon(path, requestedSize, isDirectory: isDirectory);
        }

        return TryGetSystemImageListIcon(path, requestedSize, isDirectory: isDirectory)
            ?? TryGetShellImage(path, requestedSize, SiigbfIconOnly, AlphaFormat.Premul, PendingRetryCount, out _);
    }

    public static Bitmap? TryGetIcon(
        string path, int requestedSize, Dictionary<int, Bitmap> sharedByIndex, out bool isShared,
        bool? isDirectory = null)
    {
        isShared = false;
        if (UsesPerItemIcon(Path.GetExtension(path)))
        {
            return TryGetIcon(path, requestedSize, isDirectory);
        }

        if (TryGetSystemImageListIcon(path, requestedSize, sharedByIndex, isDirectory) is { } shared)
        {
            isShared = true;
            return shared;
        }

        return TryGetShellImage(path, requestedSize, SiigbfIconOnly, AlphaFormat.Premul, PendingRetryCount, out _);
    }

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

    public static Bitmap? TryGetFolderIcon(string path, int requestedSize, Dictionary<int, Bitmap> sharedByIndex)
    {
        if (UsesPerItemIcon(Path.GetExtension(path)))
        {
            return TryGetIcon(path, requestedSize, isDirectory: true);
        }

        var initializeResult = ComApartment.Initialize(ComApartment.Multithreaded, out var shouldUninitialize);
        if (ComApartment.IsFailure(initializeResult))
        {
            return null;
        }

        try
        {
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

        return TryGetIcon(path, requestedSize, isDirectory: true);
    }

    private static Bitmap? GetOrAddSharedIcon(
        Dictionary<int, Bitmap> sharedByIndex, int index, int requestedSize, nint imageList)
    {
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

            created.Dispose();
            return sharedByIndex[index];
        }
    }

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
                isDirectory == true ? 0 : ShgfiAttributes,
                out var actualIndex,
                out var shellAttributes,
                out var actualImageList);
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

        return alphaFormat == AlphaFormat.Opaque ? KeepTransparency(bitmap) : bitmap;
    }

    private static unsafe Bitmap KeepTransparency(WriteableBitmap bitmap)
    {
        Bitmap transparent;
        using (var framebuffer = bitmap.Lock())
        {
            var size = framebuffer.Size;
            if (!HasTransparency(new ReadOnlySpan<byte>((void*)framebuffer.Address, checked(framebuffer.RowBytes * size.Height))))
            {
                return bitmap;
            }

            transparent = new Bitmap(
                PixelFormat.Bgra8888, AlphaFormat.Premul, framebuffer.Address, size, bitmap.Dpi, framebuffer.RowBytes);
        }

        bitmap.Dispose();
        return transparent;
    }

    internal static bool HasTransparency(ReadOnlySpan<byte> pixels)
    {
        bool visible = false, transparent = false;
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            var alpha = pixels[i + 3];
            if (pixels[i] > alpha || pixels[i + 1] > alpha || pixels[i + 2] > alpha) return false;
            visible |= alpha != 0;
            transparent |= alpha != byte.MaxValue;
        }

        return visible && transparent;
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
