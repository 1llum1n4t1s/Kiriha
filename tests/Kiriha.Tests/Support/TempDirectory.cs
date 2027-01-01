namespace Kiriha.Tests;

public sealed class TempDirectory : IDisposable
{
    public TempDirectory(string label = "temp")
    {
        Root = Path.Combine(Path.GetTempPath(), "Kiriha.Tests", $"{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string Combine(string name) => Path.Combine(Root, name);

    public string CreateFile(string name, int size = 0, bool hidden = false)
    {
        var full = Combine(name);
        File.WriteAllBytes(full, new byte[size]);
        if (hidden)
        {
            File.SetAttributes(full, File.GetAttributes(full) | FileAttributes.Hidden);
        }
        return full;
    }

    public string CreateSubDirectory(string name, bool hidden = false)
    {
        var full = Combine(name);
        Directory.CreateDirectory(full);
        if (hidden)
        {
            File.SetAttributes(full, File.GetAttributes(full) | FileAttributes.Hidden);
        }
        return full;
    }

    public static async Task MoveDirectoryWhenReleasedAsync(string source, string destination)
    {
        var deadline = DateTime.UtcNow + TestWait.Limit;
        while (true)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (IOException) when (Directory.Exists(source) && !Directory.Exists(destination) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }
        }
    }

    public void Dispose() => TempFileCleanup.DeleteRecursive(Root);
}

internal static class TempFileCleanup
{
    public static void DeleteRecursive(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); }
                catch (Exception) { }
            }

            foreach (var directory in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
            {
                try { new DirectoryInfo(directory).Attributes = FileAttributes.Directory; }
                catch (Exception) { }
            }
        }
        catch (Exception) { }

        try { Directory.Delete(path, recursive: true); }
        catch (Exception) { }
    }
}
