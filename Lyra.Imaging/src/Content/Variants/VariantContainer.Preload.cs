namespace Lyra.Imaging.Content.Variants;

/// <summary>
/// Preloading: the neighbors of the selection in <see cref="StepOrder"/> decoded ahead of being
/// asked for, one at a time, only within the budget, and only once the container is on screen.
/// With a host, by the loader's rules: on its workers, only while the file is current, and
/// stepping aside while what is on screen finishes.
/// </summary>
public sealed partial class VariantContainer
{
    private CancellationTokenSource? _preload;
    private int _preloadIndex = -1;
    private bool _preloadStarted;
    private IVariantPreloadHost? _host;
    private Task? _preloadStart;

    public bool PreloadsNeighbours { get; init; }

    /// <summary>
    /// Starts decoding neighbors ahead, if this container preloads. Called when it is first drawn,
    /// so a file that is itself only being preloaded does not preload its renditions too.
    /// </summary>
    public void StartPreloading()
    {
        if (!PreloadsNeighbours || Volatile.Read(ref _preloadStarted))
            return;

        lock (_gate)
        {
            _preloadStarted = true;
            SchedulePreload();
        }
    }

    /// <summary>Hands preloading over to the loader's rules. Set once, by the loader.</summary>
    internal void AttachPreloadHost(IVariantPreloadHost host)
    {
        lock (_gate)
        {
            _host = host;
            SchedulePreload();
        }
    }

    /// <summary>
    /// The file left the screen: the preload in hand is dropped and no more are started. One that
    /// has been asked for since is a request, and runs on.
    /// </summary>
    internal void PausePreloading()
    {
        lock (_gate)
        {
            if (_pendingIndex < 0 || _pendingIndex != _preloadIndex)
                CancelPreload();
        }
    }

    /// <summary>The file is on screen again: preloading picks up where it stopped.</summary>
    internal void ResumePreloading()
    {
        lock (_gate)
            SchedulePreload();
    }

    /// <summary>
    /// Decodes the nearest neighbor of the selection that is not decoded yet, one at a time and
    /// never while a requested rendition is on its way. Only what fits the budget as it stands is
    /// preloaded: nothing is trimmed to make room, so preloads cannot push one another out.
    /// Call under the lock.
    /// </summary>
    private void SchedulePreload()
    {
        if (!_preloadStarted || _provider is null || _disposed || _pendingIndex >= 0)
            return;

        if (_host is { MayPreload: false })
        {
            CancelPreload();
            return;
        }

        int?[] neighbours = [StepFrom(+1), StepFrom(-1)];
        var wanted = neighbours.OfType<int>().FirstOrDefault(i => _contents[i] is null && !_failures.ContainsKey(i), -1);

        if (_preloadIndex >= 0)
        {
            if (neighbours.Contains(_preloadIndex))
                return;

            CancelPreload();
        }

        if (wanted < 0 || !Fits(wanted))
            return;

        var cts = new CancellationTokenSource();
        _preload = cts;
        _preloadIndex = wanted;

        if (_host is { } host)
        {
            try
            {
                _preloadStart = host.Queue(() => PreloadOnHost(host, wanted, cts.Token));
                return;
            }
            catch (InvalidOperationException)
            {
                // The workers are shutting down; nothing more is preloaded.
                CancelPreload();
                return;
            }
        }

        _ = Task.Run(() => Fetch(wanted, cts.Token), CancellationToken.None);
    }

    /// <summary>
    /// A canceled preload has already been let go of by <see cref="CancelPreload"/>, and may have
    /// waited in the queue past <see cref="Dispose"/>, so it returns without touching the provider.
    /// </summary>
    private void PreloadOnHost(IVariantPreloadHost host, int index, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return;

        // Measured here, off the lock: the cache's total takes every container's lock in turn.
        if (StillAhead(index, ct) && !host.HasRoomFor(ExpectedBytes(Variants[index])) && Abandon(index, ct))
            return;

        using var preload = host.EnterPreload(Variants[index].Label, () => StillAhead(index, ct));

        try
        {
            host.WaitTurn(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Fetch(index, ct);
    }

    private bool Abandon(int index, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_pendingIndex == index && !ct.IsCancellationRequested)
                return false;

            if (_preloadIndex == index && _preload is { } preload && preload.Token == ct)
                CancelPreload();

            return true;
        }
    }

    /// <summary>Whether this preload is still only a preload: not asked for, not dropped.</summary>
    private bool StillAhead(int index, CancellationToken ct)
    {
        lock (_gate)
            return !ct.IsCancellationRequested && _pendingIndex != index;
    }

    /// <summary>Asked for while queued: it starts now instead of waiting its turn. Call under the lock.</summary>
    private void PromotePreload()
    {
        if (_host is { } host && _preloadStart is { } start)
            host.Promote(start);
    }

    private void CancelPreload()
    {
        _preload?.Cancel();
        _preload = null;
        _preloadIndex = -1;
        _preloadStart = null;
    }

    /// <summary>
    /// Whether a rendition is expected to fit the budget beside what is resident. When its size is
    /// not known yet, only while under half the budget is used.
    /// </summary>
    private bool Fits(int index)
    {
        var resident = _contents.Sum(c => c?.ByteSize ?? 0);
        var expected = ExpectedBytes(Variants[index]);

        return expected > 0
            ? resident + expected <= _residentByteBudget
            : resident <= _residentByteBudget / 2;
    }

    private static long ExpectedBytes(ImageVariant variant) => variant is { Width: > 0, Height: > 0 } ? (long)variant.Width * variant.Height * 4 : 0;
}