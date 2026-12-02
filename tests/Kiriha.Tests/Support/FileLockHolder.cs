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
    /// <summary>準備完了と終了の待ち上限。pwsh の起動が遅い CI でも足りる既存の最大値にそろえる。</summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private readonly string _readyPath;

    private FileLockHolder(Process process, string readyPath)
    {
        Process = process;
        _readyPath = readyPath;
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
        // 準備完了の合図は対象と別の場所に置く。フォルダー削除の検証で対象フォルダーへ余分なファイルを混ぜない。
        var readyDirectory = Path.Combine(Path.GetTempPath(), "Kiriha.Tests");
        Directory.CreateDirectory(readyDirectory);
        var readyPath = Path.Combine(readyDirectory, $"lock-ready-{Guid.NewGuid():N}.txt");

        var start = new ProcessStartInfo("pwsh.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        };
        // パスは環境変数で渡し、コマンド文字列へ連結しない（引用符やスペースを含む一時パスでも壊れない）。
        start.Environment["KIRIHA_TEST_LOCK_PATH"] = lockedPath;
        start.Environment["KIRIHA_TEST_LOCK_READY"] = readyPath;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(
            "$f=[IO.File]::Open($env:KIRIHA_TEST_LOCK_PATH,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None);" +
            "try{[IO.File]::WriteAllText($env:KIRIHA_TEST_LOCK_READY,'ready');[Console]::ReadLine()|Out-Null}finally{$f.Dispose()}");

        var process = Process.Start(start) ?? throw new IOException("ロック用プロセスを起動できませんでした。");
        var holder = new FileLockHolder(process, readyPath);
        if (SpinWait.SpinUntil(() => File.Exists(readyPath) || process.HasExited, WaitLimit) && File.Exists(readyPath))
        {
            return holder;
        }

        holder.Dispose();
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
                    // 書き込み直前に終了してパイプが閉じた場合。下の待機で終了を確認する。
                }

                if (!Process.WaitForExit(WaitLimit))
                {
                    Process.Kill(entireProcessTree: true);
                    Process.WaitForExit(WaitLimit);
                }
            }
        }
        finally
        {
            Process.Dispose();
            try { File.Delete(_readyPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
