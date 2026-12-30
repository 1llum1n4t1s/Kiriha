using Kiriha.Models;
using Kiriha.Services;
using Xunit;

namespace Kiriha.Tests;

/// <summary>新規ファイルの項目の検証・正規化・既定値・作成名の組み立て（副作用なしの規則）。</summary>
public sealed class NewFileItemRulesTests
{
    [Theory]
    [InlineData("md", ".md")]
    [InlineData("*.md", ".md")]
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
    [InlineData("*.")]
    [InlineData("a.b")]
    [InlineData("..md")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData("12345678901234567")]
    public void 不正な拡張子は受け付けない(string? input)
    {
        Assert.False(NewFileItemRules.TryNormalizeExtension(input, out var extension));
        Assert.Equal(string.Empty, extension);
    }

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
    [InlineData("   ")]
    [InlineData("a/b")]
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


    [Fact]
    public void 作成名の使えない文字はアンダースコアにし末尾のドットと空白を落とす()
    {
        Assert.Equal("a_b_c", NewFileItemRules.SanitizeStem("a/b:c", ".x"));
        Assert.Equal("name", NewFileItemRules.SanitizeStem("name. . ", ".x"));
        Assert.Equal("a_b", NewFileItemRules.SanitizeStem("a\tb", ".x"));
    }
}
