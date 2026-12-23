using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// テスト用の一時ツリーへジャンクションを作る。管理者権限なしで作れるリンク種別のため、
/// 「リンクを経由する保存先を拒否する」系の検証で共有する。パスは環境変数で渡し、
/// コマンド文字列へ連結しない（引用符やスペースを含む一時パスでも壊れない）。
/// </summary>
internal static class TestJunction
{
    /// <summary>cmd が応答しない場合にテスト全体（CI）を止めないための上限。</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static void Create(string link, string target)
    {
        // ArgumentList は引用符を付け直して mklink の解釈が変わるので、コマンド行をそのまま渡す。
        // 遅延展開は切り、パス中の「!」を変数として読ませない。
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = "/d /v:off /c mklink /J \"%KIRIHA_TEST_LINK%\" \"%KIRIHA_TEST_TARGET%\" >nul",
        };
        start.Environment["KIRIHA_TEST_LINK"] = link;
        start.Environment["KIRIHA_TEST_TARGET"] = target;
        using var process = System.Diagnostics.Process.Start(start)!;
        if (!process.WaitForExit(Timeout))
        {
            // 無期限に待つと、固まったプロセスが CI をジョブ上限まで止めるので、失敗として返す。
            process.Kill(entireProcessTree: true);
            Assert.Fail($"ジャンクションの作成が {Timeout.TotalSeconds} 秒以内に終わりませんでした: {link}");
        }

        Assert.Equal(0, process.ExitCode);
    }
}
