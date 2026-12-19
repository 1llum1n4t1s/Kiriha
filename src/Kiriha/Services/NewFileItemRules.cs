using Kiriha.Models;

namespace Kiriha.Services;

/// <summary>組み込みの新規ファイル項目 1 種の定義（コード固定の表）。</summary>
/// <param name="Id">settings.json に保存する識別子。</param>
/// <param name="MenuKey">メニューと設定画面に出す表示名のリソースキー。<paramref name="Label"/> があれば、それを {0} に入れる書式のキー。</param>
/// <param name="StemKey">作成するファイル名（拡張子の前）のリソースキー。言語ごとの完全名で持つ（書式で組むと de の性変化や id の後置に対応できない）。
/// null なら、利用者の項目と同じく表示名から「新規 {0}」の書式で組み立てる。</param>
/// <param name="Extension">先頭ドット付きの拡張子。</param>
/// <param name="Label">形式名（CSV・JSON など）。言語によらない名前で、<paramref name="MenuKey"/> の書式に入れて表示名にする。</param>
internal sealed record NewFilePreset(string Id, string MenuKey, string? StemKey, string Extension, string? Label = null)
{
    /// <summary>現在の言語での表示名。</summary>
    internal string DisplayName => Label is null
        ? LocalizationService.Text(MenuKey)
        : LocalizationService.Text(MenuKey, Label);
}

/// <summary>
/// 「新規ファイル作成」の項目の検証・正規化・既定値・作成名の組み立て。
/// 検証と正規化は副作用を持たず、設定の読み込み（<see cref="SettingsService"/>）と設定画面の入力の両方から使う。
/// </summary>
internal static class NewFileItemRules
{
    /// <summary>拡張子（ドットを除く）の最大文字数。</summary>
    internal const int MaxExtensionLength = 16;

    /// <summary>表示名の最大文字数。</summary>
    internal const int MaxDisplayNameLength = 64;

    /// <summary>作成するファイル名（拡張子の前）の最大文字数。</summary>
    internal const int MaxStemLength = 120;

    /// <summary>組み込み項目。並びは「戻す」ときの順序と一致する。</summary>
    internal static IReadOnlyList<NewFilePreset> Presets { get; } =
    [
        new("Text", "Text.NewFile.Preset.Text", "Text.New.TextDocumentName", ".txt"),
        new("Markdown", "Text.NewFile.Preset.Markdown", "Text.New.MarkdownDocumentName", ".md"),
        new("Csv", FileTypeFormatKey, null, ".csv", "CSV"),
        new("Sql", FileTypeFormatKey, null, ".sql", "SQL"),
        new("Json", FileTypeFormatKey, null, ".json", "JSON"),
        new("Yaml", FileTypeFormatKey, null, ".yaml", "YAML"),
        new("Toml", FileTypeFormatKey, null, ".toml", "TOML"),
    ];

    /// <summary>形式名から表示名（「JSON ファイル」など）を組む書式のキー。</summary>
    private const string FileTypeFormatKey = "Text.NewFile.FileTypeFormat";

    /// <summary>識別子から組み込み項目を引く。未知の識別子（新しい版が保存したもの）は null。</summary>
    internal static NewFilePreset? FindPreset(string? id)
        => string.IsNullOrEmpty(id) ? null : Presets.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    /// <summary>設定が無いときの初期の一覧（組み込み項目だけ）。</summary>
    internal static List<NewFileItemSetting> CreateDefaults()
        => Presets.Select(p => new NewFileItemSetting { Preset = p.Id }).ToList();

    /// <summary>
    /// 入力された拡張子を正規化する。前後の空白を除き、先頭の「*.」か「.」を 1 つ外し、
    /// 1～<see cref="MaxExtensionLength"/> 文字で「.」・空白・制御文字・ファイル名に使えない文字を含まないことを確かめる。
    /// 大小文字は入力のまま、先頭ドット付き（".md"）で返す。
    /// </summary>
    internal static bool TryNormalizeExtension(string? input, out string extension)
    {
        extension = string.Empty;
        if (input is null)
        {
            return false;
        }

        var text = input.Trim();
        if (text.StartsWith("*.", StringComparison.Ordinal))
        {
            text = text[2..];
        }
        else if (text.StartsWith('.'))
        {
            text = text[1..];
        }

        if (text.Length is < 1 or > MaxExtensionLength)
        {
            return false;
        }

        var invalid = Path.GetInvalidFileNameChars();
        foreach (var c in text)
        {
            if (c == '.' || char.IsWhiteSpace(c) || char.IsControl(c) || Array.IndexOf(invalid, c) >= 0)
            {
                return false;
            }
        }

        extension = "." + text;
        return true;
    }

