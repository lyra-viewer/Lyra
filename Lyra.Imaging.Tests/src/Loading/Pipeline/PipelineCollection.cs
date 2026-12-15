using Lyra.Imaging.Tests.Decoding.Sweep;
using Lyra.Imaging.Tests.Support;
using SkiaSharp;

namespace Lyra.Imaging.Tests.Loading.Pipeline;

internal enum Expectation
{
    Shows,
    Fails,
    Missing
}

internal sealed record PipelineFile(string Label, string Path, Expectation Expect, int Renditions = 1)
{
    public long DiskBytes => File.Exists(Path) ? new FileInfo(Path).Length : 0;
}

internal sealed class PipelineCollection : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("lyra-pipeline-").FullName;
    private readonly List<PipelineFile> _files = [];

    public IReadOnlyList<PipelineFile> Files => _files;

    public string[] Paths => [.. _files.Select(file => file.Path)];

    public static bool MultiPageTiffAvailable => SweepFixtures.Named("tiff").IsAvailable;

    public static PipelineCollection Mixed(int rasterEdge = 1600)
    {
        var collection = new PipelineCollection();

        foreach (var fixture in SweepFixtures.All.Where(fixture => fixture.IsAvailable))
            collection.Add(fixture.Name, fixture.Extension, fixture.Build());

        collection.Raster(SKEncodedImageFormat.Png, rasterEdge, rasterEdge * 3 / 4);
        collection.Corrupt();
        collection.Raster(SKEncodedImageFormat.Jpeg, rasterEdge * 2, rasterEdge * 4 / 3);
        collection.Model(textures: 6, edge: 256);
        collection.Missing();
        collection.Raster(SKEncodedImageFormat.Webp, rasterEdge, rasterEdge);
        collection.Misnamed();

        if (MultiPageTiffAvailable)
            collection.Document(pages: 5, edge: 512);

        collection.Empty();
        collection.Raster(SKEncodedImageFormat.Png, rasterEdge / 2, rasterEdge / 2);

        return collection;
    }

    public static PipelineCollection Uniform(int count, int edge, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        var collection = new PipelineCollection();

        for (var i = 0; i < count; i++)
            collection.Raster(format, edge, edge, seed: i);

        return collection;
    }

    public static PipelineCollection Renditions()
    {
        var collection = new PipelineCollection();

        foreach (var textures in new[] { 2, 4, 8, 12 })
            collection.Model(textures, edge: 192);

        if (MultiPageTiffAvailable)
        {
            collection.Document(pages: 3, edge: 384);
            collection.Document(pages: 8, edge: 256);
        }

        return collection;
    }

    public PipelineCollection Raster(SKEncodedImageFormat format, int width, int height, int seed = 0)
    {
        var extension = format switch
        {
            SKEncodedImageFormat.Jpeg => ".jpg",
            SKEncodedImageFormat.Webp => ".webp",
            _ => ".png"
        };

        Add($"{extension.TrimStart('.')}-{width}x{height}", extension, Encode(format, width, height, seed));
        return this;
    }

    public PipelineCollection Model(int textures, int edge)
    {
        var images = string.Join(", ", Enumerable.Range(0, textures).Select(i =>
            $$"""{ "name": "t{{i}}", "uri": "data:image/png;base64,{{Convert.ToBase64String(Encode(SKEncodedImageFormat.Png, edge + i, edge, i))}}" }"""));
        var refs = string.Join(", ", Enumerable.Range(0, textures).Select(i => $$"""{ "source": {{i}} }"""));

        var json = $$"""{ "asset": { "version": "2.0" }, "images": [ {{images}} ], "textures": [ {{refs}} ] }""";
        Add($"gltf-{textures}-textures", ".gltf", System.Text.Encoding.UTF8.GetBytes(json), renditions: textures);
        return this;
    }

    public PipelineCollection Document(int pages, int edge)
    {
        var bytes = TiffBuilder.Build([.. Enumerable.Range(0, pages).Select(i => TiffBuilder.Rgb(edge + i, edge))]);
        Add($"tiff-{pages}-pages", ".tif", bytes, renditions: pages);
        return this;
    }

    public PipelineCollection Corrupt()
    {
        var noise = new byte[4096];
        new Random(7).NextBytes(noise);
        Add("corrupt-png", ".png", [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, .. noise], Expectation.Fails);
        return this;
    }

    public PipelineCollection Empty()
    {
        Add("empty-jpg", ".jpg", [], Expectation.Fails);
        return this;
    }

    public PipelineCollection Misnamed()
    {
        Add("png-named-jpg", ".jpg", Encode(SKEncodedImageFormat.Png, 320, 240, 3));
        return this;
    }
    
    public PipelineCollection Missing()
    {
        _files.Add(new PipelineFile("missing", NextPath("missing", ".png"), Expectation.Missing));
        return this;
    }

    private void Add(string label, string extension, byte[] bytes, Expectation expect = Expectation.Shows, int renditions = 1)
    {
        var path = NextPath(label, extension);
        File.WriteAllBytes(path, bytes);
        _files.Add(new PipelineFile(label, path, expect, renditions));
    }

    private string NextPath(string label, string extension) => System.IO.Path.Combine(_folder, $"{_files.Count:D3}-{label}{extension}");

    private static byte[] Encode(SKEncodedImageFormat format, int width, int height, int seed)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var pixels = bitmap.GetPixelSpan();

        for (var y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * bitmap.RowBytes, width * 4);

            for (var x = 0; x < width; x++)
            {
                var noise = (uint)((x * 73856093) ^ (y * 19349663) ^ (seed * 83492791));
                row[x * 4] = (byte)(x + seed * 17);
                row[x * 4 + 1] = (byte)(y + (noise & 0x1F));
                row[x * 4 + 2] = (byte)((x ^ y) + (noise >> 27));
                row[x * 4 + 3] = 255;
            }
        }

        using var data = bitmap.Encode(format, 85);
        return data.ToArray();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
