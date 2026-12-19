using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kiriha.Models;
using Kiriha.Services;

namespace Kiriha.ViewModels;

/// <summary>
/// 「新規ファイル作成」の項目（設定画面の一覧と、コマンドバー・右クリックの一覧の元）。
/// 利用者の項目は設定へ保存し、この PC の ShellNew 登録は <see cref="NewFileCatalog"/> が背景で走査する。
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>新規ファイル作成の一覧の元。走査は <see cref="NewFileCatalog.StartRefresh"/> を呼んだときだけ始まる
    /// （起動時は App が呼ぶ。ViewModel の生成では始めない）。</summary>
    internal NewFileCatalog NewFileCatalog { get; private set; } = null!;

    /// <summary>設定画面に並べる、利用者が管理する項目（組み込み項目を含む。保存順）。</summary>
    public ObservableCollection<NewFileItemViewModel> NewFileItems { get; } = new();

    /// <summary>追加する項目の表示名の入力。</summary>
    [ObservableProperty]
    private string _newFileNameInput = "";

    /// <summary>追加する項目の拡張子の入力。</summary>
    [ObservableProperty]
    private string _newFileExtensionInput = "";

    /// <summary>追加できなかった理由。空なら表示しない。</summary>
    [ObservableProperty]
    private string _newFileItemError = "";

    partial void OnNewFileNameInputChanged(string value) => NewFileItemError = "";

    partial void OnNewFileExtensionInputChanged(string value) => NewFileItemError = "";

    /// <summary>コンストラクターから呼ぶ。保存済みの項目を並べ、カタログを用意する（走査はまだ始めない）。</summary>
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

    /// <summary>終了時にカタログを止める。</summary>
    private void ShutdownNewFileItems()
    {
        NewFileCatalog.IconLoaded -= OnNewFileIconLoaded;
        NewFileCatalog.Dispose();
    }

    /// <summary>表示言語が変わったとき、組み込み項目の名前を引き直させる。</summary>
    private void RefreshNewFileItemsLocale()
    {
        foreach (var item in NewFileItems)
        {
            item.NotifyLocaleChanged();
        }
    }

    /// <summary>設定画面の「追加」。入力を検証して利用者の項目を末尾へ足し、保存する。</summary>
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

    /// <summary>設定画面の削除ボタン。組み込み項目も消せる（「初期の項目を戻す」で復元できる）。</summary>
    [RelayCommand]
    private void RemoveNewFileItem(NewFileItemViewModel? item)
    {
        if (item is null || !NewFileItems.Remove(item))
        {
            return;
        }

        PersistNewFileItems();
    }

    /// <summary>欠けている組み込み項目を先頭へ戻す。戻せる項目が無いときは押せない。</summary>
    [RelayCommand(CanExecute = nameof(CanRestoreNewFileItemDefaults))]
    private void RestoreNewFileItemDefaults()
    {
        ReplaceNewFileItems(NewFileItemRules.RestoreDefaults(NewFileItems.Select(item => item.Setting)));
        NewFileItemError = "";
        PersistNewFileItems();
    }

    private bool CanRestoreNewFileItemDefaults()
        => NewFileItemRules.HasRestorableDefaults(NewFileItems.Select(item => item.Setting));

    /// <summary>「設定を既定値に戻す」から呼ぶ。一覧を初期項目（<see cref="NewFileItemRules.CreateDefaults"/>）へ戻す（保存は呼び出し側がまとめて行う）。</summary>
    private void ResetNewFileItems()
    {
        _settings.NewFileItems = NewFileItemRules.CreateDefaults();
        ReplaceNewFileItems(_settings.NewFileItems);
        NewFileNameInput = "";
        NewFileExtensionInput = "";
        NewFileItemError = "";
    }

    /// <summary>画面の一覧を、設定の項目で作り直す。未知の組み込み識別子は表示しない。</summary>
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

    /// <summary>
    /// 画面の一覧から保存する項目を作り直し、設定へ書く。新しい版が保存した未知の組み込み識別子は、
    /// 画面には出さないだけで保存には残す（古い版へ戻して再び開いても失わない）。
    /// </summary>
    private void PersistNewFileItems()
    {
        var items = NewFileItems.Select(item => item.Setting).ToList();
        items.AddRange(_settings.NewFileItems.Where(
            setting => !string.IsNullOrEmpty(setting.Preset) && NewFileItemRules.FindPreset(setting.Preset) is null));
        _settings.NewFileItems = items;
        SettingsService.Save(_settings);
        RestoreNewFileItemDefaultsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>取得済みの拡張子アイコン。まだなら null（走査が済んでいれば背景で取得を始め、取れたら <see cref="OnNewFileIconLoaded"/> で反映する）。</summary>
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
