using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// テスト用の一時ツリーへジャンクションを作る。管理者権限なしで作れるリンク種別のため、
/// 「リンクを経由する保存先を拒否する」系の検証で共有する。パスは環境変数で渡し、
/// コマンド文字列へ連結しない（引用符やスペースを含む一時パスでも壊れない）。
/// </summary>
internal static class TestJunction
{
    /// <summary>pwsh が応答しない場合にテスト全体（CI）を止めないための上限。</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static void Create(string link, string target)
    {
        var start = new System.Diagnostics.ProcessStartInfo("pwsh.exe") { UseShellExecute = false };
        foreach (var argument in new[]
                 {
                     "-NoProfile", "-NonInteractive", "-Command",
                     "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:KIRIHA_TEST_LINK -Target $env:KIRIHA_TEST_TARGET | Out-Null",
                 })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["KIRIHA_TEST_LINK"] = link;
        start.Environment["KIRIHA_TEST_TARGET"] = target;
        using var process = System.Diagnostics.Process.Start(start)!;
        if (!process.WaitForExit(Timeout))
        {
            // 以前は無期限待ちで、pwsh が固まると CI がジョブ上限まで停止していた。失敗として返す。
            process.Kill(entireProcessTree: true);
            Assert.Fail($"ジャンクションの作成が {Timeout.TotalSeconds} 秒以内に終わりませんでした: {link}");
        }

        Assert.Equal(0, process.ExitCode);
    }
}
