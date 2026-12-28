using Kiriha.Services;
using Microsoft.Win32;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// エクスプローラー右クリックメニュー登録と既定フォルダーアプリ登録は
/// <c>Directory\shell\Kiriha</c> という同じ verb キーを共有する。
/// 以前は片方を OFF にするともう片方が必要とするキーまで消えて、
/// 「既定値は Kiriha を指しているのに command が無い＝どのアプリからもフォルダーが開けない」
/// 状態になった。全 4 組み合わせと往復で、共有キーが正しく生き残ることを固定する。
/// </summary>
[Collection(AppStorageCollection.Name)]
public sealed class ShellIntegrationTests
{
    private const string DirectoryClass = "Directory";
    private const string BackgroundClass = @"Directory\Background";
    private const string DriveClass = "Drive";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void 右クリックメニューと既定アプリの全組み合わせでレジストリが期待どおりになること(
        bool contextMenu, bool defaultApp)
    {
        using var scope = new AppStorageScope();

        Assert.True(WindowsIntegrationService.SetExplorerMenuEnabled(contextMenu));
        Assert.True(WindowsIntegrationService.SetDefaultFolderAppEnabled(defaultApp));

        Assert.Equal(contextMenu, WindowsIntegrationService.IsExplorerMenuEnabled());
        Assert.Equal(defaultApp, WindowsIntegrationService.IsDefaultFolderAppEnabled());

        // Directory\shell\Kiriha は共有。どちらかが ON の間は残る。
        Assert.Equal(contextMenu || defaultApp, VerbCommand(DirectoryClass) is not null);
        // 背景の右クリックは右クリックメニュー専用。
        Assert.Equal(contextMenu, VerbCommand(BackgroundClass) is not null);
        // ドライブは既定フォルダーアプリ専用。
        Assert.Equal(defaultApp, VerbCommand(DriveClass) is not null);
        Assert.Equal(defaultApp ? "Kiriha" : null, DefaultVerb(DirectoryClass));
        Assert.Equal(defaultApp ? "Kiriha" : null, DefaultVerb(DriveClass));
    }

    [Fact]
    public void 既定アプリを有効にしたまま右クリックメニューを切っても共有verbが残ること()
    {
        using var scope = new AppStorageScope();
        EnableBoth();

        Assert.True(WindowsIntegrationService.SetExplorerMenuEnabled(false));

        Assert.False(WindowsIntegrationService.IsExplorerMenuEnabled());
        Assert.True(WindowsIntegrationService.IsDefaultFolderAppEnabled());
        Assert.NotNull(VerbCommand(DirectoryClass));
        Assert.Null(VerbCommand(BackgroundClass));
        Assert.Equal("Kiriha", DefaultVerb(DirectoryClass));
    }

    [Fact]
    public void 右クリックメニューを有効にしたまま既定アプリを切ってもメニューが残ること()
    {
        using var scope = new AppStorageScope();
        EnableBoth();

        Assert.True(WindowsIntegrationService.SetDefaultFolderAppEnabled(false));

        Assert.True(WindowsIntegrationService.IsExplorerMenuEnabled());
        Assert.False(WindowsIntegrationService.IsDefaultFolderAppEnabled());
        Assert.NotNull(VerbCommand(DirectoryClass));
        Assert.NotNull(VerbCommand(BackgroundClass));
        Assert.Null(VerbCommand(DriveClass));
        Assert.Null(DefaultVerb(DirectoryClass));
    }

    [Fact]
    public void 設定を往復させてもレジストリが要求状態へ追従すること()
    {
        using var scope = new AppStorageScope();

        (bool ContextMenu, bool DefaultApp)[] sequence =
        [
            (true, true), (false, true), (false, false), (true, false),
            (true, true), (true, false), (false, true), (false, false),
        ];

        foreach (var (contextMenu, defaultApp) in sequence)
        {
            Assert.True(WindowsIntegrationService.SetExplorerMenuEnabled(contextMenu));
            Assert.True(WindowsIntegrationService.SetDefaultFolderAppEnabled(defaultApp));

            Assert.Equal(contextMenu, WindowsIntegrationService.IsExplorerMenuEnabled());
            Assert.Equal(defaultApp, WindowsIntegrationService.IsDefaultFolderAppEnabled());
            Assert.Equal(contextMenu || defaultApp, VerbCommand(DirectoryClass) is not null);
        }
    }

