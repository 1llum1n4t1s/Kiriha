using Avalonia.Media;

namespace Kiriha.Models;

/// <summary>新規ファイルの中身の作り方。</summary>
public enum NewFileContentKind
{
    /// <summary>長さ 0 の空ファイル。</summary>
    Empty,

    /// <summary>固定のバイト列（ShellNew の Data）。</summary>
    Bytes,

    /// <summary>テンプレートファイルの内容（ShellNew の FileName）。</summary>
    Template,
}

/// <summary>新規ファイルの中身。<see cref="Kind"/> に応じて <see cref="Data"/> か <see cref="TemplatePath"/> を使う。</summary>
public sealed record NewFileContent(NewFileContentKind Kind, byte[]? Data = null, string? TemplatePath = null)
{
    /// <summary>空ファイル。</summary>
    public static NewFileContent Empty { get; } = new(NewFileContentKind.Empty);

    /// <summary>固定のバイト列から作る。</summary>
    public static NewFileContent FromBytes(byte[] data) => new(NewFileContentKind.Bytes, data);

    /// <summary>テンプレートファイルのコピーから作る。</summary>
    public static NewFileContent FromTemplate(string path) => new(NewFileContentKind.Template, TemplatePath: path);
}

/// <summary>「新規ファイル作成」の一覧で選べる 1 項目。</summary>
/// <param name="DisplayName">メニューに出す表示名。</param>
/// <param name="Extension">先頭ドット付きの拡張子（例: ".md"）。</param>
/// <param name="StemKey">組み込み項目の作成名（拡張子の前の部分）のリソースキー。それ以外は null で、表示名から組み立てる。</param>
/// <param name="Content">作るファイルの中身。</param>
/// <param name="IsFromWindows">この PC の ShellNew 登録に由来する項目か。</param>
/// <param name="Icon">拡張子に登録された Windows のアイコン。まだ取れていなければ null（呼び出し側はグリフで代用する）。</param>
public sealed record NewFileChoice(
    string DisplayName,
    string Extension,
    string? StemKey,
    NewFileContent Content,
    bool IsFromWindows,
    IImage? Icon);
