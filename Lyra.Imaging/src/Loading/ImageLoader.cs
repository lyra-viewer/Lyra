using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Lyra.Common;
using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;

namespace Lyra.Imaging.Loading;

/// <summary>Loads images in the background and caches the ones around the image on screen.</summary>
internal sealed partial class ImageLoader : IDisposable
{
    private sealed record ImageJob(Composite Composite, Task Task, CancellationTokenSource Cancellation, Task? PreloadStart = null);

    private readonly ConcurrentDictionary<string, Lazy<ImageJob>> _jobs = new(PathComparer.CommonPathComparer);
    private readonly OnScreenImage _onScreen = new();
    private readonly PreloadCost _preloadCost = new();
    private readonly PreloadTaskScheduler _preloadScheduler;
    private readonly TaskFactory _preloadTaskFactory;
    private readonly long _budgetBytes;
    private readonly Lock _budgetGate = new();
    
    private readonly ConcurrentDictionary<string, long> _decodedBytes = new(PathComparer.CommonPathComparer);

    private volatile string[] _keepWindow = [];
    private volatile string? _previousPath;
    private int _jobsStarted;
    private int _budgetEvictions;

    public ImageLoader() : this(new PreloadTaskScheduler(2))
    {
    }

    /// <summary>Takes ownership of <paramref name="preloadScheduler"/>. The budget defaults to <see cref="CacheBudget.Bytes"/>.</summary>
    internal ImageLoader(PreloadTaskScheduler preloadScheduler, long? budgetBytes = null)
    {
        _preloadScheduler = preloadScheduler;
        _preloadTaskFactory = new TaskFactory(_preloadScheduler);
        _budgetBytes = budgetBytes ?? CacheBudget.Bytes;

        Logger.Info(typeof(ImageLoader),
            $"Decoded-image cache budget: {_budgetBytes / 1024 / 1024} MB " +
            $"(of {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024} MB available)."
        );
    }

    internal long BudgetBytes => _budgetBytes;

    /// <summary>Loads started, preloads included, over the loader's life. For diagnostics and benchmarks.</summary>
    internal int JobsStarted => Volatile.Read(ref _jobsStarted);

    internal int BudgetEvictions => Volatile.Read(ref _budgetEvictions);

    internal bool OnScreenLoading => ForegroundYieldRules.IsLoadingOnScreen(_onScreen.Composite);

    /// <summary>Returns at once; the load, if one is needed, runs in the background.</summary>
    public Composite GetImage(string path)
    {
        ImageJob job;
        
        lock (_budgetGate)
        {
            if (_onScreen.Composite?.FileInfo.FullName is { } outgoing && !PathComparer.Equals(outgoing, path))
                _previousPath = outgoing;

            // Cleared first so the load started below never yields to the outgoing image.
            _onScreen.Clear();

            if (FailedTransiently(path))
                Remove(path, "Retrying");

            job = GetOrStartJob(path, isPreload: false);
            _onScreen.Show(job.Composite);
        }

        Promote(job);

        return job.Composite;
    }

    public void CloseCurrent() => _onScreen.Clear();

    public bool IsLoading(string path) => TryGetStarted(path, out var job) && job.Composite.State is CompositeState.Pending or CompositeState.Loading;

    public void PreloadAdjacent(string[] paths)
    {
        foreach (var path in PlanPreloads(paths))
            TryPreload(path);
    }

    /// <summary>Drops every image not in <paramref name="keep"/>, then as many of the rest as the budget requires.</summary>
    public void Cleanup(string[] keep)
    {
        var keepSet = new HashSet<string>(keep, PathComparer.CommonPathComparer);
        RemoveWhere(key => !keepSet.Contains(key), "Cleanup");

        foreach (var path in _decodedBytes.Keys)
        {
            if (!keepSet.Contains(path))
                _decodedBytes.TryRemove(path, out _);
        }

        _keepWindow = keep;
        EnforceBudget();
    }

    public void Purge(string path) => Remove(path, "Purge");

    public void Dispose()
    {
        RemoveWhere(_ => true, "Disposing");
        _decodedBytes.Clear();
        _onScreen.Clear();
        _preloadScheduler.Dispose();
    }

    internal static bool IsWorthRetrying(Composite composite) => composite is { State: CompositeState.Failed, Failure.IsTransient: true };

    private bool FailedTransiently(string path) => TryGetStarted(path, out var job) && IsWorthRetrying(job.Composite);

    private void TryPreload(string path)
    {
        if (ImageFormat.IsPreloadDisabled(Path.GetExtension(path)))
            return;

        if (!_jobs.ContainsKey(path) && !_preloadCost.IsAffordable(path))
            return;

        try
        {
            GetOrStartJob(path, isPreload: true);
        }
        catch (Exception ex)
        {
            Logger.Debug(typeof(ImageLoader), $"Could not start the preload of {path}: {ex.Message}");
        }
    }

    /// <summary>A queued preload of the image now on screen runs at once, background decode included.</summary>
    private void Promote(ImageJob job)
    {
        if (_preloadScheduler.Promote(job.PreloadStart))
            Logger.Debug(typeof(ImageLoader), $"Promoted the queued preload of {job.Composite.FileInfo.Name}.");

        // Pairs with the barrier in PromoteBackgroundDecodeIfOnScreen.
        Interlocked.MemoryBarrier();
        _preloadScheduler.Promote(job.Composite.BackgroundDecodeStart);
    }

    private ImageJob GetOrStartJob(string path, bool isPreload)
    {
        var lazy = _jobs.GetOrAdd(path, p => new Lazy<ImageJob>(() => StartJob(p, isPreload), LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return lazy.Value;
        }
        catch
        {
            // Lazy caches the exception; dropping the entry lets the next call retry.
            _jobs.TryRemove(KeyValuePair.Create(path, lazy));
            throw;
        }
    }

    private ImageJob StartJob(string path, bool isPreload)
    {
        var composite = new Composite(new FileInfo(path));
        var cancellation = new CancellationTokenSource();
        Interlocked.Increment(ref _jobsStarted);

        if (!isPreload)
            return new ImageJob(composite, Task.Run(() => LoadAsync(composite, cancellation.Token), CancellationToken.None), cancellation);

        var start = _preloadTaskFactory.StartNew(() => LoadAsync(composite, cancellation.Token), CancellationToken.None);

        return new ImageJob(composite, start.Unwrap(), cancellation, start);
    }

    private bool TryGetStarted(string path, [NotNullWhen(true)] out ImageJob? job)
    {
        if (_jobs.TryGetValue(path, out var lazy) && lazy.IsValueCreated)
        {
            job = lazy.Value;
            return true;
        }

        job = null;
        return false;
    }
}