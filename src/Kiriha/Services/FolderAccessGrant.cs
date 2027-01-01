using System.ComponentModel;
using System.Security.Principal;

namespace Kiriha.Services;

internal enum FolderAccessGrantResult
{
    Granted,

    Cancelled,

    Failed,
}

internal static class FolderAccessGrant
{
    private const int ErrorCancelled = 1223;

    public static bool IsLocalDrivePath(string path)
        => path.Length >= 3
           && char.IsAsciiLetter(path[0])
           && path[1] == ':'
           && (path[2] == '\\' || path[2] == '/');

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
            return false;
        }
    }

    public static string[] BuildIcaclsArguments(string path, string userSid)
        => [path, "/grant", $"*{userSid}:(OI)(CI)(RX)", "/L"];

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

            if (!await Task.Run(() => IsGrantableDirectory(path)))
            {
                Logger.Log($"確認の間に対象が変わったため権限を付与しません: {path}", LogLevel.Warning);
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
            return FolderAccessGrantResult.Cancelled;
        }
        catch (Exception ex)
        {
            Logger.LogException($"フォルダーのアクセス権を付与できませんでした: {path}", ex);
            return FolderAccessGrantResult.Failed;
        }
    }
}
