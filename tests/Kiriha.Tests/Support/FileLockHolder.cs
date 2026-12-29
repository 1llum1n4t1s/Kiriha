using System.Diagnostics;

namespace Kiriha.Tests;

/// <summary>
/// 指定ファイルを共有なし（FileShare.None）で開いたまま待機する独立プロセス（pwsh）。
/// Restart Manager の使用元検出・ロック元終了・Setup のプロセス検出を、テスト自身ではなく
/// 別プロセスがファイルを掴んでいる状態で検証するために使う。
/// <para>
/// 補助プロセスは標準入力の 1 行を待って正常終了する。終了させられる側（承認時にテスト対象が Kill する）も、
/// 拒否時に生存を確認する側も同じ方式で扱え、固定時間の Sleep で寿命を決めない。
/// Dispose では標準入力で終了を促し、応答しなければプロセスツリーごと強制終了して確実に止める。
/// </para>
/// </summary>
public sealed class FileLockHolder : IDisposable
{
    /// <summary>
    /// 準備完了の待ち上限。全件の並列実行では pwsh の起動が 10 秒を超えることがあったため、
    /// 失敗の判定にだけ使う長めの上限にする（正常時は合図を受け取った時点で戻る）。
    /// </summary>
    private static readonly TimeSpan ReadyLimit = TimeSpan.FromSeconds(60);

    /// <summary>終了の待ち上限。応答しなければ強制終了する。</summary>
    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// pwsh の同時起動数。並列のテストが一斉に起動すると CPU を奪い合って全部が遅れるため、
    /// 起動から準備完了までだけ数を絞る（ファイルを掴んだ後の待機は制限しない）。
    /// </summary>
    private static readonly SemaphoreSlim StartGate = new(2);

    private FileLockHolder(Process process)
    {
        Process = process;
    }

    /// <summary>ファイルを掴んでいる補助プロセス。PID・開始時刻・終了状態の照合に使う。</summary>
    public Process Process { get; }

    public int Id => Process.Id;

    public bool HasExited => Process.HasExited;

    /// <summary>
    /// <paramref name="lockedPath"/> を掴む補助プロセスを起動し、ファイルを開き終えるまで待つ。
    /// 準備できなければ補助プロセスを止めてから例外を投げる（呼び出し側の using に到達しないため）。
    /// </summary>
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
