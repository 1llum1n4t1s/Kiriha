using Kiriha.Services;

namespace Kiriha.Tests;

/// <summary>認証を拒否する架空の共有。属性の取得だけを差し替え、試した回数を数える。
/// 差し替えは static なので、<see cref="NetworkAuthenticationCollection"/> のテストで使う。</summary>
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
