// Kiriha の実ウィンドウを Avalonia.Headless で描画して操作する driver（画面にウィンドウを出さない）。
// 使い方: dotnet run .claude/skills/run-kiriha/driver.cs -- <手順>...
//   open <フォルダー> | dblclick <表示名> | list | shot <png> | wait <ミリ秒>
#:project ../../../src/Kiriha/Kiriha.csproj
#:package Avalonia.Headless@12.2.2
#:package Avalonia.Skia@12.2.2
#:property AssemblyName=Kiriha.Tests
#:property TargetFramework=net11.0-windows10.0.26100.0
#:property RuntimeIdentifier=win-x64
#:property PublishAot=false
#:property RestorePackagesWithLockFile=false
#:property EnforceCodeStyleInBuild=false

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Kiriha.Views;

// 設定・ログを一時フォルダーへ、HKCU の参照先をテスト用の接頭辞へ差し替える（本人の Kiriha に触れない）
var work = Path.Combine(Path.GetTempPath(), "run-skills", "Kiriha");
var data = Path.Combine(work, "data");
Directory.CreateDirectory(data);
AppStoragePaths.OverrideForTests(data, @"Software\Kiriha.Tests\run-skill");
var steps = args.Select((a, i) => (a, i)).ToList();

using var session = HeadlessUnitTestSession.StartNew(typeof(Driver));
await session.Dispatch(async () =>
{
    var vm = new MainWindowViewModel();
    var window = new MainWindow { DataContext = vm, Width = 1100, Height = 720 };
    window.Show();
    await Settle(800);

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "open":
                vm.OpenShellPaths([Path.GetFullPath(args[++i])]);
                await Settle(2000);
                break;
            case "dblclick":
                var name = args[++i];
                var row = window.GetVisualDescendants().OfType<ListBoxItem>()
                    .FirstOrDefault(x => x.DataContext is FileSystemEntry e && e.DisplayName == name && x.IsEffectivelyVisible)
                    ?? throw new InvalidOperationException($"一覧に無い: {name}");
                var p = row.TranslatePoint(new Point(row.Bounds.Width / 4, row.Bounds.Height / 2), window)!.Value;
                for (var n = 0; n < 2; n++)
                {
                    window.MouseDown(p, MouseButton.Left);
                    window.MouseUp(p, MouseButton.Left);
                }
                await Settle(2000);
                break;
            case "list":
                Console.WriteLine($"path: {vm.SelectedTab?.CurrentPath}");
                foreach (var item in window.GetVisualDescendants().OfType<ListBoxItem>())
                    if (item.DataContext is FileSystemEntry entry && item.IsEffectivelyVisible)
                        Console.WriteLine($"  {entry.DisplayName}");
                break;
            case "shot":
                var png = Path.GetFullPath(args[++i]);
                Directory.CreateDirectory(Path.GetDirectoryName(png)!);
                using (var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("描画結果が無い"))
                {
                    frame.Save(png, new PngBitmapEncoderOptions());
                }
                Console.WriteLine($"shot: {png}");
                break;
            case "wait":
                await Settle(int.Parse(args[++i]));
                break;
            default:
                throw new ArgumentException($"不明な手順: {args[i]}");
        }
    }

    window.Close();
    // Kiriha のサービスが残すスレッドでプロセスが終わらないので、ここで終了する
    Environment.Exit(0);
    return true;
}, CancellationToken.None);

static async Task Settle(int milliseconds)
{
    var end = DateTime.UtcNow.AddMilliseconds(milliseconds);
    while (DateTime.UtcNow < end)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        await Task.Delay(50);
    }
}

public static class Driver
{
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<Kiriha.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
