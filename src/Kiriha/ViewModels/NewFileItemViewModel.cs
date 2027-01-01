using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

public sealed partial class NewFileItemViewModel : ObservableObject
{
    private readonly NewFilePreset? _preset;

    internal NewFileItemSetting Setting { get; }

    [ObservableProperty]
    private IImage? _icon;

    internal NewFileItemViewModel(NewFileItemSetting setting, NewFilePreset? preset, IImage? icon)
    {
        Setting = setting;
        _preset = preset;
        _icon = icon;
    }

    public string DisplayName => _preset is { } preset
        ? preset.DisplayName
        : Setting.Name ?? string.Empty;

    public string Extension => _preset?.Extension ?? Setting.Extension ?? string.Empty;

    internal void NotifyLocaleChanged() => OnPropertyChanged(nameof(DisplayName));

    internal static NewFileItemViewModel? TryCreate(NewFileItemSetting setting, IImage? icon)
    {
        if (!string.IsNullOrEmpty(setting.Preset))
        {
            return NewFileItemRules.FindPreset(setting.Preset) is { } preset
                ? new NewFileItemViewModel(setting, preset, icon)
                : null;
        }

        return setting.Name is { Length: > 0 } && setting.Extension is { Length: > 0 }
            ? new NewFileItemViewModel(setting, null, icon)
            : null;
    }
}
