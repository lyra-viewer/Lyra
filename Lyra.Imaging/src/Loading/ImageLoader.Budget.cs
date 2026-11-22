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

    private void EnforceBudgetAfterDecode() => EnforceBudget(_keepWindow);

    /// <summary>Evicts until the cache fits <see cref="CacheBudget"/>. The image on screen is never evicted, however large.</summary>
    private void EnforceBudget(string[] keep)
    {
        var resident = ResidentBytes();
        if (resident <= CacheBudget.Bytes)
            return;

        foreach (var candidate in Eviction.Order(EvictionCandidates(keep)))
        {
            if (resident <= CacheBudget.Bytes)
                return;

            Remove(candidate.Path, "Budget");
            resident -= candidate.Bytes;

            Logger.Debug(typeof(ImageLoader), $"Evicted {Path.GetFileName(candidate.Path)} " +
                                              $"({candidate.Bytes / 1024 / 1024} MB, {candidate.Distance} away) to stay in budget."
            );
        }
    }

    private List<Eviction.Candidate> EvictionCandidates(string[] keep)
    {
        var onScreen = _onScreen.Composite;
        var centre = Eviction.Centre(keep, onScreen?.FileInfo.FullName);

        var candidates = new List<Eviction.Candidate>();
        for (var index = 0; index < keep.Length; index++)
        {
            if (!TryGetStarted(keep[index], out var job) || ReferenceEquals(job.Composite, onScreen))
                continue;

            var bytes = SafeByteSize(job.Composite);
            if (bytes > 0)
                candidates.Add(new Eviction.Candidate(keep[index], Math.Abs(index - centre), bytes));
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