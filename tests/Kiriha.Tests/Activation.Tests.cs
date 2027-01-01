using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

public sealed class ActivationTests
{
    private static readonly TimeSpan LongWait = TestWait.Limit;

    private static string UniquePipeName() => $"Kiriha.Tests.Activation.{Guid.NewGuid():N}";

    [Fact]
    public async Task 登録前の要求は上限まで保留して受領し超えた分は受領しないこと()
    {
        var inbox = new ActivationInbox();
        for (var i = 0; i < ActivationInbox.MaxPending; i++)
        {
            Assert.True(await inbox.DeliverAsync([$"{i}"], LongWait));
        }

        Assert.False(await inbox.DeliverAsync(["over"], LongWait));

        var delivered = new List<string>();
        inbox.Register(request => delivered.Add(request.Args[0]));
        Assert.Equal((64, "0", "63"), (delivered.Count, delivered[0], delivered[^1]));
    }

    [Fact]
    public async Task 再起動の引数を渡した後の要求は再開するまで受領しないこと()
    {
        var inbox = new ActivationInbox();
        Assert.True(await inbox.DeliverAsync(["first"], LongWait));

        Assert.Equal(["first"], inbox.PauseAndGetPending());
        Assert.False(await inbox.DeliverAsync(["late"], LongWait));

        inbox.Resume();
        Assert.True(await inbox.DeliverAsync(["next"], LongWait));
        var delivered = new List<string>();
        inbox.Register(request => delivered.Add(request.Args[0]));
        Assert.Equal(["first", "next"], delivered);
    }

    [Fact]
    public async Task UIが処理を始めたら受領すること()
    {
        var inbox = new ActivationInbox();
        inbox.Register(request => Assert.True(request.TryStart()));

        Assert.True(await inbox.DeliverAsync([@"C:\work"], LongWait));
    }

    [Fact]
    public async Task UIが忙しいだけなら受領して後から実行できること()
    {
        var inbox = new ActivationInbox();
        ActivationRequest? posted = null;
        inbox.Register(request => posted = request);

        Assert.True(await inbox.DeliverAsync([@"C:\work"], TimeSpan.FromMilliseconds(10)));
        Assert.True(posted!.TryStart());
    }

    [Fact]
    public async Task 受付を止めたら未実行の要求は受領も実行もしないこと()
    {
        var inbox = new ActivationInbox();
        ActivationRequest? posted = null;
        inbox.Register(request => posted = request);
        var delivering = inbox.DeliverAsync([@"C:\work"], LongWait);

        inbox.Close();

        Assert.False(await delivering);
        Assert.False(posted!.TryStart());
        Assert.False(await inbox.DeliverAsync([@"C:\next"], LongWait));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task パイプの送信は受領の有無で結果が決まること(bool closed, bool expected)
    {
        var name = UniquePipeName();
        var inbox = new ActivationInbox();
        string[]? received = null;
        inbox.Register(request =>
        {
            received = request.Args;
            request.TryStart();
        });
        if (closed) inbox.Close();
        var server = Program.CreateActivationServer(name);
        var sending = Task.Run(() => Program.TrySendActivation(name, [@"C:\作業"], LongWait));
        await server.WaitForConnectionAsync();

        try { await Program.ServeActivationAsync(server, inbox, LongWait); }
        catch (OperationCanceledException) when (closed) { }
        await server.DisposeAsync();

        bool sent;
        try { sent = await sending; }
        catch (IOException) when (closed) { sent = false; }
        Assert.Equal(expected, sent);
        Assert.Equal(closed ? null : [@"C:\作業"], received);
    }

    [Fact]
    public async Task 要求を読み終えても受領を書かずに切断されたら未達とすること()
    {
        var name = UniquePipeName();
        var server = Program.CreateActivationServer(name);
        var sending = Task.Run(() => Program.TrySendActivation(name, ["work"], LongWait));
        await server.WaitForConnectionAsync();
        using (var reader = new StreamReader(server, leaveOpen: true))
        {
            Assert.Equal("1", await reader.ReadLineAsync());
            Assert.Equal("work", await reader.ReadLineAsync());
        }

        await server.DisposeAsync();

        Assert.False(await sending);
    }

    [Fact]
    public async Task 書き込みだけで接続してすぐ閉じる旧版の要求も処理すること()
    {
        var name = UniquePipeName();
        var inbox = new ActivationInbox();
        await using var server = Program.CreateActivationServer(name);
        var sending = Task.Run(() =>
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.Out);
            client.Connect(5000);
            client.Write(Encoding.UTF8.GetBytes("1\r\nC:\\work\r\n"));
        });
        await server.WaitForConnectionAsync();

