using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The four pages' drift detection and re-apply, run against described PCs and the real managers, so what is proven is what a person would get.</summary>
public sealed class DriftSourceTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-driftsrc-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private static DriftService Service(params IDriftSource[] sources) =>
        new(sources, new FileDriftStateStore(Path.Combine(Path.GetTempPath(), "tw-driftsrc-state-" + Guid.NewGuid().ToString("N"))), new Reader());

    private sealed class Reader : IWindowsBuildReader { public WindowsBuild Read() => new("Windows 11 Pro", "24H2", 26100, 3775); }

    // ================= Tune =================

    private const string Mouse = @"Control Panel\Mouse";
    private static readonly TuneTarget Speed = new() { Key = Mouse, Name = "MouseSpeed", Kind = TuneKind.String, Value = "0", Normal = "1" };
    private static TuneItem TuneItemOf(TuneScope scope = TuneScope.User, int minBuild = 0, params TuneTarget[] targets) =>
        new() { Id = "item", Name = "The item", Group = TuneGroup.Comfort, Scope = scope, MinBuild = minBuild, Summary = "s", Effect = "e", Targets = targets.Length > 0 ? targets : [Speed] };

    private sealed class NoTune : ITuneChanger { public TuneOutcome Change(TuneRequest request) => throw new InvalidOperationException("the helper must not be used"); }

    private (FakeTunePc Pc, TuneItem Item, TuneManager Manager, TuneDriftSource Source) Tune(Func<Task>? unlock = null, TuneItem? item = null)
    {
        var pc = new FakeTunePc().Has(TuneScope.User, Mouse, "MouseSpeed", "1", TuneKind.String);
        item ??= TuneItemOf();
        var manager = new TuneManager(new LocalTuneChanger(pc, pc, [item]), new NoTune(), unlock ?? (() => Task.CompletedTask), new TuneHistory(Path.Combine(folder, "tune")));
        return (pc, item, manager, new TuneDriftSource(pc, [item], manager));
    }

    private static async Task ApplyTune(TuneManager manager, FakeTunePc pc, TuneItem item) =>
        Assert.True((await manager.SetAsync(TuneScan.Find(pc, [item], item.Id)!, true)).Ok);

    [Fact]
    public async Task ATweakWindowsSetBackIsDriftAndOneStillAppliedIsNot()
    {
        var (pc, item, manager, source) = Tune();
        await ApplyTune(manager, pc, item);

        var still = await source.ScanAsync();
        Assert.Equal(1, still.Tracked); Assert.Empty(still.Drifted);

        pc.Has(TuneScope.User, Mouse, "MouseSpeed", "1", TuneKind.String);
        var drifted = Assert.Single((await source.ScanAsync()).Drifted);
        Assert.Equal((DriftDomain.Tune, "item", "The item"), (drifted.Domain, drifted.Id, drifted.Name));
        Assert.True(drifted.CanReapply);
    }

    [Fact]
    public async Task ReapplyingATweakIsTheTunePagesOwnChangeSoItCanStillBePutBack()
    {
        var (pc, item, manager, source) = Tune();
        await ApplyTune(manager, pc, item);
        pc.Has(TuneScope.User, Mouse, "MouseSpeed", "1", TuneKind.String);

        Assert.True((await Service(source).ReapplyAsync((await source.ScanAsync()).Drifted[0])).Ok);

        Assert.Equal("0", pc.Read(TuneScope.User, Mouse, "MouseSpeed")!.Text);
        Assert.Empty((await source.ScanAsync()).Drifted);
        Assert.True((await manager.SetAsync(TuneScan.Find(pc, [item], "item")!, false)).Ok);
        Assert.Equal("1", pc.Read(TuneScope.User, Mouse, "MouseSpeed")!.Text);
    }

    [Fact]
    public async Task ReapplyingSomethingAlreadyBackInPlaceDoesNothing()
    {
        var (pc, item, manager, source) = Tune();
        await ApplyTune(manager, pc, item);
        pc.Writes.Clear();

        Assert.True((await source.ReapplyAsync("item")).Ok);
        Assert.Empty(pc.Writes);
    }

    [Fact]
    public async Task ATweakThatBelongsToANewerWindowsIsNotDrift()
    {
        var (pc, item, manager, source) = Tune(item: TuneItemOf(minBuild: 99999));
        manager.History.Add(new("item", "The item", DateTimeOffset.Now, [new(Mouse, "MouseSpeed", true, TuneKind.String, "1", false)]));

        var scan = await source.ScanAsync();
        Assert.Equal(1, scan.Tracked); Assert.Empty(scan.Drifted);
        Assert.False((await source.ReapplyAsync("item")).Ok);
    }

    [Fact]
    public async Task ADeclinedPromptWhileReapplyingAMachineSettingChangesNothingAndKeepsTheRecord()
    {
        var machine = new TuneTarget { Key = @"SYSTEM\CurrentControlSet\Control\FileSystem", Name = "LongPathsEnabled", Value = "1", Normal = "0" };
        var item = TuneItemOf(TuneScope.Machine, 0, machine);
        var pc = new FakeTunePc().Has(TuneScope.Machine, machine.Key, "LongPathsEnabled", "0");
        pc.DenyWrites = true;
        var manager = new TuneManager(new LocalTuneChanger(pc, pc, [item]), new NoTune(), () => throw new OperationCanceledException(), new TuneHistory(Path.Combine(folder, "tune")));
        manager.History.Add(new("item", "The item", DateTimeOffset.Now, [new(machine.Key, "LongPathsEnabled", true, TuneKind.Dword, "0", false)]));
        var source = new TuneDriftSource(pc, [item], manager);

        var drifted = Assert.Single((await source.ScanAsync()).Drifted);
        var outcome = await Service(source).ReapplyAsync(drifted);

        Assert.True(outcome.Declined); Assert.False(outcome.Ok);
        Assert.Equal("0", pc.Read(TuneScope.Machine, machine.Key, "LongPathsEnabled")!.Text);
        Assert.Single(manager.History.All());
    }

    [Fact]
    public async Task DismissingATweakAcceptsWindowsVersionAndItStopsBeingTracked()
    {
        var (pc, item, manager, source) = Tune();
        await ApplyTune(manager, pc, item);
        pc.Has(TuneScope.User, Mouse, "MouseSpeed", "1", TuneKind.String);

        Assert.True((await Service(source).DismissAsync((await source.ScanAsync()).Drifted[0])).Ok);

        var scan = await source.ScanAsync();
        Assert.Equal(0, scan.Tracked); Assert.Empty(scan.Drifted);
        Assert.Equal("1", pc.Read(TuneScope.User, Mouse, "MouseSpeed")!.Text);
    }

    // ================= Quiet =================

    private static BackgroundTarget Svc(string name) => new() { Kind = BackgroundTargetKind.Service, Name = name, Off = "disabled", DefaultStart = 3 };
    private static BackgroundItem QuietItem(params BackgroundTarget[] targets) => new() { Id = "item", Name = "The item", Group = BackgroundGroup.Optional, Summary = "s", Effect = "e", Targets = targets };
    private sealed class NoQuiet : IBackgroundChanger { public BackgroundOutcome Change(BackgroundRequest request) => throw new InvalidOperationException("the helper must not be used"); }

    private (FakeBackgroundPc Pc, BackgroundItem Item, BackgroundManager Manager, BackgroundDriftSource Source) Quiet(params string[] services)
    {
        var pc = new FakeBackgroundPc();
        foreach (var name in services) pc.Svc(name, start: 2, running: true);
        var item = QuietItem([.. services.Select(Svc)]);
        var manager = new BackgroundManager(new LocalBackgroundChanger(pc, pc, [item]), new NoQuiet(), () => Task.CompletedTask, new BackgroundHistory(Path.Combine(folder, "quiet")));
        return (pc, item, manager, new BackgroundDriftSource(pc, [item], manager));
    }

    private static void WindowsTurnsBackOn(FakeBackgroundPc pc, string service) => pc.ServiceList[service] = pc.ServiceList[service] with { Start = 2 };

    [Fact]
    public async Task SomethingWindowsTurnedBackOnIsDrift()
    {
        var (pc, item, manager, source) = Quiet("Diag");
        Assert.True((await manager.SetAsync(BackgroundScan.Find(pc, [item], "item")!, false)).Ok);

        Assert.Empty((await source.ScanAsync()).Drifted);
        WindowsTurnsBackOn(pc, "Diag");

        var scan = await source.ScanAsync();
        Assert.Equal(1, scan.Tracked);
        Assert.Equal("Windows turned it back on.", Assert.Single(scan.Drifted).Detail);
    }

    [Fact]
    public async Task ReapplyTurnsItOffAgainThroughTheManagerAndKeepsItReversible()
    {
        var (pc, item, manager, source) = Quiet("Diag");
        await manager.SetAsync(BackgroundScan.Find(pc, [item], "item")!, false);
        WindowsTurnsBackOn(pc, "Diag");

        Assert.True((await source.ReapplyAsync("item")).Ok);

        Assert.Equal(4, pc.ServiceList["Diag"].Start);
        Assert.Empty((await source.ScanAsync()).Drifted);
        Assert.True((await manager.SetAsync(BackgroundScan.Find(pc, [item], "item")!, true)).Ok);
        Assert.Equal(2, pc.ServiceList["Diag"].Start);
    }

    [Fact]
    public async Task AnItemThatIsOnlyPartlyBackOnIsLeftAloneAndAFullyRevertedOneIsTurnedOffWhole()
    {
        var (pc, item, manager, source) = Quiet("Alpha", "Beta");
        await manager.SetAsync(BackgroundScan.Find(pc, [item], "item")!, false);
        WindowsTurnsBackOn(pc, "Alpha");
        Assert.Empty((await source.ScanAsync()).Drifted);
        pc.Writes.Clear();
        Assert.True((await source.ReapplyAsync("item")).Ok);
        Assert.Empty(pc.Writes);

        WindowsTurnsBackOn(pc, "Beta");
        Assert.Single((await source.ScanAsync()).Drifted);
        Assert.True((await source.ReapplyAsync("item")).Ok);
        Assert.Equal(4, pc.ServiceList["Alpha"].Start); Assert.Equal(4, pc.ServiceList["Beta"].Start);
    }

    [Fact]
    public async Task ATargetThePersonLeftOnWhileCustomizingIsNeverCalledDrift()
    {
        var (pc, item, manager, source) = Quiet("Alpha", "Beta");
        var entry = BackgroundScan.Find(pc, [item], "item")!;
        Assert.True((await manager.SetTargetsAsync(entry, [new(BackgroundTargetKind.Service, "Alpha", false)])).Ok);

        Assert.Equal(2, pc.ServiceList["Beta"].Start);
        Assert.Empty((await source.ScanAsync()).Drifted);
    }

    [Fact]
    public async Task DismissingAQuietItemForgetsItWithoutChangingThePc()
    {
        var (pc, item, manager, source) = Quiet("Diag");
        await manager.SetAsync(BackgroundScan.Find(pc, [item], "item")!, false);
        WindowsTurnsBackOn(pc, "Diag");
        pc.Writes.Clear();

        Assert.True((await source.DismissAsync("item")).Ok);

        Assert.Empty(pc.Writes); Assert.Empty(manager.History.All());
        Assert.Empty((await source.ScanAsync()).Drifted);
    }

    // ================= Debloat =================

    private const string News = "Microsoft.BingNews";
    private static DebloatItem DebloatItemOf(string id = "news") => new() { Id = id, Name = "News", Group = DebloatGroup.Microsoft, Summary = "s", Effect = "e", Packages = [News] };

    /// <summary>Stands in for the administrator helper: removes the app from the described PC and reports its families, as the real one does.</summary>
    private sealed class FakeHelper(FakeDebloatPc pc) : IDebloatChanger
    {
        public int Calls;
        public DebloatOutcome Change(DebloatRequest request)
        {
            Calls++;
            var families = pc.Installed.Where(x => x.Name == News).Select(x => x.FamilyName).ToList();
            pc.Installed.RemoveAll(x => x.Name == News);
            return new(true, Families: families);
        }
    }

    private (FakeDebloatPc Pc, FakeHelper Helper, DebloatManager Manager, DebloatDriftSource Source) Debloat(Func<Task>? unlock = null)
    {
        var pc = new FakeDebloatPc(); pc.Installed.Add(FakeDebloatPc.Package(News));
        var helper = new FakeHelper(pc);
        var manager = new DebloatManager(helper, unlock ?? (() => Task.CompletedTask), new DebloatHistory(Path.Combine(folder, "debloat")));
        return (pc, helper, manager, new DebloatDriftSource(pc, [DebloatItemOf()], manager));
    }

    [Fact]
    public async Task AnAppWindowsInstalledAgainIsDriftAndOneThatStaysGoneIsNot()
    {
        var (pc, helper, manager, source) = Debloat();
        Assert.True((await manager.RemoveAsync(DebloatScan.Find(pc, [DebloatItemOf()], "news")!)).Ok);

        Assert.Empty((await source.ScanAsync()).Drifted);
        pc.Installed.Add(FakeDebloatPc.Package(News));

        var scan = await source.ScanAsync();
        Assert.Equal(1, scan.Tracked);
        Assert.Equal("Windows installed it again.", Assert.Single(scan.Drifted).Detail);
    }

    [Fact]
    public async Task AnAppThatOnlyComesBackStagedForNewAccountsIsDriftToo()
    {
        var (pc, helper, manager, source) = Debloat();
        await manager.RemoveAsync(DebloatScan.Find(pc, [DebloatItemOf()], "news")!);
        pc.Staged.Add(new(News, News + "_1.0.0.0_neutral_~_8wekyb3d8bbwe"));

        Assert.Single((await source.ScanAsync()).Drifted);
    }

    [Fact]
    public async Task ReapplyRemovesItAgainOnlyThroughTheHelper()
    {
        var (pc, helper, manager, source) = Debloat();
        await manager.RemoveAsync(DebloatScan.Find(pc, [DebloatItemOf()], "news")!);
        pc.Installed.Add(FakeDebloatPc.Package(News));

        Assert.True((await source.ReapplyAsync("news")).Ok);

        Assert.Equal(2, helper.Calls); Assert.Empty(pc.Installed);
        Assert.Empty((await source.ScanAsync()).Drifted);
        Assert.Single(manager.History.All());
    }

    [Fact]
    public async Task ADeclinedPromptRemovesNothingAndIsReportedAsDeclined()
    {
        var (pc, helper, manager, source) = Debloat();
        await manager.RemoveAsync(DebloatScan.Find(pc, [DebloatItemOf()], "news")!);
        pc.Installed.Add(FakeDebloatPc.Package(News));
        var declining = new DebloatManager(helper, () => throw new OperationCanceledException(), manager.History);
        var service = Service(new DebloatDriftSource(pc, [DebloatItemOf()], declining));
        var calls = helper.Calls;

        var outcome = await service.ReapplyAsync((await source.ScanAsync()).Drifted[0]);

        Assert.True(outcome.Declined);
        Assert.Equal(calls, helper.Calls); Assert.Single(pc.Installed);
        Assert.Single(manager.History.All());
    }

    [Fact]
    public async Task AnItemThatAPutBackAllowedButDidNotInstallIsNotDrift()
    {
        var (pc, helper, manager, source) = Debloat();
        await manager.RemoveAsync(DebloatScan.Find(pc, [DebloatItemOf()], "news")!);
        manager.History.Note("news", "Allowed again, but nothing installed it.");
        pc.Installed.Add(FakeDebloatPc.Package(News));

        Assert.Empty((await source.ScanAsync()).Drifted);
    }

    [Fact]
    public async Task ARecordForSomethingThatIsNoLongerInTheCatalogIsKeptButNeverListed()
    {
        var (pc, helper, manager, source) = Debloat();
        manager.History.Add(new("retired-item", "Retired", DateTimeOffset.Now, ["Retired_8wekyb3d8bbwe"]));

        var scan = await source.ScanAsync();
        Assert.Equal(1, scan.Tracked); Assert.Empty(scan.Drifted);
    }

    [Fact]
    public async Task DismissingARemovedAppForgetsTheRecord()
    {
        var (pc, helper, manager, source) = Debloat();
        await manager.RemoveAsync(DebloatScan.Find(pc, [DebloatItemOf()], "news")!);
        pc.Installed.Add(FakeDebloatPc.Package(News));

        Assert.True((await source.DismissAsync("news")).Ok);
        Assert.Empty(manager.History.All()); Assert.Single(pc.Installed);
    }

    // ================= Startup =================

    private sealed class NoStartup : IStartupChanger { public StartupOutcome Change(StartupRequest request) => throw new InvalidOperationException("the helper must not be used"); }

    private (FakeStartupPc Pc, StartupService Service, StartupDriftSource Source) StartupFor(FakeStartupPc pc)
    {
        var service = new StartupService(new LocalStartupChanger(pc, pc), new NoStartup(), () => Task.CompletedTask, new StartupHistory(Path.Combine(folder, "startup")));
        return (pc, service, new StartupDriftSource(pc, service));
    }

    private static FakeStartupPc WithService()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\svc.exe");
        pc.ServiceList.Add(new("Acme", "Acme", "", "\"C:\\Apps\\svc.exe\"", 0x10, 2, true, "LocalSystem", []));
        return pc;
    }

    [Fact]
    public async Task AnItemSwitchedOffThatIsOnAgainIsDriftAndReapplySwitchesItOffThroughTheService()
    {
        var (pc, service, source) = StartupFor(WithService());
        var entry = StartupScan.Run(pc).Entries[0];
        Assert.True((await service.SetAsync(entry, false)).Ok);
        Assert.Empty((await source.ScanAsync()).Drifted);

        pc.SetService("Acme", 2, true);
        var scan = await source.ScanAsync();
        Assert.Equal(1, scan.Tracked);
        var drifted = Assert.Single(scan.Drifted);
        Assert.Equal("It is switched back on.", drifted.Detail);

        Assert.True((await source.ReapplyAsync(drifted.Id)).Ok);
        Assert.Equal(3, pc.ServiceList[0].Start);
        Assert.Empty((await source.ScanAsync()).Drifted);
    }

    [Fact]
    public async Task AnItemTakenOutThatHasComeBackIsDriftAndReapplyTakesItOutAgain()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\acme.exe");
        var run = new RunValue(StartupScope.User, false, "Acme", "\"C:\\Apps\\acme.exe\"");
        pc.Runs.Add(run);
        var (_, service, source) = StartupFor(pc);
        var entry = StartupScan.Run(pc).Entries.Single(x => x.Name == "Acme");
        Assert.True((await service.RemoveAsync(entry)).Ok);
        Assert.Empty(pc.Runs); Assert.Empty((await source.ScanAsync()).Drifted);

        pc.Runs.Add(run);
        var drifted = Assert.Single((await source.ScanAsync()).Drifted);
        Assert.Equal("It came back after you took it out.", drifted.Detail);

        Assert.True((await source.ReapplyAsync(drifted.Id)).Ok);
        Assert.Empty(pc.Runs);
        Assert.True(service.History.Get(drifted.Id)!.Removed);
    }

    [Fact]
    public async Task AnItemThatIsNoLongerOnThePcIsNotDriftAndReapplyingItIsHarmless()
    {
        var (pc, service, source) = StartupFor(WithService());
        var entry = StartupScan.Run(pc).Entries[0];
        await service.SetAsync(entry, false);
        pc.ServiceList.Clear();

        Assert.Empty((await source.ScanAsync()).Drifted);
        Assert.True((await source.ReapplyAsync(entry.Id)).Ok);
    }

    [Fact]
    public async Task DismissingAStartupItemForgetsItAndLeavesItAsWindowsHasIt()
    {
        var (pc, service, source) = StartupFor(WithService());
        var entry = StartupScan.Run(pc).Entries[0];
        await service.SetAsync(entry, false);
        pc.SetService("Acme", 2, true);
        pc.Writes.Clear();

        Assert.True((await source.DismissAsync(entry.Id)).Ok);

        Assert.Empty(pc.Writes); Assert.Empty(service.History.All());
        Assert.Equal(2, pc.ServiceList[0].Start);
    }

    // ================= All four together =================

    [Fact]
    public async Task OneCheckAndOneReapplyAllPutsRightWhatEveryPageRecorded()
    {
        var (tunePc, tuneItem, tuneManager, tuneSource) = Tune();
        await ApplyTune(tuneManager, tunePc, tuneItem);
        tunePc.Has(TuneScope.User, Mouse, "MouseSpeed", "1", TuneKind.String);
        var (quietPc, quietItem, quietManager, quietSource) = Quiet("Diag");
        await quietManager.SetAsync(BackgroundScan.Find(quietPc, [quietItem], "item")!, false);
        WindowsTurnsBackOn(quietPc, "Diag");
        var (debloatPc, helper, debloatManager, debloatSource) = Debloat();
        await debloatManager.RemoveAsync(DebloatScan.Find(debloatPc, [DebloatItemOf()], "news")!);
        debloatPc.Installed.Add(FakeDebloatPc.Package(News));
        var (startupPc, startupService, startupSource) = StartupFor(WithService());
        await startupService.SetAsync(StartupScan.Run(startupPc).Entries[0], false);
        startupPc.SetService("Acme", 2, true);

        var service = Service(tuneSource, quietSource, debloatSource, startupSource);
        var report = await service.CheckAsync();
        Assert.Equal([DriftDomain.Tune, DriftDomain.Quiet, DriftDomain.Debloat, DriftDomain.Startup], report.Items.Select(x => x.Domain));
        Assert.Equal(4, report.Tracked);

        var batch = await service.ReapplyAllAsync(report.Items);

        Assert.False(batch.Declined); Assert.Equal(4, batch.Fixed); Assert.Equal(0, batch.Failed);
        Assert.Equal(0, (await service.CheckAsync()).Drifted);
    }
}
