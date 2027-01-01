using Avalonia.Media;

namespace Kiriha.Models;

public enum NewFileContentKind
{
    Empty,

    Bytes,

    Template,
}

public sealed record NewFileContent(NewFileContentKind Kind, byte[]? Data = null, string? TemplatePath = null)
{
    public static NewFileContent Empty { get; } = new(NewFileContentKind.Empty);

    public static NewFileContent FromBytes(byte[] data) => new(NewFileContentKind.Bytes, data);

    public static NewFileContent FromTemplate(string path) => new(NewFileContentKind.Template, TemplatePath: path);
}

public sealed record NewFileChoice(
    string DisplayName,
    string Extension,
    string? StemKey,
    NewFileContent Content,
    bool IsFromWindows,
    IImage? Icon);