    /// <summary>入力された表示名を正規化する（trim 後 1～<see cref="MaxDisplayNameLength"/> 文字、ファイル名に使えない文字・制御文字は不可）。</summary>
    internal static bool TryNormalizeDisplayName(string? input, out string name)
    {
        name = string.Empty;
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxDisplayNameLength)
        {
            return false;
        }

        var invalid = Path.GetInvalidFileNameChars();
        foreach (var c in text)
        {
            if (char.IsControl(c) || Array.IndexOf(invalid, c) >= 0)
            {
                return false;
            }
        }

        name = text;
        return true;
    }

    /// <summary>
    /// 読み込んだ一覧を整える。null の一覧は初期項目（<see cref="CreateDefaults"/>）へ、null 要素と不正な利用者項目は除き、
    /// 拡張子の重複（組み込み項目を含め大小文字無視）は先に出たものを残す。
    /// 未知の組み込み識別子は、新しい版の保存値を失わないよう残す（表示側で飛ばす）。
    /// </summary>
    internal static List<NewFileItemSetting> Normalize(IEnumerable<NewFileItemSetting?>? items)
    {
        if (items is null)
        {
            return CreateDefaults();
        }

        var result = new List<NewFileItemSetting>();
        var usedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item is null)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(item.Preset))
            {
                if (FindPreset(item.Preset) is not { } preset)
                {
                    result.Add(new NewFileItemSetting { Preset = item.Preset });
                    continue;
                }

                if (usedExtensions.Add(preset.Extension))
                {
                    result.Add(new NewFileItemSetting { Preset = preset.Id });
                }

                continue;
            }

            if (!TryNormalizeDisplayName(item.Name, out var name)
                || !TryNormalizeExtension(item.Extension, out var extension)
                || !usedExtensions.Add(extension))
            {
                continue;
            }

            result.Add(new NewFileItemSetting { Name = name, Extension = extension });
        }

        return result;
    }

    /// <summary>欠けている組み込み項目が、同じ拡張子の利用者項目に塞がれずに戻せるか。</summary>
    internal static bool HasRestorableDefaults(IEnumerable<NewFileItemSetting> items)
        => GetMissingPresets(items).Count > 0;

    /// <summary>
    /// 欠けている組み込み項目を先頭へ組み込み順で戻した一覧を返す。
    /// 同じ拡張子の利用者項目がある組み込み項目は、重複になるので戻さない。
    /// </summary>
    internal static List<NewFileItemSetting> RestoreDefaults(IEnumerable<NewFileItemSetting> items)
    {
        var current = items.ToList();
        var restored = GetMissingPresets(current)
            .Select(p => new NewFileItemSetting { Preset = p.Id })
            .ToList();
        restored.AddRange(current);
        return restored;
    }

    private static List<NewFilePreset> GetMissingPresets(IEnumerable<NewFileItemSetting> items)
    {
        var current = items.ToList();
        var presentPresets = current
            .Where(i => !string.IsNullOrEmpty(i.Preset))
            .Select(i => i.Preset!)
            .ToHashSet(StringComparer.Ordinal);
        var userExtensions = current
            .Where(i => string.IsNullOrEmpty(i.Preset) && i.Extension is not null)
            .Select(i => i.Extension!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Presets
            .Where(p => !presentPresets.Contains(p.Id) && !userExtensions.Contains(p.Extension))
            .ToList();
    }

    /// <summary>
    /// 新規ファイルの名前（拡張子の前）を決める。組み込み項目は言語ごとの完全名、
    /// 利用者項目と Windows の項目は「新しい {表示名}」の書式で組み立てる。
    /// </summary>
    internal static string BuildStem(NewFileChoice choice)
    {
        var raw = choice.StemKey is { } key
            ? LocalizationService.Text(key)
            : LocalizationService.Text("Text.New.FileNameFormat", choice.DisplayName);
        return SanitizeStem(raw, choice.Extension);
    }

    /// <summary>
    /// 名前に使えない文字を「_」へ置き換え、末尾の「.」と空白を落とし、<see cref="MaxStemLength"/> 文字で切る。
    /// 何も残らなければ拡張子の大文字（ドットなし）にする。
    /// </summary>
    internal static string SanitizeStem(string raw, string extension)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Select(c => char.IsControl(c) || Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        var text = new string(chars);
        if (text.Length > MaxStemLength)
        {
            text = text[..MaxStemLength];
            // サロゲートペアの途中で切れた場合は、壊れた片割れを落とす。
            if (char.IsHighSurrogate(text[^1]))
            {
                text = text[..^1];
            }
        }

        text = text.TrimEnd('.', ' ');
        return text.Length > 0 ? text : extension.TrimStart('.').ToUpperInvariant();
    }
}
