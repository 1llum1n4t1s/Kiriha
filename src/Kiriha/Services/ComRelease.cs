using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Kiriha.Services;

internal static class ComRelease
{
    private static readonly StrategyBasedComWrappers Wrappers = new();

    internal static T Wrap<T>(nint pointer) where T : class
    {
        ArgumentOutOfRangeException.ThrowIfZero(pointer);
        object rcw;
        try
        {
            rcw = Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(pointer);
        }

        return Cast<T>(rcw);
    }

    internal static T WrapBorrowed<T>(nint pointer) where T : class
    {
        ArgumentOutOfRangeException.ThrowIfZero(pointer);
        var rcw = Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);
        return Cast<T>(rcw);
    }

    internal static void Release(object? comObject)
        => (comObject as ComObject)?.FinalRelease();

    private static T Cast<T>(object rcw) where T : class
    {
        try
        {
            return (T)rcw;
        }
        catch
        {
            Release(rcw);
            throw;
        }
    }
}
