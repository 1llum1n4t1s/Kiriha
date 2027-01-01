using System.Collections.Concurrent;

namespace Kiriha.Services;

internal sealed class DeniedShares
{
    private readonly ConcurrentDictionary<string, byte> _roots = new(WindowsPathIdentity.Instance);

    public bool IsEmpty => _roots.IsEmpty;

    public bool Covers(string path)
        => !_roots.IsEmpty && NetworkAuthenticationError.GetAuthenticationRoot(path) is { } root
           && _roots.ContainsKey(root);

    public void Add(string path)
    {
        if (NetworkAuthenticationError.GetAuthenticationRoot(path) is { } root) _roots[root] = 0;
    }

    public bool Remove(string path)
        => !_roots.IsEmpty && NetworkAuthenticationError.GetAuthenticationRoot(path) is { } root
           && _roots.TryRemove(root, out _);
}
