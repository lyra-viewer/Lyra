using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;
using Lyra.Imaging.Content.Variants;
using Lyra.Imaging.Loading;
using Lyra.Imaging.Tests.Support;
using SkiaSharp;
using Xunit;

namespace Lyra.Imaging.Tests.Loading;

/// <summary>A model's textures preloaded through the loader: while it is on screen, and not after.</summary>
public sealed class RenditionPreloadLoaderTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    private readonly string _folder = Directory.CreateTempSubdirectory("lyra-preload-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException) { }
    }

    private string Model(int textures)
    {
        var images = string.Join(", ", Enumerable.Range(0, textures).Select(i => $$"""{ "name": "t{{i}}", "uri": "{{DataUri(Png(16 + i, 16))}}" }"""));
        var refs = string.Join(", ", Enumerable.Range(0, textures).Select(i => $$"""{ "source": {{i}} }"""));

        var path = Path.Combine(_folder, $"model-{Guid.NewGuid():N}.gltf");
        File.WriteAllText(path, $$"""{ "asset": { "version": "2.0" }, "images": [ {{images}} ], "textures": [ {{refs}} ] }""");
        return path;
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(SKColors.Teal);

        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static string DataUri(byte[] png) => $"data:image/png;base64,{Convert.ToBase64String(png)}";

    private static VariantContainer Textures(Composite composite)
    {
        Assert.True(SpinWait.SpinUntil(() => composite.State == CompositeState.Complete, Patience), $"State: {composite.State}");
        return Assert.IsType<VariantContainer>(composite.Content);
    }

    [Fact]
    public void TheTextureOnScreen_HasItsNeighbourPreloaded()
    {
        using var loader = new ImageLoader(new PreloadTaskScheduler(2));
        var textures = Textures(loader.GetImage(Model(3)));
        var before = textures.ByteSize;

        textures.StartPreloading();

        Assert.True(SpinWait.SpinUntil(() => textures.ByteSize > before, Patience), "the next texture was never preloaded");

        var next = textures.StepFrom(+1);
        Assert.NotNull(next);
        Assert.True(textures.Select(next.Value));
        Assert.False(textures.IsWaiting);
    }

    [Fact]
    public void AFileOffScreen_PreloadsNothing_UntilItIsShownAgain()
    {
        var other = MinimalImageBuilder.WriteBmp();

        try
        {
            using var loader = new ImageLoader(new PreloadTaskScheduler(2));
            var model = Model(3);
            var composite = loader.GetImage(model);
            var textures = Textures(composite);

            _ = loader.GetImage(other);
            Assert.False(composite.IsCurrent);

            var before = textures.ByteSize;
            textures.StartPreloading();
            Thread.Sleep(Settle);
            Assert.Equal(before, textures.ByteSize);

            Assert.Same(composite, loader.GetImage(model));
            Assert.True(SpinWait.SpinUntil(() => textures.ByteSize > before, Patience), "preloading did not pick up again");
        }
        finally
        {
            File.Delete(other);
        }
    }
}
