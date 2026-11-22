using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;
using Lyra.Imaging.Content.Variants;

namespace Lyra.Imaging.Loading;

/// <summary>When work that is not on screen steps aside for the image that is.</summary>
internal static class ForegroundYieldRules
{
    /// <summary>Ordinary images load within this, so browsing them never makes other loads wait.</summary>
    public const double YieldAfterMs = 500;

    /// <summary>Whether the image on screen, or a rendition of it, is still on its way.</summary>
    public static bool IsLoadingOnScreen(Composite? onScreen) =>
        onScreen is { State: CompositeState.Pending or CompositeState.Loading } || onScreen?.Content is VariantContainer { IsWaiting: true };

    public static bool ShouldYield(Composite? onScreen, Composite load, double yieldAfterMs = YieldAfterMs) =>
        onScreen is { } current
        && !ReferenceEquals(current, load)
        && (current is { State: CompositeState.Loading } && current.Timing.ElapsedMs >= yieldAfterMs
            || current.Content is VariantContainer { Waiting.ElapsedMs: var waited } && waited >= yieldAfterMs);
    
    public static bool VariantPreloadWaits(Composite owner) =>
        owner.BackgroundDecodeStart.Status is not (TaskStatus.Created or TaskStatus.WaitingToRun) && !owner.BackgroundDecodeTask.IsCompleted;
}