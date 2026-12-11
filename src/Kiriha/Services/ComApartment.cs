using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>
/// COM アパートメントの初期化規則と、ole32 / shell32 の共通 P/Invoke 宣言。
/// 終了処理（<see cref="CoUninitialize"/>）は、COM オブジェクトを手放した後の各呼び出し元の finally に置く。
/// </summary>
internal static partial class ComApartment
{
    /// <summary>MTA で初期化する <c>COINIT_MULTITHREADED</c>。</summary>
    internal const uint Multithreaded = 0x0;

    /// <summary>STA で初期化する <c>COINIT_APARTMENTTHREADED</c>。</summary>
    internal const uint ApartmentThreaded = 0x2;

    /// <summary>このスレッドが別のアパートメントで初期化済みであることを示す HRESULT（<c>RPC_E_CHANGED_MODE</c>）。</summary>
    internal const int RpcEChangedMode = unchecked((int)0x80010106);

    /// <summary>
    /// このスレッドの COM を初期化する。<paramref name="shouldUninitialize"/> が true のときだけ、
    /// 呼び出し側が <see cref="CoUninitialize"/> を呼ぶ。
    /// 戻り値の HRESULT が負で <see cref="RpcEChangedMode"/> 以外なら初期化に失敗しており、COM は使えない
    /// （<see cref="RpcEChangedMode"/> は既存のアパートメントのまま使えるので、呼び出し側は続行してよい）。
    /// </summary>
    internal static int Initialize(uint flags, out bool shouldUninitialize)
    {
        var result = CoInitializeEx(0, flags);
        shouldUninitialize = result >= 0;
        return result;
    }

    /// <summary><see cref="Initialize"/> の結果が、COM を使い続けられない失敗かどうか。</summary>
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
