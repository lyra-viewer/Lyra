namespace Lyra.Imaging.Content.Variants;

/// <summary>
/// Runs a container's neighbor preloads by the loader's rules: on its preload workers, ahead of
/// neighboring files, only while the file is on screen, and within the cache budget.
/// </summary>
internal interface IVariantPreloadHost
{
    /// <summary>Whether the file is on screen, the only time its renditions are preloaded.</summary>
    bool MayPreload { get; }

    /// <summary>Whether the cache as a whole has room for this many more bytes.</summary>
    bool HasRoomFor(long bytes);

    /// <summary>Queues <paramref name="work"/>; returns the task that starts it, for <see cref="Promote"/>.</summary>
    Task Queue(Action work);

    /// <summary>Starts queued work at once, when what it decodes has been asked for.</summary>
    bool Promote(Task start);

    /// <summary>
    /// Marks the calling flow as a preload of <paramref name="name"/> until disposed: it, and every
    /// read it makes, waits while the file is still finishing what is on screen, for as long as
    /// <paramref name="stillAhead"/> says nobody has asked for it yet.
    /// </summary>
    IDisposable EnterPreload(string name, Func<bool> stillAhead);

    /// <summary>Waits, inside <see cref="EnterPreload"/>, until the work may go on.</summary>
    void WaitTurn(CancellationToken ct);
}
