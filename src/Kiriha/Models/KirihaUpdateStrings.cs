using System.ComponentModel;
using Kiriha.Services;
using VelopackUpdateDialog;

namespace Kiriha.Models;

public sealed class KirihaUpdateStrings : IUpdateDialogStrings, INotifyPropertyChanged
{
    public static KirihaUpdateStrings Instance { get; } = new();

    private KirihaUpdateStrings()
    {
        LocalizationService.Changed += (_, _) => NotifyLocaleChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void NotifyLocaleChanged()
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public string Title => LocalizationService.Text("Text.Update.Title");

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
