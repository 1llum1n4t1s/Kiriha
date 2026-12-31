using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using SkiaSharp;
using Xunit;

namespace Kiriha.Tests;

/// <summary>ツールバーとギャラリーから始める画像の高画質化。適用量 0 にして、モデルを取得せずに通す。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class TabViewModelGalleryMlTests
{
    private static Task WithImageAsync(Func<TabViewModel, TempDirectory, Task> body) => UiThread.Instance.Run(async () =>
    {
        using var storage = new AppStorageScope();
        using var temp = new TempDirectory("tab-enhance");
        using (var bitmap = new SKBitmap(2, 2))
        {
            bitmap.Erase(new SKColor(10, 60, 120));
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(temp.Combine("photo.png"), data.ToArray());
        }

        var previous = (GalleryMlService.Enabled, GalleryMlService.StrengthPercent);
        var tab = new TabViewModel(temp.Root, new ShellOptions());
        try
        {
            (GalleryMlService.Enabled, GalleryMlService.StrengthPercent) = (true, 0);
            await tab.NavigateToAsync(temp.Root, record: false);
            tab.SelectedEntry = tab.Entries.Single();
            tab.SetSelection([tab.SelectedEntry]);
            await body(tab, temp);
        }
        finally
        {
            tab.Detach();
            (GalleryMlService.Enabled, GalleryMlService.StrengthPercent) = previous;
        }
    });

    [Fact]
    public Task 一覧で選んだ画像を別のファイルへ保存して結果を知らせる() => WithImageAsync(async (tab, temp) =>
    {
        Assert.True(tab.EnhanceSelectionCommand.CanExecute(null));

        await tab.EnhanceSelectionCommand.ExecuteAsync(null);

        var output = Directory.GetFiles(temp.Root).Single(path => !path.EndsWith("photo.png", StringComparison.Ordinal));
        Assert.Equal(LocalizationService.Text("Text.Status.MlSaved", Path.GetFileName(output)), tab.StatusText);
        Assert.False(ImageEnhanceViewModel.Shared.IsBusy);
    });

    [Fact]
    public Task 一覧を読めなかった後は選択とギャラリーのどちらからも始められない() => WithImageAsync((tab, _) =>
    {
        tab.ViewMode = ViewMode.Gallery;
        Assert.True(tab.RunGalleryMlCommand.CanExecute(null));

        typeof(TabViewModel).GetMethod("SetListLoadState", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(tab, [false, true]);

        Assert.False(tab.EnhanceSelectionCommand.CanExecute(null));
        Assert.False(tab.RunGalleryMlCommand.CanExecute(null));
        return Task.CompletedTask;
    });

    [Fact]
    public Task 進捗の表示から中止すると保存せずに知らせる() => WithImageAsync(async (tab, temp) =>
    {
        using (await GalleryMlService.AcquireComputeAsync(CancellationToken.None))
        {
            var running = tab.EnhanceSelectionCommand.ExecuteAsync(null);
            Assert.True(ImageEnhanceViewModel.Shared.IsBusy);

            ImageEnhanceViewModel.Shared.CancelCommand.Execute(null);
            await running;
        }

        Assert.Single(Directory.GetFiles(temp.Root));
        Assert.Equal(LocalizationService.Text("Text.Status.MlCanceled"), tab.StatusText);
        Assert.False(ImageEnhanceViewModel.Shared.IsBusy);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task 始めたタブやビューアーを閉じても最後まで続けて開いている画面へ知らせる(bool viewer) => WithImageAsync(async (tab, temp) =>
    {
        (string Key, object?[] Arguments)? notice = null;
        ImageEnhanceViewModel.Shared.NoticeRequested = (key, arguments) => notice = (key, arguments);
        try
        {
            Task running;
            using (await GalleryMlService.AcquireComputeAsync(CancellationToken.None))
            {
                if (viewer)
                {
                    using var window = new MediaViewerViewModel(_ => { });
                    window.Load(tab.Entries.ToList(), 0);
                    running = window.RunMlCommand.ExecuteAsync(null);
                }
                else
                {
                    running = tab.EnhanceSelectionCommand.ExecuteAsync(null);
                    tab.Detach();
                }

                Assert.True(ImageEnhanceViewModel.Shared.IsBusy);
            }

            await running;

            var output = Directory.GetFiles(temp.Root).Single(path => !path.EndsWith("photo.png", StringComparison.Ordinal));
            Assert.Equal("Text.Status.MlSaved", notice?.Key);
            Assert.Equal([Path.GetFileName(output)], notice!.Value.Arguments);
        }
        finally
        {
            ImageEnhanceViewModel.Shared.NoticeRequested = null;
        }
    });

    [Fact]
    public Task 読めない画像は失敗を知らせて次を始められる() => WithImageAsync(async (tab, temp) =>
    {
        File.WriteAllText(temp.Combine("photo.png"), "broken");

        await tab.EnhanceSelectionCommand.ExecuteAsync(null);

        Assert.StartsWith(LocalizationService.Text("Text.Status.MlFailed", ""), tab.StatusText);
        Assert.False(ImageEnhanceViewModel.Shared.IsBusy);
    });
}
