using Lyra.Common;

namespace Lyra.Imaging.Loading;

/// <summary>Which cached images go first when the cache is over budget.</summary>
internal static class Eviction
{
    /// <summary>One cached image the budget could reclaim, and what reclaiming it would cost.</summary>
    internal readonly record struct Candidate(string Path, int Distance, long Bytes);

    /// <summary>Where in the keep window the current image sits - the point distances are measured from.</summary>
    public static int Centre(string[] keep, string? currentPath)
    {
        if (currentPath is null)
            return keep.Length / 2;

        var index = Array.FindIndex(keep, path => PathComparer.Equals(path, currentPath));

        return index >= 0 ? index : keep.Length / 2;
    }

    /// <summary>Big and far goes first, small and near last.</summary>
    public static IReadOnlyList<Candidate> Order(IReadOnlyList<Candidate> candidates)
        => candidates
            .OrderByDescending(c => c.Bytes * (c.Distance + 1L))
            .ThenByDescending(c => c.Distance)
            .ToList();
}