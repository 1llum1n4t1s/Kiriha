using System.ComponentModel;
using System.Security.Principal;

namespace Kiriha.Services;

/// <summary>フォルダー アクセス付与の結果。</summary>
internal enum FolderAccessGrantResult
{
    /// <summary>付与に成功した。</summary>
    Granted,

    /// <summary>UAC が取り消された（再試行しない）。</summary>
    Cancelled,

    /// <summary>icacls が失敗した、または起動できなかった。</summary>
    Failed,
}

/// <summary>
/// アクセス拒否のフォルダーを Explorer と同じ方式で開くための権限付与。
/// 昇格した icacls に、そのフォルダーと、<c>(OI)(CI)</c> で継承する配下へ現在の利用者の読み取り権限を足させる
/// （永続。/T は付けない）。
/// 昇格するのは icacls だけで、Kiriha は通常権限のまま。
/// </summary>
internal static class FolderAccessGrant
{
    private const int ErrorCancelled = 1223;

    /// <summary>パスの形がドライブ文字で始まる絶対パスか（UNC・デバイスパスは対象外）。ファイルシステムは見ない。</summary>
    public static bool IsLocalDrivePath(string path)
        => path.Length >= 3
           && char.IsAsciiLetter(path[0])
           && path[1] == ':'
           && (path[2] == '\\' || path[2] == '/');

    /// <summary>権限を付与してよいフォルダーか。ファイルシステムへ問い合わせるため背景スレッドで呼ぶ。
    /// 対象外は、ドライブ直下（継承がボリューム全体へ伝わり長時間止まる）、再解析ポイント（ジャンクション・
    /// シンボリックリンク。付与が別の場所へ及ぶ）、固定・リムーバブル以外のドライブ（ネットワーク）、UNC、
    /// 存在しないフォルダー。subst のドライブは <see cref="DriveInfo.DriveType"/> が元のドライブの種類（Fixed）を
    /// 返すためここを通る。昇格側から subst が見えないことがあり、その場合は UAC の承認後に付与が失敗して
    /// 従来の失敗表示になる（限界として受け入れる）。</summary>
    public static bool IsGrantableDirectory(string path)
    {
        if (!IsLocalDrivePath(path)) return false;

        var trimmed = path.TrimEnd('\\', '/');
        if (trimmed.Length <= 2) return false;

        try
        {
            var driveType = new DriveInfo(path[..1]).DriveType;
            if (driveType is not (DriveType.Fixed or DriveType.Removable)) return false;

            return Directory.Exists(path)
                   && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 調べる間にフォルダーが消えた・読めなくなった場合は、対象外として従来の失敗表示へ。
            return false;
        }
    }

    /// <summary>icacls へ渡す引数。パスは連結せず独立した引数にし、利用者は名前でなく SID（<c>*S-1-...</c>）で指定する。
    /// 別の管理者の資格情報で昇格しても、Kiriha を使っている利用者に権限が付く。</summary>
    public static string[] BuildIcaclsArguments(string path, string userSid)
        => [path, "/grant", $"*{userSid}:(OI)(CI)(RX)"];

    /// <summary>既定の付与処理。UAC で昇格した icacls を起動し、終了コードで結果を判定する。</summary>
    public static async Task<FolderAccessGrantResult> GrantReadAsync(string path)
    {
        try
        {
            var sid = WindowsIdentity.GetCurrent().User?.Value;
            if (sid is null)
            {
                Logger.Log($"現在の利用者の SID を取得できないため権限を付与できません: {path}", LogLevel.Warning);
                return FolderAccessGrantResult.Failed;
            }

            var exitCode = await TrustedProcessLauncher.RunAndWaitAsync(
                "icacls.exe", BuildIcaclsArguments(path, sid), Environment.SystemDirectory, runAsAdmin: true);
            if (exitCode == 0)
            {
                return FolderAccessGrantResult.Granted;
            }

            Logger.Log($"icacls が失敗しました（終了コード {exitCode}）: {path}", LogLevel.Warning);
            return FolderAccessGrantResult.Failed;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            // UAC の取消。利用者の意思なので再試行せず終える。
            return FolderAccessGrantResult.Cancelled;
        }
        catch (Exception ex)
        {
            Logger.LogException($"フォルダーのアクセス権を付与できませんでした: {path}", ex);
            return FolderAccessGrantResult.Failed;
        }
    }
}
