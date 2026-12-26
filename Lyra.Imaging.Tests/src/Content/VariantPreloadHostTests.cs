using System.Collections.Concurrent;
using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Variants;
using Xunit;

namespace Lyra.Imaging.Tests.Content;

/// <summary>Rendition preloads under the loader's rules: only while on screen, queued, promoted when asked for, within the cache.</summary>
public class VariantPreloadHostTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(150);

    private sealed class FakeContent : ICompositeContent
    {
        public bool IsResolutionIndependent => false;
        public float? DecodedWidth => 10;
        public float? DecodedHeight => 10;
        public long ByteSize => 64;
        public void Dispose() { }
    }

    private sealed class Provider : IVariantProvider
    {
        public ConcurrentQueue<int> Decoded { get; } = new();
        public ConcurrentQueue<int> Cancelled { get; } = new();
        public ManualResetEventSlim Release { get; } = new(true);
        public ManualResetEventSlim Started { get; } = new(false);

        public ICompositeContent Decode(int index, CancellationToken ct)
        {
            Started.Set();

            try
            {
                Release.Wait(ct);
            }
            catch (OperationCanceledException)
            {
                Cancelled.Enqueue(index);
                throw;
            }

            Decoded.Enqueue(index);
            return new FakeContent();
        }
    }

    /// <summary>Holds queued work until released, so tests decide when it runs.</summary>
    private sealed class Host : IVariantPreloadHost
    {
        private readonly ConcurrentQueue<Task> _queued = new();

        public volatile bool OnScreen = true;
        public volatile bool Room = true;
        public volatile bool HoldPromoted;
        public Action? OnRoomCheck;
        public int Queued;
        public int Promoted;

        public bool MayPreload => OnScreen;

        public bool HasRoomFor(long bytes)
        {
            OnRoomCheck?.Invoke();
            return Room;
        }

        public Task Queue(Action work)
        {
            Interlocked.Increment(ref Queued);
            var start = new Task(work);
            _queued.Enqueue(start);
            return start;
        }

        public bool Promote(Task start)
        {
            Interlocked.Increment(ref Promoted);
            return !HoldPromoted && RunIfWaiting(start);
        }

        public void RunQueued()
        {
            while (_queued.TryDequeue(out var start))
                RunIfWaiting(start);
        }

        private static bool RunIfWaiting(Task start)
        {
            try
            {
                start.Start(TaskScheduler.Default);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false; // already started
            }
        }

        public IDisposable EnterPreload(string name, Func<bool> stillAhead) => new Nothing();

        public void WaitTurn(CancellationToken ct) { }

        private sealed class Nothing : IDisposable
        {
            public void Dispose() { }
        }
    }

    private static VariantContainer Container(Provider provider, int count = 3) =>
        new([.. Enumerable.Range(0, count).Select(i => new ImageVariant($"{i}", 0, 0, "", 64))], 0, new FakeContent(), provider, 1 << 20)
        {
            PreloadsNeighbours = true
        };

    private static void WaitFor(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, Patience), "the condition never held");

    [Fact]
    public void APreload_IsQueuedOnTheHost_NotStartedDirectly()
    {
        var provider = new Provider();
        var host = new Host();
        using var set = Container(provider);

        set.AttachPreloadHost(host);
        set.StartPreloading();

        Assert.Equal(1, host.Queued);
        Thread.Sleep(Settle);
        Assert.Empty(provider.Decoded);

        host.RunQueued();
        WaitFor(() => provider.Decoded.Contains(1));
    }

    [Fact]
    public void AFileOffScreen_PreloadsNothing_UntilItIsBack()
    {
        var provider = new Provider();
        var host = new Host { OnScreen = false };
        using var set = Container(provider);

        set.AttachPreloadHost(host);
        set.StartPreloading();
        Assert.Equal(0, host.Queued);

        host.OnScreen = true;
        set.ResumePreloading();
        host.RunQueued();

        WaitFor(() => provider.Decoded.Contains(1));
    }

    [Fact]
    public void LeavingTheScreen_DropsThePreloadInHand()
    {
        var provider = new Provider();
        provider.Release.Reset();
        var host = new Host();
        using var set = Container(provider);

        set.AttachPreloadHost(host);
        set.StartPreloading();
        host.RunQueued();
        Assert.True(provider.Started.Wait(Patience, TestContext.Current.CancellationToken));

        host.OnScreen = false;
        set.PausePreloading();

        WaitFor(() => provider.Cancelled.Contains(1));
        Thread.Sleep(Settle);
        Assert.Equal(1, host.Queued); // and nothing new after it
    }

    [Fact]
    public void AskingForTheQueuedPreload_StartsItAtOnce()
    {
        var provider = new Provider();
        var host = new Host();
        using var set = Container(provider);

        set.AttachPreloadHost(host);
        set.StartPreloading();

        Assert.True(set.Select(1));
        Assert.Equal(1, host.Promoted);

        WaitFor(() => !set.IsWaiting);
        Assert.Equal(1, set.ShownIndex);
        Assert.Equal([1], provider.Decoded);
    }

    [Fact]
    public void LeavingTheScreen_KeepsAPreloadThatWasAskedFor()
    {
        var provider = new Provider();
        provider.Release.Reset();
        var host = new Host();
        using var set = Container(provider);

        set.AttachPreloadHost(host);
        set.StartPreloading();
        host.RunQueued();
        Assert.True(provider.Started.Wait(Patience, TestContext.Current.CancellationToken));
        Assert.True(set.Select(1));

        host.OnScreen = false;
        set.PausePreloading();
        provider.Release.Set();

        WaitFor(() => !set.IsWaiting);
        Assert.Equal(1, set.ShownIndex);
        Assert.Empty(provider.Cancelled);
    }

    [Fact]
    public void LeavingTheScreen_BeforeTheAskedForPreloadStarts_DoesNotStrandIt()
    {
        var provider = new Provider();
        var host = new Host { HoldPromoted = true };
        using var set = Container(provider);

        set.AttachPreloadHost(host);
        set.StartPreloading();
        Assert.True(set.Select(1));

        host.OnScreen = false;
        set.PausePreloading();
        host.RunQueued();

        WaitFor(() => !set.IsWaiting);
        Assert.Equal(1, set.ShownIndex);
    }

    [Fact]
    public void WithoutRoomInTheCache_ThePreloadIsLetGo()
    {
        var provider = new Provider();
        var host = new Host { Room = false };
        using var set = Container(provider);

        set.AttachPreloadHost(host);
        set.StartPreloading();
        host.RunQueued();

        Thread.Sleep(Settle);
        Assert.Empty(provider.Decoded);

        // Moving on tries again, now that there is room.
        host.Room = true;
        Assert.True(set.Select(2));
        WaitFor(() => !set.IsWaiting);
        host.RunQueued();

        WaitFor(() => provider.Decoded.Contains(1));
    }

    [Fact]
    public void AskedForJustAsItIsLetGoForWantOfRoom_ItIsStillDecoded()
    {
        var provider = new Provider();
        var host = new Host { Room = false };
        using var set = Container(provider);
        using var asked = new ManualResetEventSlim(false);

        // The request lands between the preload's room check and its letting go.
        host.OnRoomCheck = () =>
        {
            set.Select(1);
            asked.Set();
        };

        set.AttachPreloadHost(host);
        set.StartPreloading();
        host.RunQueued();

        Assert.True(asked.Wait(Patience, TestContext.Current.CancellationToken));
        WaitFor(() => !set.IsWaiting);
        Assert.Equal(1, set.ShownIndex);
        Assert.Equal([1], provider.Decoded);
    }

    [Fact]
    public void APreloadStillQueued_WhenTheContainerGoes_NeverTouchesTheProvider()
    {
        var provider = new Provider();
        var host = new Host();
        var set = Container(provider);

        set.AttachPreloadHost(host);
        set.StartPreloading();
        set.Dispose();

        host.RunQueued();
        Thread.Sleep(Settle);

        Assert.Empty(provider.Decoded);
        Assert.Empty(provider.Cancelled);
    }
}