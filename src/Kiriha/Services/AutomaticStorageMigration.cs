using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Kiriha.Services;

internal static class AutomaticStorageMigration
{
    private static int _running;

    internal static bool IsRequired(string local, string? executable)
    {
        if (executable is null || !StorageLayout.UsesLegacyStorage(local) || StorageLayout.HasSeparateBackups(local)) return false;
        var path = Path.GetFullPath(executable);
        return (path.Equals(Path.Combine(StorageLayout.Root(local), "current", "Kiriha.exe"), StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(StorageLayout.Root(local), "Update.exe")))
            || (path.Equals(Path.Combine(StorageLayout.App(local), "current", "Kiriha.exe"), StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(StorageLayout.App(local), "Update.exe")));
    }

    internal static Uri SetupUri(Architecture architecture) => architecture switch
    {
        Architecture.X64 => new("https://kiriha.kagayoi.com/Kiriha-win-Setup.exe"),
        Architecture.Arm64 => new("https://kiriha.kagayoi.com/Kiriha-win-arm64-Setup.exe"),
        _ => throw new PlatformNotSupportedException("保存先移行に対応しないCPUです。"),
    };

    internal static Uri ReleasesUri(Architecture architecture) => architecture switch
    {
        Architecture.X64 => new("https://kiriha.kagayoi.com/releases.win.json"),
        Architecture.Arm64 => new("https://kiriha.kagayoi.com/releases.win-arm64.json"),
        _ => throw new PlatformNotSupportedException("保存先移行に対応しないCPUです。"),
    };

    internal static bool PublishesOtherVersion(string releases, Version current)
    {
        try
        {
            using var document = JsonDocument.Parse(releases);
            Version? latest = null;
            foreach (var asset in document.RootElement.GetProperty("Assets").EnumerateArray())
            {
                if (asset.GetProperty("Type").GetString() == "Full"
                    && Version.TryParse(asset.GetProperty("Version").GetString(), out var version)
                    && (latest is null || version > latest))
                {
                    latest = version;
                }
            }

            return latest is not null && latest != new Version(current.Major, current.Minor, Math.Max(0, current.Build));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<bool> PublishesOtherVersionAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var releases = await client.GetStringAsync(ReleasesUri(RuntimeInformation.ProcessArchitecture), timeout.Token)
                .ConfigureAwait(false);
            return PublishesOtherVersion(releases, typeof(AutomaticStorageMigration).Assembly.GetName().Version!);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                                   && !cancellationToken.IsCancellationRequested)
        {
            Logger.Log($"配信中の版を確かめられませんでした: {ex.Message}", LogLevel.Warning);
            return false;
        }
    }

    internal static async Task<bool> TryStartAsync(CancellationToken cancellationToken)
    {
        if (AppStoragePaths.IsOverriddenForTests) return false;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? directory = null;
        var started = false;
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return false;
        try
        {
            var cache = Path.Combine(Path.GetTempPath(), "Kiriha.StorageMigration");
            if (!PrepareCache(cache, () => IsRequired(local, Environment.ProcessPath))) return false;
            Directory.CreateDirectory(cache);
            directory = Path.Combine(cache, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var setup = Path.Combine(directory, "Setup.exe");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler);
            if (await PublishesOtherVersionAsync(client, timeout.Token).ConfigureAwait(false))
            {
                Logger.Log("配信中の版がこのアプリと違うため、保存先の自動移行を次回起動時に回します。");
                return false;
            }

            using var response = await client.GetAsync(SetupUri(RuntimeInformation.ProcessArchitecture),
                HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await SaveDownloadAsync(response.Content, setup, timeout.Token).ConfigureAwait(false);
            using var protection = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read);
            SignedMigrationSetup.Verify(setup, typeof(AutomaticStorageMigration).Assembly.GetName().Version!, RuntimeInformation.ProcessArchitecture);
            timeout.Token.ThrowIfCancellationRequested();
            TrustedProcessLauncher.Start(setup, ["--migrate-storage", .. Program.MigrationRestartArguments()],
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            started = true;
            Logger.Log("保存先の自動移行をSetupへ引き継ぎました。");
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogException("保存先の自動移行を開始できませんでした。次回起動時に再試行します", ex);
            return false;
        }
        finally
        {
            if (!started && directory is not null) CleanupDirectory(directory);
            Interlocked.Exchange(ref _running, 0);
        }
    }

    internal static async Task SaveDownloadAsync(HttpContent content, string path, CancellationToken cancellationToken)
    {
        const long maximum = 256L * 1024 * 1024;
        if (content.Headers.ContentLength is > maximum or 0) throw new IOException("移行用Setupのサイズが不正です。");
        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            total += count;
            if (total > maximum) throw new IOException("移行用Setupがサイズ上限を超えました。");
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
        if (total == 0 || (content.Headers.ContentLength is long expected && total != expected))
            throw new IOException("移行用Setupの取得が完了していません。");
    }

    internal static bool PrepareCache(string cache, Func<bool> isRequired)
    {
        var required = isRequired();
        try { Cleanup(cache); }
        catch (Exception ex) when (!required && ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log($"移行用Setupの一時ファイルを清掃できませんでした: {ex.Message}");
        }
        return required;
    }

    private static void Cleanup(string root)
    {
        StorageLayout.EnsureSafePath(root);
        if (!Directory.Exists(root)) return;
        foreach (var directory in Directory.EnumerateDirectories(root))
            if (Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) CleanupDirectory(directory);
    }

    private static void CleanupDirectory(string directory)
    {
        try
        {
            StorageLayout.EnsureSafePath(directory);
            var setup = Path.Combine(directory, "Setup.exe");
            StorageLayout.EnsureSafePath(setup);
            File.Delete(setup);
            Directory.Delete(directory, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log($"移行用Setupの一時ファイルを清掃できませんでした: {ex.Message}");
        }
    }
}
