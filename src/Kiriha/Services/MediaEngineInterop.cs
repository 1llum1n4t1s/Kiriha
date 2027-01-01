using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Kiriha.Services;

internal static partial class MediaEngineInterop
{
    internal const uint MfVersion = 0x00020070;

    internal const uint MfStartupLite = 1;

    internal const uint DxgiFormatB8G8R8A8Unorm = 87;

    internal const uint WicBitmapCacheOnLoad = 2;

    internal const uint EventError = 5;
    internal const uint EventLoadedMetadata = 10;
    internal const uint EventCanPlay = 14;
    internal const uint EventSeeked = 17;
    internal const uint EventEnded = 19;
    internal const uint EventDurationChange = 21;
    internal const uint EventFormatChange = 1000;
    internal const uint EventFirstFrameReady = 1009;

    internal static readonly Guid ClsidMfMediaEngineClassFactory =
        new("b44392da-499b-446b-a4cb-005fead0e6d5");

    internal static readonly Guid IidIMFMediaEngineClassFactory =
        new("4d645ace-26aa-4688-9be1-df3516990b93");

    internal static readonly Guid ClsidWicImagingFactory =
        new("cacaf262-9370-4615-a13b-9f5539da4c0a");

    internal static readonly Guid IidIWicImagingFactory =
        new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");

    internal static readonly Guid PixelFormat32bppPBGRA =
        new("6fddc324-4e03-4bfe-b185-3d77768dc910");

    internal static readonly Guid AttributeMediaEngineCallback =
        new("c60381b8-83a4-41f8-a3d0-de05076849a9");

    internal static readonly Guid AttributeVideoOutputFormat =
        new("5066893c-8cf9-42bc-8b8a-472212e52726");

    internal static readonly Guid AttributeSynchronousClose =
        new("c3c2e12f-7e0e-4e43-b91c-dc992ccdfa5e");

    [LibraryImport("mfplat.dll")]
    internal static partial int MFStartup(uint version, uint flags);

    [LibraryImport("mfplat.dll")]
    internal static partial int MFCreateAttributes(out nint attributes, uint initialSize);

    internal static int CoCreateInstance(
        in Guid classId,
        nint outer,
        uint context,
        in Guid interfaceId,
        out nint instance)
        => ComApartment.CoCreateInstance(classId, outer, context, interfaceId, out instance);

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}

