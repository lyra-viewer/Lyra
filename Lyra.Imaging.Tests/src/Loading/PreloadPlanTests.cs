using Lyra.Imaging.Loading;
using Xunit;

namespace Lyra.Imaging.Tests.Loading;

/// <summary>Which neighbours are worth preloading under the budget, and in what order.</summary>
public class PreloadPlanTests
{
    private const long Mb = 1024L * 1024;

    private static PreloadPlan.Entry Entry(int offset, long? megabytes = null, bool started = false)
        => new($"{(offset < 0 ? "m" : "p")}{Math.Abs(offset)}", offset, megabytes * Mb, started);

    private static PreloadPlan.Entry[] Window(int depth, long? megabytes = null)
        => [.. Enumerable.Range(-depth, depth * 2 + 1).Where(offset => offset != 0).Select(offset => Entry(offset, megabytes))];

    [Fact]
    public void WithRoomForAll_EveryNeighbourIsQueued_NearestFirst_AheadBeforeBehind()
    {
        var plan = PreloadPlan.Make(Window(3, 10), budgetBytes: 1000 * Mb, onScreenBytes: 10 * Mb, travel: 1);

        Assert.Equal(["p1", "m1", "p2", "m2", "p3", "m3"], plan.Queue);
        Assert.Empty(plan.Withheld);
    }

    [Fact]
    public void MovingBack_BehindIsTheOtherSide()
    {
        var plan = PreloadPlan.Make(Window(2, 10), budgetBytes: 1000 * Mb, onScreenBytes: 10 * Mb, travel: -1);

        Assert.Equal(["m1", "p1", "m2", "p2"], plan.Queue);
    }

    [Fact]
    public void WhatTheBudgetWouldEvict_IsNotQueued()
    {
        // Room for the image on screen and two neighbours.
        var plan = PreloadPlan.Make(Window(3, 100), budgetBytes: 350 * Mb, onScreenBytes: 100 * Mb, travel: 1);

        Assert.Equal(["p1", "m1"], plan.Queue);
        Assert.Equal(["p2", "m2", "p3", "m3"], plan.Withheld);
    }

    [Fact]
    public void RoomForOneNeighbour_GoesAhead()
    {
        var forward = PreloadPlan.Make(Window(2, 100), budgetBytes: 250 * Mb, onScreenBytes: 100 * Mb, travel: 1);
        var back = PreloadPlan.Make(Window(2, 100), budgetBytes: 250 * Mb, onScreenBytes: 100 * Mb, travel: -1);

        Assert.Equal(["p1"], forward.Queue);
        Assert.Equal(["m1"], back.Queue);
    }

    [Fact]
    public void AlreadyStarted_IsNotQueuedAgain_ButStillTakesItsRoom()
    {
        PreloadPlan.Entry[] entries = [Entry(-1, 100, started: true), Entry(1), Entry(2)];

        var plan = PreloadPlan.Make(entries, budgetBytes: 300 * Mb, onScreenBytes: 100 * Mb, travel: 1);

        Assert.Equal(["p1"], plan.Queue);
        Assert.Equal(["p2"], plan.Withheld);
    }

    [Fact]
    public void UnknownSizes_AreTakenAsTheTypicalOne()
    {
        PreloadPlan.Entry[] entries = [Entry(-1, 200, started: true), Entry(1), Entry(2), Entry(3)];

        var plan = PreloadPlan.Make(entries, budgetBytes: 700 * Mb, onScreenBytes: 200 * Mb, travel: 1);

        Assert.Equal(["p1"], plan.Queue);
        Assert.Equal(["p2", "p3"], plan.Withheld);
    }

    [Fact]
    public void WithNothingMeasuredYet_EverythingIsQueued()
    {
        var plan = PreloadPlan.Make(Window(3), budgetBytes: 1, onScreenBytes: null, travel: 1);

        Assert.Equal(6, plan.Queue.Count);
        Assert.Empty(plan.Withheld);
    }

    [Fact]
    public void ASmallFarFile_IsKeptBeforeAHugeNearOne()
    {
        PreloadPlan.Entry[] entries = [Entry(1, 900), Entry(3, 5)];

        var plan = PreloadPlan.Make(entries, budgetBytes: 200 * Mb, onScreenBytes: 100 * Mb, travel: 1);

        Assert.Equal(["p3"], plan.Queue);
        Assert.Equal(["p1"], plan.Withheld);
    }

    [Fact]
    public void AnImageOnScreenLargerThanTheBudget_LeavesRoomForNothing()
    {
        var plan = PreloadPlan.Make(Window(2, 10), budgetBytes: 500 * Mb, onScreenBytes: 900 * Mb, travel: 1);

        Assert.Empty(plan.Queue);
        Assert.Equal(4, plan.Withheld.Count);
    }

    [Fact]
    public void ThePlanKeepsExactlyWhatEvictionWouldKeep()
    {
        var random = new Random(3);

        for (var trial = 0; trial < 200; trial++)
        {
            var entries = Window(4).Select(entry => entry with { Bytes = random.Next(1, 400) * Mb }).ToArray();
            var budget = random.Next(100, 2000) * Mb;
            var onScreen = random.Next(1, 300) * Mb;
            var travel = random.Next(2) == 0 ? 1 : -1;

            var plan = PreloadPlan.Make(entries, budget, onScreen, travel);

            // Decode everything, then evict as the loader does.
            var candidates = entries.Select(e => new Eviction.Candidate(e.Path, Math.Abs(e.Offset), e.Bytes!.Value, Math.Sign(e.Offset) == -travel)).ToList();
            var resident = onScreen + candidates.Sum(c => c.Bytes);
            var evicted = new List<string>();

            foreach (var candidate in Eviction.Order(candidates))
            {
                if (resident <= budget)
                    break;

                evicted.Add(candidate.Path);
                resident -= candidate.Bytes;
            }

            Assert.Equal(evicted.Order(), plan.Withheld.Order());
        }
    }
}
