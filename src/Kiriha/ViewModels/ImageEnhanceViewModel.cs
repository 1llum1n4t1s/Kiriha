using Kiriha.Services;

namespace Kiriha.ViewModels;

/// <summary>画像の高画質化（超解像）の進捗。始めた画面がどれでも、アプリ全体で 1 件だけ進める。</summary>
internal sealed class ImageEnhanceViewModel : EnhanceViewModel
{
    public static ImageEnhanceViewModel Shared { get; } = new();

    private CancellationTokenSource? _cancellation;
    private GalleryMlProgress? _progress;
    private string _modelName = "";

    public override string ButtonText => !IsBusy
        ? LocalizationService.Text("Text.VideoEnhance.Button")
        : _progress?.Phase switch
        {
            GalleryMlPhase.Sending => LocalizationService.Text("Text.VideoEnhance.ButtonSending", ShownFraction),
            GalleryMlPhase.Receiving => LocalizationService.Text("Text.VideoEnhance.ButtonReceiving", ShownFraction),
            GalleryMlPhase.Downloading or GalleryMlPhase.Processing => LocalizationService.Text("Text.VideoEnhance.ButtonRunning", ShownFraction),
            _ => LocalizationService.Text("Text.VideoEnhance.Preparing"),
        };

    public override string StatusText
    {
        get
        {
            var (key, arguments) = GalleryMlService.StatusText(_modelName,
                (_progress ?? new(GalleryMlPhase.Preparing, null)) with { Fraction = ShownFraction });
            return LocalizationService.Text(key, arguments);
        }
    }

    protected override string IdleTip => LocalizationService.Text("Text.Gallery.MlTip");

    protected override double? Fraction => _progress switch
    {
        { Phase: GalleryMlPhase.Processing, Completed: > 0, Total: > 0 } => (double)_progress.Completed / _progress.Total,
        { Phase: GalleryMlPhase.Sending or GalleryMlPhase.Receiving or GalleryMlPhase.Downloading } => _progress.Fraction,
        _ => null,
    };

    public override void Cancel() => _cancellation?.Cancel();

    /// <summary>画像を高画質化し、できたファイルのパスを返す。ほかの画像を処理中なら <see cref="GalleryMlBusyException"/>。</summary>
    public async Task<string> RunAsync(string path, string model, CancellationToken cancellationToken)
    {
        if (IsBusy) throw new GalleryMlBusyException();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _cancellation = cancellation;
        _progress = null;
        _modelName = GalleryMlService.ModelDisplayName(model);
        IsBusy = true;
        NotifyText();
        try
        {
            return await GalleryMlService.RunAsync(path, model, new Progress<GalleryMlProgress>(value =>
            {
                if (ReferenceEquals(_cancellation, cancellation)) Report(value);
            }), cancellation.Token);
        }
        finally
        {
            _cancellation = null;
            _progress = null;
            IsBusy = false;
            NotifyText();
        }
    }

    internal void Report(GalleryMlProgress value)
    {
        _progress = value;
        NotifyText();
    }
}
