using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

public partial class MainWindowViewModel
{
    internal NewFileCatalog NewFileCatalog { get; private set; } = null!;

    public ObservableCollection<NewFileItemViewModel> NewFileItems { get; } = new();

    [ObservableProperty]
    private string _newFileNameInput = "";

    [ObservableProperty]
    private string _newFileExtensionInput = "";

    [ObservableProperty]
    private string _newFileItemError = "";

    partial void OnNewFileNameInputChanged(string value) => NewFileItemError = "";

    partial void OnNewFileExtensionInputChanged(string value) => NewFileItemError = "";

    private void InitializeNewFileItems()
    {
        NewFileCatalog = new NewFileCatalog(
            () => _settings.NewFileItems,
            ShellNewScanner.Scan,
            extension => ShellThumbnailService.TryGetExtensionIcon(extension),
            () => DateTimeOffset.UtcNow);
        NewFileCatalog.IconLoaded += OnNewFileIconLoaded;
        ReplaceNewFileItems(_settings.NewFileItems);
    }

    private void ShutdownNewFileItems()
    {
        NewFileCatalog.IconLoaded -= OnNewFileIconLoaded;
        NewFileCatalog.Dispose();
    }

    private void RefreshNewFileItemsLocale()
    {
        foreach (var item in NewFileItems)
        {
            item.NotifyLocaleChanged();
        }
    }

    [RelayCommand]
    private void AddNewFileItem()
    {
        if (!NewFileItemRules.TryNormalizeDisplayName(NewFileNameInput, out var name))
        {
            NewFileItemError = LocalizationService.Text("Text.Settings.NewFile.NameInvalid");
            return;
        }

        if (!NewFileItemRules.TryNormalizeExtension(NewFileExtensionInput, out var extension))
        {
            NewFileItemError = LocalizationService.Text("Text.Settings.NewFile.ExtensionInvalid");
            return;
        }

        if (NewFileItems.Any(item => string.Equals(item.Extension, extension, StringComparison.OrdinalIgnoreCase)))
        {
            NewFileItemError = LocalizationService.Text("Text.Settings.NewFile.Duplicate", extension);
            return;
        }

        var item = NewFileItemViewModel.TryCreate(new NewFileItemSetting { Name = name, Extension = extension }, null)!;
        item.Icon = GetNewFileItemIcon(extension);
        NewFileItems.Add(item);
        NewFileNameInput = "";
        NewFileExtensionInput = "";
        NewFileItemError = "";
        PersistNewFileItems();
    }

    [RelayCommand]
    private void RemoveNewFileItem(NewFileItemViewModel? item)
    {
        if (item is null || !NewFileItems.Remove(item))
        {
            return;
        }

        PersistNewFileItems();
    }

    [RelayCommand(CanExecute = nameof(CanRestoreNewFileItemDefaults))]
    private void RestoreNewFileItemDefaults()
    {
        ReplaceNewFileItems(NewFileItemRules.RestoreDefaults(NewFileItems.Select(item => item.Setting)));
        NewFileItemError = "";
        PersistNewFileItems();
    }

    private bool CanRestoreNewFileItemDefaults()
        => NewFileItemRules.HasRestorableDefaults(NewFileItems.Select(item => item.Setting));

    private void ResetNewFileItems()
    {
        _settings.NewFileItems = NewFileItemRules.CreateDefaults();
        ReplaceNewFileItems(_settings.NewFileItems);
        NewFileNameInput = "";
        NewFileExtensionInput = "";
        NewFileItemError = "";
    }

    private void ReplaceNewFileItems(IEnumerable<NewFileItemSetting> settings)
    {
        NewFileItems.Clear();
        foreach (var setting in settings)
        {
            if (NewFileItemViewModel.TryCreate(setting, null) is { } item)
            {
                item.Icon = GetNewFileItemIcon(item.Extension);
                NewFileItems.Add(item);
            }
        }

        RestoreNewFileItemDefaultsCommand.NotifyCanExecuteChanged();
    }

    private void PersistNewFileItems()
    {
        var items = NewFileItems.Select(item => item.Setting).ToList();
        items.AddRange(_settings.NewFileItems.Where(
            setting => !string.IsNullOrEmpty(setting.Preset) && NewFileItemRules.FindPreset(setting.Preset) is null));
        _settings.NewFileItems = items;
        SaveSettings();
        RestoreNewFileItemDefaultsCommand.NotifyCanExecuteChanged();
    }

    private IImage? GetNewFileItemIcon(string extension)
    {
        var icon = NewFileCatalog.TryGetCachedIcon(extension);
        if (icon is null && NewFileCatalog.HasScanned)
        {
            NewFileCatalog.RequestIcon(extension);
        }

        return icon;
    }

    private void OnNewFileIconLoaded(string extension)
        => Dispatcher.UIThread.Post(() =>
        {
            var icon = NewFileCatalog.TryGetCachedIcon(extension);
            foreach (var item in NewFileItems.Where(
                         item => string.Equals(item.Extension, extension, StringComparison.OrdinalIgnoreCase)))
            {
                item.Icon = icon;
            }
        });
}
