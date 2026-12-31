using Kiriha.Services;
using LlmChamber.SuperResolution;
using SkiaSharp;
using Xunit;

namespace Kiriha.Tests;

public sealed class GalleryMlTests
{
    [Theory]
    [InlineData(0, 0, 100, 200)]
    [InlineData(50, 100, 60, 100)]
    [InlineData(100, 200, 20, 0)]
    public void 適用量の両端と中間で原画像とML結果を混合し透明度を保つ(int strength, byte red, byte green, byte blue)
    {
        byte[] source = [0, 100, 200, 128];
        var pixels = Enumerable.Range(0, 16).SelectMany(_ => new byte[] { 200, 20, 0, 128 }).ToArray();
        var result = new SuperResolutionImage(4, 4, pixels);

        GalleryMlService.ApplyStrength(source, 1, 1, result, strength, CancellationToken.None);

        Assert.Equal(Enumerable.Range(0, 16).SelectMany(_ => new byte[] { red, green, blue, 128 }), pixels);
        Assert.Equal(new byte[] { 0, 100, 200, 128 }, source);
    }

    [Fact]
    public void 通常拡大では透明画素の隠れた色を半透明の境界へ混ぜない()
    {
        byte[] source = [255, 0, 0, 0, 0, 0, 255, 255];
        var result = new SuperResolutionImage(8, 4, new byte[8 * 4 * 4]);
        GalleryMlService.ApplyStrength(source, 2, 1, result, 0, CancellationToken.None);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, result.Rgba32[..4]);
        Assert.Equal(new byte[] { 0, 0, 255, 96 }, result.Rgba32[12..16]);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, result.Rgba32[28..32]);
    }

    [Fact]
    public void 適用量の反映もキャンセルに応答する()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var result = new SuperResolutionImage(4, 4, new byte[64]);
        Assert.Throws<OperationCanceledException>(() => GalleryMlService.ApplyStrength([0, 0, 0, 255],
            1, 1, result, 50, cancellation.Token));
    }

    [Theory]
    [InlineData("RealEsrgan", "RealESRGAN")]
    public void 既存の元画像と同名出力を上書きせず連番PNGへ保存する(string model, string label)
    {
        using var directory = new TempDirectory("gallery-ml-save");
        var source = directory.Combine("原画.png");
        var original = new byte[] { 1, 2, 3 };
        File.WriteAllBytes(source, original);
        var pixels = Enumerable.Range(0, 16).SelectMany(i => new byte[] { (byte)(i * 16), 80, 120, (byte)(i * 17) }).ToArray();
        var result = new SuperResolutionImage(4, 4, pixels);

        var first = GalleryMlService.SaveResult(source, model, result, CancellationToken.None);
        var firstBytes = File.ReadAllBytes(first);
        var second = GalleryMlService.SaveResult(source, model, result, CancellationToken.None);

        Assert.NotEqual(source, first);
        Assert.NotEqual(first, second);
        Assert.EndsWith($".ML-{label}-x4 (1).png", second);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(firstBytes, File.ReadAllBytes(first));
        using var codec = SKCodec.Create(second);
        Assert.NotNull(codec);
        Assert.Equal(4, codec.Info.Width);
        Assert.Equal(4, codec.Info.Height);
        var decoded = GalleryMlService.ReadSource(second, CancellationToken.None);
        Assert.Equal(pixels, decoded.Pixels);
        Assert.Empty(Directory.GetFiles(directory.Root, "*.tmp"));
    }

    [Fact]
    public void 出力PNGが64MiBを超えても元画像を保って保存する()
    {
        using var directory = new TempDirectory("gallery-ml-large-save");
        var source = directory.Combine("source.png");
        byte[] original = [1, 2, 3];
        File.WriteAllBytes(source, original);
        const int width = 4096, height = 4100;
        var pixels = new byte[width * height * 4];
        new Random(20261030).NextBytes(pixels);

        var output = GalleryMlService.SaveResult(source, "RealHatGan",
            new SuperResolutionImage(width, height, pixels), CancellationToken.None);

        Assert.True(new FileInfo(output).Length > ImageDecodeService.MaxFileBytes);
        Assert.Equal(original, File.ReadAllBytes(source));
        using var codec = SKCodec.Create(output);
        Assert.NotNull(codec);
        Assert.Equal(width, codec.Info.Width);
        Assert.Equal(height, codec.Info.Height);
        Assert.Empty(Directory.GetFiles(directory.Root, "*.tmp"));
    }

    [Fact]
    public void キャンセル済みの出力には途中ファイルを残さない()
    {
        using var directory = new TempDirectory("gallery-ml-cancel");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var result = new SuperResolutionImage(1, 1, [1, 2, 3, 255]);

        Assert.Throws<OperationCanceledException>(() => GalleryMlService.SaveResult(directory.Combine("source.png"),
            "RealHatGan", result, cancellation.Token));
        Assert.Empty(Directory.GetFiles(directory.Root));
    }

    [Theory]
    [InlineData(2, new byte[] { 2, 1, 4, 3, 6, 5 })]
    [InlineData(3, new byte[] { 6, 5, 4, 3, 2, 1 })]
    [InlineData(4, new byte[] { 5, 6, 3, 4, 1, 2 })]
    [InlineData(5, new byte[] { 1, 3, 5, 2, 4, 6 })]
    [InlineData(6, new byte[] { 5, 3, 1, 6, 4, 2 })]
    [InlineData(7, new byte[] { 6, 4, 2, 5, 3, 1 })]
    [InlineData(8, new byte[] { 2, 4, 6, 1, 3, 5 })]
    public void 元画像のExifの向きをRGBAと透明度に適用する(int orientation, byte[] expected)
    {
        var pixels = Enumerable.Range(1, 6).SelectMany(i => new byte[] { (byte)i, 10, 20, (byte)(i * 30) }).ToArray();
        var result = GalleryMlService.Orient(pixels, 2, 3, orientation, CancellationToken.None);
        Assert.Equal(orientation >= 5 ? 3 : 2, result.Width);
        Assert.Equal(orientation >= 5 ? 2 : 3, result.Height);
        Assert.Equal(expected, result.Pixels.Where((_, i) => i % 4 == 0).ToArray());
        Assert.Equal(expected.Select(i => (byte)(i * 30)), result.Pixels.Where((_, i) => i % 4 == 3));
    }

    [Fact]
    public void 未対応の拡張子の元画像は読み込まずに拒否する()
    {
        using var directory = new TempDirectory("gallery-ml-unsupported");
        var path = directory.Combine("note.txt");
        File.WriteAllText(path, "text");

        Assert.Throws<NotSupportedException>(() => GalleryMlService.ReadSource(path, CancellationToken.None));
    }

    [Fact]
    public void 存在しない元画像は読み込めない例外にする()
    {
        using var directory = new TempDirectory("gallery-ml-missing");

        Assert.Throws<IOException>(() => GalleryMlService.ReadSource(directory.Combine("missing.png"),
            CancellationToken.None));
    }

    [Fact]
    public void 画像として解釈できない元画像はデコードできない例外にする()
    {
        using var directory = new TempDirectory("gallery-ml-garbage");
        var path = directory.Combine("garbage.png");
        File.WriteAllBytes(path, "not an image"u8.ToArray());

        Assert.Throws<IOException>(() => GalleryMlService.ReadSource(path, CancellationToken.None));
    }

    [Fact]
    public void キャンセル済みなら元画像を読み込まない()
    {
        using var directory = new TempDirectory("gallery-ml-read-cancel");
        var path = directory.Combine("source.png");
        File.WriteAllBytes(path, [1, 2, 3]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => GalleryMlService.ReadSource(path, cancellation.Token));
    }

    [Theory]
    [InlineData("RealHatGan", "RealHATGAN")]
    [InlineData("RealHatGanSharper", "RealHATGAN-Sharper")]
    [InlineData("UnknownModel", "RealESRGAN")]
    public void モデルごとの名前を付けた出力ファイルへ保存する(string model, string label)
    {
        using var directory = new TempDirectory("gallery-ml-label");
        var source = directory.Combine("photo.jpg");

        var output = GalleryMlService.SaveResult(source, model, new SuperResolutionImage(1, 1, [1, 2, 3, 255]),
            CancellationToken.None);

        Assert.Equal(directory.Combine($"photo.ML-{label}-x4.png"), output);
        Assert.True(File.Exists(output));
    }

    [Theory]
    [InlineData(1, "-denoise")]
    [InlineData(2, "-denoise2")]
    public void ノイズを除いた画像は名前で見分けられる(int denoise, string label)
    {
        using var directory = new TempDirectory("gallery-ml-denoise");

        var output = GalleryMlService.SaveResult(directory.Combine("photo.jpg"), "RealEsrgan",
            new SuperResolutionImage(1, 1, [1, 2, 3, 255]), CancellationToken.None, (MlDenoise)denoise);

        Assert.Equal(directory.Combine($"photo.ML-RealESRGAN{label}-x4.png"), output);
    }

    [Fact]
    public void 長すぎる元の名前は160文字へ切り詰めて保存する()
    {
        using var directory = new TempDirectory("gallery-ml-long");
        var source = directory.Combine(new string('a', 200) + ".png");

        var output = GalleryMlService.SaveResult(source, "RealHatGan", new SuperResolutionImage(1, 1, [1, 2, 3, 255]),
            CancellationToken.None);

        Assert.Equal(directory.Combine(new string('a', 160) + ".ML-RealHATGAN-x4.png"), output);
    }

    [Theory]
    [InlineData(2, 2, 15)]
    [InlineData(2, 2, 17)]
    [InlineData(0, 2, 0)]
    public void 寸法と画素数が一致しない結果は保存せず例外にする(int width, int height, int length)
    {
        using var directory = new TempDirectory("gallery-ml-mismatch");

        Assert.Throws<InvalidDataException>(() => GalleryMlService.SaveResult(directory.Combine("source.png"),
            "RealHatGan", new SuperResolutionImage(width, height, new byte[length]), CancellationToken.None));
        Assert.Empty(Directory.GetFileSystemEntries(directory.Root));
    }

    [Fact]
    public void 保存先のフォルダーが無ければ例外にして何も残さない()
    {
        using var directory = new TempDirectory("gallery-ml-nodir");
        var source = Path.Combine(directory.Root, "missing-folder", "source.png");

        Assert.ThrowsAny<IOException>(() => GalleryMlService.SaveResult(source, "RealHatGan",
            new SuperResolutionImage(1, 1, [1, 2, 3, 255]), CancellationToken.None));
        Assert.Empty(Directory.GetFileSystemEntries(directory.Root));
    }
}

