using Kiriha.Models;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>新規ファイルの項目の検証・正規化・既定値・作成名の組み立て（副作用なしの規則）。</summary>
public sealed class NewFileItemRulesTests
{
    /// <summary>組み込み項目の識別子（組み込み順）。実装の一覧に依らず、仕様として明示する。</summary>
    private static readonly string[] AllPresetIds = ["Text", "Markdown", "Csv", "Sql", "Json", "Yaml", "Toml"];

    // ---- 拡張子 ----

    [Theory]
    [InlineData("md", ".md")]
    [InlineData(".md", ".md")]
    [InlineData("*.md", ".md")]
    [InlineData("  md  ", ".md")]
    [InlineData(" *.md ", ".md")]
    [InlineData("MdX", ".MdX")]
    [InlineData("1234567890123456", ".1234567890123456")]
    public void 拡張子は先頭ドット付きへ正規化し大小文字は入力のまま残す(string input, string expected)
    {
        Assert.True(NewFileItemRules.TryNormalizeExtension(input, out var extension));
        Assert.Equal(expected, extension);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("*.")]
    [InlineData("a.b")]
    [InlineData("..md")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("a\tb")]
    [InlineData("12345678901234567")]
    public void 不正な拡張子は受け付けない(string? input)
    {
        Assert.False(NewFileItemRules.TryNormalizeExtension(input, out var extension));
        Assert.Equal(string.Empty, extension);
    }

    // ---- 表示名 ----

