using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Kiriha.Models;

namespace Kiriha.Services;

public static class MaterialIconService
{
    private const string BaseUri = "avares://Kiriha/Assets/MaterialIcons";

    private static MaterialIconManifest? _manifest;
    private static readonly ConcurrentDictionary<string, IImage?> ImageCache = new();
    private static readonly ConcurrentQueue<string> ImageCacheOrder = new();
    private const int ImageCacheLimit = 256;

    public static void ClearImageCache()
    {
        ImageCache.Clear();
        ImageCacheOrder.Clear();
    }

    private static MaterialIconManifest Manifest => _manifest ??= Load();

    private static MaterialIconManifest Load()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri($"{BaseUri}/manifest.json"));
            return System.Text.Json.JsonSerializer.Deserialize(stream, MaterialIconManifestJsonContext.Default.MaterialIconManifest)
                   ?? new MaterialIconManifest();
        }
        catch
        {
            return new MaterialIconManifest();
        }
    }

    private static volatile bool _isLightTheme;

    private static bool _themeWatchAttached;

    public static bool IsLightTheme() => _isLightTheme;

    public static void AttachThemeWatch()
    {
        if (_themeWatchAttached || Application.Current is not { } app)
        {
            return;
        }

        _themeWatchAttached = true;
        _isLightTheme = app.ActualThemeVariant == ThemeVariant.Light;
        app.ActualThemeVariantChanged += (_, _) => ApplyTheme(app.ActualThemeVariant == ThemeVariant.Light);
    }

    public static event Action? ThemeChanged;

    internal static void ApplyTheme(bool isLight)
    {
        if (_isLightTheme == isLight) return;
        _isLightTheme = isLight;
        ThemeChanged?.Invoke();
    }

    public static string ResolveIconKey(string name, bool isDirectory, bool preferLight)
        => ResolveIconKey(Manifest, name, isDirectory, preferLight);

    internal static string ResolveIconKey(MaterialIconManifest m, string name, bool isDirectory, bool preferLight)
    {
        if (isDirectory)
        {
            var lower = name.ToLowerInvariant();
            if (preferLight && m.LightFolderNames.TryGetValue(lower, out var lightFolder))
            {
                return lightFolder;
            }

            return m.FolderNames.TryGetValue(lower, out var folder) ? folder : m.DefaultFolder;
        }

        if (preferLight && (m.LightFileNames.TryGetValue(name, out var lightExact)
                             || m.LightFileNames.TryGetValue(name.ToLowerInvariant(), out lightExact)))
        {
            return lightExact;
        }

        if (m.FileNames.TryGetValue(name, out var exact)
            || m.FileNames.TryGetValue(name.ToLowerInvariant(), out exact))
        {
            return exact;
        }

        var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        if (ext.Length > 0)
        {
            if (preferLight && m.LightFileExtensions.TryGetValue(ext, out var lightExt))
            {
                return lightExt;
            }

            if (m.FileExtensions.TryGetValue(ext, out var byExt))
            {
                return byExt;
            }
        }

        return m.DefaultFile;
    }

    public static IImage? GetImage(string iconKey)
    {
        if (ImageCache.TryGetValue(iconKey, out var cached))
        {
            return cached;
        }

        var created = LoadImage(iconKey);
        var image = ImageCache.GetOrAdd(iconKey, created);
        if (!ReferenceEquals(image, created) && created is Bitmap loser)
        {
            loser.Dispose();
        }
        ImageCacheOrder.Enqueue(iconKey);
        while (ImageCache.Count > ImageCacheLimit && ImageCacheOrder.TryDequeue(out var oldest))
        {
            ImageCache.TryRemove(oldest, out _);
        }
        return image;
    }

    private static IImage? LoadImage(string key)
    {
        var image = TryLoadImage(key) ?? TryLoadImage($"{key}.clone");
        if (image is not null)
        {
            return image;
        }

        var fallbackKey = key.StartsWith("folder-", StringComparison.Ordinal)
            ? Manifest.DefaultFolder
            : Manifest.DefaultFile;
        return TryLoadImage(fallbackKey);
    }

    private static IImage? TryLoadImage(string iconKey)
    {
        try
        {
            var uri = new Uri($"{BaseUri}/icons/{iconKey}.png");
            using var stream = AssetLoader.Open(uri);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }
}
