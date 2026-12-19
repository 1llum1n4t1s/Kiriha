using System.Text;
using Kiriha.Models;
using Kiriha.Services;
using Microsoft.Win32;
using Xunit;

namespace Kiriha.Tests;

/// <summary>
/// ShellNew 登録の読み取り。実際の HKCR は読まず、HKCU 配下に作った偽の Classes（<see cref="TempRegistryRoot"/>）を渡す。
/// </summary>
public sealed class ShellNewScannerTests
{
    private static ShellNewEnvironment Env(
        IReadOnlyList<string>? templateDirectories = null,
        Func<string, string?>? loadIndirectString = null,
        Func<string, string?>? getTypeName = null,
        Func<string, bool>? fileExists = null,
        Func<string, string>? expand = null)
        => new(
            loadIndirectString ?? (_ => null),
            getTypeName ?? (_ => null),
            templateDirectories ?? [],
            fileExists ?? File.Exists,
            expand ?? (text => text));

    private static IReadOnlyList<ShellNewEntry> Scan(TempRegistryRoot root, ShellNewEnvironment? env = null)
        => ShellNewScanner.Scan(root.Classes, env ?? Env(), CancellationToken.None);

    // ---- 作れる型 ----

    [Fact]
    public void NullFileは空のファイルとして拾う()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".abc\ShellNew", "NullFile", "");

        var entry = Assert.Single(Scan(root, Env(getTypeName: ext => ext == ".abc" ? "ABC ファイル" : null)));

        Assert.Equal((".abc", "ABC ファイル", NewFileContentKind.Empty), (entry.Extension, entry.DisplayName, entry.Content.Kind));
    }

    [Fact]
    public void DataのREG_BINARYはそのままのバイト列になり0バイトなら空になる()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".bin\ShellNew", "Data", new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
        root.Set(@".zero\ShellNew", "Data", Array.Empty<byte>(), RegistryValueKind.Binary);

        var entries = Scan(root).ToDictionary(e => e.Extension, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(
            (NewFileContentKind.Bytes, "010203", NewFileContentKind.Empty),
            (entries[".bin"].Content.Kind, Convert.ToHexString(entries[".bin"].Content.Data!), entries[".zero"].Content.Kind));
    }

    [Fact]
    public void DataのASCII文字列は終端NULなしのバイト列になり非ASCIIは除外する()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".asc\ShellNew", "Data", "{\\rtf1}", RegistryValueKind.String);
        root.Set(@".uni\ShellNew", "Data", "あいう", RegistryValueKind.String);

        var entry = Assert.Single(Scan(root));

        Assert.Equal(
            (".asc", Convert.ToHexString(Encoding.ASCII.GetBytes("{\\rtf1}"))),
            (entry.Extension, Convert.ToHexString(entry.Content.Data!)));
    }

    [Fact]
    public void DataのDWORDや1MiBを超えるものは除外する()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".num\ShellNew", "Data", 5, RegistryValueKind.DWord);
        root.Set(@".big\ShellNew", "Data", new byte[1024 * 1024 + 1], RegistryValueKind.Binary);

        Assert.Empty(Scan(root));
    }

    // ---- FileName ----

    [Fact]
    public void FileNameの実在する絶対パスはテンプレートとして拾い存在しないものは除外する()
    {
        using var temp = new TempDirectory("shellnew-abs");
        var template = temp.CreateFile("sample.abc", 3);
        using var root = new TempRegistryRoot();
        root.Set(@".abc\ShellNew", "FileName", template);
        root.Set(@".gone\ShellNew", "FileName", temp.Combine("missing.gone"));

        var entry = Assert.Single(Scan(root));

        Assert.Equal((".abc", NewFileContentKind.Template, template), (entry.Extension, entry.Content.Kind, entry.Content.TemplatePath));
    }

    [Fact]
    public void FileNameが名前だけならTemplatesの優先順に探す()
    {
        using var user = new TempDirectory("shellnew-user");
        using var common = new TempDirectory("shellnew-common");
        user.CreateFile("both.abc", 1);
        common.CreateFile("both.abc", 2);
        common.CreateFile("only-common.abc", 2);
        using var root = new TempRegistryRoot();
        root.Set(@".both\ShellNew", "FileName", "both.abc");
        root.Set(@".only\ShellNew", "FileName", "only-common.abc");
        root.Set(@".none\ShellNew", "FileName", "nothing.abc");

        var entries = Scan(root, Env([user.Root, common.Root])).ToDictionary(e => e.Extension, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(
            (2, user.Combine("both.abc"), common.Combine("only-common.abc")),
            (entries.Count, entries[".both"].Content.TemplatePath, entries[".only"].Content.TemplatePath));
    }

    [Theory]
    [InlineData(@"..\x.abc")]
    [InlineData(@"C:\Windows\..\x.abc")]
    [InlineData(@"\\server\share\x.abc")]
    [InlineData(@"\\?\C:\x.abc")]
    [InlineData(@"\\.\C:\x.abc")]
    [InlineData(@"\x.abc")]
    [InlineData(@"C:x.abc")]
    [InlineData(@"sub\x.abc")]
    public void FileNameの危険な指定や曖昧な指定は実在しても除外する(string fileName)
    {
        using var root = new TempRegistryRoot();
        root.Set(@".abc\ShellNew", "FileName", fileName);

        // どこへ解決しても「実在する」環境でも、指定の形そのもので除外されること。
        Assert.Empty(Scan(root, Env(["C:\\templates"], fileExists: _ => true)));
    }

    [Fact]
    public void FileNameのEXPAND_SZは環境変数を展開して探す()
    {
        using var temp = new TempDirectory("shellnew-expand");
        var template = temp.CreateFile("sample.abc", 1);
        using var root = new TempRegistryRoot();
        root.Set(@".abc\ShellNew", "FileName", "%KIRIHA_TEST_TEMPLATES%\\sample.abc", RegistryValueKind.ExpandString);

        var entry = Assert.Single(Scan(root, Env(expand: text => text.Replace("%KIRIHA_TEST_TEMPLATES%", temp.Root))));

        Assert.Equal(template, entry.Content.TemplatePath);
    }

    // ---- 除外と優先順位 ----

    [Fact]
    public void HandlerやCommandやConfigのIsFolderは除外する()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".han\ShellNew", "NullFile", "");
        root.Set(@".han\ShellNew", "Handler", "{00000000-0000-0000-0000-000000000000}");
        root.Set(@".cmd\ShellNew", "NullFile", "");
        root.Set(@".cmd\ShellNew", "Command", "notepad.exe");
        root.Set(@".fld\ShellNew", "NullFile", "");
        root.Set(@".fld\ShellNew\Config", "IsFolder", "");
        root.Set(@".noext\ShellNew", "NullFile", "");
        root.Set(@".noext\ShellNew\Config", "NoExtension", "");

        Assert.Empty(Scan(root));
    }

    [Fact]
    public void 小文字のcommandも認識して除外する()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".cmd\ShellNew", "NullFile", "");
        root.Set(@".cmd\ShellNew", "command", "notepad.exe");

        Assert.Empty(Scan(root));
    }

    [Fact]
    public void FileNameとCommandが両方あればFileNameで作る()
    {
        using var temp = new TempDirectory("shellnew-both");
        var template = temp.CreateFile("sample.abc", 1);
        using var root = new TempRegistryRoot();
        root.Set(@".abc\ShellNew", "Command", "notepad.exe");
        root.Set(@".abc\ShellNew", "FileName", template);

        var entry = Assert.Single(Scan(root));

        Assert.Equal(template, entry.Content.TemplatePath);
    }

    [Fact]
    public void FileNameが解決できなければ他の値へ落とさず除外する()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".abc\ShellNew", "FileName", "missing.abc");
        root.Set(@".abc\ShellNew", "NullFile", "");

        Assert.Empty(Scan(root));
    }

    [Fact]
    public void ShellNewの無い拡張子や不正な拡張子名は対象にしない()
    {
        using var root = new TempRegistryRoot();
        root.Create(".plain");
        root.Set("NotExtension\\ShellNew", "NullFile", "");
        root.Set(@".a.b\ShellNew", "NullFile", "");
        root.Set(@".ok\ShellNew", "Other", "x");

        Assert.Empty(Scan(root));
    }

    // ---- 探す場所 ----

    [Fact]
    public void 既定値のProgIDの下のShellNewを拡張子直下より優先する()
    {
        using var root = new TempRegistryRoot();
        root.Set(".abc", null, "Abc.File");
        root.Set(@".abc\Abc.File\ShellNew", "Data", new byte[] { 9 }, RegistryValueKind.Binary);
        root.Set(@".abc\ShellNew", "NullFile", "");

        var entry = Assert.Single(Scan(root));

        Assert.Equal(new byte[] { 9 }, entry.Content.Data);
    }

    [Fact]
    public void 拡張子直下のShellNewをその他のサブキーより優先する()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".abc\ShellNew", "NullFile", "");
        root.Set(@".abc\Abc.File\ShellNew", "Data", new byte[] { 9 }, RegistryValueKind.Binary);

        var entry = Assert.Single(Scan(root));

        Assert.Equal(NewFileContentKind.Empty, entry.Content.Kind);
    }

    [Fact]
    public void 最初に見つかったShellNewが除外対象なら次の候補へは進まない()
    {
        using var root = new TempRegistryRoot();
        root.Set(".abc", null, "Abc.File");
        root.Set(@".abc\Abc.File\ShellNew", "NullFile", "");
        root.Set(@".abc\Abc.File\ShellNew", "Handler", "{00000000-0000-0000-0000-000000000000}");
        root.Set(@".abc\ShellNew", "NullFile", "");

        Assert.Empty(Scan(root));
    }

    [Fact]
    public void 既定値が実在しないProgIDでも他のサブキーのShellNewを名前順で見つける()
    {
        using var root = new TempRegistryRoot();
        root.Set(".docx", null, "Missing.Document");
        root.Set(@".docx\Word.Document.12\ShellNew", "NullFile", "");
        root.Set(@".docx\Word.Document.12", "FriendlyTypeName", "@word,-1");
        root.Set(@".docx\Another.Document\ShellNew", "Data", new byte[] { 1 }, RegistryValueKind.Binary);
        root.Set(@".docx\OpenWithProgids\ShellNew", "NullFile", "");

        var entry = Assert.Single(Scan(root, Env(loadIndirectString: _ => "Word 文書")));

        // 名前順で先の Another.Document が選ばれる（OpenWithProgids は ProgID ではないので飛ばす）。
        Assert.Equal((NewFileContentKind.Bytes, "DOCX"), (entry.Content.Kind, entry.DisplayName));
    }

    // ---- 表示名 ----

    [Fact]
    public void 表示名はMenuTextのアクセスキーを外して使う()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".abc\ShellNew", "NullFile", "");
        root.Set(@".abc\ShellNew", "MenuText", "新しい ABC(&A)");

        var entry = Assert.Single(Scan(root, Env(getTypeName: _ => "種類名")));

        Assert.Equal("新しい ABC", entry.DisplayName);
    }

    [Fact]
    public void MenuTextが間接文字列なら解決して使い解決できなければ次の候補へ進む()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".ok\ShellNew", "NullFile", "");
        root.Set(@".ok\ShellNew", "MenuText", "@shell32.dll,-100");
        root.Set(@".ng\ShellNew", "NullFile", "");
        root.Set(@".ng\ShellNew", "MenuText", "@shell32.dll,-999");

        var entries = Scan(root, Env(
                loadIndirectString: source => source.EndsWith("-100", StringComparison.Ordinal) ? "解決した名前" : null,
                getTypeName: ext => $"{ext} の種類名"))
            .ToDictionary(e => e.Extension, e => e.DisplayName, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(("解決した名前", ".ng の種類名"), (entries[".ok"], entries[".ng"]));
    }

    [Fact]
    public void MenuTextが無ければProgIDのFriendlyTypeNameそれも無ければ既定値を使う()
    {
        using var root = new TempRegistryRoot();
        root.Set(".fri", null, "Fri.File");
        root.Set(@".fri\Fri.File\ShellNew", "NullFile", "");
        root.Set("Fri.File", "FriendlyTypeName", "@fri.dll,-1");
        root.Set("Fri.File", null, "既定値の名前");
        root.Set(".def", null, "Def.File");
        root.Set(@".def\Def.File\ShellNew", "NullFile", "");
        root.Set("Def.File", null, "ProgID の既定値");

        var entries = Scan(root, Env(
                loadIndirectString: source => source == "@fri.dll,-1" ? "FriendlyTypeName の名前" : null,
                getTypeName: _ => "種類名"))
            .ToDictionary(e => e.Extension, e => e.DisplayName, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(("FriendlyTypeName の名前", "ProgID の既定値"), (entries[".fri"], entries[".def"]));
    }

    [Fact]
    public void 拡張子直下のShellNewや名前が取れないときはWindowsの種類名それも無ければ拡張子の大文字になる()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".typ\ShellNew", "NullFile", "");
        root.Set(@".upp\ShellNew", "NullFile", "");

        var entries = Scan(root, Env(getTypeName: ext => ext == ".typ" ? "種類名" : null))
            .ToDictionary(e => e.Extension, e => e.DisplayName, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(("種類名", "UPP"), (entries[".typ"], entries[".upp"]));
    }

    [Fact]
    public void 走査はキャンセルできる()
    {
        using var root = new TempRegistryRoot();
        root.Set(@".abc\ShellNew", "NullFile", "");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => ShellNewScanner.Scan(root.Classes, Env(), cancellation.Token));
    }
}
