using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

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

    [Fact]
    public async Task 準備に失敗してオフへ戻るときは動画の高画質化も中止する()
    {
        using var host = new MainWindowViewModelHost((s, _) => s.GalleryMlEnabled = true);
        var vm = host.ViewModel;
        using var files = new TempDirectory("video-cancel");
        var shared = VideoEnhanceViewModel.Shared;
        var asked = new TaskCompletionSource();
        var answer = new TaskCompletionSource<bool>();
        VideoEnhanceFiles.DirectoryOverride = files.Root;
        shared.ConfirmRequested = (_, _) =>
        {
            asked.TrySetResult();
            return answer.Task;
        };
        vm.PrepareMlModel = (_, _, _) => throw new InvalidOperationException("boom");
        try
        {
            GalleryMlService.Enabled = true;
            var running = shared.ToggleCommand.ExecuteAsync(files.Combine("a.mp4"));
            await asked.Task.WaitAsync(TestWait.Limit);
            GalleryMlService.Enabled = false;
            Assert.True(vm.IsVideoEnhanceVisible);

            await vm.PrepareGalleryMlAsync();

            Assert.True(shared.IsCancelRequested);
            answer.SetResult(false);
            await running;
            Assert.False(vm.IsVideoEnhanceVisible);
        }
        finally
        {
            answer.TrySetResult(false);
            shared.ConfirmRequested = null;
            VideoEnhanceFiles.DirectoryOverride = null;
            GalleryMlService.Enabled = false;
        }
    }

    [Fact]
    public void 探して見つけた住所は入力した住所を残して別に保存する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        try
        {
            vm.AddMlComputer(new RemoteMlPeer { Id = "a", Name = "GPU-PC", Address = "gpu.example" });

            vm.SaveMlFoundAddress("a", "192.168.0.5");

            var saved = host.LoadSaved();
            Assert.Equal("gpu.example", Assert.Single(saved.GalleryMlHosts).Address);
            Assert.Equal("192.168.0.5", saved.GalleryMlFoundAddresses["a"]);
            Assert.Equal("192.168.0.5", GalleryMlService.RemoteFoundAddress);

            vm.AddMlComputer(new RemoteMlPeer { Id = "a", Name = "GPU-PC", Address = "gpu2" });
            Assert.Empty(host.LoadSaved().GalleryMlFoundAddresses);
            Assert.Null(GalleryMlService.RemoteFoundAddress);
        }
        finally
        {
            GalleryMlService.Enabled = false;
            GalleryMlService.Remote = null;
        }
    }

    [Fact]
    public async Task 別のPCに任せる間は手元のモデルを取得せず登録を解除すると取得する()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        var prepared = 0;
        vm.PrepareMlModel = (_, _, _) =>
        {
            prepared++;
            return Task.CompletedTask;
        };
        try
        {
            vm.AddMlComputer(new RemoteMlPeer { Id = "a", Name = "GPU-PC", Address = "gpu" });
            await vm.PrepareGalleryMlAsync();

            Assert.True(vm.IsGalleryMlReady);
            Assert.Equal(0, prepared);
            var states = new List<bool>();
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(vm.IsGalleryMlReady)) states.Add(vm.IsGalleryMlReady);
            };
            vm.AddMlComputer(new RemoteMlPeer { Id = "b", Name = "OTHER", Address = "other" });
            Assert.DoesNotContain(false, states);
            vm.RemoveMlComputerCommand.Execute(null);
            prepared = 0;
            vm.AddMlComputer(new RemoteMlPeer { Id = "a", Name = "GPU-PC", Address = "gpu" });
            Assert.Equal("GPU-PC", vm.SelectedMlComputer?.Name);
            Assert.Equal("gpu", GalleryMlService.Remote?.Address);

            vm.OptGalleryMlEnabled = false;
            vm.OptGalleryMlEnabled = true;
            vm.RemoveMlComputerCommand.Execute(null);

            Assert.Equal(1, prepared);
            Assert.Null(GalleryMlService.Remote);
            Assert.Empty(host.LoadSaved().GalleryMlHosts);
        }
        finally
        {
            GalleryMlService.Enabled = false;
            GalleryMlService.Remote = null;
        }
    }

    [Fact]
    public void 許可したPCは名前を変えて登録し直しても一つだけ残り解除すると消える()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.AddMlClient(new RemoteMlPeer { Id = "a", Name = "old" });
        vm.AddMlClient(new RemoteMlPeer { Id = "a", Name = "new" });

        Assert.Equal("new", Assert.Single(host.LoadSaved().GalleryMlClients).Name);

        vm.RemoveMlClientCommand.Execute(vm.MlLendClients[0]);

        Assert.Empty(host.LoadSaved().GalleryMlClients);
        Assert.False(vm.HasMlLendClients);
    }

    [Fact]
    public async Task 準備に失敗してオフへ戻るときは画像の高画質化も中止する()
    {
        using var host = new MainWindowViewModelHost((s, _) => s.GalleryMlEnabled = true);
        var vm = host.ViewModel;
        using var files = new TempDirectory("image-cancel");
        var shared = ImageEnhanceViewModel.Shared;
        vm.PrepareMlModel = (_, _, _) => throw new InvalidOperationException("boom");
        try
        {
            GalleryMlService.Enabled = true;
            using (await GalleryMlService.AcquireComputeAsync(CancellationToken.None))
            {
                var running = shared.RunAsync(files.CreateFile("a.png"), vm.OptGalleryMlModel);
                Assert.True(shared.IsBusy);

                await vm.PrepareGalleryMlAsync();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TestWait.Limit));
            }
        }
        finally
        {
            shared.Cancel();
            GalleryMlService.Enabled = false;
        }
    }
}