    /// <summary>
    /// 共有キーの command が「どちらの設定を後に切り替えたか」で変わらないこと。
    /// 以前は右クリック側が <c>%V</c>、既定アプリ側が <c>%1</c> を書いて上書きし合っていた。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 切り替え順に関わらず全ルートのcommandが同じ展開子を使うこと(bool menuLast)
    {
        using var scope = new AppStorageScope();

        if (menuLast)
        {
            WindowsIntegrationService.SetDefaultFolderAppEnabled(true);
            WindowsIntegrationService.SetExplorerMenuEnabled(true);
        }
        else
        {
            WindowsIntegrationService.SetExplorerMenuEnabled(true);
            WindowsIntegrationService.SetDefaultFolderAppEnabled(true);
        }

        foreach (var className in new[] { DirectoryClass, BackgroundClass, DriveClass })
        {
            Assert.EndsWith(" \"%V\"", VerbCommand(className));
        }
    }

    [Fact]
    public void 既定アプリを解除したら有効化前の既定verbへ戻すこと()
    {
        using var scope = new AppStorageScope();
        using (var shell = Registry.CurrentUser.CreateSubKey(ShellPath(DirectoryClass)))
        {
            shell!.SetValue(null, "OtherApp");
        }

        Assert.True(WindowsIntegrationService.SetDefaultFolderAppEnabled(true));
        Assert.Equal("Kiriha", DefaultVerb(DirectoryClass));

        Assert.True(WindowsIntegrationService.SetDefaultFolderAppEnabled(false));

        Assert.Equal("OtherApp", DefaultVerb(DirectoryClass));
    }

    [Fact]
    public void アンインストール時の一括解除で登録が残らないこと()
    {
        using var scope = new AppStorageScope();
        EnableBoth();

        Assert.True(WindowsIntegrationService.DisableShellIntegration());

        Assert.False(WindowsIntegrationService.IsExplorerMenuEnabled());
        Assert.False(WindowsIntegrationService.IsDefaultFolderAppEnabled());
        Assert.Null(VerbCommand(DirectoryClass));
        Assert.Null(VerbCommand(BackgroundClass));
        Assert.Null(VerbCommand(DriveClass));
    }

