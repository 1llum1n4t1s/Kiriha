using System.Runtime.InteropServices;

namespace Kiriha.Services;

internal sealed partial class SleepBlocker : IDisposable
{
    private const int DisplayRequired = 0;
    private const int SystemRequired = 1;
    private nint _request;

    public SleepBlocker(string reason, bool display = false)
    {
        var text = Marshal.StringToHGlobalUni(reason);
        try
        {
            var context = new ReasonContext { Flags = 1, Reason = text };
            var request = PowerCreateRequest(in context);
            if (request is 0 or -1)
            {
                Logger.Log($"スリープを防ぐ要求を作れませんでした: {Marshal.GetLastPInvokeError()}", LogLevel.Warning);
                return;
            }

            _request = request;
            if (!PowerSetRequest(request, SystemRequired) || (display && !PowerSetRequest(request, DisplayRequired)))
                Logger.Log($"スリープを防げませんでした: {Marshal.GetLastPInvokeError()}", LogLevel.Warning);
        }
        finally
        {
            Marshal.FreeHGlobal(text);
        }
    }

    public void Dispose()
    {
        var request = Interlocked.Exchange(ref _request, 0);
        if (request != 0) CloseHandle(request);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public nint Reason;
        private readonly nint _reserved1;
        private readonly nint _reserved2;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint PowerCreateRequest(in ReasonContext context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerSetRequest(nint request, int type);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
