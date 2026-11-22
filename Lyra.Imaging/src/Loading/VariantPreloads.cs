using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;
using Lyra.Imaging.Content.Variants;

namespace Lyra.Imaging.Loading;

internal sealed class VariantPreloads(Composite owner, PreloadTaskScheduler scheduler, Func<long> residentBytes, long budgetBytes) : IVariantPreloadHost
{
    private readonly TaskFactory _aheadOfFilePreloads = new(scheduler.Ahead);

    public bool MayPreload => owner.IsCurrent && owner.State != CompositeState.Disposed;

    public bool HasRoomFor(long bytes) => residentBytes() + bytes <= budgetBytes;

    public Task Queue(Action work) => _aheadOfFilePreloads.StartNew(work, CancellationToken.None);

    public bool Promote(Task start) => scheduler.Promote(start);

    public IDisposable EnterPreload(string name, Func<bool> stillAhead) =>
        ForegroundYield.EnterLoad(name, () => stillAhead() && ForegroundYieldRules.VariantPreloadWaits(owner), _ => { });

    public void WaitTurn(CancellationToken ct) => ForegroundYield.WaitForForeground(ct);
}
