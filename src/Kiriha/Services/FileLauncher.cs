using System.Diagnostics;

namespace Kiriha.Services;

/// <summary>ファイルを関連付けられたアプリで開く、ただ 1 つの入口。</summary>
internal static class FileLauncher
{
    /// <summary>ファイルを開く。失敗は例外のまま返し、知らせ方は呼び出し側が決める。</summary>
    public static void Open(string path) => Process.Start(CreateStartInfo(path))?.Dispose();

    /// <summary>
    /// 作業フォルダーはエクスプローラーと同じくファイルのある場所にする。省略すると Kiriha 自身の
    /// 作業フォルダーを継ぐため、隣のファイルを相対パスで読むバッチなどが失敗する。
    /// </summary>
    internal static ProcessStartInfo CreateStartInfo(string path)
    {
        if (!ShellContextMenuService.IsExactTarget(path))
        {
            throw new IOException(LocalizationService.Text("Text.Shell.NameSkipped", Path.GetFileName(path)));
        }

        return new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            WorkingDirectory = ShellContextMenuService.ResolveWorkingDirectory(path) ?? "",
        };
    }
}
