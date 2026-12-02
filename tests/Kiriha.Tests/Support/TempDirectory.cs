namespace Kiriha.Tests;

/// <summary>テスト専用の一意な一時ディレクトリ。using で必ず後始末する。</summary>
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

    public void Dispose() => TempFileCleanup.DeleteRecursive(Root);
}

internal static class TempFileCleanup
{
    /// <summary>Hidden / System / ReadOnly を落としてから再帰削除する（属性付きテストデータを残さない）。</summary>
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
                catch (Exception) { /* 消せる限りで良い */ }
            }

            foreach (var directory in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
            {
                try { new DirectoryInfo(directory).Attributes = FileAttributes.Directory; }
                catch (Exception) { /* 消せる限りで良い */ }
            }
        }
        catch (Exception) { /* 列挙自体が失敗しても削除を試みる */ }

        try { Directory.Delete(path, recursive: true); }
        catch (Exception) { /* 一時ディレクトリの残骸はテスト失敗にしない */ }
    }
}
