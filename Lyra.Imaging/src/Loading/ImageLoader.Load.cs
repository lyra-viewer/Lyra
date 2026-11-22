using Lyra.Common;
using Lyra.Common.SystemExtensions;
using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;
using Lyra.Imaging.Content.Tiling;
using Lyra.Imaging.Content.Variants;
using Lyra.Imaging.Detection;

namespace Lyra.Imaging.Loading;

internal sealed partial class ImageLoader
{
    private async Task LoadAsync(Composite composite, CancellationToken ct)
    {
        composite.ImageFormatType = ImageFormat.GetImageFormat(composite.FileInfo.Extension);
        var timing = LoadTimingFeedback.Attach(composite);

        using var yielding = ForegroundYield.EnterLoad(
            composite.FileInfo.Name,
            () => ForegroundYieldRules.ShouldYield(_onScreen.Composite, composite),
            composite.Timing.AddPause
        );

        try
        {
            ForegroundYield.WaitForForeground(ct);

            DetectFormat(composite, timing);
            var decoder = DecoderManager.GetDecoder(composite.ImageFormatType);

            if (!composite.TryTransition(CompositeState.Pending, CompositeState.Loading))
                throw new OperationCanceledException($"{composite.FileInfo.Name} was {composite.State} before it began loading.");

            composite.BeginLoadTiming();
            ct.ThrowIfCancellationRequested();

            await decoder.DecodeAsync(composite, ct).ConfigureAwait(false);

            PromoteBackgroundDecodeIfOnScreen(composite);
            ct.ThrowIfCancellationRequested();

            if (composite.IsEmpty)
            {
                Fail(composite, LoadFailure.NothingDecoded);
                return;
            }

            AttachToContent(composite);
            composite.SignalReady();

            EnforceBudgetAfterDecode();
            CompleteIfFullyDecoded(composite);
        }
        catch (OperationCanceledException)
        {
            composite.TryTransition(CompositeState.Cancelled);
        }
        catch (Exception ex)
        {
            var failure = LoadFailure.From(ex, composite.FileInfo.FullName);

            if (!failure.IsExpected)
                Logger.Error(typeof(ImageLoader), $"Failed to load image {composite.FileInfo.FullName}{DecodedBy(composite)}: {ex}");

            Fail(composite, failure);
        }
    }

    private static void DetectFormat(Composite composite, LoadTimingFeedback timing)
    {
        var detection = FormatDetector.Detect(composite.FileInfo.FullName, out var head);
        composite.Head = head;

        if (!detection.IsMisnamed)
            return;

        Logger.Warning(typeof(ImageLoader), $"{composite.FileInfo.Name} reads as {detection.Format} from its contents, not as its name says; decoding it as that.");

        var namedExtension = composite.FileInfo.Extension;
        composite.ImageFormatType = detection.Format;
        composite.Warning = LoadWarning.Misnamed(namedExtension, detection.Format.Description());

        timing.DecodeAs(ImageFormat.PrimaryExtension(detection.Format) ?? namedExtension);
    }

    private void PromoteBackgroundDecodeIfOnScreen(Composite composite)
    {
        // Pairs with the barrier in Promote: either that sees the background task, or this sees IsCurrent.
        Interlocked.MemoryBarrier();

        if (composite.IsCurrent)
            _preloadScheduler.Promote(composite.BackgroundDecodeStart);
    }

    private void AttachToContent(Composite composite)
    {
        if (composite.Content is RasterLargeContent large)
        {
            large.TilesProgressChanged += _ => composite.SignalProgress();

            if (large.TileSource is LazyTileSource lazyTiles)
                lazyTiles.TileReady += _ => composite.SignalProgress();
        }

        if (composite.Content is VariantContainer variants)
        {
            variants.VariantReady += _ => composite.SignalProgress();
            variants.VariantFailed += _ => composite.SignalProgress();
            variants.AttachPreloadHost(new VariantPreloads(composite, _preloadScheduler, ResidentBytes, _budgetBytes));
        }
    }

    private void CompleteIfFullyDecoded(Composite composite)
    {
        var background = composite.BackgroundDecodeTask;
        if (!background.IsCompleted)
        {
            _ = background.ContinueWith(_ => EnforceBudgetAfterDecode(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return;
        }

        if (composite.State == CompositeState.Loading || composite.State == CompositeState.Ready && HasNoTilesPending(composite))
            composite.SignalComplete();
    }

    private static bool HasNoTilesPending(Composite composite) =>
        composite.Content is not RasterLargeContent { HasTiles: true } large || large.TilesTotal is { } total && large.TilesReady >= total;

    private static void Fail(Composite composite, LoadFailure failure)
    {
        if (failure.IsExpected)
            Logger.Warning(typeof(ImageLoader), $"{failure.Message}: {composite.FileInfo.FullName}{DecodedBy(composite)}. Detail: {failure.Detail}");

        composite.Fail(failure);
    }

    private static string DecodedBy(Composite composite) => composite.DecoderName is { } decoder ? $" ({decoder})" : string.Empty;
}