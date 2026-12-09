using System.Diagnostics;
using TidyWindow.Next.Core;
using Xunit;
using Xunit.Abstractions;

namespace TidyWindow.Next.Tests;

/// <summary>
/// How long a scan of this PC takes and, as much to the point, how long until the first finding reaches the list. Opt in with TIDYWINDOW_LIVE_TESTS=1; the numbers go to the test output
/// (run with <c>--logger "console;verbosity=detailed"</c>). The assertions are loose on purpose: a slow disk must not fail the build, only an obviously broken scan.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class CleanupScanTimingTests(ITestOutputHelper output)
{
    private static long Median(List<long> values) => values.OrderBy(x => x).ElementAt(values.Count / 2);

    [LiveFact]
    public async Task ScanTimingOnThisPc()
    {
        var rules = CleanupCatalog.Load();
        var context = CleanupContext.Current;
        // The first run warms the file system cache and the JIT, like the second scan a person makes; the runs after it are what is reported.
        await new CleanupScanner(context).ScanAsync(rules);
        var first = new List<long>(); var total = new List<long>(); var plan = new List<long>();
        for (var run = 0; run < 7; run++)
        {
            var clock = Stopwatch.StartNew();
            long firstFinding = -1;
            var progress = new Collect(finding => { if (finding.HasContent && Interlocked.CompareExchange(ref firstFinding, clock.ElapsedMilliseconds, -1) == -1) { } });
            await new CleanupScanner(context).ScanAsync(rules, progress);
            total.Add(clock.ElapsedMilliseconds); first.Add(firstFinding);
            clock.Restart();
            CleanupPaths.Plan(rules, context);
            plan.Add(clock.ElapsedMilliseconds);
        }
        output.WriteLine($"Scan of {rules.Count} rules: total median {Median(total)} ms (runs: {string.Join(", ", total)}); first finding median {Median(first)} ms (runs: {string.Join(", ", first)}); Plan alone median {Median(plan)} ms (runs: {string.Join(", ", plan)})");
        Assert.True(Median(total) < 60_000);
    }

    private sealed class Collect(Action<CleanupFinding> action) : IProgress<CleanupFinding> { public void Report(CleanupFinding value) => action(value); }
}
