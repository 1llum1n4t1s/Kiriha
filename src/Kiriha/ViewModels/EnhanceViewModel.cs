using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Services;

namespace Kiriha.ViewModels;

internal abstract partial class EnhanceViewModel : ObservableObject
{
    protected EnhanceViewModel() => LocalizationService.Changed += (_, _) => NotifyText();

    [ObservableProperty]
    private bool _isBusy;

    public abstract string ButtonText { get; }

    public abstract string StatusText { get; }

    protected abstract string IdleTip { get; }

    protected abstract double? Fraction { get; }

    public string TipText => IsBusy
        ? StatusText + "\n" + LocalizationService.Text("Text.VideoEnhance.CancelTip")
        : IdleTip;

    protected double ShownFraction => Math.Floor((Fraction ?? 0) * 100) / 100;

    public double Percent => ShownFraction * 100;

    public bool IsIndeterminate => Fraction is null;

    [RelayCommand]
    public abstract void Cancel();

    protected void NotifyText()
    {
        OnPropertyChanged(nameof(ButtonText));
        OnPropertyChanged(nameof(TipText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(IsIndeterminate));
    }
}
