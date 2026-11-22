using Lyra.Common;

namespace Lyra.Imaging.Loading;

/// <summary>Which cached images go first when the cache is over budget.</summary>
internal static class Eviction
{
    /// <summary>One cached image the budget could reclaim, and what reclaiming it would cost.</summary>
    /// <param name="Behind">On the side the viewer is moving away from.</param>
    internal readonly record struct Candidate(string Path, int Distance, long Bytes, bool Behind = false);

    /// <summary>Where in the keep window the current image sits - the point distances are measured from.</summary>
    public static int Centre(string[] keep, string? currentPath)
    {
        if (currentPath is null)
            return keep.Length / 2;

        var index = Array.FindIndex(keep, path => PathComparer.Equals(path, currentPath));

        return index >= 0 ? index : keep.Length / 2;
    }

    /// <summary>+1 when the viewer arrived from an earlier index or from outside the window, -1 from a later one.</summary>
    public static int Travel(string[] window, int centre, string? previousPath)
    {
        if (previousPath is null)
            return 1;

        var index = Array.FindIndex(window, path => PathComparer.Equals(path, previousPath));

        return index > centre ? -1 : 1;
    }

    /// <summary>Big and far goes first, small and near last; of two alike, the one behind.</summary>
    public static IReadOnlyList<Candidate> Order(IReadOnlyList<Candidate> candidates)
        => candidates
            .OrderByDescending(Score)
            .ThenByDescending(c => c.Distance)
            .ThenByDescending(c => c.Behind)
            .ToList();

    /// <summary>The reverse of <see cref="Order"/>: what the budget keeps longest comes first.</summary>
    public static IEnumerable<Candidate> KeepOrder(IEnumerable<Candidate> candidates)
        => candidates
            .OrderBy(Score)
            .ThenBy(c => c.Distance)
            .ThenBy(c => c.Behind);

    private static long Score(Candidate candidate) => candidate.Bytes * (candidate.Distance + 1L);
}