using System.Diagnostics;

namespace Kiriha.Tests;

public sealed class FileLockHolder : IDisposable
{
    private static readonly TimeSpan ReadyLimit = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(10);

    private static readonly SemaphoreSlim StartGate = new(2);

    private FileLockHolder(Process process)
    {
        Process = process;
    }

    public Process Process { get; }

    public int Id => Process.Id;

    public bool HasExited => Process.HasExited;

    public static FileLockHolder Start(string lockedPath)
    {
        var start = new ProcessStartInfo("pwsh.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        start.Environment["KIRIHA_TEST_LOCK_PATH"] = lockedPath;
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(
            "$f=[IO.File]::Open($env:KIRIHA_TEST_LOCK_PATH,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None);" +
            "try{[Console]::Out.WriteLine('ready');[Console]::Out.Flush();[Console]::ReadLine()|Out-Null}finally{$f.Dispose()}");

        StartGate.Wait();
        FileLockHolder? holder = null;
        try
        {
            var process = Process.Start(start) ?? throw new IOException("ロック用プロセスを起動できませんでした。");
            holder = new FileLockHolder(process);
            var ready = process.StandardOutput.ReadLineAsync();
            if (ready.Wait(ReadyLimit) && ready.Result == "ready")
            {
                return holder;
            }
        }
        catch (AggregateException ex) when (ex.InnerException is IOException or ObjectDisposedException)
        {
        }
        finally
        {
            StartGate.Release();
        }

        holder?.Dispose();
        throw new IOException("ロック用プロセスが準備完了になりませんでした。");
    }

    public void Dispose()
    {
        try
        {
            if (!Process.HasExited)
            {
                try
                {
                    Process.StandardInput.WriteLine("finish");
                    Process.StandardInput.Close();
                }
                catch (IOException)
                {
                }

                if (!Process.WaitForExit(ExitLimit))
                {
                    Process.Kill(entireProcessTree: true);
                    Process.WaitForExit(ExitLimit);
                }
            }
        }
        finally
        {
            Process.Dispose();
        }
    }
}
