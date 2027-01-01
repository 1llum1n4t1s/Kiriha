using System.Runtime.InteropServices;

namespace Kiriha.Services;

internal static partial class ComApartment
{
    internal const uint Multithreaded = 0x0;

    internal const uint ApartmentThreaded = 0x2;

    internal const int RpcEChangedMode = unchecked((int)0x80010106);

    internal static int Initialize(uint flags, out bool shouldUninitialize)
    {
        var result = CoInitializeEx(0, flags);
        shouldUninitialize = result >= 0;
        return result;
    }

    internal static bool IsFailure(int initializeResult)
        => initializeResult < 0 && initializeResult != RpcEChangedMode;

    [LibraryImport("ole32.dll")]
    internal static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    internal static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    internal static partial int CoCreateInstance(
        in Guid classId,
        nint outer,
        uint context,
        in Guid interfaceId,
        out nint instance);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int SHCreateItemFromParsingName(
        string path,
        nint bindContext,
        in Guid interfaceId,
        out nint shellItem);
}