    [Theory]
    [InlineData("Markdown", "Markdown")]
    [InlineData("  設定ファイル  ", "設定ファイル")]
    public void 表示名は前後の空白を除いて受け付ける(string input, string expected)
    {
        Assert.True(NewFileItemRules.TryNormalizeDisplayName(input, out var name));
        Assert.Equal(expected, name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b")]
    [InlineData("a:b")]
    [InlineData("a?b")]
    [InlineData("a\nb")]
    public void 不正な表示名は受け付けない(string? input)
    {
        Assert.False(NewFileItemRules.TryNormalizeDisplayName(input, out _));
    }

    [Fact]
    public void 表示名は64文字まで受け付け65文字は受け付けない()
    {
        Assert.True(NewFileItemRules.TryNormalizeDisplayName(new string('あ', 64), out _));
        Assert.False(NewFileItemRules.TryNormalizeDisplayName(new string('あ', 65), out _));
    }

    // ---- 既定値と正規化 ----

    [Fact]
    public void 既定の一覧は組み込みの7件()
    {
        Assert.Equal(AllPresetIds, NewFileItemRules.CreateDefaults().Select(item => item.Preset));
    }

    [Fact]
    public void Normalizeはnullの一覧を既定の7件にし空の一覧は空のまま残す()
    {
        Assert.Equal(AllPresetIds, NewFileItemRules.Normalize(null).Select(item => item.Preset));
        Assert.Empty(NewFileItemRules.Normalize([]));
    }

    [Fact]
    public void Normalizeはnull要素と不正な利用者項目を除く()
    {
        var items = NewFileItemRules.Normalize(
        [
            null,
            new NewFileItemSetting { Name = "ok", Extension = "ok" },
            new NewFileItemSetting { Name = "", Extension = ".a" },
            new NewFileItemSetting { Name = "bad", Extension = "a.b" },
            new NewFileItemSetting { Name = "no ext" },
            new NewFileItemSetting(),
        ]);

        var item = Assert.Single(items);
        Assert.Equal(("ok", ".ok"), (item.Name, item.Extension));
    }

    [Fact]
    public void Normalizeは組み込み項目と同じ拡張子の利用者項目を先勝ちで除く()
    {
        var items = NewFileItemRules.Normalize(
        [
            new NewFileItemSetting { Preset = "Text" },
            new NewFileItemSetting { Name = "テキスト", Extension = ".TXT" },
            new NewFileItemSetting { Name = "メモ", Extension = "memo" },
        ]);

        Assert.Equal(["Text", null], items.Select(item => item.Preset));
        Assert.Equal(".memo", items[1].Extension);
    }

    [Fact]
    public void Normalizeは利用者項目が先なら後の組み込み項目を除く()
    {
        var items = NewFileItemRules.Normalize(
        [
            new NewFileItemSetting { Name = "Markdown 拡張", Extension = ".MD" },
            new NewFileItemSetting { Preset = "Markdown" },
        ]);

        var item = Assert.Single(items);
        Assert.Equal(".MD", item.Extension);
    }

    [Fact]
    public void Normalizeは大小文字違いの重複を先勝ちで除く()
    {
        var items = NewFileItemRules.Normalize(
        [
            new NewFileItemSetting { Name = "A", Extension = ".Log" },
            new NewFileItemSetting { Name = "B", Extension = ".LOG" },
            new NewFileItemSetting { Name = "C", Extension = ".log" },
        ]);

        var item = Assert.Single(items);
        Assert.Equal(("A", ".Log"), (item.Name, item.Extension));
    }

    [Fact]
    public void Normalizeは未知の組み込み識別子を保存上は残す()
    {
        var items = NewFileItemRules.Normalize(
        [
            new NewFileItemSetting { Preset = "Future" },
            new NewFileItemSetting { Preset = "Markdown" },
        ]);

        Assert.Equal(["Future", "Markdown"], items.Select(item => item.Preset));
    }

    [Fact]
    public void Normalizeは組み込み項目の余計な名前や拡張子を保存しない()
    {
        var item = Assert.Single(NewFileItemRules.Normalize(
            [new NewFileItemSetting { Preset = "Text", Name = "x", Extension = ".x" }]));

        Assert.Equal(("Text", null, null), (item.Preset, item.Name, item.Extension));
    }

    // ---- 初期の項目を戻す ----

    [Fact]
    public void 欠けている組み込み項目を組み込み順で先頭へ戻す()
    {
        var restored = NewFileItemRules.RestoreDefaults(
            [new NewFileItemSetting { Name = "メモ", Extension = ".memo" }]);

        Assert.Equal([.. AllPresetIds, null], restored.Select(item => item.Preset));
    }

    [Fact]
    public void 同じ拡張子の利用者項目がある組み込み項目は戻さない()
    {
        var current = new List<NewFileItemSetting> { new() { Name = "マークダウン", Extension = ".MD" } };

        var restored = NewFileItemRules.RestoreDefaults(current);

        Assert.Equal(["Text", "Csv", "Sql", "Json", "Yaml", "Toml", null], restored.Select(item => item.Preset));
        Assert.True(NewFileItemRules.HasRestorableDefaults(current));
    }

    [Fact]
    public void 組み込み項目が全部ある一覧は戻すものが無い()
    {
        var current = NewFileItemRules.CreateDefaults();

        Assert.False(NewFileItemRules.HasRestorableDefaults(current));
        Assert.Equal(AllPresetIds, NewFileItemRules.RestoreDefaults(current).Select(item => item.Preset));
    }

    // ---- 作成名（stem） ----

    [Fact]
    public void 組み込み項目の作成名は言語ごとの完全名を使う()
    {
        var text = new NewFileChoice("テキスト ドキュメント", ".txt", "Text.New.TextDocumentName", NewFileContent.Empty, false, null);
        var markdown = new NewFileChoice("Markdown ドキュメント", ".md", "Text.New.MarkdownDocumentName", NewFileContent.Empty, false, null);

        Assert.Equal(
            ("新しいテキスト ドキュメント", "新しい Markdown ドキュメント"),
            (NewFileItemRules.BuildStem(text), NewFileItemRules.BuildStem(markdown)));
    }

    [Fact]
    public void 追加の組み込み項目は形式名から表示名と作成名を組む()
    {
        var json = Assert.IsType<NewFilePreset>(NewFileItemRules.FindPreset("Json"));
        var choice = new NewFileChoice(json.DisplayName, json.Extension, json.StemKey, NewFileContent.Empty, false, null);

        Assert.Equal(
            ("JSON ファイル", ".json", "新規 JSON ファイル"),
            (json.DisplayName, json.Extension, NewFileItemRules.BuildStem(choice)));
    }

    [Fact]
    public void 利用者項目とWindowsの項目の作成名は新規表示名の書式で組む()
    {
        var user = new NewFileChoice("設定ファイル", ".cfg", null, NewFileContent.Empty, false, null);
        var windows = new NewFileChoice("Rich Text Document", ".rtf", null, NewFileContent.Empty, true, null);

        Assert.Equal(
            ("新規 設定ファイル", "新規 Rich Text Document"),
            (NewFileItemRules.BuildStem(user), NewFileItemRules.BuildStem(windows)));
    }

    [Fact]
    public void 作成名の使えない文字はアンダースコアにし末尾のドットと空白を落とす()
    {
        Assert.Equal("a_b_c", NewFileItemRules.SanitizeStem("a/b:c", ".x"));
        Assert.Equal("name", NewFileItemRules.SanitizeStem("name. . ", ".x"));
        Assert.Equal("a_b", NewFileItemRules.SanitizeStem("a\tb", ".x"));
    }

    [Fact]
    public void 作成名は120文字で切り切った末尾のドットと空白も落とす()
    {
        var raw = new string('a', 119) + " " + new string('b', 10);

        var stem = NewFileItemRules.SanitizeStem(raw, ".x");

        Assert.Equal(new string('a', 119), stem);
    }

    [Fact]
    public void 作成名が空になれば拡張子の大文字にする()
    {
        Assert.Equal("MD", NewFileItemRules.SanitizeStem("", ".md"));
        Assert.Equal("MD", NewFileItemRules.SanitizeStem(" ... ", ".md"));
    }
}
