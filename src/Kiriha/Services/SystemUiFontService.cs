using System.Runtime.InteropServices;

namespace Kiriha.Services;

/// <summary>
/// Windows が UI に使っているフォント名を返す。
///
/// Kiriha は既定フォントに Inter（欧文フォント）を使っていたが、日本語環境では
/// エクスプローラーや Chrome が游ゴシック UI で描く一方、Kiriha だけ欧文フォントで描くことになり、
/// 同じ文字が別の字形で出ていた。実害が分かりやすいのは区切りの U+005C で、
/// 日本語 UI フォントは `¥`、欧文フォントは `\` の字形を持つため、
/// エクスプローラーのアドレスバーと並べると同じパスが別物に見えていた。
///
/// 参照するのは OS の UI 言語（Kiriha の表示言語ではなく）。エクスプローラーがそうであるように、
/// 「この Windows の UI はこのフォントで描く」という設定に従うのが利用者の見た目の期待に合う。
/// 表示言語を切り替えても、その言語の字はフォントフォールバックが拾う。
/// </summary>
internal static partial class SystemUiFontService
{
    /// <summary>アイコンタイトルのフォント（＝シェルの UI フォント）を取得する。</summary>
    private const uint SpiGetIconTitleLogFont = 0x001F;

    /// <summary>取得に失敗した環境向けの既定（Windows 8 以降の欧文 UI フォント）。</summary>
    private const string FallbackFamilyName = "Segoe UI";

    private static string? _familyName;

    /// <summary>OS の UI フォント名（例: 日本語環境なら "Yu Gothic UI"）。</summary>
    public static string FamilyName => _familyName ??= Resolve();

    private static string Resolve()
    {
        try
        {
            // SPI_GETNONCLIENTMETRICS の lfMessageFont が本来の「UI フォント」だが、
            // そちらは LOGFONTW を 5 つ抱えた大きな構造体が必要になる。アイコンタイトルの
            // フォントは同じシェルの UI フォントで、構造体 1 つで済む（実測: 日本語環境の
            // Windows 11 では message / menu / status / アイコンタイトルのすべてが "Yu Gothic UI"）。
            var logFont = default(LogFontW);
            unsafe
            {
                if (!SystemParametersInfoW(SpiGetIconTitleLogFont, (uint)sizeof(LogFontW), &logFont, 0))
                {
                    Logger.Log("OS の UI フォントを取得できませんでした（既定のフォントを使います）", LogLevel.Warning);
                    return FallbackFamilyName;
                }
            }

            var name = logFont.FaceName;
            if (name.Length == 0)
            {
                return FallbackFamilyName;
            }

            // どのフォントで描いているかは見た目の問い合わせで最初に必要になる情報なので残す。
            Logger.Log($"OS の UI フォント: {name}");
            return name;
        }
        catch (Exception ex)
        {
            Logger.LogException("OS の UI フォントの取得に失敗しました", ex);
            return FallbackFamilyName;
        }
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SystemParametersInfoW(uint action, uint param, LogFontW* data, uint update);

    /// <summary>
    /// Win32 の LOGFONTW。<c>lfFaceName</c> は固定長 32 文字の配列なので、
    /// マーシャラを挟まず blittable なまま扱える形（fixed バッファ）で持つ。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct LogFontW
    {
        public int Height;
        public int Width;
        public int Escapement;
        public int Orientation;
        public int Weight;
        public byte Italic;
        public byte Underline;
        public byte StrikeOut;
        public byte CharSet;
        public byte OutPrecision;
        public byte ClipPrecision;
        public byte Quality;
        public byte PitchAndFamily;
        private fixed char _faceName[32];

        /// <summary>フォント名（NUL 終端。埋まりきっている場合は 32 文字すべて）。</summary>
        public string FaceName
        {
            get
            {
                fixed (char* p = _faceName)
                {
                    var span = new ReadOnlySpan<char>(p, 32);
                    var end = span.IndexOf('\0');
                    return new string(end >= 0 ? span[..end] : span);
                }
            }
        }
    }
}
