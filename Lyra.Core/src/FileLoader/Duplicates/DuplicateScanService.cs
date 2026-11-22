using Lyra.Common;
using Lyra.DuplicateStatusProvider;
using Lyra.FileLoader.Duplicates.Exact;
using Lyra.FileLoader.Duplicates.Perceptual;
using Lyra.FileLoader.Store;

namespace Lyra.FileLoader.Duplicates;

/// <summary>
/// Runs the duplicate-scan phases (exact: size -> content hash; perceptual: pHash) over a copy of
/// the collection, off the calling thread, and gives every file in the same cluster (exact and/or
/// perceptual edges merged) a shared GroupId. The store itself is never touched from the scan
/// thread: the result is handed back for the main thread to apply.
/// </summary>
public sealed class DuplicateScanService(IThumbnailSource thumbnails)
{
    private readonly ScanProgressTracker _tracker = new();
    private Task? _task;
    private CancellationTokenSource? _cts;
    private int _hashTolerance = PerceptualDuplicateFinder.DefaultMaxDistance;

    public IScanProgressProvider Progress => _tracker;

    /// <summary>
    /// When true, only the exact phase (size + content hash) runs and perceptual (pHash)
    /// similarity is skipped, so groups contain byte-identical files only.
    /// </summary>
    public bool ExactOnly { get; set; }

    public int HashTolerance
    {
        get => _hashTolerance;
        set => _hashTolerance = Math.Clamp(value, 1, 9);
    }

    /// <summary>Raised on the scan thread, with the groups found; also after a failed scan, with none.</summary>
    public event Action<DuplicateScanResult>? Completed;

    /// <summary>Raised on the scan thread when cancelled, with the sizes and hashes learned so far.</summary>
    public event Action<DuplicateScanResult>? Aborted;

    public bool IsScanning => _task is { IsCompleted: false };

    /// <summary>Scans a copy of <paramref name="records"/>, taken from the collection of <paramref name="generation"/>.</summary>
    public void Start(IReadOnlyList<FileRecord> records, int generation)
    {
        if (IsScanning)
            return;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        var snapshot = records.ToArray();
        var ct = _cts.Token;
        _task = Task.Run(() => RunScan(snapshot, generation, ct), ct);
    }

    /// <summary>
    /// Requests cancellation of a running scan. Returns false when there is nothing to cancel or
    /// cancellation was already requested, so a caller like Esc can fall through to its normal
    /// action instead of being swallowed by a scan that refuses to unwind.
    /// </summary>
    public bool CancelIfRunning()
    {
        if (!IsScanning || _cts is not { IsCancellationRequested: false })
            return false;

        Logger.Info("[Duplicates] Cancelling scan.");
        Cancel();
        
        _tracker.MarkAborted();
        return true;
    }

    /// <summary>Cancels any running scan and waits briefly for it to unwind before shutdown.</summary>
    public void Shutdown()
    {
        Cancel();

        try
        {
            _task?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            Logger.Warning($"[Duplicates] Scan did not stop cleanly: {ex.Message}");
        }
    }

    private void Cancel()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down
        }
    }

    private void RunScan(FileRecord[] records, int generation, CancellationToken ct)
    {
        _tracker.Start();
        var groupCount = 0;
        var cancelled = false;
        try
        {
            for (var i = 0; i < records.Length; i++)
                records[i] = records[i] with { GroupId = null };

            var exact = DuplicateFinder.Scan(records, progress: _tracker, ct);
            var perceptual = ExactOnly
                ? (IReadOnlyList<PerceptualGroup>)[]
                : new PerceptualDuplicateFinder(thumbnails).Scan(records, maxDistance: _hashTolerance, progress: _tracker, ct);

            groupCount = AssignGroups(records, exact, perceptual);
            Logger.Info($"[Duplicates] {groupCount} group(s) from {exact.Count} exact + {perceptual.Count} perceptual cluster(s).");
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            Logger.Info("[Duplicates] Scan aborted.");
        }
        catch (Exception ex)
        {
            Logger.Error($"[Duplicates] Scan failed: {ex}");
        }
        finally
        {
            var result = new DuplicateScanResult(records, generation, groupCount);
            if (cancelled)
            {
                _tracker.MarkAborted();
                Aborted?.Invoke(result);
            }
            else
            {
                _tracker.Finish();
                Completed?.Invoke(result);
            }
        }
    }

    /// <summary>
    /// Merges exact and perceptual clusters into connected components (a file that is an exact
    /// duplicate of A and perceptually similar to B lands in one group), then writes an
    /// incrementing GroupId onto every member. Returns the number of groups.
    /// </summary>
    private static int AssignGroups(FileRecord[] records, IReadOnlyList<DuplicateGroup> exact, IReadOnlyList<PerceptualGroup> perceptual)
    {
        var indexOf = new Dictionary<string, int>(PathComparer.CommonPathComparer);
        var paths = new List<string>();

        int Index(string path)
        {
            if (indexOf.TryGetValue(path, out var existing))
                return existing;

            var i = paths.Count;
            indexOf[path] = i;
            paths.Add(path);
            return i;
        }

        var clusters = new List<List<int>>();
        foreach (var g in exact)
            clusters.Add(g.Files.Select(f => Index(f.Path)).ToList());

        foreach (var g in perceptual)
            clusters.Add(g.Files.Select(f => Index(f.Path)).ToList());

        var uf = new UnionFind(paths.Count);
        foreach (var cluster in clusters)
            for (var k = 1; k < cluster.Count; k++)
                uf.Union(cluster[0], cluster[k]);

        // Every path here came from a cluster of 2+, so every component is a real group.
        var rootToGroup = new Dictionary<int, int>();
        var groupOf = new Dictionary<string, int>(PathComparer.CommonPathComparer);
        var nextId = 1;
        for (var i = 0; i < paths.Count; i++)
        {
            var root = uf.Find(i);
            if (!rootToGroup.TryGetValue(root, out var gid))
                rootToGroup[root] = gid = nextId++;

            groupOf[paths[i]] = gid;
        }

        for (var i = 0; i < records.Length; i++)
        {
            if (groupOf.TryGetValue(records[i].Path, out var gid))
                records[i] = records[i] with { GroupId = gid };
        }

        return rootToGroup.Count;
    }
}

/// <summary>
/// What a scan learned, on its own copy of the records: sizes and hashes, and group ids when it finished.
/// <see cref="Generation"/> says which collection it was taken from.
/// </summary>
public sealed record DuplicateScanResult(IReadOnlyList<FileRecord> Records, int Generation, int GroupCount);
