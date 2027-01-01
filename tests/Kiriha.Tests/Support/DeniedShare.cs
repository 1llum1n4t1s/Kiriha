using Kiriha.Services;

namespace Kiriha.Tests;

internal sealed class DeniedShare : IDisposable
{
    private readonly Func<string, FileAttributes> _original = NetworkAuthenticationError.ReadAttributes;
    private int _attempts;

    public DeniedShare()
    {
        Root = $@"\\kiriha-test-{Guid.NewGuid():N}\share";
        NetworkAuthenticationError.ReadAttributes = path =>
        {
            if (!path.StartsWith(Root, StringComparison.OrdinalIgnoreCase)) return _original(path);
            Interlocked.Increment(ref _attempts);
            throw new IOException("認証の拒否", unchecked((int)0x80070000) | 1326);
        };
    }

    public string Root { get; }

    public int Attempts => Volatile.Read(ref _attempts);

    public void Dispose() => NetworkAuthenticationError.ReadAttributes = _original;
}
