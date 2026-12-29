using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>DirectML に渡す GPU の選択。</summary>
internal static unsafe partial class GpuAdapters
{
    // DXGI_ADAPTER_DESC1 の大きさと、DedicatedVideoMemory・Flags の位置（64 bit）。
    private const int DescriptionBytes = 312, DedicatedOffset = 272, FlagsOffset = 304;
    private const uint SoftwareFlag = 2;

    /// <summary>
    /// 専用メモリが最も多い GPU の番号（DXGI の列挙順）と、その専用メモリの量。調べられなければどちらも 0。
    /// 番号 0 は画面をつないだ GPU なので、内蔵 GPU と専用 GPU を持つノート PC では内蔵側になることがある。
    /// </summary>
    public static (int Index, long DedicatedBytes) FindPreferred()
    {
        var preferred = (Index: 0, DedicatedBytes: 0L);
        var factoryId = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        if (CreateDXGIFactory1(factoryId, out var factory) < 0) return preferred;
        try
        {
            var description = stackalloc byte[DescriptionBytes];
            for (var index = 0; ; index++)
            {
                void* adapter;
                // IDXGIFactory1::EnumAdapters1
                if (((delegate* unmanaged<void*, uint, void**, int>)(*(void***)factory)[12])(factory, (uint)index, &adapter) < 0) return preferred;
                // IDXGIAdapter1::GetDesc1
                var result = ((delegate* unmanaged<void*, byte*, int>)(*(void***)adapter)[10])(adapter, description);
                Release(adapter);
                if (result < 0 || (*(uint*)(description + FlagsOffset) & SoftwareFlag) != 0) continue;
                var dedicated = *(long*)(description + DedicatedOffset);
                if (dedicated > preferred.DedicatedBytes) preferred = (index, dedicated);
            }
        }
        finally
        {
            Release(factory);
        }
    }

    private static void Release(void* instance) => ((delegate* unmanaged<void*, uint>)(*(void***)instance)[2])(instance);

    [LibraryImport("dxgi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CreateDXGIFactory1(in Guid interfaceId, out void* factory);
}
