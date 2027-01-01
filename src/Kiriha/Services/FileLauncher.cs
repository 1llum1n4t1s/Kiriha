using System.Diagnostics;

namespace Kiriha.Services;

internal static class FileLauncher
{
    public static void Open(string path) => Process.Start(CreateStartInfo(path))?.Dispose();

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
