using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Services;

namespace Kiriha.ViewModels;

/// <summary>
/// 画像か動画の高画質化の、ボタンの文字と進捗。それぞれアプリ全体で 1 件だけ進めるので、ギャラリー・ビューアー・
/// ツールバー・進捗の表示（<see cref="Controls.EnhanceProgressPanel"/>）は同じものを見せる。
/// </summary>
internal abstract partial class EnhanceViewModel : ObservableObject
{
    protected EnhanceViewModel() => LocalizationService.Changed += (_, _) => NotifyText();

    /// <summary>進行中か（確認の表示中も含む）。</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>ボタンの文字。進行中は割合を出す。</summary>
    public abstract string ButtonText { get; }

    /// <summary>進行中の状態。</summary>
    public abstract string StatusText { get; }

    /// <summary>止まっているときの、ボタンの説明。</summary>
    protected abstract string IdleTip { get; }

    /// <summary>今の段階の進んだ割合（0〜1）。まだ分からなければ null。</summary>
    protected abstract double? Fraction { get; }

    public string TipText => IsBusy
        ? StatusText + "\n" + LocalizationService.Text("Text.VideoEnhance.CancelTip")
        : IdleTip;

    /// <summary>終わる前に 100% と出さないよう、切り捨てた割合。</summary>
    protected double ShownFraction => Math.Floor((Fraction ?? 0) * 100) / 100;

    /// <summary>進捗の棒の長さ（0〜100）。</summary>
    public double Percent => ShownFraction * 100;

    /// <summary>割合が分からず、動き続ける棒を出すか。</summary>
    public bool IsIndeterminate => Fraction is null;

    /// <summary>進行中なら中止する。</summary>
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
