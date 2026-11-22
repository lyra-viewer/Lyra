using System.Globalization;
using System.Text;
using Lyra.Imaging.Loading;
using SkiaSharp;
using Xunit;

namespace Lyra.Imaging.Tests.Loading.Pipeline;

/// <summary>
/// How well the pipeline serves browsing at different paces, over collections of different shape.
/// Explicit: run on demand, compare the report across changes. Measures; asserts only that the run
/// stayed sound.
/// </summary>
[Collection(nameof(LoadingPipeline))]
public sealed class LoadingPipelineBenchmark
{
    private sealed record Pace(string Name, Func<int, int, Dwell> DwellAt, bool RandomJumps = false);

    private static readonly Pace[] Paces =
    [
        new("steady 400 ms", (_, _) => Dwell.For(400)),
        new("browse 120 ms", (_, _) => Dwell.For(120)),
        new("flick 16 ms, rest every 8", (i, _) => i % 8 == 7 ? Dwell.For(600) : Dwell.For(16)),
        new("random jumps 0-200 ms", (i, _) => Dwell.For(i * 37 % 200), RandomJumps: true)
    ];

    [Fact(Explicit = true)]
    public void Report()
    {
        var report = new StringBuilder();
        report.AppendLine($"Loading pipeline benchmark, {DateTime.Now:yyyy-MM-dd HH:mm}, {Environment.ProcessorCount} cores, budget {CacheBudget.Bytes / 1024 / 1024} MiB");
        report.AppendLine();
        report.AppendLine("| collection | pace | steps | hit | in flight | cold | shown p50 | shown p95 | shown max | loads/step | evictions | peak MiB | paused ms |");
        report.AppendLine("|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|");

        Run(report, "mixed formats", () => PipelineCollection.Mixed(rasterEdge: 3000), budget: null);
        Run(report, "24 photos 16 MP", () => PipelineCollection.Uniform(24, 4000, SKEncodedImageFormat.Jpeg), budget: null);
        Run(report, "24 PNG 2048², tight budget", () => PipelineCollection.Uniform(24, 2048), budget: 2048L * 2048 * 4 * 7 / 2);

        report.AppendLine();
        Renditions(report);

        var text = report.ToString();
        TestContext.Current.TestOutputHelper?.WriteLine(text);
        TestContext.Current.AddAttachment("loading-pipeline-benchmark.md", text);
    }

    private static void Run(StringBuilder report, string name, Func<PipelineCollection> build, long? budget)
    {
        using var collection = build();
        var problems = new List<string>();

        foreach (var pace in Paces)
        {
            using var loader = new ImageLoader(new PreloadTaskScheduler(2), budget);
            using var driver = new ViewerDriver(loader, collection.Files);

            var count = collection.Files.Count;
            var random = new Random(42);
            var steps = pace.RandomJumps ? count * 2 : count;

            for (var i = 0; i < steps; i++)
                driver.Open(pace.RandomJumps ? random.Next(count) : i, pace.DwellAt(i, count));

            driver.Open(driver.Index, Dwell.Settled);
            problems.AddRange(driver.Violations);

            report.AppendLine(Row(name, pace.Name, driver, loader));
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private static void Renditions(StringBuilder report)
    {
        using var collection = PipelineCollection.Renditions();

        report.AppendLine("| renditions | dwell per rendition | steps | preloaded | shown p50 | shown p95 | shown max |");
        report.AppendLine("|---|--:|--:|--:|--:|--:|--:|");

        foreach (var waitForPreload in new[] { true, false })
        {
            using var loader = new ImageLoader(new PreloadTaskScheduler(2));
            using var driver = new ViewerDriver(loader, collection.Files);

            for (var i = 0; i < collection.Files.Count; i++)
            {
                driver.Open(i, Dwell.Settled);
                driver.StepRenditions(waitForPreload);
            }

            var shown = driver.RenditionSteps.Select(step => step.ShownMs).ToList();
            var hits = driver.RenditionSteps.Count(step => step.Hit);

            report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| {collection.Files.Count} files | {(waitForPreload ? "until preloaded" : "none")} | {shown.Count} | {Percent(hits, shown.Count)} | " +
                                                                          $"{Ms(Percentile(shown, 0.5))} | {Ms(Percentile(shown, 0.95))} | {Ms(shown.DefaultIfEmpty().Max())} |"));
        }
    }

    private static string Row(string collection, string pace, ViewerDriver driver, ImageLoader loader)
    {
        var steps = driver.Steps;
        var shown = steps.Where(step => step.ShownMs is not null).Select(step => step.ShownMs!.Value).ToList();

        return string.Create(CultureInfo.InvariantCulture, $"| {collection} | {pace} | {steps.Count} | {Percent(Count(Arrival.Hit), steps.Count)} | {Count(Arrival.InFlight)} | {Count(Arrival.Cold)} | " +
                                                           $"{Ms(Percentile(shown, 0.5))} | {Ms(Percentile(shown, 0.95))} | {Ms(shown.DefaultIfEmpty().Max())} | " +
                                                           $"{(double)loader.JobsStarted / steps.Count:F2} | {loader.BudgetEvictions} | {driver.PeakResidentBytes / 1024 / 1024} | " +
                                                           $"{steps.Sum(step => step.PausedMs):F0} |");

        int Count(Arrival arrival) => steps.Count(step => step.Arrival == arrival);
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0)
            return 0;

        var sorted = values.Order().ToList();
        return sorted[(int)Math.Clamp(Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    private static string Percent(int part, int whole) => whole == 0 ? "-" : $"{100.0 * part / whole:F0}%";

    private static string Ms(double ms) => ms.ToString("F0", CultureInfo.InvariantCulture);
}