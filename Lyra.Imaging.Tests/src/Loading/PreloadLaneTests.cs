using System.Collections.Concurrent;
using Lyra.Imaging.Loading;
using Xunit;

namespace Lyra.Imaging.Tests.Loading;

/// <summary>One set of preload workers: renditions beside the one on screen go ahead of neighboring files.</summary>
public class PreloadLaneTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TheAheadLane_IsTakenBeforeFilesQueuedEarlier()
    {
        using var scheduler = new PreloadTaskScheduler(1);
        using var release = new ManualResetEventSlim(false);
        var order = new ConcurrentQueue<string>();
        var ct = TestContext.Current.CancellationToken;

        var blocker = new TaskFactory(scheduler).StartNew(() => release.Wait(Patience), ct);
        var file = new TaskFactory(scheduler).StartNew(() => order.Enqueue("file"), ct);
        var rendition = new TaskFactory(scheduler.Ahead).StartNew(() => order.Enqueue("rendition"), ct);

        release.Set();
        await Task.WhenAll(blocker, file, rendition);

        Assert.Equal(["rendition", "file"], order);
    }

    [Fact]
    public async Task AQueuedRendition_CanBePromoted()
    {
        using var scheduler = new PreloadTaskScheduler(1);
        using var blocking = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var ran = new ManualResetEventSlim(false);
        var ct = TestContext.Current.CancellationToken;

        var blocker = new TaskFactory(scheduler).StartNew(() =>
        {
            blocking.Set();
            release.Wait(Patience);
        }, ct);
        Assert.True(blocking.Wait(Patience, ct));

        var rendition = new TaskFactory(scheduler.Ahead).StartNew(ran.Set, ct);

        Assert.True(scheduler.Promote(rendition));
        Assert.True(ran.Wait(Patience, ct));
        Assert.False(blocker.IsCompleted);

        release.Set();
        await Task.WhenAll(blocker, rendition);
    }

    [Fact]
    public async Task WorkQueuedBeforeShutdown_StillRuns_AndNothingIsTakenAfter()
    {
        var scheduler = new PreloadTaskScheduler(2);
        var runs = 0;

        var tasks = Enumerable.Range(0, 20)
            .Select(i => new TaskFactory(i % 2 == 0 ? scheduler : scheduler.Ahead).StartNew(() => Interlocked.Increment(ref runs), CancellationToken.None))
            .ToArray();

        scheduler.Dispose();

        await Task.WhenAll(tasks).WaitAsync(Patience, TestContext.Current.CancellationToken);
        Assert.Equal(20, runs);
        Assert.ThrowsAny<Exception>(() => { _ = new TaskFactory(scheduler).StartNew(() => { }, CancellationToken.None); });
    }
}