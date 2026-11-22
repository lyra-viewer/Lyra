using Lyra.Imaging;
using Lyra.Imaging.Content;

namespace Lyra.Session;

internal interface IImageCache
{
    Composite Open(string path);

    void Close();

    bool IsLoading(string path);

    void Preload(string[] paths);

    void Cleanup(string[] keep);

    void Purge(string path);

    void Prewarm(IReadOnlySet<WarmTarget> targets);
}

internal sealed class ImageStoreCache : IImageCache
{
    public Composite Open(string path) => ImageStore.GetImage(path);

    public void Close() => ImageStore.CloseCurrent();

    public bool IsLoading(string path) => ImageStore.IsLoading(path);

    public void Preload(string[] paths) => ImageStore.Preload(paths);

    public void Cleanup(string[] keep) => ImageStore.Cleanup(keep);

    public void Purge(string path) => ImageStore.Purge(path);

    public void Prewarm(IReadOnlySet<WarmTarget> targets) => ImageStore.Prewarm(targets);
}
