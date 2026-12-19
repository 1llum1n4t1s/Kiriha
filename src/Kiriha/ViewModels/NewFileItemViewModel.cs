using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

/// <summary>
/// 設定画面の「新規ファイル作成」の項目一覧の 1 行。保存形式（<see cref="NewFileItemSetting"/>）を包み、
/// 組み込み項目は表示名を現在の言語で引き直す。
/// </summary>
public sealed partial class NewFileItemViewModel : ObservableObject
{
    private readonly NewFilePreset? _preset;

    /// <summary>settings.json へ保存する元の項目。</summary>
    internal NewFileItemSetting Setting { get; }

    /// <summary>この行のアイコン（Windows が拡張子に登録したもの）。まだ取れていなければ null。</summary>
    [ObservableProperty]
    private IImage? _icon;

    internal NewFileItemViewModel(NewFileItemSetting setting, NewFilePreset? preset, IImage? icon)
    {
        Setting = setting;
        _preset = preset;
        _icon = icon;
    }

    /// <summary>組み込み項目か（利用者の項目と同じく削除できるが、「初期の項目を戻す」で復元できる）。</summary>
    public bool IsPreset => _preset is not null;

    /// <summary>一覧とメニューに出す名前。組み込み項目は現在の言語の名前。</summary>
    public string DisplayName => _preset is { } preset
        ? preset.DisplayName
        : Setting.Name ?? string.Empty;

    /// <summary>先頭ドット付きの拡張子。</summary>
    public string Extension => _preset?.Extension ?? Setting.Extension ?? string.Empty;

    /// <summary>表示言語が変わったときに、組み込み項目の名前を引き直させる。</summary>
    internal void NotifyLocaleChanged() => OnPropertyChanged(nameof(DisplayName));

    /// <summary>設定の 1 項目から行を作る。未知の組み込み識別子と不正な項目は null（表示せず、保存だけ残す）。</summary>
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
