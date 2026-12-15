using System.Diagnostics;
using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;
using Lyra.Imaging.Content.Variants;
using Lyra.Imaging.Loading;

namespace Lyra.Imaging.Tests.Loading.Pipeline;

/// <summary>How the image opened was found: decoded ahead, still on its way, or not started at all.</summary>
internal enum Arrival
{
    Hit,
    InFlight,
    Cold
}

/// <summary>How long the viewer stays on an image before moving on.</summary>
internal readonly record struct Dwell(double Ms, bool Settle)
{
    public static Dwell Settled => new(0, true);

    public static Dwell For(double ms) => new(ms, false);

    public static Dwell Flick => new(0, false);
}

/// <param name="ShownMs">From opening to first pixels (or the failure), when that happened during the dwell.</param>
internal sealed record Step(int Index, PipelineFile File, Arrival Arrival, double? ShownMs, CompositeState State, LoadFailureKind? Failure, long ResidentBytes, double PausedMs);

internal readonly record struct RenditionStep(string File, int Index, bool Hit, double ShownMs);

/// <summary>
/// Browses a collection the way <c>ViewerSession.OpenCurrent</c> does - open, cleanup ±4, preload ±3 -
/// and starts rendition preloads once an image is shown, as the drawer does. Watches the whole run
/// for an image disposed while on screen.
/// </summary>
internal sealed class ViewerDriver : IDisposable
{
    public const int PreloadDepth = 3;
    public const int CleanupSafeRange = 4;

    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly ImageLoader _loader;
    private readonly IReadOnlyList<PipelineFile> _files;
    private readonly Lock _screen = new();
    private readonly HashSet<Composite> _opened = new(ReferenceEqualityComparer.Instance);
    private readonly List<string> _violations = [];
    private readonly Thread _watcher;
    private volatile bool _stopping;
    private Composite? _current;
    private long _peakResident;

    public ViewerDriver(ImageLoader loader, IReadOnlyList<PipelineFile> files)
    {
        _loader = loader;
        _files = files;
        _watcher = new Thread(Watch) { IsBackground = true, Name = "PipelineWatcher" };
        _watcher.Start();
    }

    public bool StartsRenditionPreloads { get; init; } = true;

    public List<Step> Steps { get; } = [];

    public List<RenditionStep> RenditionSteps { get; } = [];

    public int Index { get; private set; } = -1;

    public Composite? Current
    {
        get
        {
            lock (_screen)
                return _current;
        }
    }

    public long PeakResidentBytes => Interlocked.Read(ref _peakResident);

    public IReadOnlyList<string> Violations
    {
        get
        {
            lock (_violations)
                return [.. _violations];
        }
    }

    public IReadOnlyCollection<Composite> Opened => _opened;

    public Step Open(int index, Dwell dwell)
    {
        var file = _files[index];
        var startedBefore = _loader.JobsStarted;
        var clock = Stopwatch.StartNew();
        Composite composite;

        lock (_screen)
        {
            composite = _loader.GetImage(file.Path);
            _current = composite;
        }

        var arrivedAs = composite.State;
        var arrival = _loader.JobsStarted > startedBefore ? Arrival.Cold
            : arrivedAs is CompositeState.Pending or CompositeState.Loading ? Arrival.InFlight
            : Arrival.Hit;

        Index = index;
        _opened.Add(composite);

        _loader.Cleanup(Range(CleanupSafeRange));
        _loader.PreloadAdjacent(Range(PreloadDepth));

        var shownMs = IsShown(composite) ? clock.Elapsed.TotalMilliseconds : (double?)null;

        if (dwell.Settle)
        {
            shownMs ??= WaitShown(composite, clock, Patience);
            WaitNeighbours();
        }
        else if (dwell.Ms > 0)
        {
            var until = dwell.Ms;
            while (clock.Elapsed.TotalMilliseconds < until)
            {
                if (shownMs is null && IsShown(composite))
                    shownMs = clock.Elapsed.TotalMilliseconds;

                StartRenditionPreloads(composite);
                Thread.Sleep(1);
            }
        }

        if (shownMs is not null)
            StartRenditionPreloads(composite);

        var resident = _loader.ResidentBytes();
        RecordPeak(resident);

        var step = new Step(index, file, arrival, shownMs, composite.State, composite.Failure?.Kind, resident, composite.Timing.PausedMs);
        Steps.Add(step);
        return step;
    }

