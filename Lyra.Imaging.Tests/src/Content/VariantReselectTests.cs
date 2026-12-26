using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Variants;
using Xunit;

namespace Lyra.Imaging.Tests.Content;

/// <summary>A decode that was given up on must not answer for a newer request for the same rendition.</summary>
public class VariantReselectTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private sealed class FakeContent : ICompositeContent
    {
        private volatile bool _disposed;

        public bool IsDisposed => _disposed;
        public bool IsResolutionIndependent => false;
        public float? DecodedWidth => 10;
        public float? DecodedHeight => 10;
        public long ByteSize => 64;
        public void Dispose() => _disposed = true;
    }

    /// <summary>One held decode. Like a native decoder, it does not notice being cancelled.</summary>
    private sealed class Call(int index)
    {
        public int Index => index;
        public FakeContent Content { get; } = new();
        public Exception? Error { get; set; }
        public ManualResetEventSlim Release { get; } = new(false);
    }

    private sealed class Provider : IVariantProvider
    {
        private readonly List<Call> _calls = [];

        public ICompositeContent Decode(int index, CancellationToken ct)
        {
            var call = new Call(index);
            lock (_calls)
                _calls.Add(call);

            call.Release.Wait(Patience, CancellationToken.None);
            return call.Error is { } error ? throw error : call.Content;
        }

        /// <summary>The <paramref name="nth"/> decode of a rendition, once it has started.</summary>
        public Call Started(int index, int nth)
        {
            Call? found = null;
            WaitFor(() =>
            {
                lock (_calls)
                    found = _calls.Where(call => call.Index == index).ElementAtOrDefault(nth);
                    
                return found is not null;
            });
            return found!;
        }
    }

    private static VariantContainer Container(Provider provider) =>
        new([.. Enumerable.Range(0, 3).Select(i => new ImageVariant($"{i}", 0, 0, "", 64))], 0, new FakeContent(), provider, 1 << 20);

    private static void WaitFor(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, Patience), "the condition never held");

    [Fact]
    public void AskingAgain_IsNotAnsweredByTheAbandonedDecode()
    {
        var provider = new Provider();
        using var set = Container(provider);
        var failures = 0;
        set.VariantFailed += _ => Interlocked.Increment(ref failures);

        Assert.True(set.Select(1));
        var abandoned = provider.Started(1, nth: 0);
        Assert.True(set.Select(2));
        var passedOver = provider.Started(2, nth: 0);
        Assert.True(set.Select(1));
        var wanted = provider.Started(1, nth: 1);

        abandoned.Release.Set();
        passedOver.Release.Set();
        WaitFor(() => abandoned.Content.IsDisposed && passedOver.Content.IsDisposed);

        Assert.True(set.IsWaiting);
        Assert.Equal(1, set.ActiveIndex);

        wanted.Release.Set();
        WaitFor(() => !set.IsWaiting);

        Assert.Equal(1, set.ShownIndex);
        Assert.Equal(1, set.ActiveIndex);
        Assert.False(wanted.Content.IsDisposed);
        Assert.Equal(0, Volatile.Read(ref failures));
    }

    [Fact]
    public void AnAbandonedDecodeThatFails_IsNotReportedAgainstTheNewRequest()
    {
        var provider = new Provider();
        using var set = Container(provider);

        Assert.True(set.Select(1));
        var abandoned = provider.Started(1, nth: 0);
        Assert.True(set.Select(2));
        Assert.True(set.Select(1));
        var wanted = provider.Started(1, nth: 1);

        abandoned.Error = new InvalidDataException("cut short");
        abandoned.Release.Set();
        Thread.Sleep(150);

        Assert.True(set.IsWaiting);
        Assert.Null(set.FailureOf(1));

        wanted.Release.Set();
        WaitFor(() => !set.IsWaiting);

        Assert.Equal(1, set.ShownIndex);
        provider.Started(2, nth: 0).Release.Set();
    }

    [Fact]
    public void ADisposedContainer_IsNoLongerWaiting()
    {
        var provider = new Provider();
        var set = Container(provider);

        Assert.True(set.Select(1));
        var call = provider.Started(1, nth: 0);
        set.Dispose();

        Assert.False(set.IsWaiting);
        call.Release.Set();
        WaitFor(() => call.Content.IsDisposed);
    }
}
