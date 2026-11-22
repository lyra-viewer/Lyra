using Lyra.Common;
using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;
using Lyra.Imaging.Content.Variants;
using Lyra.Imaging.Decoding.Decoders.Raw;

namespace Lyra.Imaging.Loading;

internal sealed class OnScreenImage
{
    private readonly Lock _gate = new();
    private volatile Composite? _composite;
    private Composite? _evictedWhileShown;

    public Composite? Composite => _composite;

    public void Show(Composite? composite)
    {
        Composite? previous;
        Composite? evicted = null;

        lock (_gate)
        {
            previous = _composite;
            if (ReferenceEquals(previous, composite))
                return;

            if (previous is not null)
                previous.IsCurrent = false;

            if (composite is not null)
                composite.IsCurrent = true;

            _composite = composite;

            if (previous is not null && ReferenceEquals(previous, _evictedWhileShown))
            {
                evicted = previous;
                _evictedWhileShown = null;
            }
        }

        if (previous?.Content is VariantContainer hidden)
            hidden.PausePreloading();

        if (evicted is not null)
            DisposeQuietly(evicted);

        if (composite?.Content is VariantContainer shown)
            shown.ResumePreloading();

        RawDevelopQueue.Shared.Reprioritize();
    }

    public void Clear() => Show(null);

    /// <summary>Disposes <paramref name="composite"/> now, or when it leaves the screen.</summary>
    public void DisposeWhenHidden(Composite composite)
    {
        lock (_gate)
        {
            if (ReferenceEquals(composite, _composite))
            {
                _evictedWhileShown = composite;
                return;
            }
        }

        DisposeQuietly(composite);
    }

    private static void DisposeQuietly(Composite composite)
    {
        if (composite.State == CompositeState.Disposed)
            return;

        try
        {
            composite.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Warning(typeof(OnScreenImage), $"Disposing {composite.FileInfo.Name} failed: {ex.Message}");
        }
    }
}
