using System.Collections.Concurrent;

namespace Kiriha.Services;

/// <summary>
/// 項目ごとの読み込み（サムネイル・アイコン・コマ）の 1 世代が、認証の拒否で試すのをやめた共有。
/// 別の共有やローカルの項目は止めない。
/// </summary>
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

    /// <summary>認証が通ったと分かった項目と同じ共有を外す。外すものがあれば true。</summary>
    public bool Remove(string path)
        => !_roots.IsEmpty && NetworkAuthenticationError.GetAuthenticationRoot(path) is { } root
           && _roots.TryRemove(root, out _);
}
