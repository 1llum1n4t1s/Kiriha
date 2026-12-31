namespace Kiriha.Services;

/// <summary>
/// 画像の超解像と動画の高画質化の前に、ノイズを除く強さ。圧縮で出た四角い模様と、暗い場所で撮ったときのざらつきを減らす。
/// 値は別の PC との通信でも使うので変えない。
/// </summary>
internal enum MlDenoise
{
    None = 0,
    Weak = 1,
    Strong = 2,
}

internal static class MlDenoiseExtensions
{
    /// <summary>設定の文字列から読む。知らない値は「なし」にする。</summary>
    public static MlDenoise Parse(string? value) => value switch
    {
        nameof(MlDenoise.Weak) => MlDenoise.Weak,
        nameof(MlDenoise.Strong) => MlDenoise.Strong,
        _ => MlDenoise.None,
    };

    /// <summary>保存する名前に入れる印。</summary>
    public static string Label(this MlDenoise denoise) => denoise switch
    {
        MlDenoise.Weak => "-denoise",
        MlDenoise.Strong => "-denoise2",
        _ => "",
    };

    /// <summary>この版が知っている強さか。</summary>
    public static bool IsKnown(this MlDenoise denoise) => denoise is >= MlDenoise.None and <= MlDenoise.Strong;
}