[GeneratedComInterface]
[Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
internal partial interface IMFAttributes
{
    [PreserveSig] int ReservedGetItem(nint key, nint value);
    [PreserveSig] int ReservedGetItemType(nint key, nint type);
    [PreserveSig] int ReservedCompareItem(nint key, nint value, nint result);
    [PreserveSig] int ReservedCompare(nint theirs, uint matchType, nint result);
    [PreserveSig] int ReservedGetUINT32(nint key, nint value);
    [PreserveSig] int ReservedGetUINT64(nint key, nint value);
    [PreserveSig] int ReservedGetDouble(nint key, nint value);
    [PreserveSig] int ReservedGetGUID(nint key, nint value);
    [PreserveSig] int ReservedGetStringLength(nint key, nint length);
    [PreserveSig] int ReservedGetString(nint key, nint value, uint size, nint length);
    [PreserveSig] int ReservedGetAllocatedString(nint key, nint value, nint length);
    [PreserveSig] int ReservedGetBlobSize(nint key, nint size);
    [PreserveSig] int ReservedGetBlob(nint key, nint buffer, uint size, nint written);
    [PreserveSig] int ReservedGetAllocatedBlob(nint key, nint buffer, nint size);
    [PreserveSig] int ReservedGetUnknown(nint key, in Guid interfaceId, out nint value);
    [PreserveSig] int ReservedSetItem(nint key, nint value);
    [PreserveSig] int ReservedDeleteItem(nint key);
    [PreserveSig] int ReservedDeleteAllItems();

    [PreserveSig] int SetUINT32(in Guid key, uint value);

    [PreserveSig] int ReservedSetUINT64(in Guid key, ulong value);
    [PreserveSig] int ReservedSetDouble(in Guid key, double value);
    [PreserveSig] int ReservedSetGUID(in Guid key, in Guid value);
    [PreserveSig] int ReservedSetString(in Guid key, nint value);
    [PreserveSig] int ReservedSetBlob(in Guid key, nint buffer, uint size);

    [PreserveSig] int SetUnknown(in Guid key, nint value);

    [PreserveSig] int ReservedLockStore();
    [PreserveSig] int ReservedUnlockStore();
    [PreserveSig] int ReservedGetCount(nint count);
    [PreserveSig] int ReservedGetItemByIndex(uint index, nint key, nint value);
    [PreserveSig] int ReservedCopyAllItems(nint destination);
}

[GeneratedComInterface]
[Guid("4d645ace-26aa-4688-9be1-df3516990b93")]
internal partial interface IMFMediaEngineClassFactory
{
    [PreserveSig]
    int CreateInstance(uint flags, IMFAttributes attributes, out nint engine);

    [PreserveSig] int ReservedCreateTimeRange(out nint timeRange);
    [PreserveSig] int ReservedCreateError(out nint error);
}

[GeneratedComInterface]
[Guid("98a1b0bb-03eb-4935-ae7c-93c1fa0e1c93")]
internal partial interface IMFMediaEngine
{
    [PreserveSig] int ReservedGetError(out nint error);
    [PreserveSig] int ReservedSetErrorCode(uint error);
    [PreserveSig] int ReservedSetSourceElements(nint elements);

    [PreserveSig] int SetSource(nint url);

    [PreserveSig] int ReservedGetCurrentSource(out nint url);
    [PreserveSig] ushort ReservedGetNetworkState();
    [PreserveSig] int ReservedGetPreload();
    [PreserveSig] int ReservedSetPreload(int preload);
    [PreserveSig] int ReservedGetBuffered(out nint ranges);

    [PreserveSig] int Load();

    [PreserveSig] int ReservedCanPlayType(nint type, out int answer);

    [PreserveSig] ushort GetReadyState();

    [PreserveSig] int ReservedIsSeeking();

    [PreserveSig] double GetCurrentTime();

    [PreserveSig] int SetCurrentTime(double seconds);

    [PreserveSig] double ReservedGetStartTime();

    [PreserveSig] double GetDuration();

    [PreserveSig] int IsPaused();

    [PreserveSig] double ReservedGetDefaultPlaybackRate();
    [PreserveSig] int ReservedSetDefaultPlaybackRate(double rate);

    [PreserveSig] double GetPlaybackRate();

    [PreserveSig] int SetPlaybackRate(double rate);

    [PreserveSig] int ReservedGetPlayed(out nint ranges);
    [PreserveSig] int ReservedGetSeekable(out nint ranges);

    [PreserveSig] int IsEnded();

    [PreserveSig] int ReservedGetAutoPlay();
    [PreserveSig] int ReservedSetAutoPlay(int autoPlay);
    [PreserveSig] int ReservedGetLoop();

    [PreserveSig] int SetLoop(int loop);

    [PreserveSig] int Play();

    [PreserveSig] int Pause();

    [PreserveSig] int ReservedGetMuted();

    [PreserveSig] int SetMuted(int muted);

    [PreserveSig] double ReservedGetVolume();

    [PreserveSig] int SetVolume(double volume);

    [PreserveSig] int HasVideo();

    [PreserveSig] int HasAudio();

    [PreserveSig] int GetNativeVideoSize(out uint width, out uint height);

    [PreserveSig] int ReservedGetVideoAspectRatio(out uint x, out uint y);

    [PreserveSig] int Shutdown();

    [PreserveSig]
    int TransferVideoFrame(
        nint destination,
        nint sourceRect,
        in MediaEngineInterop.NativeRect destinationRect,
        nint borderColor);

    [PreserveSig] int OnVideoStreamTick(out long presentationTime);
}

[GeneratedComInterface]
[Guid("fee7c112-e776-42b5-9bbf-0048524e2bd5")]
internal partial interface IMFMediaEngineNotify
{
    [PreserveSig]
    int EventNotify(uint mediaEvent, nuint param1, uint param2);
}

[GeneratedComInterface]
[Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70")]
internal partial interface IWICImagingFactory
{
    [PreserveSig] int ReservedCreateDecoderFromFilename(nint a, nint b, uint c, uint d, out nint e);
    [PreserveSig] int ReservedCreateDecoderFromStream(nint a, nint b, uint c, out nint d);
    [PreserveSig] int ReservedCreateDecoderFromFileHandle(nuint a, nint b, uint c, out nint d);
    [PreserveSig] int ReservedCreateComponentInfo(in Guid a, out nint b);
    [PreserveSig] int ReservedCreateDecoder(in Guid a, nint b, out nint c);
    [PreserveSig] int ReservedCreateEncoder(in Guid a, nint b, out nint c);
    [PreserveSig] int ReservedCreatePalette(out nint a);
    [PreserveSig] int ReservedCreateFormatConverter(out nint a);
    [PreserveSig] int ReservedCreateBitmapScaler(out nint a);
    [PreserveSig] int ReservedCreateBitmapClipper(out nint a);
    [PreserveSig] int ReservedCreateBitmapFlipRotator(out nint a);
    [PreserveSig] int ReservedCreateStream(out nint a);
    [PreserveSig] int ReservedCreateColorContext(out nint a);
    [PreserveSig] int ReservedCreateColorTransformer(out nint a);

    [PreserveSig]
    int CreateBitmap(uint width, uint height, in Guid pixelFormat, uint cacheOption, out nint bitmap);
}

[GeneratedComInterface]
[Guid("00000121-a8f2-4877-ba0a-fd2b6645fb94")]
internal partial interface IWICBitmap
{
    [PreserveSig] int GetSize(out uint width, out uint height);
    [PreserveSig] int ReservedGetPixelFormat(out Guid format);
    [PreserveSig] int ReservedGetResolution(out double dpiX, out double dpiY);
    [PreserveSig] int ReservedCopyPalette(nint palette);
    [PreserveSig] int CopyPixels(nint rect, uint stride, uint bufferSize, nint buffer);

    [PreserveSig] int ReservedLock(nint rect, uint flags, out nint bitmapLock);

    [PreserveSig] int ReservedSetPalette(nint palette);
    [PreserveSig] int ReservedSetResolution(double dpiX, double dpiY);
}
