using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>失敗時の診断ログの書式化（COM・I/O を使わない純関数）。</summary>
public sealed class FileOperationDiagnosticsTests
{
    private static FileOperationSinkSummary Sink(params FileOperationItemFailure[] failures)
        => new(true, 2, 1, failures.Length, failures, null);

    [Fact]
    public void 項目名なしの失敗は名前なしと明示し項目の詳細を出す()
    {
        var item = new ItemDiagnostics(
            @"C:\a\b.txt",
            new ShellItemInfo(@"C:\a\b.txt", 0x40000020),
            0x20,
            null,
            "Fixed",
            "NTFS",
            new VolumeRecycleInfo("{1234}", 1, null, 0));
        var text = FileOperationDiagnostics.Format(new FailureDiagnostics(
            0x00140400,
            true,
            1,
            12,
            [item],
            Sink(new FileOperationItemFailure(null, unchecked((int)0x80070001)))));

        Assert.Contains("flags=0x00140400", text);
        Assert.Contains("owner=あり", text);
        Assert.Contains("perform=12ms", text);
        Assert.Contains("sink失敗: (名前なし) hr=0x80070001", text);
        Assert.Contains("fs=NTFS", text);
        Assert.Contains("FILESYSTEM", text);
        Assert.Contains("CANDELETE", text);
        Assert.Contains("NukeOnDelete=1", text);
        Assert.Contains("NoRecycleFiles(HKCU)=未設定", text);
    }

    [Fact]
    public void 情報を取れない項目と省略件数を示す()
    {
        var item = new ItemDiagnostics(@"C:\x", null, null, 0xA000000C, null, null, null);
        var text = FileOperationDiagnostics.Format(new FailureDiagnostics(
            0, false, 11, 0, [item], Sink()));

        Assert.Contains("owner=なし", text);
        Assert.Contains("sink失敗: なし", text);
        Assert.Contains("shell: 取得できず", text);
        Assert.Contains("reparse=0xA000000C", text);
        Assert.Contains("ボリューム情報を取得できず", text);
        Assert.Contains("2 件目以降は省略", text);
    }

    [Fact]
    public void ファイルの属性とドライブ情報を集めShell情報をそのまま保持する()
    {
        using var temp = new TempDirectory("collectitem");
        var path = temp.CreateFile("a.txt", size: 1);
        var shell = new ShellItemInfo(path, 0x40000020);

        var item = FileOperationDiagnostics.CollectItem(
            path, shell, new Dictionary<string, VolumeRecycleInfo?>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal(path, item.Path);
        Assert.Same(shell, item.Shell);
        Assert.NotNull(item.FileAttributes);
        Assert.Equal(0, item.FileAttributes!.Value & (int)FileAttributes.Directory);
        Assert.Null(item.ReparseTag);
        Assert.NotNull(item.DriveType);
        Assert.NotNull(item.FileSystem);
    }

    [Fact]
    public void フォルダーはディレクトリ属性を持ちShell情報なしでも集める()
    {
        using var temp = new TempDirectory("collectitem");
        var path = temp.CreateSubDirectory("dir");

        var item = FileOperationDiagnostics.CollectItem(
            path, null, new Dictionary<string, VolumeRecycleInfo?>(StringComparer.OrdinalIgnoreCase));

        Assert.Null(item.Shell);
        Assert.NotEqual(0, item.FileAttributes!.Value & (int)FileAttributes.Directory);
        Assert.Null(item.ReparseTag);
    }

    [Fact]
    public void 存在しないパスは属性を不明とし例外を出さない()
    {
        using var temp = new TempDirectory("collectitem");
        var path = temp.Combine("missing.txt");

        var item = FileOperationDiagnostics.CollectItem(
            path, null, new Dictionary<string, VolumeRecycleInfo?>(StringComparer.OrdinalIgnoreCase));

        Assert.Null(item.FileAttributes);
        Assert.Null(item.ReparseTag);
        Assert.Equal(path, item.Path);
    }

    [Fact]
    public void 同じボリュームのごみ箱情報は1回だけ読んで使い回す()
    {
        using var temp = new TempDirectory("collectitem");
        var first = temp.CreateFile("a.txt");
        var second = temp.CreateFile("b.txt");
        var volumes = new Dictionary<string, VolumeRecycleInfo?>(StringComparer.OrdinalIgnoreCase);

        var a = FileOperationDiagnostics.CollectItem(first, null, volumes);
        var b = FileOperationDiagnostics.CollectItem(second, null, volumes);

        Assert.Single(volumes);
        Assert.Same(a.Recycle, b.Recycle);
    }

    [Fact]
    public void 取得できた値と未設定の値を書き分ける()
    {
        var item = new ItemDiagnostics(
            @"C:\y",
            new ShellItemInfo(null, null),
            0x10,
            null,
            "Fixed",
            "NTFS",
            new VolumeRecycleInfo(null, null, 1, null));
        var text = FileOperationDiagnostics.Format(new FailureDiagnostics(
            0x40, true, 1, 3, [item],
            new FileOperationSinkSummary(true, 1, 0, 0, [], unchecked((int)0x80270027))));

        Assert.Contains("Finish=0x80270027", text);
        Assert.Contains("parsing=(取得できず)", text);
        Assert.Contains("sfgao=取得できず", text);
        Assert.Contains("attr=0x10", text);
        Assert.Contains("volume=不明", text);
        Assert.Contains("NoRecycleFiles(HKCU)=1", text);
        Assert.Contains("NoRecycleFiles(HKLM)=未設定", text);
    }

    [Fact]
    public void ジャンクションは再解析タグを持つ項目として集める()
    {
        using var temp = new TempDirectory("collectitem-junction");
        var target = temp.CreateSubDirectory("target");
        var link = temp.Combine("link");
        TestJunction.Create(link, target);

        var item = FileOperationDiagnostics.CollectItem(
            link, null, new Dictionary<string, VolumeRecycleInfo?>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal(0xA0000003u, item.ReparseTag);
    }

    [Fact]
    public void ボリュームGUIDを取り出す()
    {
        Assert.Equal("{ab-12}", FileOperationDiagnostics.ExtractVolumeGuid(@"\\?\Volume{ab-12}\"));
        Assert.Null(FileOperationDiagnostics.ExtractVolumeGuid(@"C:\"));
    }
}
