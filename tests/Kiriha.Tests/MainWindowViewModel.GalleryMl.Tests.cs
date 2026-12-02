using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>ギャラリー ML の準備状態の案内文と、モデル準備の成功・失敗・取り消しの扱い。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class MainWindowViewModelGalleryMlTests
{
    [Fact]
    public void 失敗の文言は他の状態より優先される()
    {
        var text = MainWindowViewModel.BuildMlModelStatusText("boom", isDownloading: true, downloadReported: true, 0.5, isReady: true);

        Assert.Equal(LocalizationService.Text("Text.Settings.MlEnableFailed", "boom"), text);
    }

    [Fact]
    public void 取得中で進捗が届いていれば割合つきの文言になる()
    {
        var text = MainWindowViewModel.BuildMlModelStatusText(null, isDownloading: true, downloadReported: true, 0.25, isReady: false);

        Assert.Equal(LocalizationService.Text("Text.Settings.MlDownloading", 0.25), text);
    }

    [Fact]
    public void 取得中で進捗が未着なら準備中の文言になる()
    {
        var text = MainWindowViewModel.BuildMlModelStatusText(null, isDownloading: true, downloadReported: false, 0, isReady: false);

        Assert.Equal(LocalizationService.Text("Text.Settings.MlPreparing"), text);
    }

    [Theory]
    [InlineData(true, "Text.Settings.MlReady")]
    [InlineData(false, "Text.Settings.MlOff")]
    public void 取得中でなければ準備完了かオフの文言になる(bool ready, string key)
    {
        var text = MainWindowViewModel.BuildMlModelStatusText(null, isDownloading: false, downloadReported: true, 1, ready);

        Assert.Equal(LocalizationService.Text(key), text);
    }

    [Fact]
    public async Task 準備に成功すると有効が保存されて準備完了になる()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.PrepareMlModel = (_, _, _) => Task.CompletedTask;
        try
        {
            await vm.PrepareGalleryMlAsync();

            Assert.True(vm.IsGalleryMlReady);
            Assert.False(vm.IsMlModelDownloading);
            Assert.True(host.LoadSaved().GalleryMlEnabled);
            Assert.Equal(LocalizationService.Text("Text.Settings.MlReady"), vm.MlModelStatusText);
        }
        finally
        {
            GalleryMlService.Enabled = false;
        }
    }

    [Fact]
    public async Task 準備中は保存済みの有効が一旦外れ準備完了でもなくなる()
    {
        using var host = new MainWindowViewModelHost((s, _) => s.GalleryMlEnabled = true);
        var vm = host.ViewModel;
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        vm.PrepareMlModel = async (_, _, _) =>
        {
            started.SetResult();
            await release.Task;
        };
        try
        {
            var task = vm.PrepareGalleryMlAsync();
            await started.Task;

            Assert.False(vm.IsGalleryMlReady);
            Assert.True(vm.IsMlModelDownloading);
            Assert.False(host.LoadSaved().GalleryMlEnabled);
            Assert.Equal(LocalizationService.Text("Text.Settings.MlPreparing"), vm.MlModelStatusText);

            release.SetResult();
            await task;

            Assert.True(vm.IsGalleryMlReady);
        }
        finally
        {
            GalleryMlService.Enabled = false;
        }
    }

    [Fact]
    public async Task 準備に失敗するとエラーを案内しスイッチと保存を無効へ戻す()
    {
        using var host = new MainWindowViewModelHost((s, _) => s.GalleryMlEnabled = true);
        var vm = host.ViewModel;
        vm.PrepareMlModel = (_, _, _) => throw new InvalidOperationException("boom");
        try
        {
            await vm.PrepareGalleryMlAsync();

            Assert.False(vm.OptGalleryMlEnabled);
            Assert.False(vm.IsGalleryMlReady);
            Assert.False(vm.IsMlModelDownloading);
            Assert.False(host.LoadSaved().GalleryMlEnabled);
            Assert.Equal(LocalizationService.Text("Text.Settings.MlEnableFailed", "boom"), vm.MlModelStatusText);
        }
        finally
        {
            GalleryMlService.Enabled = false;
        }
    }

    [Fact]
    public async Task 準備中にオフへ戻すとエラーを出さず無効のままになる()
    {
        using var host = new MainWindowViewModelHost((s, _) => s.GalleryMlEnabled = true);
        var vm = host.ViewModel;
        var started = new TaskCompletionSource();
        vm.PrepareMlModel = async (_, _, cancellation) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, cancellation);
        };
        try
        {
            var task = vm.PrepareGalleryMlAsync();
            await started.Task;

            vm.OptGalleryMlEnabled = false;
            await task;

            Assert.False(vm.IsGalleryMlReady);
            Assert.False(vm.IsMlModelDownloading);
            Assert.False(host.LoadSaved().GalleryMlEnabled);
            Assert.Equal(LocalizationService.Text("Text.Settings.MlOff"), vm.MlModelStatusText);
        }
        finally
        {
            GalleryMlService.Enabled = false;
        }
    }
}
