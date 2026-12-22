using System.Collections.Concurrent;
using Lyra.Common;
using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;
using Lyra.Imaging.Decoding.Decoders;
using Lyra.Imaging.Decoding.Support;
using Lyra.Imaging.Interop;
using Lyra.Imaging.Loading;
using Lyra.Imaging.Tests.Support;
using Xunit;

namespace Lyra.Imaging.Tests.Loading;

[Collection(nameof(ScratchSession))]
public class DecoderPrewarmTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static readonly Lazy<bool> BasisReady = new(() => NativeWrapper.TryLoad("libbasis_native", typeof(BasisNative).Assembly));
    private static readonly Lazy<bool> ExrReady = new(() => NativeWrapper.TryLoad("libexr_native", typeof(ExrDecoder).Assembly));
    private static readonly Lazy<bool> TiffReady = new(() => NativeWrapper.TryLoad("libtiff_native", typeof(TiffNative).Assembly,
        () => TiffNative.DescribeDirectories("lyra-absent.tif", IntPtr.Zero, 0)));

    public static TheoryData<WarmTarget> Targets => new(Enum.GetValues<WarmTarget>());

    [Theory]
    [MemberData(nameof(Targets))]
    public void EverySample_DecodesThroughItsDecoder(WarmTarget target)
    {
        var available = target switch
        {
            WarmTarget.Avif or WarmTarget.Heic => Libheif.Ready,
            WarmTarget.Basis => BasisReady.Value,
            WarmTarget.Exr => ExrReady.Value,
            WarmTarget.Tiff => TiffReady.Value,
            _ => true
        };
        Assert.SkipUnless(available, $"What reads {target} is not available on this machine.");

        DecoderPrewarm.Warm(target, TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void EveryTargetButBasis_HasASample(WarmTarget target)
    {
        if (target == WarmTarget.Basis)
            return;

        Assert.NotEmpty(DecoderPrewarm.ReadSample(target));
    }

    [Theory]
    [InlineData(ImageFormatType.Svg, "/x/a.svg", WarmTarget.Svg)]
    [InlineData(ImageFormatType.Heif, "/x/a.heic", WarmTarget.Heic)]
    [InlineData(ImageFormatType.Heif, "/x/a.AVIF", WarmTarget.Avif)]
    [InlineData(ImageFormatType.Ktx, "/x/a.ktx2", WarmTarget.Basis)]
    [InlineData(ImageFormatType.Ktx, "/x/a.ktx", null)]
    [InlineData(ImageFormatType.Psb, "/x/a.psb", WarmTarget.Psd)]
    [InlineData(ImageFormatType.Jpeg, "/x/a.jpg", null)]
    [InlineData(ImageFormatType.Jxl, "/x/a.jxl", null)]
    public void Formats_MapToWhatTheyWarm(ImageFormatType format, string path, WarmTarget? expected)
    {
        Assert.Equal(expected, WarmTargets.For(format, path));
    }

    [Fact]
    public void Targets_AreWarmedOnce_MostWorthItFirst()
    {
        var warmed = new ConcurrentQueue<WarmTarget>();
        using var prewarm = new DecoderPrewarm(() => false, (t, _) => warmed.Enqueue(t));

        prewarm.Request(new HashSet<WarmTarget> { WarmTarget.Tiff, WarmTarget.Svg });
        Assert.True(prewarm.WaitIdle(Patience));

        prewarm.Request(new HashSet<WarmTarget> { WarmTarget.Svg, WarmTarget.Hdr });
        Assert.True(prewarm.WaitIdle(Patience));

        Assert.Equal([WarmTarget.Svg, WarmTarget.Tiff, WarmTarget.Hdr], warmed);
    }

    [Fact]
    public void NothingIsWarmed_WhileTheImageOnScreenLoads()
    {
        var busy = true;
        var warmed = new ConcurrentQueue<WarmTarget>();
        using var prewarm = new DecoderPrewarm(() => Volatile.Read(ref busy), (t, _) => warmed.Enqueue(t));

        prewarm.Request(new HashSet<WarmTarget> { WarmTarget.Svg });

        Assert.False(prewarm.WaitIdle(TimeSpan.FromMilliseconds(200)));
        Assert.Empty(warmed);

        Volatile.Write(ref busy, false);

        Assert.True(prewarm.WaitIdle(Patience));
        Assert.Equal([WarmTarget.Svg], warmed);
    }

    [Fact]
    public void ANewRequest_ReplacesTheRunStillWaiting()
    {
        var busy = true;
        var warmed = new ConcurrentQueue<WarmTarget>();
        using var prewarm = new DecoderPrewarm(() => Volatile.Read(ref busy), (t, _) => warmed.Enqueue(t));

        prewarm.Request(new HashSet<WarmTarget> { WarmTarget.Svg, WarmTarget.Psd });
        prewarm.Request(new HashSet<WarmTarget> { WarmTarget.Hdr });
        Volatile.Write(ref busy, false);

        Assert.True(prewarm.WaitIdle(Patience));
        Assert.Equal([WarmTarget.Hdr], warmed);
    }

    [Fact]
    public void AWarmCancelledPartWay_IsTriedAgain()
    {
        using var started = new ManualResetEventSlim();
        var warmed = new ConcurrentQueue<WarmTarget>();
        var attempts = 0;

        using var prewarm = new DecoderPrewarm(() => false, (t, ct) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                started.Set();
                ct.WaitHandle.WaitOne(Patience);
                ct.ThrowIfCancellationRequested();
            }

            warmed.Enqueue(t);
        });

        prewarm.Request(new HashSet<WarmTarget> { WarmTarget.Svg });
        Assert.True(started.Wait(Patience, TestContext.Current.CancellationToken));

        prewarm.Request(new HashSet<WarmTarget> { WarmTarget.Svg });

        Assert.True(prewarm.WaitIdle(Patience));
        Assert.Equal([WarmTarget.Svg], warmed);
    }

    [Fact]
    public void AFailure_IsSwallowed_TheRestStillWarm_AndItIsNotRetried()
    {
        var calls = new ConcurrentQueue<WarmTarget>();
        using var prewarm = new DecoderPrewarm(() => false, (t, _) =>
        {
            calls.Enqueue(t);
            if (t == WarmTarget.Svg)
                throw new InvalidOperationException("broken sample");
        });

        prewarm.Request(new HashSet<WarmTarget> { WarmTarget.Svg, WarmTarget.Psd });
        Assert.True(prewarm.WaitIdle(Patience));

        prewarm.Request(new HashSet<WarmTarget> { WarmTarget.Svg });
        Assert.True(prewarm.WaitIdle(Patience));

        Assert.Equal([WarmTarget.Svg, WarmTarget.Psd], calls);
    }

    [Fact]
    public void AfterDispose_NothingIsWarmed()
    {
        var warmed = new ConcurrentQueue<WarmTarget>();
        var prewarm = new DecoderPrewarm(() => false, (t, _) => warmed.Enqueue(t));

        prewarm.Dispose();
        prewarm.Request(new HashSet<WarmTarget> { WarmTarget.Svg });

        Assert.True(prewarm.WaitIdle(Patience));
        Assert.Empty(warmed);
    }

    [Theory]
    [InlineData(CompositeState.Pending, true)]
    [InlineData(CompositeState.Loading, true)]
    [InlineData(CompositeState.Ready, false)]
    [InlineData(CompositeState.Complete, false)]
    [InlineData(CompositeState.Failed, false)]
    public void APrewarmWaits_OnlyWhileTheImageOnScreenIsOnItsWay(CompositeState state, bool waits)
    {
        using var composite = new Composite(new FileInfo("/x/on-screen.png"));
        composite.MoveTo(state);

        Assert.Equal(waits, ForegroundYieldRules.IsLoadingOnScreen(composite));
    }

    [Fact]
    public void WithNothingOnScreen_APrewarmDoesNotWait()
    {
        Assert.False(ForegroundYieldRules.IsLoadingOnScreen(null));
    }
}
