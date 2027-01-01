using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public class AtomicFileTests
{
    [Fact]
    public void WriteAllBytes_LeavesNoTemporaryFiles()
    {
        using var temp = new TempDirectory("atomic-clean");
        var path = temp.Combine("target.bin");

        AtomicFile.WriteAllBytes(path, [1]);
        Assert.Equal<byte[]>([1], File.ReadAllBytes(path));
        AtomicFile.WriteAllBytes(path, [2]);
        Assert.Equal<byte[]>([2], File.ReadAllBytes(path));

        var files = Directory.GetFiles(temp.Root, "*", SearchOption.AllDirectories);
        Assert.Equal([path], files);
    }

    [Fact]
    public void WriteAllBytes_KeepsOriginalWhenReplaceFails()
    {
        using var temp = new TempDirectory("atomic-fail");
        var path = temp.Combine("photo.bin");
        var original = new byte[] { 7, 7, 7, 7 };
        File.WriteAllBytes(path, original);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllBytes(path, [1, 2]));
        }

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(temp.Root));
    }

    [Fact]
    public void 差し替えの途中で元のファイルが消えたら新しい内容を残す()
    {
        using var temp = new TempDirectory("atomic-lost");
        var path = temp.Combine("photo.bin");
        File.WriteAllBytes(path, [7]);

        Assert.Throws<IOException>(() => AtomicFile.WriteAllBytes(path, [1, 2], null,
            (_, destination, _) =>
            {
                File.Delete(destination);
                throw new IOException("replace");
            },
            (_, _) => throw new IOException("move")));

        var kept = Assert.Single(Directory.GetFiles(temp.Root));
        Assert.Equal<byte[]>([1, 2], File.ReadAllBytes(kept));
    }

    [Fact]
    public void 差し替えの途中で元のファイルが消えても移動をやり直して書き終える()
    {
        using var temp = new TempDirectory("atomic-retry");
        var path = temp.Combine("photo.bin");
        File.WriteAllBytes(path, [7]);
        var moves = 0;

        AtomicFile.WriteAllBytes(path, [1, 2], null,
            (_, destination, _) =>
            {
                File.Delete(destination);
                throw new IOException("replace");
            },
            (source, destination) =>
            {
                if (++moves == 1) throw new IOException("busy");
                File.Move(source, destination);
            });

        Assert.Equal(2, moves);
        Assert.Equal([path], Directory.GetFiles(temp.Root));
        Assert.Equal<byte[]>([1, 2], File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 認証を拒否されたら続きの操作をせず新しい内容を残す(bool deniedAtReplace)
    {
        using var temp = new TempDirectory("atomic-denied");
        var path = temp.Combine("photo.bin");
        File.WriteAllBytes(path, [7]);
        var moves = 0;

        Assert.Throws<IOException>(() => AtomicFile.WriteAllBytes(path, [1, 2], temp.Combine("photo.bak"),
            (_, _, _) => throw (deniedAtReplace ? Denied() : new IOException("replace")),
            (_, _) =>
            {
                moves++;
                throw Denied();
            }));

        Assert.Equal(deniedAtReplace ? 0 : 1, moves);
        Assert.Equal(!deniedAtReplace, File.Exists(temp.Combine("photo.bak")));
        Assert.Equal<byte[]>([7], File.ReadAllBytes(path));
        Assert.Equal<byte[]>([1, 2], File.ReadAllBytes(Assert.Single(Directory.GetFiles(temp.Root, "*.tmp"))));

        static IOException Denied() => new("denied", unchecked((int)0x8007052E));
    }
}