        await Program.ServeActivationAsync(server, inbox, LongWait);
        await sending;

        Assert.Equal([@"C:\work"], inbox.PauseAndGetPending());
    }

    [Theory]
    [InlineData("free", "BecomeFirst", 0, false)]
    [InlineData("setup-after-acquire", "SetupRunning", 0, true)]
    [InlineData("setup", "SetupRunning", 1, false)]
    [InlineData("acked", "Delivered", 1, false)]
    [InlineData("expired", "Expired", 1, false)]
    public void 起動要求の渡し直しは状況に応じて終えること(
        string scenario, string expected, int expectedSends, bool expectedRelease)
    {
        var setupChecks = 0;
        var sends = 0;
        var released = false;

        var result = Program.ForwardActivation(
            () => scenario == "setup" || (scenario == "setup-after-acquire" && setupChecks++ > 0),
            () => scenario is "free" or "setup-after-acquire",
            () => released = true,
            () => { sends++; return scenario == "acked"; },
            () => scenario == "expired",
            () => Assert.Fail("待たずに終えるはず"));

        Assert.Equal((expected, expectedSends, expectedRelease), (result.ToString(), sends, released));
    }

    [Fact]
    public void 受領されない間は単一起動を引き継げるまで渡し直すこと()
    {
        var attempts = 0;
        var waits = 0;

        var result = Program.ForwardActivation(
            () => false, () => ++attempts == 3, () => Assert.Fail("返さないはず"),
            () => false, () => false, () => waits++);

        Assert.Equal((ActivationForwardResult.BecomeFirst, 2), (result, waits));
    }

    [Fact]
    public async Task 相手が読まなければ書き込みを期限で打ち切ること()
    {
        var name = UniquePipeName();
        await using var server = Program.CreateActivationServer(name);
        var sending = Task.Run(() => Program.TrySendActivation(name, ["work"], TimeSpan.FromMilliseconds(200)));

        await Assert.ThrowsAsync<TimeoutException>(() => sending.WaitAsync(LongWait));
        Assert.True(sending.IsFaulted);
    }

    [Theory]
    [InlineData(30, 30_000, false)]
    [InlineData(Timeout.Infinite, 250, true)]
    public void 一瞬だけの保持はSetupの実行中とみなさないこと(int holdMilliseconds, int waitMilliseconds, bool expected)
    {
        var name = $@"Local\Kiriha.Tests.Setup.{Guid.NewGuid():N}";
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var mutex = new Mutex(initiallyOwned: true, name);
            held.Set();
            release.Wait(holdMilliseconds);
            mutex.ReleaseMutex();
        });
        holder.Start();
        held.Wait();

        var running = Program.IsMutexHeld(name, waitMilliseconds);

        release.Set();
        holder.Join();
        Assert.Equal(expected, running);
    }

    [Fact]
    public void 開く権限のない排他は保持中とみなし解放後に取得できること()
    {
        var name = $@"Local\Kiriha.Tests.Denied.{Guid.NewGuid():N}";
        using var identity = WindowsIdentity.GetCurrent();
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(identity.User!, MutexRights.ReadPermissions, AccessControlType.Allow));
        using var waiting = new SharedMutex(name);
        using (MutexAcl.Create(initiallyOwned: false, name, out _, security))
        {
            Assert.Throws<UnauthorizedAccessException>(() => new Mutex(initiallyOwned: false, name));
            Assert.False(waiting.TryAcquire(TimeSpan.Zero));
            Assert.True(Program.IsMutexHeld(name, waitMilliseconds: 50));
        }

        Assert.True(waiting.TryAcquire(TimeSpan.Zero));
        waiting.Release();
    }

    [Fact]
    public void 再起動の引数はコマンドラインの長さに収まる分だけにすること()
    {
        string[] args = [@"C:\a", @"C:\b b\", new string('x', 100), "y"];

        Assert.Equal(args[..2], Program.FitCommandLine(args, 18));
        Assert.Equal(args[..1], Program.FitCommandLine(args, 17));
        Assert.Equal(args, Program.FitCommandLine(args, Program.MaxRestartArgumentsLength));
    }
}
