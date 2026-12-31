using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Tests;

/// <summary>
/// <see cref="MainWindowViewModel"/> を隔離した保存先で生成して後始末する土台。
/// 保存先（設定・レジストリ）は <see cref="AppStorageScope"/> で差し替え、タブが開く実フォルダーは
/// 一時ディレクトリへ向ける。実ユーザーのデータには触れない。
/// </summary>
internal sealed class MainWindowViewModelHost : IDisposable
{
    private readonly AppStorageScope _scope = new();

    /// <param name="configure">コンストラクターが読み込む設定ファイルを組み立てる（一時ディレクトリも渡す）。</param>
    public MainWindowViewModelHost(Action<AppSettings, TempDirectory>? configure = null)
    {
        Temp = new TempDirectory("main-window");
        var settings = new AppSettings();
        configure?.Invoke(settings, Temp);
        SettingsService.Save(settings);
        ViewModel = new MainWindowViewModel();
    }

    public TempDirectory Temp { get; }

    public MainWindowViewModel ViewModel { get; }

    /// <summary>ディスクへ保存済みの設定を読み直す（保存の有無を確かめる用）。</summary>
    public AppSettings LoadSaved() => SettingsService.Load();

    public void Dispose()
    {
        ViewModel.Shutdown();
        VideoPlayerViewModel.VideoPreferencesChanged = null;
        foreach (var tab in ViewModel.Tabs.ToList())
        {
            tab.Detach();
        }

        ViewModel.LeftoverCleanup.Wait(TimeSpan.FromSeconds(30));
        Temp.Dispose();
        _scope.Dispose();
    }
}