    /// <summary>
    /// v1.0.79 以前に壊れた環境（既定値は Kiriha のまま verb キーだけ消えている）を
    /// 起動時の点検が直すこと。直らないと、どのアプリからフォルダーを開いても無反応のままになる。
    /// </summary>
    [Fact]
    public void 共有verbが失われた環境を起動時の点検で直すこと()
    {
        using var scope = new AppStorageScope();
        EnableBoth();
        Registry.CurrentUser.DeleteSubKeyTree($@"{ShellPath(DirectoryClass)}\Kiriha", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree($@"{ShellPath(BackgroundClass)}\Kiriha", throwOnMissingSubKey: false);
        Assert.False(WindowsIntegrationService.IsDefaultFolderAppEnabled());

        WindowsIntegrationService.RepairShellRegistration();

        Assert.True(WindowsIntegrationService.IsDefaultFolderAppEnabled());
        Assert.NotNull(VerbCommand(DirectoryClass));
        // 背景 verb まで消えていた＝右クリックメニューは OFF だったので、勝手に復活させない。
        Assert.False(WindowsIntegrationService.IsExplorerMenuEnabled());
        Assert.Null(VerbCommand(BackgroundClass));
    }

    /// <summary>
    /// 右クリックメニュー ON のまま既定アプリを OFF にして共有キーだけ失われた状態も、
    /// 点検で戻ること（背景 verb が残っている＝メニューを使いたい意思がある）。
    /// </summary>
    [Fact]
    public void 右クリックメニューの共有verbだけ失われた環境を点検で直すこと()
    {
        using var scope = new AppStorageScope();
        Assert.True(WindowsIntegrationService.SetExplorerMenuEnabled(true));
        Registry.CurrentUser.DeleteSubKeyTree($@"{ShellPath(DirectoryClass)}\Kiriha", throwOnMissingSubKey: false);
        Assert.False(WindowsIntegrationService.IsExplorerMenuEnabled());

        WindowsIntegrationService.RepairShellRegistration();

        Assert.True(WindowsIntegrationService.IsExplorerMenuEnabled());
        Assert.EndsWith(" \"%V\"", VerbCommand(DirectoryClass));
    }

    /// <summary>
    /// 利用者が別のアプリを既定に選び直した後で、点検がそれを Kiriha へ奪い返さないこと。
    /// 点検で触ってよいのは「指されているのに中身が無い verb キー」だけ。
    /// </summary>
    [Fact]
    public void 点検は他アプリが既定になった選択を奪い返さないこと()
    {
        using var scope = new AppStorageScope();
        EnableBoth();
        Assert.True(WindowsIntegrationService.SetDefaultFolderAppEnabled(false));
        using (var shell = Registry.CurrentUser.CreateSubKey(ShellPath(DriveClass)))
        {
            shell!.SetValue(null, "OtherApp");
        }

        WindowsIntegrationService.RepairShellRegistration();

        Assert.Equal("OtherApp", DefaultVerb(DriveClass));
        Assert.Null(VerbCommand(DriveClass));
        Assert.False(WindowsIntegrationService.IsDefaultFolderAppEnabled());
    }

    [Fact]
    public void 登録が整っていれば点検はレジストリを書き換えないこと()
    {
        using var scope = new AppStorageScope();
        EnableBoth();
        using (var verb = Registry.CurrentUser.OpenSubKey($@"{ShellPath(DirectoryClass)}\Kiriha", writable: true))
        {
            verb!.SetValue(null, "手動で変えたラベル");
        }

        WindowsIntegrationService.RepairShellRegistration();

        using var after = Registry.CurrentUser.OpenSubKey($@"{ShellPath(DirectoryClass)}\Kiriha");
        Assert.Equal("手動で変えたラベル", after?.GetValue(null) as string);
    }

    [Theory]
    [InlineData("SecondApp")]
    [InlineData(null)]
    public void 有効化し直すと直前の既定へ戻すこと(string? replaced)
    {
        using var scope = new AppStorageScope();
        SetShellDefault(DriveClass, "FirstApp");
        Assert.True(WindowsIntegrationService.SetDefaultFolderAppEnabled(true));
        SetShellDefault(DriveClass, replaced);

        Assert.True(WindowsIntegrationService.SetDefaultFolderAppEnabled(true));
        Assert.True(WindowsIntegrationService.SetDefaultFolderAppEnabled(false));

        Assert.Equal(replaced, DefaultVerb(DriveClass));
    }

    [Fact]
    public async Task 表示名の更新は登録済みのverbだけを書き直し既定値に触れないこと()
    {
        using var scope = new AppStorageScope();
        Assert.True(WindowsIntegrationService.SetExplorerMenuEnabled(true));
        SetShellDefault(DirectoryClass, "OtherApp");
        using (var verb = Registry.CurrentUser.OpenSubKey($@"{ShellPath(DirectoryClass)}\Kiriha", writable: true))
        {
            verb!.SetValue(null, "旧言語の表示名");
        }

        await WindowsIntegrationService.RefreshMenuLabelAsync();

        using var after = Registry.CurrentUser.OpenSubKey($@"{ShellPath(DirectoryClass)}\Kiriha");
        Assert.Equal(LocalizationService.Text("Text.Integration.OpenWithKiriha"), after?.GetValue(null) as string);
        Assert.Equal("OtherApp", DefaultVerb(DirectoryClass));
        using var drive = Registry.CurrentUser.OpenSubKey($@"{ShellPath(DriveClass)}\Kiriha");
        Assert.Null(drive);
    }

    private static void SetShellDefault(string className, string? value)
    {
        using var shell = Registry.CurrentUser.CreateSubKey(ShellPath(className))!;
        if (value is null) shell.DeleteValue(string.Empty, throwOnMissingValue: false);
        else shell.SetValue(null, value);
    }

    private static void EnableBoth()
    {
        Assert.True(WindowsIntegrationService.SetExplorerMenuEnabled(true));
        Assert.True(WindowsIntegrationService.SetDefaultFolderAppEnabled(true));
    }

    private static string ShellPath(string className)
        => AppStoragePaths.RegistryPath($@"Software\Classes\{className}\shell");

    private static string? VerbCommand(string className)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{ShellPath(className)}\Kiriha\command");
        return key?.GetValue(null) as string;
    }

    private static string? DefaultVerb(string className)
    {
        using var key = Registry.CurrentUser.OpenSubKey(ShellPath(className));
        return key?.GetValue(null) as string;
    }
}
