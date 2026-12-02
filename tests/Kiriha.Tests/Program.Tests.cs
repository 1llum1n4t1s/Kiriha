using System.Text;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// 多重起動の通知（<see cref="Program.ReadActivationLineAsync"/>）。
/// cccc 判定: ReadActivationLineAsync=18 はテストを書く。ListenForActivationAsync（13）は受信と配送を
/// ReadActivationArgumentsAsync（3）・DispatchActivation（2）へ取り出して 5 になったため、いずれも低いのでテストを書かない。
/// </summary>
public sealed class ProgramTests
{
    private static StreamReader ReaderOf(string text) => new(new MemoryStream(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public async Task 起動通知のCRLF行を上限内で読めること()
    {
        using var reader = ReaderOf("C:\\work\r\n");

        var line = await Program.ReadActivationLineAsync(reader, 32, CancellationToken.None);

        Assert.Equal(@"C:\work", line);
    }

    [Fact]
    public async Task 起動通知のLFだけの行を読めること()
    {
        using var reader = ReaderOf("C:\\work\n");

        var line = await Program.ReadActivationLineAsync(reader, 32, CancellationToken.None);

        Assert.Equal(@"C:\work", line);
    }

    [Fact]
    public async Task 起動通知の空行は空文字列を返すこと()
    {
        using var reader = ReaderOf("\n");

        var line = await Program.ReadActivationLineAsync(reader, 32, CancellationToken.None);

        Assert.Equal("", line);
    }

    [Fact]
    public async Task 起動通知が改行なしで終わったら読めた分を返すこと()
    {
        using var reader = ReaderOf("C:\\work");

        var line = await Program.ReadActivationLineAsync(reader, 32, CancellationToken.None);

        Assert.Equal(@"C:\work", line);
    }

    [Fact]
    public async Task 起動通知が何も読めずに終わったらnullを返すこと()
    {
        using var reader = ReaderOf("");

        var line = await Program.ReadActivationLineAsync(reader, 32, CancellationToken.None);

        Assert.Null(line);
    }

    [Fact]
    public async Task 起動通知の末尾のCRだけで終わったら空文字列を返すこと()
    {
        using var reader = ReaderOf("\r");

        var line = await Program.ReadActivationLineAsync(reader, 32, CancellationToken.None);

        Assert.Equal("", line);
    }

    [Fact]
    public async Task 起動通知の行内のCRは内容として残すこと()
    {
        using var reader = ReaderOf("a\rb\n");

        var line = await Program.ReadActivationLineAsync(reader, 32, CancellationToken.None);

        Assert.Equal("a\rb", line);
    }

    [Fact]
    public async Task 起動通知の一行がちょうど上限なら読めること()
    {
        using var reader = ReaderOf("123\n");

        var line = await Program.ReadActivationLineAsync(reader, 3, CancellationToken.None);

        Assert.Equal("123", line);
    }

    [Fact]
    public async Task 起動通知の一行が上限を超えたら拒否すること()
    {
        using var reader = ReaderOf("1234\n");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Program.ReadActivationLineAsync(reader, 3, CancellationToken.None));
    }

    [Fact]
    public async Task 起動通知の行内のCRが上限を超えさせたら拒否すること()
    {
        using var reader = ReaderOf("123\rx\n");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Program.ReadActivationLineAsync(reader, 3, CancellationToken.None));
    }

    [Fact]
    public async Task 起動通知の読み取りは取り消されたら中断すること()
    {
        using var reader = ReaderOf("abc\n");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Program.ReadActivationLineAsync(reader, 32, cancellation.Token));
    }
}
