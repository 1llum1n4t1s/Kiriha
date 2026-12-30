using Kiriha.Models;
using Kiriha.Services;
using Kiriha.ViewModels;
using Xunit;

namespace Kiriha.Tests;

/// <summary>設定画面の「新規ファイルの項目」の追加・削除・初期化と保存。保存先は <see cref="AppStorageScope"/> で隔離する。</summary>
[Collection(AppStorageCollection.Name)]
public sealed class MainWindowViewModelNewFileTests
{
    private static IEnumerable<(string? Preset, string? Name, string? Extension)> Saved(MainWindowViewModelHost host)
        => host.LoadSaved().NewFileItems.Select(item => (item.Preset, item.Name, item.Extension));

    /// <summary>組み込み項目の識別子（組み込み順）。実装の一覧に依らず、仕様として明示する。</summary>
    private static readonly string[] AllPresetIds = ["Text", "Markdown", "Csv", "Sql", "Json", "Yaml", "Toml"];

    [Fact]
    public void 初期状態は組み込みの7件を表示名つきで並べる()
    {
        using var host = new MainWindowViewModelHost();

        Assert.Equal(
            [
                ("テキスト ドキュメント", ".txt", true),
                ("Markdown ドキュメント", ".md", true),
                ("CSV ファイル", ".csv", true),
                ("SQL ファイル", ".sql", true),
                ("JSON ファイル", ".json", true),
                ("YAML ファイル", ".yaml", true),
                ("TOML ファイル", ".toml", true),
            ],
            host.ViewModel.NewFileItems.Select(item => (item.DisplayName, item.Extension, item.Setting.Preset is not null)));
    }

    [Fact]
    public void 追加すると一覧に加わり保存され入力が空になる()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.NewFileNameInput = "  設定ファイル ";
        vm.NewFileExtensionInput = "*.CFG";

        vm.AddNewFileItemCommand.Execute(null);

        Assert.Equal(
            [.. AllPresetIds.Select(id => ((string?)id, (string?)null, (string?)null)), (null, "設定ファイル", ".CFG")],
            Saved(host));
        Assert.Equal(("", "", ""), (vm.NewFileNameInput, vm.NewFileExtensionInput, vm.NewFileItemError));
        Assert.Equal("設定ファイル", vm.NewFileItems[^1].DisplayName);
    }

    [Theory]
    [InlineData("", "cfg", "Text.Settings.NewFile.NameInvalid")]
    [InlineData("設定", "a.b", "Text.Settings.NewFile.ExtensionInvalid")]
    public void 不正な入力はエラーを出して保存しない(string name, string extension, string errorKey)
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.NewFileNameInput = name;
        vm.NewFileExtensionInput = extension;

        vm.AddNewFileItemCommand.Execute(null);

        Assert.Equal(
            (LocalizationService.Text(errorKey), AllPresetIds.Length, name, extension),
            (vm.NewFileItemError, vm.NewFileItems.Count, vm.NewFileNameInput, vm.NewFileExtensionInput));
        Assert.Equal(AllPresetIds, Saved(host).Select(item => item.Preset));
    }

    [Fact]
    public void 組み込み項目と同じ拡張子はエラーにして保存しない()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.NewFileNameInput = "別名";
        vm.NewFileExtensionInput = ".MD";

        vm.AddNewFileItemCommand.Execute(null);

        Assert.Equal(
            (LocalizationService.Text("Text.Settings.NewFile.Duplicate", ".MD"), AllPresetIds.Length),
            (vm.NewFileItemError, vm.NewFileItems.Count));
    }

    [Fact]
    public void 入力を直すとエラーが消える()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;
        vm.NewFileNameInput = "";
        vm.NewFileExtensionInput = "cfg";
        vm.AddNewFileItemCommand.Execute(null);

        vm.NewFileNameInput = "設定";

        Assert.Equal("", vm.NewFileItemError);
    }

    [Fact]
    public void 削除すると一覧から消えて保存される()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;

        vm.RemoveNewFileItemCommand.Execute(vm.NewFileItems[0]);

        Assert.Equal(AllPresetIds[1..], Saved(host).Select(item => item.Preset));
        Assert.Equal(
            ["Markdown ドキュメント", "CSV ファイル", "SQL ファイル", "JSON ファイル", "YAML ファイル", "TOML ファイル"],
            vm.NewFileItems.Select(item => item.DisplayName));
    }

    [Fact]
    public void 全部削除すると空のまま保存され次回も空で読まれる()
    {
        using var host = new MainWindowViewModelHost();
        var vm = host.ViewModel;

        for (var i = 0; i < AllPresetIds.Length; i++)
        {
            vm.RemoveNewFileItemCommand.Execute(vm.NewFileItems[0]);
        }

        Assert.Empty(host.LoadSaved().NewFileItems);
        Assert.Empty(vm.NewFileItems);
    }

    [Fact]
    public void 初期の項目を戻すと欠けた組み込み項目が先頭へ戻り利用者項目は残る()
    {
        using var host = new MainWindowViewModelHost((settings, _) =>
            settings.NewFileItems =
            [
                new NewFileItemSetting { Name = "ログ", Extension = ".log" },
                new NewFileItemSetting { Name = "マークダウン", Extension = ".MD" },
            ]);
        var vm = host.ViewModel;

        Assert.True(vm.RestoreNewFileItemDefaultsCommand.CanExecute(null));
        vm.RestoreNewFileItemDefaultsCommand.Execute(null);

        Assert.Equal(
            [
                .. AllPresetIds.Where(id => id != "Markdown").Select(id => ((string?)id, (string?)null, (string?)null)),
                (null, "ログ", ".log"),
                (null, "マークダウン", ".MD"),
            ],
            Saved(host));
        Assert.False(vm.RestoreNewFileItemDefaultsCommand.CanExecute(null));
    }

    [Fact]
    public void 設定を既定値に戻すと新規ファイルの項目も既定の7件になる()
    {
        using var host = new MainWindowViewModelHost((settings, _) =>
            settings.NewFileItems = [new NewFileItemSetting { Name = "ログ", Extension = ".log" }]);
        var vm = host.ViewModel;

        vm.ResetSettingsCommand.Execute(null);

        Assert.Equal(
            AllPresetIds,
            vm.NewFileItems.Select(item => item.Setting.Preset));
        Assert.Equal(AllPresetIds, Saved(host).Select(item => item.Preset));
    }
}
