using System.Collections.Concurrent;
using Lyra.Common;
using Lyra.Common.Estimation;

namespace Lyra.Imaging.Loading;

/// <summary>Whether a file is cheap enough to fetch before it is asked for.</summary>
internal sealed class PreloadCost
{
    private const double TransferCeilingMs = 10_000;
    private const long UnmeasuredSourceCeilingBytes = 256L * 1024 * 1024;

    private readonly ConcurrentDictionary<string, byte> _skipsReported = new(PathComparer.CommonPathComparer);

    public static bool IsAffordable(long fileBytes, TransferEstimate? estimate, out double expectedMs)
    {
        if (estimate is { } source)
        {
            expectedMs = source.MsFor(fileBytes);
            return expectedMs <= TransferCeilingMs;
        }

        expectedMs = 0;
        return fileBytes <= UnmeasuredSourceCeilingBytes;
    }

    public bool IsAffordable(string path)
    {
        long fileBytes;
        try
        {
            fileBytes = new FileInfo(path).Length;
        }
        catch (Exception ex)
        {
            Logger.Debug(typeof(PreloadCost), $"Could not size {path} for preload: {ex.Message}");
            return true;
        }

        var estimate = SourceThroughputEstimator.EstimateTransfer(path);
        if (IsAffordable(fileBytes, estimate, out var expectedMs))
            return true;

        if (_skipsReported.TryAdd(path, 0))
            ReportSkip(path, fileBytes, estimate, expectedMs);

        return false;
    }

    private static void ReportSkip(string path, long fileBytes, TransferEstimate? estimate, double expectedMs)
    {
        var name = Path.GetFileName(path);
        var megabytes = fileBytes / (1024 * 1024);

        Logger.Debug(typeof(PreloadCost), estimate is null
            ? $"Not preloading {name}: {megabytes} MB from a source whose speed is not known yet. It loads when opened."
            : $"Not preloading {name}: {megabytes} MB would take about {expectedMs / 1000:F0}s to fetch. It loads when opened."
        );
    }
}