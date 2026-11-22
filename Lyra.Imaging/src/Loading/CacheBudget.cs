namespace Lyra.Imaging.Loading;

/// <summary>How much decoded pixel data the image cache may hold on this machine.</summary>
internal static class CacheBudget
{
    private const long Minimum = 1536L * 1024 * 1024;
    private const long Maximum = 8L * 1024 * 1024 * 1024;

    public static long Bytes { get; } = Compute(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    public static long Compute(long availableBytes)
        => availableBytes <= 0
            ? Minimum
            : Math.Clamp(availableBytes / 8, Minimum, Maximum);
}
