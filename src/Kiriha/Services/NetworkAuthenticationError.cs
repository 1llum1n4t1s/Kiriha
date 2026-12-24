using System.ComponentModel;
using System.Diagnostics;

namespace Kiriha.Services;

/// <summary>共有への認証が拒否された失敗の判定。同じ資格情報で繰り返すと、AD のアカウントがロックされ得る。</summary>
internal static class NetworkAuthenticationError
{
    /// <summary>属性の取得。テストが認証の拒否を起こすためだけに差し替え可能にしている。</summary>
    internal static Func<string, FileAttributes> ReadAttributes = File.GetAttributes;

    /// <summary>フォルダーの存在を確かめる。<see cref="Directory.Exists(string)"/> と違い、認証の拒否だけは
    /// 「存在しない」に変えず例外のまま返す。</summary>
    public static bool DirectoryExists(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = ReadAttributes(path);
        }
        catch (Exception exception) when (GetCode(exception) is null)
        {
            return false;
        }

        if ((attributes & FileAttributes.Directory) == 0) return false;
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            // 属性はリンク自体のものなので、リンク先の共有が認証を拒否するかは開いて確かめる。
            try
            {
                _ = DirectoryChangeSource.ResolveDirectory(path);
            }
            catch (Exception exception) when (GetCode(exception) is null)
            {
                // それ以外の失敗は、リンクがある限り従来どおり呼び出し側の操作で扱う。
            }
        }

        return true;
    }

    /// <summary>自動の読み込みが、直前の拒否を使い回して試さずに済ませる時間。</summary>
    private static readonly TimeSpan DenialLifetime = TimeSpan.FromSeconds(30);

    private sealed record Denial(int HResult, string Message, long Timestamp);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Lazy<Denial?>> Probes = new(WindowsPathIdentity.Instance);
    private static readonly Dictionary<string, Denial> Denials = new(WindowsPathIdentity.Instance);

    /// <summary>ルートがローカルのドライブか。テストが共有の扱いを確かめるためだけに差し替え可能にしている。</summary>
    internal static Func<string, bool> IsLocalRoot = root =>
        !root.StartsWith(@"\\", StringComparison.Ordinal)
        && new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram;

    /// <summary>認証を共にする範囲の名前。共有ならそのルート、ローカルなら null。</summary>
    public static string? GetShareRoot(string path)
        => Path.GetPathRoot(path) is { Length: > 0 } root && !IsLocalRoot(root) ? root : null;

    /// <summary>
    /// 共有を読み込む前に認証を 1 回だけ確かめ、拒否なら例外にする。起動時の復元のように同じ共有のタブを
    /// まとめて読む場合も、確認を 1 回に合流させ、拒否された後は試さない。
    /// </summary>
    /// <param name="automatic">利用者が頼んだ読み込みでないか。直前の拒否を使い回す。</param>
    public static void ThrowIfDenied(string path, bool automatic)
    {
        if (GetShareRoot(path) is not { } root) return;
        Lazy<Denial?> probe;
        lock (Gate)
        {
            if (automatic && Denials.TryGetValue(root, out var recent)
                && Stopwatch.GetElapsedTime(recent.Timestamp) < DenialLifetime)
            {
                throw new IOException(recent.Message, recent.HResult);
            }

            if (!Probes.TryGetValue(root, out probe!))
            {
                probe = new Lazy<Denial?>(() => Probe(root, path));
                Probes.Add(root, probe);
            }
        }

        if (probe.Value is { } denial) throw new IOException(denial.Message, denial.HResult);
    }

    /// <summary>認証が通ったと分かった共有の、控えた拒否を消す。</summary>
    public static void ClearDenial(string path)
    {
        if (GetShareRoot(path) is not { } root) return;
        lock (Gate) Denials.Remove(root);
    }

    private static Denial? Probe(string root, string path)
    {
        Denial? denial = null;
        try
        {
            _ = DirectoryExists(path);
        }
        catch (Exception exception)
        {
            denial = new Denial(
                unchecked((int)0x80070000) | (GetCode(exception) ?? 0), exception.Message, Stopwatch.GetTimestamp());
        }

        lock (Gate)
        {
            Probes.Remove(root);
            if (denial is null) Denials.Remove(root);
            else Denials[root] = denial;
        }

        return denial;
    }

    /// <summary>認証の拒否なら Win32 エラー番号を返す。圏外・サーバー停止・フォルダーのアクセス拒否は含めない。</summary>
    public static int? GetCode(Exception exception)
    {
        // Win32Exception の HResult は E_FAIL 固定なので、元の番号を見る。
        var code = exception is Win32Exception win32
            ? win32.NativeErrorCode
            : FileOperationService.ToErrorCode(exception.HResult);
        return code is
            86 // ERROR_INVALID_PASSWORD
            or 1244 // ERROR_NOT_AUTHENTICATED
            or 1326 // ERROR_LOGON_FAILURE
            or 1327 // ERROR_ACCOUNT_RESTRICTION
            or 1328 // ERROR_INVALID_LOGON_HOURS
            or 1329 // ERROR_INVALID_WORKSTATION
            or 1330 // ERROR_PASSWORD_EXPIRED
            or 1331 // ERROR_ACCOUNT_DISABLED
            or 1385 // ERROR_LOGON_TYPE_NOT_GRANTED
            or 1793 // ERROR_ACCOUNT_EXPIRED
            or 1907 // ERROR_PASSWORD_MUST_CHANGE
            or 1909 // ERROR_ACCOUNT_LOCKED_OUT
            or 2202 // ERROR_BAD_USERNAME
            ? code
            : null;
    }
}