    public void Walk(IEnumerable<int> indexes, Dwell dwell)
    {
        foreach (var index in indexes)
            Open(index, dwell);
    }

    public void StepRenditions(bool waitForPreload)
    {
        if (Current?.Content is not VariantContainer { PreloadsNeighbours: true } set)
            return;

        set.StartPreloading();
        var name = Path.GetFileName(Current.FileInfo.Name);

        while (set.StepFrom(+1) is { } next)
        {
            if (waitForPreload)
                WaitUntil(() => IsResident(set, next), TimeSpan.FromSeconds(5));

            var clock = Stopwatch.StartNew();
            if (!set.Select(next))
                break;

            var hit = !set.IsWaiting;
            WaitUntil(() => !set.IsWaiting, Patience);

            RenditionSteps.Add(new RenditionStep(name, next, hit, clock.Elapsed.TotalMilliseconds));
        }
    }

    public bool ResidentWithinBudget(out string detail)
    {
        long resident = 0, limit = 0;

        var ok = WaitUntil(() =>
        {
            resident = _loader.ResidentBytes();
            limit = Math.Max(_loader.BudgetBytes, Current?.Content?.ByteSize ?? 0);
            return resident <= limit;
        }, TimeSpan.FromSeconds(3));

        detail = $"{resident / 1024} KiB resident against a limit of {limit / 1024} KiB";
        return ok;
    }

    public string[] Range(int depth)
    {
        var start = Math.Max(0, Index - depth);
        var end = Math.Min(_files.Count - 1, Index + depth);
        return [.. _files.Skip(start).Take(end - start + 1).Select(file => file.Path)];
    }

    public static bool IsShown(Composite composite) =>
        composite.State is CompositeState.Ready or CompositeState.Complete or CompositeState.Failed or CompositeState.Cancelled;

    public static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();

        while (!condition())
        {
            if (clock.Elapsed > timeout)
                return false;

            Thread.Sleep(1);
        }

        return true;
    }

    private static double? WaitShown(Composite composite, Stopwatch clock, TimeSpan timeout) =>
        WaitUntil(() => IsShown(composite), timeout) ? clock.Elapsed.TotalMilliseconds : null;

    private void WaitNeighbours()
    {
        var neighbours = Range(PreloadDepth);
        WaitUntil(() => neighbours.All(path => !_loader.IsLoading(path)), Patience);
    }

    private void StartRenditionPreloads(Composite composite)
    {
        if (StartsRenditionPreloads && IsShown(composite) && composite.Content is VariantContainer set)
            set.StartPreloading();
    }

    private static bool IsResident(VariantContainer set, int index)
    {
        using var lease = set.Borrow(index);
        return lease is not null;
    }

    private void RecordPeak(long resident)
    {
        long peak;
        while (resident > (peak = Interlocked.Read(ref _peakResident)) && Interlocked.CompareExchange(ref _peakResident, resident, peak) != peak) { }
    }

    private void Watch()
    {
        while (!_stopping)
        {
            lock (_screen)
            {
                if (_current is { State: CompositeState.Disposed } disposed)
                    Violate($"{disposed.FileInfo.Name} was disposed while on screen");
            }

            RecordPeak(_loader.ResidentBytes());
            Thread.Sleep(1);
        }
    }

    private void Violate(string violation)
    {
        lock (_violations)
        {
            if (_violations.Count < 20 && !_violations.Contains(violation))
                _violations.Add(violation);
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _watcher.Join(TimeSpan.FromSeconds(2));
    }
}