[Collection(AppStorageCollection.Name)]
public sealed class GalleryMlOptInTests
{
    [Fact]
    public async Task 旧上限を超える画像も読み込み推論へ渡せる()
    {
        using var storage = new AppStorageScope();
        using var directory = new TempDirectory("gallery-ml-unlimited");
        var path = directory.Combine("large.png");
        const int width = 2049, height = 2048;
        using (var bitmap = new SKBitmap(width, height))
        {
            bitmap.Erase(SKColors.CornflowerBlue);
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var file = File.Create(path);
            data.SaveTo(file);
        }

        var input = GalleryMlService.ReadSource(path, CancellationToken.None);
        Assert.Equal(width, input.Width);
        Assert.Equal(height, input.Height);
        Assert.Equal(width * height * 4, input.Pixels.Length);
        foreach (var model in new[] { "RealEsrgan", "RealHatGan", "RealHatGanSharper" })
        {
            using var session = new SuperResolutionSession(GalleryMlService.Options(model));
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => session.UpscaleAsync(
                input.Pixels, input.Width, input.Height, cancellationToken: cancellation.Token));
        }
        Assert.False(Directory.Exists(Path.Combine(storage.Directory, "ml-super-resolution")));
    }

    [Theory]
    [InlineData("RealEsrgan", SuperResolutionModel.RealEsrgan)]
    public void 以前のモデル選択だけの設定ではAI機能を有効にしない(string model, SuperResolutionModel expectedModel)
    {
        using var storage = new AppStorageScope();
        File.WriteAllText(storage.SettingsPath, $$"""{"GalleryMlModel":"{{model}}"}""");
        var settings = SettingsService.Load();
        Assert.False(settings.GalleryMlEnabled);
        Assert.Equal(model, settings.GalleryMlModel);
        Assert.Equal(model, GalleryMlService.NormalizeModel(settings.GalleryMlModel));
        Assert.Equal(expectedModel, GalleryMlService.Options(settings.GalleryMlModel).Model);
        Assert.True(GalleryMlService.ModelDownloadSizeBytes(settings.GalleryMlModel) > 0);
        SettingsService.Save(settings);
        Assert.Equal(model, SettingsService.Load().GalleryMlModel);
        Assert.Equal(100, settings.GalleryMlStrengthPercent);
        Assert.Equal("Normal", settings.GalleryMlMemoryMode);
    }

    [Fact]
    public async Task 設定したノイズ除去を拡大の前に掛けて名前にも入れる()
    {
        const int size = 40;
        using var storage = new AppStorageScope();
        using var directory = new TempDirectory("gallery-ml-denoised");
        var sourcePath = directory.Combine("source.png");
        using (var bitmap = new SKBitmap(size, size))
        {
            var random = new Random(1);
            for (var i = 0; i < size * size; i++)
            {
                var value = (byte)(100 + random.Next(-15, 16));
                bitmap.SetPixel(i % size, i / size, new SKColor(value, value, value));
            }

            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(sourcePath, data.ToArray());
        }
        var source = GalleryMlService.ReadSource(sourcePath, CancellationToken.None);
        var expected = new SuperResolutionImage(size * 4, size * 4, new byte[size * size * 64]);
        GalleryMlService.ApplyStrength(ImageDenoiser.Apply(source.Pixels, size, size, MlDenoise.Strong, CancellationToken.None),
            size, size, expected, 0, CancellationToken.None);
        var previous = (GalleryMlService.Enabled, GalleryMlService.StrengthPercent, GalleryMlService.Denoise);
        try
        {
            (GalleryMlService.Enabled, GalleryMlService.StrengthPercent, GalleryMlService.Denoise) = (true, 0, MlDenoise.Strong);

            var output = await GalleryMlService.RunAsync(sourcePath, "RealEsrgan", null, CancellationToken.None);

            Assert.Equal(directory.Combine("source.ML-RealESRGAN-denoise2-x4.png"), output);
            Assert.Equal(expected.Rgba32, GalleryMlService.ReadSource(output, CancellationToken.None).Pixels);
        }
        finally
        {
            (GalleryMlService.Enabled, GalleryMlService.StrengthPercent, GalleryMlService.Denoise) = previous;
        }
    }

    [Fact]
    public async Task 適用量ゼロはモデルを取得せず通常拡大した別ファイルを保存する()
    {
        using var storage = new AppStorageScope();
        using var directory = new TempDirectory("gallery-ml-zero");
        var sourcePath = directory.Combine("source.png");
        using (var bitmap = new SKBitmap(2, 2))
        {
            bitmap.Erase(new SKColor(10, 60, 120));
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(sourcePath, data.ToArray());
        }
        var sourceBytes = File.ReadAllBytes(sourcePath);
        var previousEnabled = GalleryMlService.Enabled;
        var previousStrength = GalleryMlService.StrengthPercent;
        var previousMemory = GalleryMlService.MemoryMode;
        try
        {
            GalleryMlService.Enabled = true;
            GalleryMlService.StrengthPercent = 0;
            GalleryMlService.MemoryMode = "Low";
            var output = await GalleryMlService.RunAsync(sourcePath, "RealHatGan", null, CancellationToken.None);
            var decoded = GalleryMlService.ReadSource(output, CancellationToken.None);
            Assert.Equal(8, decoded.Width);
            Assert.Equal(8, decoded.Height);
            Assert.Equal(Enumerable.Range(0, 64).SelectMany(_ => new byte[] { 10, 60, 120, 255 }), decoded.Pixels);
            Assert.Equal(sourceBytes, File.ReadAllBytes(sourcePath));
            Assert.NotEqual(sourcePath, output);
            Assert.False(Directory.Exists(Path.Combine(storage.Directory, "ml-super-resolution")));
        }
        finally
        {
            GalleryMlService.Enabled = previousEnabled;
            GalleryMlService.StrengthPercent = previousStrength;
            GalleryMlService.MemoryMode = previousMemory;
        }
    }
}
