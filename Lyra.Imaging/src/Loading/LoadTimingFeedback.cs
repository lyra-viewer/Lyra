using Lyra.Common.Estimation;
using Lyra.Imaging.Content;

namespace Lyra.Imaging.Loading;

/// <summary>Keeps a load's decode estimate current, and feeds what the load measured back to the estimators.</summary>
internal sealed class LoadTimingFeedback
{
    private readonly Composite _composite;
    private readonly long? _fileSize;
    private string _extension;

    private LoadTimingFeedback(Composite composite)
    {
        _composite = composite;
        _fileSize = composite.FileSizeBytes;
        _extension = composite.FileInfo.Extension;
    }

    public static LoadTimingFeedback Attach(Composite composite)
    {
        var feedback = new LoadTimingFeedback(composite);

        feedback.Estimate(pixels: null);
        composite.Timing.TransferBytesTotal = feedback._fileSize ?? 0;

        composite.Completed += feedback.OnCompleted;
        composite.PixelCountReported += feedback.OnPixelCountReported;

        return feedback;
    }

    /// <summary>The file turned out to be another format than its name says.</summary>
    public void DecodeAs(string extension)
    {
        _extension = extension;
        Estimate(pixels: null);
    }

    private void Estimate(long? pixels)
    {
        var estimate = _fileSize is { } bytes
            ? DecodeTimeEstimator.EstimateDecodeTime(_extension, bytes, pixels)
            : LoadEstimate.None;

        _composite.Timing.DecodeEstimateMs = estimate.Ms;
    }

    private void OnPixelCountReported(Composite composite)
    {
        Estimate(composite.PixelCount);
        composite.SignalProgress();
    }

    private void OnCompleted(Composite composite)
    {
        if (_fileSize is { } bytes && composite.Timing.DecodeMs is { } decodeMs)
            DecodeTimeEstimator.RecordDecodeTime(_extension, bytes, PixelsOf(composite), decodeMs);

        if (composite.Timing.TransferMs is { } transferMs)
            SourceThroughputEstimator.RecordTransfer(composite.FileInfo.FullName, composite.Timing.TransferBytesRead, transferMs);

        composite.PixelCountReported -= OnPixelCountReported;
        composite.Completed -= OnCompleted;
    }

    private static long? PixelsOf(Composite composite)
    {
        if (composite.PixelCount is { } reported)
            return reported;

        var width = (long)composite.LogicalWidth;
        var height = (long)composite.LogicalHeight;

        return width > 0 && height > 0 ? width * height : null;
    }
}