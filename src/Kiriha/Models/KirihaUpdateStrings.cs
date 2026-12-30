using System.ComponentModel;
using Kiriha.Services;
using VelopackUpdateDialog;

namespace Kiriha.Models;

/// <summary>VelopackUpdateDialog.Avalonia が要求する文字列セット。
/// 各プロパティは読むたびに現在の言語で解決し、言語切り替え時は
/// <see cref="LocalizationService.Changed"/> を受けて全プロパティの再取得を通知する。</summary>
public sealed class KirihaUpdateStrings : IUpdateDialogStrings, INotifyPropertyChanged
{
    public static KirihaUpdateStrings Instance { get; } = new();

    private KirihaUpdateStrings()
    {
        LocalizationService.Changed += (_, _) => NotifyLocaleChanged();
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>プロパティ名 null で「全プロパティが変わった」と通知する（言語切り替え時）。</summary>
    public void NotifyLocaleChanged()
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public string Title => LocalizationService.Text("Text.Update.Title");

    /// <summary>更新の適用が AI の処理かファイル操作の終わりを待っているか。待つ間は見出しで理由を伝える（UI スレッドで設定する）。</summary>
    internal bool IsWaitingForProcessing
    {
        get;
        set
        {
            field = value;
            if (_availableHeader == AvailableHeader) return;
            _availableHeader = AvailableHeader;
            NotifyLocaleChanged();
        }
    }

    /// <summary>最後に知らせた見出し。待つ間に理由が AI の処理からファイル操作へ変わったときも表示を直す。</summary>
    private string? _availableHeader;

    public string AvailableHeader => LocalizationService.Text(
        !IsWaitingForProcessing ? "Text.Update.AvailableHeader"
        : GalleryMlService.IsProcessing ? "Text.Update.WaitingForProcessing"
        : "Text.Update.WaitingForFileOperation");

    public string DownloadAndInstall => LocalizationService.Text("Text.Update.DownloadAndInstall");

    public string IgnoreThisVersion => LocalizationService.Text("Text.Update.IgnoreThisVersion");

    public string UpToDateMessage => LocalizationService.Text("Text.Update.UpToDate");

    public string ErrorHeader => LocalizationService.Text("Text.Update.ErrorHeader");

    public string Close => LocalizationService.Text("Text.Common.Close");

    public string CheckingMessage => LocalizationService.Text("Text.Update.Checking");
}
