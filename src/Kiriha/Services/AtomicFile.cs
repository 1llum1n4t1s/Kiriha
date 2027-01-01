namespace Kiriha.Services;

internal static class AtomicFile
{
    private const int MoveAttempts = 4;
    private static readonly TimeSpan MoveRetryDelay = TimeSpan.FromMilliseconds(100);

    public static void WriteAllBytes(string path, byte[] bytes, string? backupPath = null)
        => WriteAllBytes(path, bytes, backupPath,
            static (source, destination, backup) => File.Replace(source, destination, backup, ignoreMetadataErrors: true),
            static (source, destination) => File.Move(source, destination, overwrite: true));

    internal static void WriteAllBytes(string path, byte[] bytes, string? backupPath,
        Action<string, string, string?> replace, Action<string, string> move)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full)
            ?? throw new IOException($"書き込み先のディレクトリを特定できません: {path}");
        Directory.CreateDirectory(directory);

        var temporary = Path.Combine(directory, $".kiriha-{Guid.NewGuid():N}.tmp");
        var replacing = false;
        var denied = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (!IsMissing(full))
            {
                replacing = true;
                Replace(temporary, full, backupPath, replace, move);
                replacing = false;
            }
            else
            {
                File.Move(temporary, full);
            }
        }
        catch (Exception ex) when (NetworkAuthenticationError.GetCode(ex) is not null)
        {
            denied = true;
            throw;
        }
        finally
        {
            try
            {
                if (denied)
                {
                    Logger.Log($"共有への認証が拒否されたため、一時ファイルを確かめずに残しました: {temporary}（保存先: {full}）", LogLevel.Error);
                }
                else if (replacing && !IsKept(full))
                {
                    Logger.Log($"差し替えに失敗し、元のファイルを確認できないため、新しい内容を残しました: {temporary}（保存先: {full}）", LogLevel.Error);
                }
                else
                {
                    File.Delete(temporary);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"一時ファイルを削除できませんでした: {temporary}（{ex.GetType().Name}）", LogLevel.Debug);
            }
        }
    }

    private static void Replace(string temporary, string destination, string? backupPath,
        Action<string, string, string?> replace, Action<string, string> move)
    {
        try
        {
            replace(temporary, destination, backupPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException
            && NetworkAuthenticationError.GetCode(ex) is null)
        {
            Logger.Log($"置き換えに失敗したため移動で差し替えます: {destination}（{ex.GetType().Name}）", LogLevel.Debug);

            if (backupPath is not null)
            {
                try
                {
                    File.Copy(destination, backupPath, overwrite: true);
                }
                catch (Exception backupEx) when (NetworkAuthenticationError.GetCode(backupEx) is null)
                {
                    Logger.Log($"退避コピーに失敗しました: {backupPath}（{backupEx.GetType().Name}）", LogLevel.Debug);
                }
            }

            MoveWithRetry(temporary, destination, move);
        }
    }

    private static bool IsMissing(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && NetworkAuthenticationError.GetCode(ex) is null)
        {
            return false;
        }
    }

    private static bool IsKept(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _ = File.GetAttributes(path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= MoveAttempts || NetworkAuthenticationError.GetCode(ex) is not null) return false;
            }

            Thread.Sleep(MoveRetryDelay);
        }
    }

    private static void MoveWithRetry(string temporary, string destination, Action<string, string> move)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                move(temporary, destination);
                return;
            }
            catch (Exception ex) when (attempt < MoveAttempts
                && ex is (IOException or UnauthorizedAccessException)
                && NetworkAuthenticationError.GetCode(ex) is null)
            {
                if (!IsMissing(destination)) throw;
                Thread.Sleep(MoveRetryDelay);
            }
        }
    }
}
