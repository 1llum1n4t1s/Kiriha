using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Kiriha.Services;

/// <summary>
/// この PC を相手に示すための鍵と証明書。秘密鍵は Windows の利用者ごとの保護（DPAPI）を掛けて保存する。
/// 別の PC へ設定ごとコピーしても開けず、その PC 用に作り直す。
/// </summary>
internal sealed partial class RemoteMlIdentity : IDisposable
{
    private const string FileName = "remote-ml-identity.bin";

    /// <summary>読み込み中の鍵の名前を控えるファイル。</summary>
    private const string KeyRecordName = "remote-ml-key.txt";

    private readonly KeyRecord _record;

    private RemoteMlIdentity(X509Certificate2 certificate, KeyRecord record)
    {
        _record = record;
        Certificate = certificate;
        Id = IdOf(certificate);
    }

    public X509Certificate2 Certificate { get; }

    public string Id { get; }

    public static string IdOf(X509Certificate certificate)
        => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>保存済みの鍵を読む。無いか、この利用者では開けないときだけ作り直す（一時的に読めないときは例外のまま返す）。</summary>
    public static RemoteMlIdentity LoadOrCreate(string directory)
    {
        var record = KeyRecord.Open(directory);
        try
        {
            record.DeleteLeftover();
            var identity = new RemoteMlIdentity(LoadOrCreateCertificate(directory), record);
            record.Remember(identity.Certificate);
            return identity;
        }
        catch
        {
            record.Dispose();
            throw;
        }
    }

    private static X509Certificate2 LoadOrCreateCertificate(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (File.Exists(path))
        {
            var stored = File.ReadAllBytes(path);
            try
            {
                return LoadCertificate(Protect(stored, unprotect: true));
            }
            catch (CryptographicException ex)
            {
                Logger.Log($"超解像の貸し借りに使う鍵を開けないため作り直します: {ex.Message}", LogLevel.Warning);
            }
        }

        var pkcs12 = CreatePkcs12();
        Directory.CreateDirectory(directory);
        AtomicFile.WriteAllBytes(path, Protect(pkcs12, unprotect: false));
        return LoadCertificate(pkcs12);
    }

    private static byte[] CreatePkcs12()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Kiriha", key, HashAlgorithmName.SHA256);
        // 相手の確認は証明書そのものの一致で行うため、期限では切れないようにする。
        using var certificate = request.CreateSelfSigned(
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2120, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return certificate.Export(X509ContentType.Pkcs12);
    }

    // Windows の TLS はメモリだけの鍵（EphemeralKeySet）を使えないため、既定の読み込み方にする。
    private static X509Certificate2 LoadCertificate(byte[] pkcs12)
        => X509CertificateLoader.LoadPkcs12(pkcs12, password: null);

    private static unsafe byte[] Protect(byte[] data, bool unprotect)
    {
        const int uiForbidden = 1;
        fixed (byte* pointer = data)
        {
            var input = new DataBlob { Size = data.Length, Data = (nint)pointer };
            var succeeded = unprotect
                ? CryptUnprotectData(in input, 0, 0, 0, 0, uiForbidden, out var output)
                : CryptProtectData(in input, 0, 0, 0, 0, uiForbidden, out output);
            if (!succeeded) throw new CryptographicException(Marshal.GetLastPInvokeError());
            try
            {
                return new ReadOnlySpan<byte>((void*)output.Data, output.Size).ToArray();
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
    }

    public void Dispose()
    {
        // 証明書を放すと Windows が鍵のファイルを消すので、控えはその後で消す。
        Certificate.Dispose();
        _record.Forget();
    }

    /// <summary>
    /// 証明書を読み込むと Windows が利用者の鍵の置き場に 1 ファイル作り、証明書を放すと消す。異常終了で残らないよう、
    /// その鍵の名前を保存先へ控え、次の読み込みで消す。控えに書いた名前の鍵だけを消す。
    /// 同じ保存先を使うものが他に動いている間は、その鍵を使っている最中なので、控えに触れない。
    /// </summary>
    private sealed class KeyRecord : IDisposable
    {
        private readonly string _path;
        // 開いている間だけ存在する名前付きの印。プロセスがどう終わっても Windows が片付ける。
        private Mutex? _owner;

        private KeyRecord(string path, Mutex? owner) => (_path, _owner) = (path, owner);

        public static KeyRecord Open(string directory)
        {
            var path = Path.GetFullPath(Path.Combine(directory, KeyRecordName));
            var name = @"Global\Kiriha.RemoteMlKey."
                + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
            try
            {
                var owner = new Mutex(initiallyOwned: false, name, out var createdNew);
                if (createdNew) return new KeyRecord(path, owner);
                owner.Dispose();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
            {
                Logger.Log($"超解像の鍵の控えを使えません: {ex.Message}", LogLevel.Warning);
            }

            return new KeyRecord(path, null);
        }

        public void DeleteLeftover()
        {
            if (_owner is null) return;
            try
            {
                if (!File.Exists(_path)) return;
                var name = File.ReadAllText(_path).Trim();
                if (name.Length > 0 && CngKey.Exists(name))
                {
                    using var key = CngKey.Open(name);
                    key.Delete();
                }

                File.Delete(_path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                Logger.Log($"前回の超解像の鍵を消せませんでした: {ex.Message}", LogLevel.Warning);
            }
        }

        public void Remember(X509Certificate2 certificate)
        {
            if (_owner is null) return;
            try
            {
                using var privateKey = certificate.GetECDsaPrivateKey();
                if (privateKey is not ECDsaCng cng) return;
                using var key = cng.Key;
                if (key.KeyName is not { } name) return;
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path, name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                Logger.Log($"超解像の鍵の名前を控えられませんでした: {ex.Message}", LogLevel.Warning);
            }
        }

        /// <summary>鍵を放した後に、控えを消して印を手放す。</summary>
        public void Forget()
        {
            if (_owner is null) return;
            try { File.Delete(_path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log($"超解像の鍵の控えを消せませんでした: {ex.Message}", LogLevel.Debug);
            }

            Dispose();
        }

        public void Dispose()
        {
            _owner?.Dispose();
            _owner = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public nint Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(in DataBlob input, nint description, nint entropy, nint reserved,
        nint prompt, int flags, out DataBlob output);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(in DataBlob input, nint description, nint entropy, nint reserved,
        nint prompt, int flags, out DataBlob output);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}
