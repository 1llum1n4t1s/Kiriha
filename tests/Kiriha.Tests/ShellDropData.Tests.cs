using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Avalonia.Input;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed partial class ShellDropDataTests
{
    [Fact]
    public void Windowsの識別子から作ったショートカットは元の対象を保持する()
    {
        using var temp = new TempDirectory("shell-pidl-link");
        var target = temp.CreateSubDirectory("target");
        var destination = temp.CreateSubDirectory("links");
        Assert.True(SHParseDisplayName(target, 0, out var pointer, 0, out _) >= 0);
        byte[] pidl;
        try
        {
            pidl = new byte[ILGetSize(pointer)];
            Marshal.Copy(pointer, pidl, 0, pidl.Length);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
        var created = new List<string>();
        Assert.True(ShellLinkService.CreateShellItems([pidl], destination, created).IsSuccess);
        Assert.True(ShellLinkService.CreateShellItems([pidl], destination, created).IsSuccess);
        Assert.Equal(2, created.Count);
        Assert.Equal("target.lnk", Path.GetFileName(created[0]));
        Assert.Equal("target (2).lnk", Path.GetFileName(created[1]));
        foreach (var shortcut in created)
        {
            Assert.True(ShellLinkService.TryResolveTarget(shortcut, out var resolved));
            Assert.True(WindowsPathIdentity.Instance.Equals(target, resolved));
        }
        Assert.True(Directory.Exists(target));
    }

    [Fact]
    public void 親と子の識別子を結合し元データから独立した絶対識別子を返す()
    {
        var data = Build([4, 0, 10, 20, 0, 0], [4, 0, 30, 40, 0, 0]);
        var pidl = Assert.Single(ShellDropData.Parse(data));
        Array.Clear(data);
        Assert.Equal(new byte[] { 4, 0, 10, 20, 4, 0, 30, 40, 0, 0 }, pidl);
    }

    [Fact]
    public void デスクトップ直下の識別子を通常パスなしで受け取る()
    {
        using var transfer = new DataTransfer();
        var item = new DataTransferItem();
        item.Set(DataFormat.CreateBytesPlatformFormat("Shell IDList Array"),
            Build([0, 0], [4, 0, 30, 40, 0, 0]));
        transfer.Add(item);
        Assert.Null(transfer.TryGetFiles());
        Assert.Equal(new byte[] { 4, 0, 30, 40, 0, 0 }, Assert.Single(ShellDropData.Read(transfer)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void 不正な外部データを部分採用せず拒否する(int scenario)
    {
        var data = Build([0, 0], [4, 0, 30, 40, 0, 0]);
        switch (scenario)
        {
            case 0: data = data[..7]; break;
            case 1: BinaryPrimitives.WriteUInt32LittleEndian(data, uint.MaxValue); break;
            case 2: BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 0); break;
            case 3: BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), uint.MaxValue); break;
            case 4: data[14] = 1; break;
            case 5: data = data[..^1]; break;
            case 6: data[14] = 0; break;
        }
        Assert.Empty(ShellDropData.Parse(data));
    }

    private static byte[] Build(byte[] parent, byte[] child)
    {
        var data = new byte[12 + parent.Length + child.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), (uint)(12 + parent.Length));
        parent.CopyTo(data, 12);
        child.CopyTo(data, 12 + parent.Length);
        return data;
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHParseDisplayName(string name, nint context, out nint pidl, uint mask, out uint attributes);

    [LibraryImport("shell32.dll")]
    private static partial uint ILGetSize(nint pidl);
}
