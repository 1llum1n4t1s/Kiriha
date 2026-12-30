using System.IO.Compression;
using System.Security.Cryptography;
using SharpCompress.Archives.SevenZip;

namespace Kiriha.Services;

/// <summary>動画の高画質化に使う外部ファイル（ffmpeg とモデル）を、固定した URL と SHA-256 で取得する。</summary>
internal static class VideoEnhanceFiles
{
    private sealed record Download(string Url, long Size, string Sha256);

    /// <param name="Entry">書庫の中のパス。書庫でなければ null。</param>
    private sealed record Item(string FileName, string Sha256, Download Source, string? Entry = null);

    private const string FfmpegFolder = "ffmpeg-9.1-essentials_build/";

    private static readonly Download FfmpegArchive = new(
        "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip",
        119467219, "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd");

    private static readonly Download RifeArchive = new(
        "https://github.com/AmusementClub/vs-mlrt/releases/download/external-models/rife_v4.25.7z",
        21026388, "172fe975c1775134bb87108e4ec6d1a89e861cc5d3be2ac23bf08afe5ed626b8");

    private static readonly Item FfmpegItem = new("ffmpeg-9.1.exe",
        "ed8f66cb877087a96f5bbb40a2944f0e764f2ad8870d5cb647360d912e62bc07", FfmpegArchive, FfmpegFolder + "bin/ffmpeg.exe");
    private static readonly Item FfprobeItem = new("ffprobe-9.1.exe",
        "df0199f606faa88e9ad192732a7c3987acfb647663534c297772e17730611a08", FfmpegArchive, FfmpegFolder + "bin/ffprobe.exe");
    private static readonly Item LicenseItem = new("ffmpeg-9.1-LICENSE.txt",
        "8ceb4b9ee5adedde47b31e975c1d90c73ad27b6b165a1dcd80c7c545eb65b903", FfmpegArchive, FfmpegFolder + "LICENSE");
    private static readonly Item RifeItem = new("rife_v4.25.onnx",
        "084f56a0c1e49f404d7a0a171b62a5d49078efdb02fea14d969069e604c60fe9", RifeArchive, "rife/rife_v4.25.onnx");
    private static readonly Item GeneralItem = Direct("realesr-general-x4v3.onnx",
        "https://huggingface.co/skillsafe-ai/realesr-general-x4v3/resolve/042a40bc4c918349ad3e2e607a68ae509a4c27b5/model.onnx",
        4866428, "a946f7a9397021b9b6b7e71df3d2821b04cc09ff244423b7ca79cb191ce4a00e");
    private static readonly Item AnimeItem = Direct("realesr-animevideov3.onnx",
        "https://huggingface.co/skillsafe-ai/realesr-animevideov3/resolve/185e9142d439d17e3fb99395600fb7d08af09de5/model.onnx",
        2492908, "78baa685a1a92cac6e14ab2af2a8ad0ef56fa48629563b1414e3a7acc54d86e2");

    private static readonly Item[] All = [FfmpegItem, FfprobeItem, LicenseItem, RifeItem, GeneralItem, AnimeItem];

    private static readonly HttpClient Client = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>取得と検証は同時に 1 件だけ。自分の変換と別の PC から受けた変換が重なると、互いの一時ファイルを消してしまう。</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>テストで取得済みのファイルを使うために差し替える。</summary>
    internal static string? DirectoryOverride { get; set; }

    public static string Directory => DirectoryOverride ?? Path.Combine(AppStoragePaths.Directory, "video-enhance");
    public static string Ffmpeg => PathOf(FfmpegItem);
    public static string Ffprobe => PathOf(FfprobeItem);
    public static string Interpolation => PathOf(RifeItem);
    public static string Upscaling(bool anime) => PathOf(anime ? AnimeItem : GeneralItem);

    private static Item Direct(string name, string url, long size, string sha256) => new(name, sha256, new Download(url, size, sha256));

    private static string PathOf(Item item) => Path.Combine(Directory, item.FileName);

    /// <summary>足りないファイルの取得に要る通信量。0 なら取得は要らない。</summary>
    public static long MissingDownloadBytes()
        => All.Where(item => !File.Exists(PathOf(item))).Select(item => item.Source).Distinct().Sum(source => source.Size);

    /// <summary>全ファイルのハッシュを確かめ、無いものと壊れたものを取得し直す。</summary>
    public static async Task EnsureAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await EnsureCoreAsync(progress, cancellationToken).ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    private static async Task EnsureCoreAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        System.IO.Directory.CreateDirectory(Directory);
        foreach (var pattern in (string[])[".download-*.tmp", ".install-*.tmp"])
        foreach (var leftover in System.IO.Directory.GetFiles(Directory, pattern)) TryDelete(leftover);

        var missing = new List<Item>();
        foreach (var item in All)
        {
            if (!await IsValidAsync(PathOf(item), item.Sha256, cancellationToken).ConfigureAwait(false)) missing.Add(item);
        }

        var groups = missing.GroupBy(item => item.Source).ToArray();
        var total = groups.Sum(group => group.Key.Size);
        long done = 0;
        foreach (var group in groups)
        {
            var archive = Path.Combine(Directory, $".download-{Guid.NewGuid():N}.tmp");
            try
            {
                var start = done;
                await DownloadAsync(group.Key, archive, count => progress?.Report((double)(start + count) / total), cancellationToken)
                    .ConfigureAwait(false);
                foreach (var item in group)
                {
                    await InstallAsync(archive, item, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                TryDelete(archive);
            }

            done += group.Key.Size;
        }
    }

    private static async Task DownloadAsync(Download source, string destination, Action<long> report, CancellationToken cancellationToken)
    {
        using var response = await Client.GetAsync(source.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            long count = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                count += read;
                if (count > source.Size) throw Invalid($"取得したファイルの大きさが一致しません: {source.Url}");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                report(count);
            }
        }

        if (!await IsValidAsync(destination, source.Sha256, cancellationToken).ConfigureAwait(false))
            throw Invalid($"取得したファイルのハッシュが一致しません: {source.Url}");
    }

    /// <summary>検証済みの取得物から 1 つを取り出し、中身のハッシュも確かめてから正式な名前にする。</summary>
    private static async Task InstallAsync(string archive, Item item, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(Directory, $".install-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                if (item.Entry is null)
                {
                    await using var input = File.OpenRead(archive);
                    await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }
                else if (item.Source == RifeArchive)
                {
                    using var sevenZip = SevenZipArchive.OpenArchive(archive);
                    var entry = sevenZip.Entries.First(e => e.Key?.Replace('\\', '/') == item.Entry);
                    await using var input = entry.OpenEntryStream();
                    await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    using var zip = ZipFile.OpenRead(archive);
                    var entry = zip.GetEntry(item.Entry) ?? throw Invalid($"書庫に {item.Entry} がありません。");
                    await using var input = entry.Open();
                    await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!await IsValidAsync(temporary, item.Sha256, cancellationToken).ConfigureAwait(false))
                throw Invalid($"取り出したファイルのハッシュが一致しません: {item.FileName}");
            File.Move(temporary, PathOf(item), overwrite: true);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private static async Task<bool> IsValidAsync(string path, string sha256, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return false;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static VideoEnhanceException Invalid(string detail)
    {
        Logger.Log(detail, LogLevel.Error);
        return new VideoEnhanceException("Text.VideoEnhance.DownloadFailed");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log($"取得用の一時ファイルを削除できませんでした: {ex.Message}", LogLevel.Debug);
        }
    }
}
