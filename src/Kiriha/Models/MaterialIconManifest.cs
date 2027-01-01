using System.Text.Json.Serialization;

namespace Kiriha.Models;

public sealed class MaterialIconManifest
{
    public string DefaultFile { get; set; } = "file";

    public string DefaultFolder { get; set; } = "folder";

    public Dictionary<string, string> FileExtensions { get; set; } = new();

    public Dictionary<string, string> FileNames { get; set; } = new();

    public Dictionary<string, string> FolderNames { get; set; } = new();

    public Dictionary<string, string> LightFileExtensions { get; set; } = new();

    public Dictionary<string, string> LightFileNames { get; set; } = new();

    public Dictionary<string, string> LightFolderNames { get; set; } = new();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MaterialIconManifest))]
internal sealed partial class MaterialIconManifestJsonContext : JsonSerializerContext;
