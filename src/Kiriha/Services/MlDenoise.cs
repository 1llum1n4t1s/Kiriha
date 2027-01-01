namespace Kiriha.Services;

internal enum MlDenoise
{
    None = 0,
    Weak = 1,
    Strong = 2,
}

internal static class MlDenoiseExtensions
{
    public static MlDenoise Parse(string? value) => value switch
    {
        nameof(MlDenoise.Weak) => MlDenoise.Weak,
        nameof(MlDenoise.Strong) => MlDenoise.Strong,
        _ => MlDenoise.None,
    };

    public static string Label(this MlDenoise denoise) => denoise switch
    {
        MlDenoise.Weak => "-denoise",
        MlDenoise.Strong => "-denoise2",
        _ => "",
    };

    public static bool IsKnown(this MlDenoise denoise) => denoise is >= MlDenoise.None and <= MlDenoise.Strong;
}
