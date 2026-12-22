using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;
using Lyra.Imaging.Content.Variants;
using Lyra.Imaging.Loading;
using Lyra.Imaging.Tests.Support;
using Xunit;

namespace Lyra.Imaging.Tests.Loading;

/// <summary>A rendition asked for counts as the image on screen; one decoded ahead waits for the file to finish what it shows.</summary>
public class VariantYieldRuleTests : IDisposable
{
    private readonly TempFile _file = new([0]);
    private readonly List<Composite> _composites = [];
    private readonly ManualResetEventSlim _hold = new(false);

    public void Dispose()
    {
        _hold.Set();

        foreach (var composite in _composites)
            composite.Dispose();

        _file.Dispose();
        _hold.Dispose();
    }

    private sealed class FakeContent : ICompositeContent
    {
        public bool IsResolutionIndependent => false;
        public float? DecodedWidth => 10;
        public float? DecodedHeight => 10;
        public long ByteSize => 64;
        public void Dispose() { }
    }

    private sealed class HeldProvider(ManualResetEventSlim hold) : IVariantProvider
    {
        public ICompositeContent Decode(int index, CancellationToken ct)
        {
            hold.Wait(ct);
            return new FakeContent();
        }
    }

    private Composite Image(CompositeState state)
    {
        var composite = new Composite(new FileInfo(_file.Path));
        _composites.Add(composite);

        if (state != CompositeState.Pending)
            composite.BeginLoadTiming();

        composite.MoveTo(state);
        return composite;
    }

    private Composite ShownWithRenditions()
    {
        var composite = Image(CompositeState.Complete);
        composite.Content = new VariantContainer(
            [new ImageVariant("0", 0, 0, "", 64), new ImageVariant("1", 0, 0, "", 64)], 0, new FakeContent(), new HeldProvider(_hold), 1 << 20);

        return composite;
    }

    [Fact]
    public void ARenditionAskedFor_OnTheImageOnScreen_IsWaitedFor()
    {
        var onScreen = ShownWithRenditions();
        Assert.True(((VariantContainer)onScreen.Content!).Select(1));

        Assert.True(ForegroundYieldRules.ShouldYield(onScreen, Image(CompositeState.Loading), yieldAfterMs: 0));
    }

    [Fact]
    public void AnImageOnScreen_WithNothingAskedFor_IsNotWaitedFor()
    {
        Assert.False(ForegroundYieldRules.ShouldYield(ShownWithRenditions(), Image(CompositeState.Loading), yieldAfterMs: 0));
    }

    [Fact]
    public async Task ARenditionAhead_WaitsWhileTheFileFinishesWhatItShows()
    {
        var owner = Image(CompositeState.Ready);
        using var finish = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);

        var start = Task.Run(() =>
        {
            started.Set();
            finish.Wait(TimeSpan.FromSeconds(10));
        }, TestContext.Current.CancellationToken);

        owner.BackgroundDecodeStart = start;
        owner.BackgroundDecodeTask = start;
        Assert.True(started.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.True(ForegroundYieldRules.VariantPreloadWaits(owner));

        finish.Set();
        await start.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(ForegroundYieldRules.VariantPreloadWaits(owner));
    }

    [Fact]
    public void ARenditionAhead_DoesNotWaitForWorkStillQueuedBehindIt()
    {
        var owner = Image(CompositeState.Ready);
        var queued = new Task(() => { });

        owner.BackgroundDecodeStart = queued;
        owner.BackgroundDecodeTask = queued;

        Assert.False(ForegroundYieldRules.VariantPreloadWaits(owner));
    }
}
