using Lyra.Common.Estimation;
using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Status;
using Lyra.Imaging.Content.Variants;
using Lyra.Imaging.Loading;
using Xunit;

namespace Lyra.Imaging.Tests.Loading.Pipeline;

[CollectionDefinition(nameof(LoadingPipeline), DisableParallelization = true)]
public sealed class LoadingPipeline;

/// <summary>
/// The whole loading pipeline driven as the viewer drives it, over generated collections: every
/// format, several sizes, multi-rendition files and broken ones. Asserts what must hold across
/// the system rather than inside one part: outcomes, preloads landing, the cache staying in
/// budget, nothing on screen disposed and nothing left behind.
/// </summary>
[Collection(nameof(LoadingPipeline))]
public sealed class LoadingPipelineSmokeTests
{
    private static readonly TimeSpan Patience = ViewerDriver.Patience;

    [Fact]
    public void SteadyBrowsing_FindsEveryNeighbourPreloaded_BothWays()
    {
        using var collection = PipelineCollection.Mixed();
        var problems = new List<string>();

        using (var loader = new ImageLoader(new PreloadTaskScheduler(2)))
        using (var driver = new ViewerDriver(loader, collection.Files))
        {
            var count = collection.Files.Count;
            driver.Walk(Enumerable.Range(0, count), Dwell.Settled);
            driver.Walk(Enumerable.Range(0, count - 1).Reverse(), Dwell.Settled);

            foreach (var step in driver.Steps.Skip(1))
            {
                CheckOutcome(step, problems);

                var expected = step.File.Expect == Expectation.Missing ? Arrival.Cold : Arrival.Hit;
                if (step.Arrival != expected)
                    problems.Add($"{step.File.Label}: arrived {step.Arrival}, expected {expected}");
            }

            CheckOutcome(driver.Steps[0], problems);
            problems.AddRange(driver.Violations);

            if (!driver.ResidentWithinBudget(out var detail))
                problems.Add(detail);

            AssertLeftNothingBehind(loader, driver, problems);
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Flicking_ThenStopping_ShowsTheLastImage_AndReleasesWhatWasPassed()
    {
        using var collection = PipelineCollection.Mixed();
        var problems = new List<string>();

        using (var loader = new ImageLoader(new PreloadTaskScheduler(2)))
        using (var driver = new ViewerDriver(loader, collection.Files))
        {
            var count = collection.Files.Count;

            driver.Walk(Enumerable.Range(0, count - 1), Dwell.Flick);
            CheckOutcome(driver.Open(count - 1, Dwell.Settled), problems);

            driver.Walk(Enumerable.Range(1, count - 2).Reverse(), Dwell.Flick);
            CheckOutcome(driver.Open(0, Dwell.Settled), problems);

            // Everything opened outside the final window is let go of.
            var window = new HashSet<string>(driver.Range(ViewerDriver.CleanupSafeRange));
            var passed = driver.Opened.Where(composite => !window.Contains(composite.FileInfo.FullName)).ToList();

            if (!ViewerDriver.WaitUntil(() => passed.All(composite => composite.State == CompositeState.Disposed), Patience))
                problems.Add($"Not released after flicking past: {Names(passed.Where(c => c.State != CompositeState.Disposed))}");

            problems.AddRange(driver.Violations);
            AssertLeftNothingBehind(loader, driver, problems);
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void RandomJumps_NeverDisposeTheImageOnScreen()
    {
        using var collection = PipelineCollection.Mixed(rasterEdge: 1200);
        var problems = new List<string>();
        var random = new Random(20261206);

        using (var loader = new ImageLoader(new PreloadTaskScheduler(2)))
        using (var driver = new ViewerDriver(loader, collection.Files))
        {
            for (var jump = 0; jump < 80; jump++)
            {
                var dwell = jump % 10 == 9 ? Dwell.Settled : Dwell.For(random.Next(0, 40));
                var step = driver.Open(random.Next(collection.Files.Count), dwell);

                if (dwell.Settle)
                    CheckOutcome(step, problems);
            }

            CheckOutcome(driver.Open(random.Next(collection.Files.Count), Dwell.Settled), problems);
            problems.AddRange(driver.Violations);

            if (!driver.ResidentWithinBudget(out var detail))
                problems.Add(detail);

            AssertLeftNothingBehind(loader, driver, problems);
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void GoingBackAndForth_ReusesTheCachedImages()
    {
        using var collection = PipelineCollection.Uniform(count: 4, edge: 640);

        using var loader = new ImageLoader(new PreloadTaskScheduler(2));
        using var driver = new ViewerDriver(loader, collection.Files);

        var first = driver.Open(1, Dwell.Settled);
        var a = driver.Current;
        _ = driver.Open(2, Dwell.Settled);
        var b = driver.Current;
        var started = loader.JobsStarted;

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(Arrival.Hit, driver.Open(1, Dwell.For(5)).Arrival);
            Assert.Same(a, driver.Current);
            Assert.Equal(Arrival.Hit, driver.Open(2, Dwell.For(5)).Arrival);
            Assert.Same(b, driver.Current);
        }

        Assert.Equal(CompositeState.Complete, first.State);
        Assert.Equal(started, loader.JobsStarted);
        Assert.Empty(driver.Violations);
    }

    [Fact]
    public void UnderATightBudget_TheNearestNeighboursStay_AndEvictedImagesLoadAgain()
    {
        const int edge = 768;
        const long imageBytes = (long)edge * edge * 4;

        using var collection = PipelineCollection.Uniform(count: 14, edge: edge);
        var problems = new List<string>();

        // Room for the image on screen and one neighbor each side, but not the whole preload window.
        using (var loader = new ImageLoader(new PreloadTaskScheduler(2), budgetBytes: imageBytes * 7 / 2))
        using (var driver = new ViewerDriver(loader, collection.Files))
        {
            var count = collection.Files.Count;
            driver.Walk(Enumerable.Range(0, count), Dwell.Settled);

            foreach (var step in driver.Steps.Skip(1))
            {
                CheckOutcome(step, problems);
                if (step.Arrival != Arrival.Hit)
                    problems.Add($"step {step.Index}: the next image was {step.Arrival}, not kept as the nearest neighbour ({PreloadVerdict(step.File)})");
            }

            if (!driver.ResidentWithinBudget(out var detail))
                problems.Add(detail);

            if (loader.BudgetEvictions == 0)
                problems.Add("Nothing was evicted, so the budget was never tested");

            // One load per step, after the first step's preloads were judged without a measured size.
            if (loader.JobsStarted > count + ViewerDriver.PreloadDepth + 1)
                problems.Add($"{loader.JobsStarted} loads for {count} images: preloads decoded only to be evicted");

            var back = driver.Open(0, Dwell.Settled);
            CheckOutcome(back, problems);

            if (back.Arrival != Arrival.Cold)
                problems.Add($"The first image was {back.Arrival} after walking {count} images away; it should have been evicted and loaded again");

            problems.AddRange(driver.Violations);
            AssertLeftNothingBehind(loader, driver, problems);
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Renditions_ArePreloadedWhileOnScreen_OneStepAhead()
    {
        using var collection = PipelineCollection.Renditions();
        var problems = new List<string>();

        using (var loader = new ImageLoader(new PreloadTaskScheduler(2)))
        using (var driver = new ViewerDriver(loader, collection.Files))
        {
            for (var i = 0; i < collection.Files.Count; i++)
            {
                var step = driver.Open(i, Dwell.Settled);
                CheckOutcome(step, problems);

                if (driver.Current!.Content is VariantContainer)
                    driver.StepRenditions(waitForPreload: true);
                else
                    problems.Add($"{step.File.Label}: opened as {driver.Current.Content?.GetType().Name ?? "nothing"}, not as renditions");
            }

            foreach (var miss in driver.RenditionSteps.Where(step => !step.Hit))
                problems.Add($"{miss.File}: rendition {miss.Index} was not preloaded ({miss.ShownMs:F0} ms to show)");

            if (driver.RenditionSteps.Count < collection.Files.Sum(file => file.Renditions - 1))
                problems.Add($"Stepped through only {driver.RenditionSteps.Count} renditions");

            problems.AddRange(driver.Violations);
            AssertLeftNothingBehind(loader, driver, problems);
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Renditions_OffScreen_PreloadNothing_UntilShownAgain()
    {
        using var collection = PipelineCollection.Renditions();
        var problems = new List<string>();

        using (var loader = new ImageLoader(new PreloadTaskScheduler(2)))
        using (var driver = new ViewerDriver(loader, collection.Files) { StartsRenditionPreloads = false })
        {
            for (var i = 0; i + 1 < collection.Files.Count; i++)
            {
                var label = collection.Files[i].Label;
                CheckOutcome(driver.Open(i, Dwell.Settled), problems);

                if (driver.Current!.Content is not VariantContainer set)
                    continue;

                var composite = driver.Current;
                _ = driver.Open(i + 1, Dwell.Settled);

                // Drawn late, after it already left the screen.
                var before = set.ByteSize;
                set.StartPreloading();
                Thread.Sleep(250);

                if (set.ByteSize != before)
                    problems.Add($"{label}: preloaded from {before} to {set.ByteSize} bytes while off screen");

                _ = driver.Open(i, Dwell.Settled);

                if (!ReferenceEquals(composite, driver.Current))
                    problems.Add($"{label}: was not kept while a neighbour");
                else if (!ViewerDriver.WaitUntil(() => set.ByteSize > before, Patience))
                    problems.Add($"{label}: preloading did not pick up once shown again");
            }

            problems.AddRange(driver.Violations);
            AssertLeftNothingBehind(loader, driver, problems);
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void ABudgetWithNoRoom_PreloadsNoRendition_YetShowsEveryOneAskedFor()
    {
        using var collection = new PipelineCollection().Model(textures: 5, edge: 256);

        using var loader = new ImageLoader(new PreloadTaskScheduler(2), budgetBytes: 1);
        using var driver = new ViewerDriver(loader, collection.Files);

        CheckOutcomeOrFail(driver.Open(0, Dwell.Settled));
        var set = Assert.IsType<VariantContainer>(driver.Current!.Content);

        set.StartPreloading();
        var before = set.ByteSize;
        Thread.Sleep(300);
        Assert.Equal(before, set.ByteSize);

        driver.StepRenditions(waitForPreload: false);

        Assert.Equal(4, driver.RenditionSteps.Count);
        Assert.All(driver.RenditionSteps, step => Assert.True(step.ShownMs < Patience.TotalMilliseconds));
        Assert.Empty(driver.Violations);
    }

    private static string PreloadVerdict(PipelineFile file)
    {
        var estimate = SourceThroughputEstimator.EstimateTransfer(file.Path);
        var affordable = PreloadCost.IsAffordable(file.DiskBytes, estimate, out var expectedMs);
        return $"preload {(affordable ? "affordable" : "refused")}: {file.DiskBytes / 1024} KiB, expected {expectedMs:F0} ms from {estimate?.ToString() ?? "no estimate"}";
    }

    private static void CheckOutcomeOrFail(Step step)
    {
        var problems = new List<string>();
        CheckOutcome(step, problems);
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private static void CheckOutcome(Step step, List<string> problems)
    {
        var label = step.File.Label;

        if (step.ShownMs is null)
        {
            problems.Add($"{label}: never shown (state {step.State})");
            return;
        }

        switch (step.File.Expect)
        {
            case Expectation.Shows when step.State is not (CompositeState.Ready or CompositeState.Complete):
                problems.Add($"{label}: expected to show, ended {step.State} ({step.Failure})");
                break;
            case Expectation.Fails when step.State != CompositeState.Failed:
                problems.Add($"{label}: expected to fail, ended {step.State}");
                break;
            case Expectation.Missing when step.Failure != LoadFailureKind.NotFound:
                problems.Add($"{label}: expected NotFound, ended {step.State} ({step.Failure})");
                break;
        }
    }

    private static void AssertLeftNothingBehind(ImageLoader loader, ViewerDriver driver, List<string> problems)
    {
        driver.Dispose();
        loader.Dispose();

        var opened = driver.Opened.ToList();
        if (!ViewerDriver.WaitUntil(() => opened.All(composite => composite.State == CompositeState.Disposed), Patience))
            problems.Add($"Still alive after the loader was disposed: {Names(opened.Where(c => c.State != CompositeState.Disposed))}");
    }

    private static string Names(IEnumerable<Composite> composites) => string.Join(", ", composites.Select(c => $"{c.FileInfo.Name} ({c.State})"));
}
