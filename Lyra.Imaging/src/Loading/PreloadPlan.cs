using Lyra.Common;

namespace Lyra.Imaging.Loading;

/// <summary>
/// Which neighbours to preload, and in what order: only those the budget would keep once decoded,
/// so nothing is decoded just to be evicted, and the nearest first, ahead before behind.
/// </summary>
internal static class PreloadPlan
{
    /// <param name="Offset">Steps from the image on screen; negative before it.</param>
    /// <param name="Bytes">Decoded size, measured or remembered; null or zero when not known.</param>
    /// <param name="Started">Has a job already, decoded or on its way.</param>
    internal readonly record struct Entry(string Path, int Offset, long? Bytes, bool Started);

    /// <param name="Queue">Not started and worth starting, in the order to queue them.</param>
    /// <param name="Withheld">What the budget would evict as soon as it was decoded.</param>
    internal sealed record Plan(IReadOnlyList<string> Queue, IReadOnlyList<string> Withheld);

    /// <param name="onScreenBytes">Null while the image on screen has no known size.</param>
    /// <param name="travel">+1 moving forward, -1 back.</param>
    public static Plan Make(IReadOnlyList<Entry> entries, long budgetBytes, long? onScreenBytes, int travel)
    {
        // Without a single measured size there is nothing to weigh; preload as before, nearest first.
        if (Typical(entries, onScreenBytes) is not { } typical)
            return new Plan(Nearest(entries.Where(entry => !entry.Started), travel), []);

        var candidates = entries.Select(entry => new Eviction.Candidate(
            entry.Path,
            Math.Abs(entry.Offset),
            entry.Bytes is > 0 and var bytes ? bytes : typical,
            Behind: Math.Sign(entry.Offset) == -Math.Sign(travel)));

        var left = budgetBytes - (onScreenBytes is > 0 and var shown ? shown : onScreenBytes is null ? typical : 0);
        var kept = new HashSet<string>(PathComparer.CommonPathComparer);
        var withheld = new List<string>();

        // The budget evicts from the far end until what is left fits, so it keeps the longest run that fits.
        foreach (var candidate in Eviction.KeepOrder(candidates))
        {
            if (withheld.Count == 0 && candidate.Bytes <= left)
            {
                kept.Add(candidate.Path);
                left -= candidate.Bytes;
            }
            else
            {
                withheld.Add(candidate.Path);
            }
        }

        return new Plan(Nearest(entries.Where(entry => !entry.Started && kept.Contains(entry.Path)), travel), withheld);
    }

    private static List<string> Nearest(IEnumerable<Entry> entries, int travel)
        => entries
            .OrderBy(entry => Math.Abs(entry.Offset))
            .ThenBy(entry => Math.Sign(entry.Offset) == -Math.Sign(travel))
            .Select(entry => entry.Path)
            .ToList();

    private static long? Typical(IReadOnlyList<Entry> entries, long? onScreenBytes)
    {
        var known = entries.Where(entry => entry.Bytes is > 0).Select(entry => entry.Bytes!.Value).ToList();

        if (onScreenBytes is > 0)
            known.Add(onScreenBytes.Value);

        if (known.Count == 0)
            return null;

        known.Sort();
        return known[known.Count / 2];
    }
}