using Lyra.Common;
using Lyra.Imaging.Content;

namespace Lyra.Imaging.Loading;

internal sealed partial class ImageLoader
{
    public long ResidentBytes()
    {
        var total = 0L;

        foreach (var lazy in _jobs.Values)
        {
            if (lazy.IsValueCreated)
                total += SafeByteSize(lazy.Value.Composite);
        }

        return total;
    }

    private void EnforceBudgetAfterDecode() => EnforceBudget();

    /// <summary>
    /// Evicts until the cache fits the budget. The image on screen is never evicted, however large.
    /// Weighed and applied under the gate, against the window and the image on screen as they are now.
    /// </summary>
    private void EnforceBudget()
    {
        lock (_budgetGate)
        {
            var resident = ResidentBytes();
            if (resident <= _budgetBytes)
                return;

            var jobs = new Dictionary<string, Lazy<ImageJob>>(PathComparer.CommonPathComparer);

            foreach (var candidate in Eviction.Order(EvictionCandidates(_keepWindow, jobs)))
            {
                if (resident <= _budgetBytes)
                    return;

                if (!RemoveExactly(candidate.Path, jobs[candidate.Path], "Budget"))
                    continue;

                resident -= candidate.Bytes;
                Interlocked.Increment(ref _budgetEvictions);

                Logger.Debug(typeof(ImageLoader), $"Evicted {Path.GetFileName(candidate.Path)} " +
                                                  $"({candidate.Bytes / 1024 / 1024} MB, {candidate.Distance} away) to stay in budget."
                );
            }
        }
    }

    private List<Eviction.Candidate> EvictionCandidates(string[] keep, Dictionary<string, Lazy<ImageJob>> jobs)
    {
        var onScreen = _onScreen.Composite;
        var centre = Eviction.Centre(keep, onScreen?.FileInfo.FullName);
        var travel = Eviction.Travel(keep, centre, _previousPath);

        var candidates = new List<Eviction.Candidate>();
        for (var index = 0; index < keep.Length; index++)
        {
            if (!_jobs.TryGetValue(keep[index], out var lazy) || !lazy.IsValueCreated || ReferenceEquals(lazy.Value.Composite, onScreen))
                continue;

            var bytes = SafeByteSize(lazy.Value.Composite);
            if (bytes > 0 && jobs.TryAdd(keep[index], lazy))
                candidates.Add(new Eviction.Candidate(keep[index], Math.Abs(index - centre), bytes, Behind: Math.Sign(index - centre) == -travel));
        }

        return candidates;
    }

    /// <summary>Zero for a composite disposed on another thread mid-measurement.</summary>
    private static long SafeByteSize(Composite composite)
    {
        try
        {
            return composite.Content?.ByteSize ?? 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }
}