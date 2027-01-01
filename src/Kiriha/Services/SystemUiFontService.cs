using System.Runtime.InteropServices;

namespace Kiriha.Services;

internal static partial class SystemUiFontService
{
    private const uint SpiGetIconTitleLogFont = 0x001F;

    private const string FallbackFamilyName = "Segoe UI";

    private static string? _familyName;

    public static string FamilyName => _familyName ??= Resolve();

    private static string Resolve()
    {
        try
        {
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
