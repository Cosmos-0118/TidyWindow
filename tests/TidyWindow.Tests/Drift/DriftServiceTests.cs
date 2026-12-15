using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class DriftServiceTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-drift-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private sealed class Build(WindowsBuild value) : IWindowsBuildReader
    {
        public WindowsBuild Value = value;
        public WindowsBuild Read() => Value;
    }

    private sealed class MemoryStore : IDriftStateStore
    {
        public DriftState? State; public bool FailSave;
        public DriftState? Load() => State;
        public void Save(DriftState state) { if (FailSave) throw new IOException("disk full"); State = state; }
    }

    private sealed class Source(DriftDomain domain, params DriftItem[] items) : IDriftSource
    {
        public DriftDomain Domain => domain;
        public int Tracked = items.Length;
        public bool BrokenScan, Decline;
        public List<string> Reapplied = [], Dismissed = [];
        public Func<string, DriftOutcome> Answer = _ => DriftOutcome.Done;
        public Task<DriftScan> ScanAsync(CancellationToken cancellationToken = default) =>
            BrokenScan ? throw new IOException("the list is damaged") : Task.FromResult(new DriftScan(Tracked, items));
        public Task<DriftOutcome> ReapplyAsync(string id, CancellationToken cancellationToken = default)
        {
            if (Decline) throw new OperationCanceledException();
            Reapplied.Add(id);
            return Task.FromResult(Answer(id));
        }
        public Task<DriftOutcome> DismissAsync(string id, CancellationToken cancellationToken = default)
        {
            if (Decline) throw new OperationCanceledException();
            Dismissed.Add(id);
            return Task.FromResult(DriftOutcome.Done);
        }
    }

    private static readonly DateTimeOffset Noon = new(2026, 12, 15, 12, 30, 0, TimeSpan.FromHours(5.5));
    private static WindowsBuild Win(int build, int revision) => new("Windows 11 Pro", "24H2", build, revision);
    private static DriftItem Item(DriftDomain domain, string id, bool can = true) => new(domain, id, "Name of " + id, "Windows set it back.", Noon, can, can ? null : "Locked.");
    private static DriftService Service(IDriftStateStore store, IWindowsBuildReader build, params IDriftSource[] sources) => new(sources, store, build, () => Noon);

    // ---- Windows build ----

    [Fact]
    public async Task TheFirstCheckRemembersTheBuildAndAnnouncesNothing()
    {
        var store = new MemoryStore();
        var report = await Service(store, new Build(Win(26100, 3476))).CheckAsync();

        Assert.Null(report.Updated);
        Assert.Equal("26100.3476", report.Windows.Number);
        Assert.Equal("Windows 11 Pro 24H2 (26100.3476)", report.Windows.Text);
        Assert.Equal(26100, store.State!.Build); Assert.Equal(3476, store.State.Revision); Assert.Equal(Noon, store.State.CheckedAt);
    }

    [Fact]
    public async Task ANewUpdateNumberIsAnnouncedWithBothBuilds()
    {
        var store = new MemoryStore { State = new(26100, 3476, "24H2", Noon.AddDays(-3)) };
        var report = await Service(store, new Build(Win(26100, 3775))).CheckAsync();

        Assert.Equal("Windows updated from 26100.3476 to 26100.3775", report.Updated!.Sentence);
        Assert.Equal(3775, store.State!.Revision);
    }

    [Fact]
    public async Task ANewBuildNumberIsAnnouncedToo()
    {
        var store = new MemoryStore { State = new(26100, 3775, "24H2", Noon.AddDays(-30)) };
        var report = await Service(store, new Build(Win(26200, 10))).CheckAsync();
        Assert.Equal("Windows updated from 26100.3775 to 26200.10", report.Updated!.Sentence);
    }

    [Fact]
    public async Task TheNoticeStaysUntilItIsAcknowledgedAndNeverComesBackForTheSameBuild()
    {
        var store = new MemoryStore { State = new(26100, 3476, "24H2", Noon.AddDays(-3)) };
        var build = new Build(Win(26100, 3775));
        var service = Service(store, build);
        Assert.NotNull((await service.CheckAsync()).Updated);

        // Opened again before anyone looked: the notice is still there, with the same two numbers.
        Assert.Equal("Windows updated from 26100.3476 to 26100.3775", (await service.CheckAsync()).Updated!.Sentence);

        service.AcknowledgeUpdate();
        Assert.Null((await service.CheckAsync()).Updated);
        Assert.Null(store.State!.Updated);
    }

    [Fact]
    public async Task ABuildThatCouldNotBeReadNeverReplacesTheRememberedOneOrCountsAsAnUpdate()
    {
        var store = new MemoryStore { State = new(26100, 3476, "24H2", Noon.AddDays(-1)) };
        var build = new Build(WindowsBuild.Unknown);
        var service = Service(store, build);

        var report = await service.CheckAsync();
        Assert.Null(report.Updated);
        Assert.Equal(3476, store.State!.Revision);

        build.Value = Win(26100, 3476);
        Assert.Null((await service.CheckAsync()).Updated);
    }

    [Fact]
    public async Task ALostStateFileNeverFailsTheCheck()
    {
        var store = new MemoryStore { FailSave = true };
        var report = await Service(store, new Build(Win(26100, 1)), new Source(DriftDomain.Tune, Item(DriftDomain.Tune, "a"))).CheckAsync();
        Assert.Equal(1, report.Drifted);
    }

    // ---- State file ----

    [Fact]
    public void TheStateIsKeptInAFileAndSurvivesARestart()
    {
        var first = new FileDriftStateStore(folder);
        Assert.Null(first.Load());
        first.Save(new(26100, 3775, "24H2", Noon, new("26100.3476", "26100.3775", Noon)));

        var second = new FileDriftStateStore(folder).Load()!;
        Assert.Equal(3775, second.Revision); Assert.Equal("Windows updated from 26100.3476 to 26100.3775", second.Updated!.Sentence);
        Assert.True(File.Exists(Path.Combine(folder, "state.json")));
        Assert.False(File.Exists(Path.Combine(folder, "state.json.tmp")));
    }

    [Fact]
    public void ADamagedStateFileReadsAsNothingSeenYet()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "state.json"), "{ not json");
        Assert.Null(new FileDriftStateStore(folder).Load());
    }

    // ---- Collecting drift ----

    [Fact]
    public async Task DriftIsCollectedFromEveryPageAndCountedAgainstWhatIsTracked()
    {
        var tune = new Source(DriftDomain.Tune, Item(DriftDomain.Tune, "a")) { Tracked = 4 };
        var quiet = new Source(DriftDomain.Quiet);
        var startup = new Source(DriftDomain.Startup, Item(DriftDomain.Startup, "b"), Item(DriftDomain.Startup, "c")) { Tracked = 3 };

        var report = await Service(new MemoryStore(), new Build(Win(26100, 1)), tune, quiet, startup).CheckAsync();

        Assert.Equal(3, report.Drifted); Assert.Equal(7, report.Tracked);
        Assert.Equal(["a", "b", "c"], report.Items.Select(x => x.Id));
        Assert.Empty(report.Problems);
    }

    [Fact]
    public async Task CheckAndReapplyAllReportStepProgress()
    {
        var scanSteps = new List<DriftScanProgress>();
        var syncScan = new ImmediateProgress<DriftScanProgress>(scanSteps.Add);
        var tune = new Source(DriftDomain.Tune, Item(DriftDomain.Tune, "a")) { Tracked = 2 };
        var debloat = new Source(DriftDomain.Debloat, Item(DriftDomain.Debloat, "b")) { Tracked = 1 };
        var service = Service(new MemoryStore(), new Build(Win(26100, 1)), tune, debloat);

        var report = await service.CheckAsync(progress: syncScan);
        Assert.Equal(4, scanSteps.Count);
        Assert.Contains(scanSteps, x => x.Domain == DriftDomain.Tune && x.Finished && x.Drifted == 1);
        Assert.Contains(scanSteps, x => x.Domain == DriftDomain.Debloat && x.Finished && x.Drifted == 1);

        var applySteps = new List<DriftStepProgress>();
        var syncApply = new ImmediateProgress<DriftStepProgress>(applySteps.Add);
        var batch = await service.ReapplyAllAsync(report.Items, progress: syncApply);
        Assert.Equal(2, batch.Results.Count(x => x.Outcome.Ok));
        Assert.Equal(4, applySteps.Count);
        Assert.Equal((1, 2, "a", false), (applySteps[0].Index, applySteps[0].Total, applySteps[0].Item.Id, applySteps[0].Finished));
        Assert.Equal((1, 2, "a", true), (applySteps[1].Index, applySteps[1].Total, applySteps[1].Item.Id, applySteps[1].Finished));
        Assert.Equal((2, 2, "b", true), (applySteps[3].Index, applySteps[3].Total, applySteps[3].Item.Id, applySteps[3].Finished));
    }

    private sealed class ImmediateProgress<T>(Action<T> onReport) : IProgress<T> { public void Report(T value) => onReport(value); }

    [Fact]
    public async Task APageThatCannotBeReadIsReportedAndTheOthersStillCount()
    {
        var report = await Service(new MemoryStore(), new Build(Win(26100, 1)), new Source(DriftDomain.Tune) { BrokenScan = true }, new Source(DriftDomain.Quiet, Item(DriftDomain.Quiet, "q"))).CheckAsync();

        Assert.Single(report.Items);
        Assert.Contains("Tune could not be read", Assert.Single(report.Problems));
    }

    // ---- Re-apply, dismiss ----

    [Fact]
    public async Task ReapplyGoesToThePageThatOwnsTheItem()
    {
        var tune = new Source(DriftDomain.Tune); var debloat = new Source(DriftDomain.Debloat);
        var outcome = await Service(new MemoryStore(), new Build(Win(1, 1)), tune, debloat).ReapplyAsync(Item(DriftDomain.Debloat, "copilot"));

        Assert.True(outcome.Ok);
        Assert.Empty(tune.Reapplied); Assert.Equal(["copilot"], debloat.Reapplied);
    }

    [Fact]
    public async Task ADeclinedPermissionPromptIsReportedAndNeverThrown()
    {
        var source = new Source(DriftDomain.Debloat) { Decline = true };
        var outcome = await Service(new MemoryStore(), new Build(Win(1, 1)), source).ReapplyAsync(Item(DriftDomain.Debloat, "copilot"));

        Assert.False(outcome.Ok); Assert.True(outcome.Declined);
        Assert.Contains("declined", outcome.Error);
    }

    [Fact]
    public async Task AFailureOfOneItemBecomesItsOutcomeNotACrash()
    {
        var source = new Source(DriftDomain.Tune) { Answer = id => id == "bad" ? throw new InvalidOperationException("the registry said no") : DriftOutcome.Done };
        var service = Service(new MemoryStore(), new Build(Win(1, 1)), source);

        var outcome = await service.ReapplyAsync(Item(DriftDomain.Tune, "bad"));
        Assert.False(outcome.Ok); Assert.False(outcome.Declined); Assert.Equal("the registry said no", outcome.Error);
    }

    [Fact]
    public async Task AnItemFromAPageThatIsNotThereFailsCleanly()
    {
        var outcome = await Service(new MemoryStore(), new Build(Win(1, 1))).ReapplyAsync(Item(DriftDomain.Quiet, "x"));
        Assert.False(outcome.Ok);
    }

    [Fact]
    public async Task AnAppClosingCancelsTheWorkInsteadOfBecomingADeclinedPrompt()
    {
        using var cancel = new CancellationTokenSource();
        var source = new Source(DriftDomain.Tune) { Answer = _ => { cancel.Cancel(); throw new OperationCanceledException(cancel.Token); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(new MemoryStore(), new Build(Win(1, 1)), source).ReapplyAsync(Item(DriftDomain.Tune, "a"), cancel.Token));
    }

    [Fact]
    public async Task ReapplyAllStopsAtTheFirstDeclinedPromptAndSaysHowFarItGot()
    {
        var tune = new Source(DriftDomain.Tune); var debloat = new Source(DriftDomain.Debloat) { Decline = true }; var startup = new Source(DriftDomain.Startup);
        var items = new[] { Item(DriftDomain.Tune, "a"), Item(DriftDomain.Debloat, "b"), Item(DriftDomain.Startup, "c") };

        var batch = await Service(new MemoryStore(), new Build(Win(1, 1)), tune, debloat, startup).ReapplyAllAsync(items);

        Assert.True(batch.Declined); Assert.Equal(2, batch.Results.Count); Assert.Equal(1, batch.Fixed);
        Assert.Empty(startup.Reapplied);
    }

    [Fact]
    public async Task ReapplyAllCarriesOnPastAnItemThatFailsOrCannotBeChanged()
    {
        var tune = new Source(DriftDomain.Tune) { Answer = id => id == "a" ? DriftOutcome.Failed("no") : DriftOutcome.Done };
        var items = new[] { Item(DriftDomain.Tune, "a"), Item(DriftDomain.Tune, "locked", can: false), Item(DriftDomain.Tune, "c") };

        var batch = await Service(new MemoryStore(), new Build(Win(1, 1)), tune).ReapplyAllAsync(items);

        Assert.False(batch.Declined); Assert.Equal(1, batch.Fixed); Assert.Equal(2, batch.Failed);
        Assert.Equal(["a", "c"], tune.Reapplied);
        Assert.Equal("Locked.", batch.Results[1].Outcome.Error);
    }

    [Fact]
    public async Task DismissAcceptsWindowsVersionThroughThePage()
    {
        var quiet = new Source(DriftDomain.Quiet);
        Assert.True((await Service(new MemoryStore(), new Build(Win(1, 1)), quiet).DismissAsync(Item(DriftDomain.Quiet, "recall"))).Ok);
        Assert.Equal(["recall"], quiet.Dismissed);
    }

    [Fact]
    public async Task ADeclinedPromptWhileDismissingChangesNothing()
    {
        var startup = new Source(DriftDomain.Startup) { Decline = true };
        var outcome = await Service(new MemoryStore(), new Build(Win(1, 1)), startup).DismissAsync(Item(DriftDomain.Startup, "x"));
        Assert.True(outcome.Declined); Assert.Empty(startup.Dismissed);
    }

    [Fact]
    public void AnItemHasOneKeyWhateverTheCaseOfItsId() =>
        Assert.Equal(Item(DriftDomain.Tune, "Classic-Menu").Key, Item(DriftDomain.Tune, "classic-menu").Key);
}
