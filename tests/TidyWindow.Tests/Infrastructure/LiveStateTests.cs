using System.Diagnostics;
using TidyWindow.Next.Core;
using TidyWindow.Tests;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class UnstickLiveStateTests
{
    private static IReadOnlyList<UnstickAction> WithTargets() => [.. UnstickCatalog.All.Where(x => x.Targets.Count > 0)];

    [Fact]
    public void WhenTheSystemCanReadTheWholeSessionAtOnceEveryActionIsAnsweredFromThatOneRead()
    {
        var actions = WithTargets();
        Assert.True(actions.Count > 5);
        var target = actions[0].Targets[0];
        var fake = new FakeUnstickSystem { Session = new(StringComparer.OrdinalIgnoreCase) { target } };
        var states = new UnstickRunner(fake).ActiveStates(actions);
        Assert.Equal(actions.Count, states.Count);
        Assert.Equal(1, fake.SessionReads);
        Assert.Equal(0, fake.RunningCalls);
        for (var i = 0; i < actions.Count; i++) Assert.True(actions[i].Targets.Contains(target, StringComparer.OrdinalIgnoreCase) == states[i], actions[i].Id);
        Assert.True(states[0]);
    }

    [Fact]
    public void ATargetWrittenWithItsExtensionStillMatches()
    {
        var action = WithTargets()[0];
        var fake = new FakeUnstickSystem { Session = new(StringComparer.OrdinalIgnoreCase) { action.Targets[0].Replace(".exe", "", StringComparison.OrdinalIgnoreCase) } };
        Assert.True(new UnstickRunner(fake).ActiveStates([action])[0]);
    }

    [Fact]
    public void ASystemThatCanOnlyAnswerPerProgramIsAskedPerAction()
    {
        var actions = WithTargets();
        var fake = new FakeUnstickSystem { Running_ = { actions[1].Targets[0] } };
        var states = new UnstickRunner(fake).ActiveStates(actions);
        Assert.Equal(actions.Count, fake.RunningCalls);
        Assert.True(states[1]);
    }

    [Fact]
    public void AnActionThatClosesNothingIsNeverActive()
    {
        var none = UnstickCatalog.All.FirstOrDefault(x => x.Targets.Count == 0);
        if (none is null) return;
        Assert.False(new UnstickRunner(new FakeUnstickSystem { Session = [] }).ActiveStates([none])[0]);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TheRealSystemReadsTheSessionOnceAndRunningNeverLeavesProcessesBehind()
    {
        var system = new WindowsUnstickSystem();
        using var self = Process.GetCurrentProcess();
        var session = system.RunningInSession();
        Assert.NotNull(session);
        Assert.Contains(self.ProcessName, session!);
        Assert.True(system.Running([self.ProcessName]));
        Assert.True(system.Running(["no-such-program-anywhere", self.ProcessName, self.ProcessName]));
        Assert.False(system.Running(["no-such-program-anywhere"]));
        Assert.DoesNotContain("no-such-program-anywhere", session);
    }
}

public sealed class BackgroundLiveStateTests
{
    private static BackgroundItem Item(params BackgroundTarget[] targets) => new() { Id = "item", Name = "Item", Group = BackgroundGroup.Optional, Summary = "s", Effect = "e", Targets = targets };
    private static BackgroundTarget Service(string name) => new() { Kind = BackgroundTargetKind.Service, Name = name, Off = "disabled", DefaultStart = 3 };
    private static BackgroundTarget Task(string path) => new() { Kind = BackgroundTargetKind.Task, Name = path };

    [Fact]
    public void OnlyTheRunningMarksAreBroughtUpToDateAndNothingElseIsReadAgain()
    {
        var pc = new FakeBackgroundPc().Svc("Alpha", start: 3, running: false).Svc("Beta", start: 3, running: true, pid: 40).Job(@"\Acme\Sync", running: false);
        var catalog = new[] { Item(Service("Alpha"), Task(@"\Acme\Sync")), new BackgroundItem { Id = "two", Name = "Two", Group = BackgroundGroup.Optional, Summary = "s", Effect = "e", Targets = [Service("Beta")] } };
        var scan = BackgroundScan.Run(pc, catalog);
        Assert.False(scan.Entries[0].Running);
        Assert.Equal([40], scan.Entries[1].ProcessIds.ToArray());

        pc.ServiceList["Alpha"] = pc.ServiceList["Alpha"] with { Running = true, ProcessId = 77 };
        pc.ServiceList["Beta"] = pc.ServiceList["Beta"] with { Running = false, ProcessId = 0 };
        var fresh = BackgroundScan.RefreshRunning(pc, scan.Entries);

        Assert.Equal(1, pc.RunningRefreshes);
        Assert.True(fresh[0].Running);
        Assert.Equal([77], fresh[0].ProcessIds.ToArray());
        Assert.False(fresh[1].Running);
        // What was on or off, and every lock, stays as it was.
        Assert.Equal(scan.Entries[0].On, fresh[0].On);
        Assert.Equal(scan.Entries[0].Lock, fresh[0].Lock);

        // A task that started is a running item too.
        pc.TaskList[@"\Acme\Sync"] = pc.TaskList[@"\Acme\Sync"] with { Running = true };
        Assert.True(BackgroundScan.RefreshRunning(pc, scan.Entries)[0].Targets.Single(x => x.Target.Kind == BackgroundTargetKind.Task).Running);
    }

    [Fact]
    public void AnEntryWhoseRunningStateDidNotChangeIsTheSameObject()
    {
        var pc = new FakeBackgroundPc().Svc("Alpha", start: 3, running: true, pid: 5);
        var scan = BackgroundScan.Run(pc, [Item(Service("Alpha"))]);
        var fresh = BackgroundScan.RefreshRunning(pc, scan.Entries);
        Assert.Same(scan.Entries[0], fresh[0]);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void TheRealSystemReadsOnlyTheRunningServicesWithoutReadingTheRegistryAgain()
    {
        var system = new WindowsBackgroundSystem();
        system.Refresh();
        var before = system.Service("EventLog");
        Assert.NotNull(before);
        Assert.True(before!.Running);
        system.RefreshRunning();
        var after = system.Service("EventLog")!;
        Assert.True(after.Running);
        Assert.Equal(before.ProcessId, after.ProcessId);
        Assert.Equal(before.ImagePath, after.ImagePath);
        Assert.Equal(before.Start, after.Start);
    }
}

public sealed class CleanupLiveStateTests
{
    [Fact]
    public void TheRunningProcessListComesFromTheSharedSnapshotAndNamesThisProcess()
    {
        using var self = Process.GetCurrentProcess();
        Assert.Contains(self.ProcessName, CleanupNative.RunningProcesses());
        // The name the cleanup rules use ("chrome", not "chrome.exe") is the one a snapshot holds.
        Assert.Contains(self.ProcessName, ProcessSnapshot.Capture().Names);
    }
}
