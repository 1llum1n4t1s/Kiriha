using System.Collections.Concurrent;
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
            FollowLinks(path);
            try
            {
                _ = DirectoryChangeSource.ResolveDirectory(path);
                ClearDenial(path);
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

    /// <summary>リンクの参照先（リンクでなければ null）。参照先へは触れない。テストだけが差し替える。</summary>
    internal static Func<string, string?> ReadLinkTarget = path => new DirectoryInfo(path).LinkTarget;

    /// <summary>認証を共にする範囲の名前。共有ならそのルート、ローカルなら null。</summary>
    public static string? GetShareRoot(string path)
        => Path.GetPathRoot(path) is { Length: > 0 } root && !IsLocalRoot(root) ? root : null;

    /// <summary>
    /// 共有を読み込む前に認証を 1 回だけ確かめ、拒否なら例外にする。起動時の復元のように同じ共有のタブを
    /// まとめて読む場合も、確認を 1 回に合流させ、拒否された後は試さない。共有を指すと分かったリンクと
    /// その配下も同じに扱う。
    /// </summary>
    /// <param name="automatic">利用者が頼んだ読み込みでないか。直前の拒否を使い回す。</param>
    /// <param name="followLinks">ローカルのパスのリンクを読んで覚えるか。項目ごとの読み込みは、
    /// 普通の項目に I/O を足さないよう false にする。</param>
    public static void ThrowIfDenied(string path, bool automatic, bool followLinks = true)
    {
        var root = GetShareRoot(path);
        string? linkedPath = null;
        if (root is null)
        {
            if (followLinks) FollowLinks(path);
            if (FindLink(path) is not { } link) return;
            root = link.Share;
            linkedPath = link.Target + Path.TrimEndingDirectorySeparator(path)[link.Path.Length..];
        }

        Lazy<Denial?> probe;
        lock (Gate)
        {
            if (automatic && Denials.TryGetValue(root, out var recent)
                && Stopwatch.GetElapsedTime(recent.Timestamp) < DenialLifetime)
            {
                throw Reused(recent);
            }

            if (!Probes.TryGetValue(root, out probe!))
            {
                probe = new Lazy<Denial?>(() => Probe(root, path, linkedPath));
                Probes.Add(root, probe);
            }
        }

        if (probe.Value is { } denial) throw Reused(denial);
    }

    private const string ReusedKey = "Kiriha.ReusedDenial";

    /// <summary>控えた拒否の例外。<see cref="RecordDenial"/> が控え直して期限を延ばさないように印を付ける。</summary>
    private static IOException Reused(Denial denial)
    {
        var exception = new IOException(denial.Message, denial.HResult);
        exception.Data[ReusedKey] = true;
        return exception;
    }

    // 判定は用途で 2 つに分ける。中身を読む（開く・列挙・サムネイル・監視）はリンクの参照先の共有、
    // 項目そのものを扱う（削除・移動・改名・履歴・残存確認）は親の共有が相手になる。

    /// <summary>中身を読むときの認証の相手。分かっているリンクとその配下は参照先の共有。I/O で調べない。</summary>
    public static string? GetAuthenticationRoot(string path)
        => GetShareRoot(path) ?? FindLink(path)?.Share;

    /// <summary>
    /// 項目そのものを削除・移動するときの認証の相手。項目がリンクでも参照先へは触れないので、親で決める。
    /// </summary>
    public static string? GetAccessRoot(string path)
        => GetShareRoot(path)
           ?? (Path.GetDirectoryName(path) is { Length: > 0 } parent ? FindLink(parent)?.Share : null);

    /// <summary>項目そのものを扱う前の確認。<see cref="ThrowIfDenied"/> を親に対して行う。</summary>
    public static void ThrowIfAccessDenied(string path, bool automatic)
        => ThrowIfDenied(Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : path,
            automatic, followLinks: false);

    /// <summary>項目そのものがあるか。リンクの参照先へは触れず、認証の拒否は例外のまま返す。</summary>
    public static bool ItemExists(string path)
    {
        try
        {
            _ = ReadAttributes(path);
            return true;
        }
        catch (Exception exception) when (GetCode(exception) is null)
        {
            return false;
        }
    }

    /// <summary>
    /// 項目ごとに中身を読む（サムネイル・アイコン・コマ・先読み）直前の確認。背景スレッドで呼ぶ。
    /// 拒否されるなら <paramref name="denied"/> へ控えて true。
    /// </summary>
    public static bool IsItemDenied(string path, DeniedShares? denied)
    {
        // 拒否が無いのが普通なので、そのときは普通の項目に I/O を足さない。
        bool any;
        lock (Gate) any = Denials.Count > 0;
        if (any || denied is { IsEmpty: false }) LearnLink(path);

        if (denied?.Covers(path) == true) return true;
        try
        {
            ThrowIfDenied(path, automatic: true, followLinks: false);
            return false;
        }
        catch (IOException ex) when (GetCode(ex) is not null)
        {
            denied?.Add(path);
            return true;
        }
    }

    /// <summary>項目を読めなかった後の確認。項目そのものがリンクなら、ここで覚えて確かめる。</summary>
    public static bool IsItemDeniedAfterFailure(string path, DeniedShares? denied)
    {
        LearnLink(path);
        return IsItemDenied(path, denied);
    }

    private sealed record Link(string Path, string Target, string Share);

    // 共有を指すと分かったローカルのリンク。キーはリンク自体のパス。
    private static readonly ConcurrentDictionary<string, Link> Links = new(WindowsPathIdentity.Instance);

    /// <summary>自身か祖先に当たる、分かっているリンクのうち最も深いもの。</summary>
    private static Link? FindLink(string path)
    {
        if (Links.IsEmpty) return null;
        for (var current = Path.TrimEndingDirectorySeparator(path); !string.IsNullOrEmpty(current);
             current = Path.GetDirectoryName(current))
        {
            if (Links.TryGetValue(current, out var link)) return link;
        }

        return null;
    }

    /// <summary>項目そのものが共有へのリンクかを読んで覚える。</summary>
    private static void LearnLink(string path)
    {
        // 項目だけを読むと祖先のリンク越しに共有へ触れるので、手前から辿って最初の共有へのリンクで止まる。
        if (GetShareRoot(path) is null) FollowLinks(path);
    }

    /// <summary>手前から順にリンクを探して覚える。参照先の共有へは触れない。</summary>
    private static void FollowLinks(string path)
    {
        if (Path.GetPathRoot(path) is not { Length: > 0 } root) return;
        var current = root;
        foreach (var part in path[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (ReadLink(current)) return;
        }
    }

    /// <summary>1 つのパスのリンクを読み、対応表を合わせる。そこで辿るのを終えるなら true。</summary>
    private static bool ReadLink(string path)
    {
        try
        {
            if (ReadLinkTarget(path) is not { } target)
            {
                if (!Links.IsEmpty) Links.TryRemove(path, out _);
                return false;
            }

            var full = Path.GetFullPath(target, Path.GetDirectoryName(path)!);
            if (ResolveToShare(full) is { } found && GetShareRoot(found) is { } share)
            {
                Links[path] = new Link(path, found, share);
                return true;
            }

            Links.TryRemove(path, out _);
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private const int MaxLinkHops = 32;

    /// <summary>ローカルの参照先にあるリンクを辿り、行き着く共有側のパスを返す。共有に着かなければ null。
    /// 循環は回数の上限で打ち切る。</summary>
    private static string? ResolveToShare(string target)
    {
        for (var hops = 1; GetShareRoot(target) is null; hops++)
        {
            if (hops >= MaxLinkHops || Path.GetPathRoot(target) is not { Length: > 0 } root) return null;
            var parts = target[root.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            string? next = null;
            for (var i = 0; i < parts.Length && next is null; i++)
            {
                current = Path.Combine(current, parts[i]);
                if (ReadLinkTarget(current) is { } linked)
                {
                    next = Path.Combine(
                        [Path.GetFullPath(linked, Path.GetDirectoryName(current)!), .. parts[(i + 1)..]]);
                }
            }

            if (next is null) return null;
            target = next;
        }

        return target;
    }

    /// <summary>
    /// 直前の拒否を控えている共有のパスか。共有へは触れず、控えだけを見る。項目ごとの読み込み（サムネイル・
    /// アイコンなど）が、拒否された後の残りを試さずに済ませるために使う。
    /// </summary>
    public static bool HasRecentDenial(string path) => HasRecentDenial(path, GetAuthenticationRoot);

    /// <summary>項目そのものを扱うときの <see cref="HasRecentDenial(string)"/>。</summary>
    public static bool HasRecentAccessDenial(string path) => HasRecentDenial(path, GetAccessRoot);

    private static bool HasRecentDenial(string path, Func<string, string?> rootOf)
    {
        // 一度も拒否されていないのが普通なので、ドライブの種類を調べる前に抜ける。
        lock (Gate)
        {
            if (Denials.Count == 0) return false;
        }

        if (rootOf(path) is not { } root) return false;
        lock (Gate)
        {
            return Denials.TryGetValue(root, out var recent)
                   && Stopwatch.GetElapsedTime(recent.Timestamp) < DenialLifetime;
        }
    }

    /// <summary>読み込みの失敗が認証の拒否なら、同じ共有の残りを試さないように控えて true を返す。</summary>
    public static bool RecordDenial(string path, Exception exception)
        => RecordDenial(path, exception, GetAuthenticationRoot, path);

    /// <summary>項目そのものを扱って失敗したときの <see cref="RecordDenial(string, Exception)"/>。</summary>
    public static bool RecordAccessDenial(string path, Exception exception)
        => RecordDenial(path, exception, GetAccessRoot, Path.GetDirectoryName(path));

    private static bool RecordDenial(string path, Exception exception, Func<string, string?> rootOf, string? linked)
    {
        if (GetCode(exception) is not { } code) return false;
        if (exception.Data.Contains(ReusedKey)) return true;
        // 読めなかった後なので、まだ知らないリンクはここで読む。
        if (rootOf(path) is null && linked is not null) FollowLinks(linked);
        if (rootOf(path) is { } root)
        {
            var denial = new Denial(unchecked((int)0x80070000) | code, exception.Message, Stopwatch.GetTimestamp());
            lock (Gate) Denials[root] = denial;
        }

        return true;
    }

    /// <summary>認証が通ったと分かった共有の、控えた拒否を消す。</summary>
    public static void ClearDenial(string path)
    {
        lock (Gate)
        {
            if (Denials.Count == 0) return;
        }

        if (GetAuthenticationRoot(path) is not { } root) return;
        lock (Gate) Denials.Remove(root);
    }

    private static Denial? Probe(string root, string path, string? linkedPath)
    {
        Denial? denial = null;
        try
        {
            // ファイルのシンボリックリンクは属性がリンク自体のものなので、参照先も確かめる。
            if (!DirectoryExists(path) && linkedPath is not null) _ = DirectoryExists(linkedPath);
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
