using Lyra.Common;
using Lyra.Imaging.Content.Status;

namespace Lyra.Imaging.Loading;

internal sealed partial class ImageLoader
{
    private IReadOnlyList<string> PlanPreloads(string[] paths)
    {
        var onScreen = _onScreen.Composite;
        var onScreenPath = onScreen?.FileInfo.FullName;
        var centre = Eviction.Centre(paths, onScreenPath);
        var travel = Eviction.Travel(paths, centre, _previousPath);

        var offsets = new Dictionary<string, int>(PathComparer.CommonPathComparer);
        var keep = _keepWindow;
        
        if (onScreenPath is not null && Array.FindIndex(keep, path => PathComparer.Equals(path, onScreenPath)) is >= 0 and var keepCentre)
        {
            for (var index = 0; index < keep.Length; index++)
            {
                if (_jobs.ContainsKey(keep[index]))
                    offsets[keep[index]] = index - keepCentre;
            }
        }

        for (var index = 0; index < paths.Length; index++)
            offsets[paths[index]] = index - centre;

        var entries = new List<PreloadPlan.Entry>(offsets.Count);
        foreach (var (path, offset) in offsets)
        {
            if (onScreenPath is not null && PathComparer.Equals(path, onScreenPath))
                continue;

            var started = TryGetStarted(path, out var job);
            entries.Add(new PreloadPlan.Entry(path, offset, KnownSize(path, job), started));
        }

        long? onScreenBytes = onScreen is null ? 0 : KnownSize(onScreenPath!, TryGetStarted(onScreenPath!, out var shown) ? shown : null);

        var plan = PreloadPlan.Make(entries, _budgetBytes, onScreenBytes, travel);
        DropQueued(plan.Withheld);

        return plan.Queue;
    }

    private long? KnownSize(string path, ImageJob? job)
    {
        if (job is not null && SafeByteSize(job.Composite) is > 0 and var measured)
            return measured;

        return _decodedBytes.TryGetValue(path, out var remembered) ? remembered : null;
    }

    private void DropQueued(IReadOnlyList<string> withheld)
    {
        if (withheld.Count == 0)
            return;

        lock (_budgetGate)
        {
            foreach (var path in withheld)
            {
                if (_jobs.TryGetValue(path, out var lazy) && lazy.IsValueCreated
                                                          && lazy.Value is { PreloadStart: not null, Composite: { State: CompositeState.Pending } composite }
                                                          && !ReferenceEquals(composite, _onScreen.Composite))
                {
                    RemoveExactly(path, lazy, "Not worth preloading");
                }
            }
        }
    }
}