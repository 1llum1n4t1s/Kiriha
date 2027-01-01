using Kiriha.Services;
using Kiriha.ViewModels;

namespace Kiriha.Tests;

internal sealed class MainWindowViewModelHost : IDisposable
{
    private readonly AppStorageScope _scope = new();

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
