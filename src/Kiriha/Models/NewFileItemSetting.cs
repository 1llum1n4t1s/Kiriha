using System.Text.Json.Serialization;

namespace Kiriha.Models;

/// <summary>
/// 「新規ファイル作成」の一覧に出す項目 1 件の保存形式（settings.json の NewFileItems の要素）。
/// 組み込み項目は <see cref="Preset"/> だけを持ち、表示名・拡張子・作成名はコード側の表から引く
/// （言語を切り替えても表示名が追従し、将来の表の変更も保存値に影響しないため）。
/// 利用者の項目は <see cref="Name"/> と <see cref="Extension"/> を持ち、空のファイルを作る。
/// </summary>
public sealed class NewFileItemSetting
{
    /// <summary>組み込み項目の識別子（"Text" / "Markdown"）。利用者の項目では null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Preset { get; set; }

    /// <summary>利用者の項目の表示名。組み込み項目では null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary>利用者の項目の拡張子（先頭ドット付き、例: ".md"）。組み込み項目では null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Extension { get; set; }
}
