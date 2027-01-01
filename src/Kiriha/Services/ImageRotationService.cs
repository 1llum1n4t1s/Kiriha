namespace Kiriha.Services;

internal static class ImageRotationService
{
    public const long FileSizeLimit = 64 * 1024 * 1024;

    public static bool CanRotate(string extension)
    {
        extension = extension.ToLowerInvariant();
        return ExifOrientationService.CanRotate(extension) || PngRotationService.CanRotate(extension);
    }

    public static bool CanRotate(string extension, long? fileSize)
        => CanRotate(extension) && (fileSize is null || fileSize is >= 0 and < FileSizeLimit);

    public static bool TryRotate(string path, bool clockwise)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var rotated = PngRotationService.CanRotate(extension)
            ? PngRotationService.TryRotate(path, clockwise)
            : ExifOrientationService.TryRotate(path, clockwise);
        if (!rotated)
        {
            Logger.Log($"画像を回転できませんでした: {path}", LogLevel.Warning);
        }

        return rotated;
    }
}
