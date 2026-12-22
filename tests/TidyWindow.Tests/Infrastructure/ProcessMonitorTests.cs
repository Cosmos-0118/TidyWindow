using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class ProcessSnapshotTests
{
    [Fact]
    public void ASnapshotDescribesThisProcessAccurately()
    {
        using var self = Process.GetCurrentProcess();
        var snapshot = ProcessSnapshot.Capture();
        var record = Assert.Single(snapshot.Processes, x => x.Pid == self.Id);
        Assert.Equal(self.ProcessName, record.Name);
        Assert.Equal(self.SessionId, record.SessionId);
        Assert.Equal(self.StartTime.ToFileTime(), record.CreateTime);
        Assert.True(record.WorkingSetBytes > 0);
        Assert.Equal(CanonicalPath.Normalize(self.MainModule!.FileName), record.Path, ignoreCase: true);
        Assert.Contains(self.ProcessName.ToUpperInvariant(), snapshot.Names);
        Assert.Contains(record.Path!, snapshot.CanonicalPaths);
        Assert.Contains(self.ProcessName, snapshot.NamesInSession(self.SessionId));
        Assert.DoesNotContain(snapshot.Names, x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ASnapshotHasEveryProcessTheFrameworkCanListAndNamesTheFileOfNearlyAll()
    {
        var snapshot = ProcessSnapshot.Capture();
        var framework = Process.GetProcesses();
        try { Assert.True(framework.Count(x => snapshot.Names.Contains(x.ProcessName)) >= framework.Length * 0.9); }
        finally { foreach (var process in framework) process.Dispose(); }
        // Reading the file needs no access to the process, so even services and protected programs are named.
        var programs = snapshot.Processes.Where(x => x.Pid > 4).ToList();
        Assert.True(programs.Count(x => x.Path is not null) >= programs.Count * 0.9, $"{programs.Count(x => x.Path is null)} of {programs.Count} had no file");
    }

    [Fact]
    public void AWarmRefreshOpensNoProcessAtAll()
    {
        var cache = new ProcessImageCache();
        var entries = NtProcessSnapshotter.Capture();
        ProcessSnapshot.From(entries, cache);
        var opened = cache.Opens;
        Assert.True(opened > 0);
        var again = ProcessSnapshot.From(entries, cache);
        Assert.Equal(opened, cache.Opens);
        Assert.Equal(entries.Count, again.Processes.Count);
    }

    [Fact]
    public void ANewProcessIsTheOnlyOneOpenedAndAnEndedOneIsForgotten()
    {
        var cache = new ProcessImageCache();
        var before = NtProcessSnapshotter.Capture();
        ProcessSnapshot.From(before, cache);
        var opened = cache.Opens;
        var child = TestProcesses.Start(20);
        try
        {
            var during = NtProcessSnapshotter.Capture();
            var snapshot = ProcessSnapshot.From(during, cache);
            Assert.True(cache.Opens - opened >= 1);
            Assert.True(cache.Opens - opened <= during.Count - before.Intersect(during).Count());
            Assert.Equal(Path.Combine(Environment.SystemDirectory, "ping.exe"), snapshot.Processes.Single(x => x.Pid == child.Id).Path, ignoreCase: true);
            Assert.Contains(Path.Combine(Environment.SystemDirectory, "ping.exe"), snapshot.CanonicalPaths, StringComparer.OrdinalIgnoreCase);
        }
        finally { TestProcesses.Stop(child); }
    }

    [Fact]
    public void TheFingerprintTellsWhetherAnyProcessStartedOrEnded()
    {
        var a = new ProcessEntry(10, 1, 1, 100, 0, "a");
        var b = new ProcessEntry(11, 1, 1, 200, 0, "b");
        Assert.Equal(ProcessSnapshot.FingerprintOf([a, b]), ProcessSnapshot.FingerprintOf([b, a]));
        Assert.NotEqual(ProcessSnapshot.FingerprintOf([a, b]), ProcessSnapshot.FingerprintOf([a]));
        // The id is reused by a different process: not the same process.
        Assert.NotEqual(ProcessSnapshot.FingerprintOf([a, b]), ProcessSnapshot.FingerprintOf([a, b with { CreateTime = 201 }]));
        // Memory moving is not a process starting.
        Assert.Equal(ProcessSnapshot.FingerprintOf([a, b]), ProcessSnapshot.FingerprintOf([a with { WorkingSetBytes = 5 }, b]));

        ProcessRecord R(int pid, long created) => new(pid, 1, 1, created, 0, "x", null, null, null);
        Assert.True(ProcessSnapshot.Of([R(1, 1), R(2, 2)]).SameProcessesAs(ProcessSnapshot.Of([R(2, 2), R(1, 1)])));
        Assert.False(ProcessSnapshot.Of([R(1, 1)]).SameProcessesAs(ProcessSnapshot.Of([R(1, 1), R(2, 2)])));
    }

    [Fact]
    public void AStoreAppCountsAsRunningOnlyForItsOwnProcessNotForWindowsBrokersThatCarryItsPackage()
    {
        ProcessRecord R(int pid, string name, string path, string? family) => new(pid, 1, 1, pid, 0, name, path, family, family is null ? null : family + "_1.0_x64");
        var snapshot = ProcessSnapshot.Of(
        [
            // The broker carries the package of the app it serves even while that app is closed.
            R(10, "RuntimeBroker", @"C:\Windows\System32\RuntimeBroker.exe", "Blip_abc"),
            R(11, "backgroundTaskHost", @"C:\Windows\System32\backgroundTaskHost.exe", "Blip_abc"),
            R(12, "ApplicationFrameHost", @"C:\Windows\System32\ApplicationFrameHost.exe", "Teams_abc"),
            R(13, "SomethingInWindows", @"C:\Windows\SystemApps\X\x.exe", "Settings_abc"),
            R(14, "ms-teams", @"C:\Program Files\WindowsApps\Teams_1\ms-teams.exe", "Teams_abc"),
            R(15, "notepad", @"C:\Windows\notepad.exe", null)
        ]);
        Assert.Equal(new[] { "Teams_abc" }, snapshot.ActivePackageFamilies.ToArray());
        Assert.DoesNotContain("Blip_abc", snapshot.ActivePackageFamilies);
    }

    [Fact]
    public void NamesInOneSessionLeaveOutTheOtherSessions()
    {
        ProcessRecord R(int pid, string name, int session) => new(pid, 1, session, pid, 0, name, null, null, null);
        var snapshot = ProcessSnapshot.Of([R(1, "svc", 0), R(2, "app", 1), R(3, "other", 2)]);
        Assert.Equal(new[] { "app" }, snapshot.NamesInSession(1).ToArray());
        Assert.Equal(new[] { "svc" }, snapshot.NamesInSession(0).ToArray());
        Assert.Empty(snapshot.NamesInSession(9));
        using var self = Process.GetCurrentProcess();
        Assert.Contains(self.ProcessName, ProcessSnapshot.CaptureNamesInSession(self.SessionId));
        Assert.Contains(self.ProcessName, ProcessSnapshot.CaptureNames());
    }

    [Fact]
    public void AskingAboutOneFileLooksOnlyAtProgramsOfThatName()
    {
        using var self = Process.GetCurrentProcess();
        Assert.True(ProcessSnapshot.IsPathRunning(self.MainModule!.FileName));
        Assert.True(ProcessSnapshot.IsPathRunning(self.MainModule.FileName.Replace('\\', '/')));
        Assert.False(ProcessSnapshot.IsPathRunning(Path.Combine(Path.GetTempPath(), Path.GetFileName(self.MainModule.FileName))));
        Assert.False(ProcessSnapshot.IsPathRunning(""));
    }

    [Fact]
    public void ProcessProbeFindsFilesOfProgramsThatCannotBeOpened()
    {
        // SYSTEM's own processes cannot be opened by a standard account but are still named.
        var named = ProcessSnapshot.Capture().Processes.Where(x => x.Pid > 4 && x.SessionId == 0 && x.Path is not null).ToList();
        Assert.NotEmpty(named);
        Assert.All(named.Take(5), x => Assert.Equal(x.Path, CanonicalPath.Normalize(NtProcessInfo.FileOf(x.Pid)), ignoreCase: true));
    }
}

public sealed class CanonicalPathTests
{
    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    [Theory]
    [InlineData(@"C:\Program Files\AMD\CNext\CNext\\cncmd.exe", @"C:\Program Files\AMD\CNext\CNext\cncmd.exe")]
    [InlineData(@"\??\C:\Windows\System32\cmd.exe", @"C:\Windows\System32\cmd.exe")]
    [InlineData(@"\\?\C:\Windows\System32\cmd.exe", @"C:\Windows\System32\cmd.exe")]
    [InlineData(@"\\?\UNC\server\share\x.exe", @"\\server\share\x.exe")]
    [InlineData("\"C:/Windows/System32/../System32/cmd.exe\"", @"C:\Windows\System32\cmd.exe")]
    [InlineData(@"  ""C:\Apps\.\a.exe""  ", @"C:\Apps\a.exe")]
    [InlineData(@"C:\Apps\a.exe", @"C:\Apps\a.exe")]
    public void DifferentSpellingsOfOneFileComeOutTheSame(string input, string expected) => Assert.Equal(expected, CanonicalPath.Normalize(input));

    [Fact]
    public void TheSystemRootPrefixIsTheWindowsFolder() =>
        Assert.Equal(Path.Combine(Windows, @"System32\smss.exe"), CanonicalPath.Normalize(@"\SystemRoot\System32\smss.exe"), ignoreCase: true);

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("cmd.exe", "cmd.exe")]
    public void NothingAndBareNamesAreLeftAlone(string? input, string expected) => Assert.Equal(expected, CanonicalPath.Normalize(input));

    [Fact]
    public void AShortNameIsExpandedToTheLongOne()
    {
        var folder = Path.Combine(Path.GetTempPath(), "TidyWindowLongFolderName" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "SomeLongFileName.exe");
            File.WriteAllBytes(file, [0]);
            var buffer = new StringBuilder(512);
            if (GetShortPathNameW(file, buffer, buffer.Capacity) == 0 || !buffer.ToString().Contains('~')) return;
            Assert.Equal(Path.GetFullPath(file), CanonicalPath.Normalize(buffer.ToString()), ignoreCase: true);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void APlainFileIsNotAnAppExecutionAlias()
    {
        using var self = Process.GetCurrentProcess();
        Assert.Null(CanonicalPath.ResolveAppExecutionAlias(self.MainModule!.FileName));
        Assert.Null(CanonicalPath.ResolveAppExecutionAlias(Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N") + ".exe")));
    }

    [Fact]
    public void AnAliasUnderWindowsAppsResolvesToItsProgramWhenOneExists()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");
        if (!Directory.Exists(folder)) return;
        foreach (var alias in Directory.EnumerateFiles(folder, "*.exe").Take(20))
        {
            var found = CanonicalPath.ResolveAppExecutionAlias(alias);
            if (found is not { Target.Length: > 0 }) continue;
            Assert.Equal(Path.GetFullPath(found.Value.Target!), CanonicalPath.Normalize(alias), ignoreCase: true);
            Assert.False(string.IsNullOrEmpty(found.Value.PackageFamily));
            return;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string longPath, StringBuilder shortPath, int size);
}

public sealed class LiveProcessMonitorTests
{
    private static ProcessEntry P(int pid, string name, long created = 0) => new(pid, 1, 1, created == 0 ? pid : created, 0, name);

    private static bool WaitFor(Func<bool> done, int milliseconds = 4000)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            if (done()) return true;
            Thread.Sleep(10);
        }
        return done();
    }

    // A made-up PC: tests change the list and the monitor looks at it.
    private sealed class FakePc
    {
        private readonly object gate = new();
        private List<ProcessEntry> list = [P(1, "a"), P(2, "b")];
        public IReadOnlyList<ProcessEntry> Read() { lock (gate) return [.. list]; }
        public void Start(ProcessEntry entry) { lock (gate) list.Add(entry); }
        public void End(int pid) { lock (gate) list.RemoveAll(x => x.Pid == pid); }
    }

    private static LiveProcessMonitor Fast(FakePc pc) => new(pc.Read, 40, 15, new ProcessImageCache());

    // Far below the minute-long tick these tests use, so hearing in time still proves the tick was not what noticed; generous because a busy build machine can hold thread pool callbacks back for seconds.
    private const int KernelNoticeMilliseconds = 20_000;

    [Fact]
    public void ANewProcessIsReportedOnceAndAQuietPcIsNotReportedAtAll()
    {
        var pc = new FakePc();
        using var monitor = Fast(pc);
        var heard = new List<ProcessSnapshot>();
        using var subscription = monitor.Subscribe(snapshot => { lock (heard) heard.Add(snapshot); });
        Assert.True(WaitFor(() => monitor.Looks >= 3), "the monitor never looked");
        // Nothing changed, so nobody is told, however often it looks.
        lock (heard) Assert.Empty(heard);

        pc.Start(P(3, "newcomer"));
        Assert.True(WaitFor(() => { lock (heard) return heard.Count > 0; }));
        Thread.Sleep(250);
        lock (heard)
        {
            Assert.Single(heard);
            Assert.Contains("newcomer", heard[0].Names);
        }
        pc.End(3);
        Assert.True(WaitFor(() => { lock (heard) return heard.Count == 2; }));
        lock (heard) Assert.DoesNotContain("newcomer", heard[1].Names);
    }

    [Fact]
    public void AnIdleMonitorReadsNothingAndAHiddenWindowStopsIt()
    {
        var pc = new FakePc();
        using var monitor = Fast(pc);
        Thread.Sleep(200);
        Assert.Equal(0, monitor.Looks);
        Assert.False(monitor.IsRunning);

        var heard = 0;
        var subscription = monitor.Subscribe(_ => Interlocked.Increment(ref heard));
        Assert.True(monitor.IsRunning);
        Assert.True(WaitFor(() => monitor.Looks >= 2));

        // Minimized: nothing is read.
        monitor.SetVisible(false);
        Assert.False(monitor.IsRunning);
        Thread.Sleep(100);
        var frozen = monitor.Looks;
        pc.Start(P(7, "while-hidden"));
        Thread.Sleep(300);
        Assert.Equal(frozen, monitor.Looks);
        Assert.Equal(0, Volatile.Read(ref heard));

        // Shown again: one look at once catches up on what happened meanwhile.
        monitor.SetVisible(true);
        Assert.True(WaitFor(() => Volatile.Read(ref heard) == 1));

        // Nobody listening: nothing is read.
        subscription.Dispose();
        Assert.False(monitor.IsRunning);
        Thread.Sleep(100);
        var stopped = monitor.Looks;
        Thread.Sleep(300);
        Assert.Equal(stopped, monitor.Looks);
        Assert.Equal(0, monitor.SubscriberCount);
    }

    [Fact]
    public void TheMonitorSaysWhenItStartsAndStopsLooking()
    {
        using var monitor = Fast(new FakePc());
        var events = new List<bool>();
        monitor.RunningChanged += running => { lock (events) events.Add(running); };
        var first = monitor.Subscribe(_ => { });
        var second = monitor.Subscribe(_ => { });
        first.Dispose();
        lock (events) Assert.Equal(new[] { true }, events.ToArray());
        second.Dispose();
        lock (events) Assert.Equal(new[] { true, false }, events.ToArray());
    }

    [Fact]
    public void AWindowEventLooksAtOnceAndOnlyAWindowAwarePageHearsOfATitleChange()
    {
        var pc = new FakePc();
        // A slow tick, so only the window event can be what makes it look in time.
        using var monitor = new LiveProcessMonitor(pc.Read, 60_000, 20, new ProcessImageCache());
        int plain = 0, aware = 0;
        using var a = monitor.Subscribe(_ => Interlocked.Increment(ref plain));
        using var b = monitor.Subscribe(_ => Interlocked.Increment(ref aware), windowAware: true);
        Assert.True(WaitFor(() => monitor.Looks >= 1));

        // A title changed: no process came or went, so only the window-aware page is told.
        monitor.NotifyWindowActivity(titleChanged: true);
        Assert.True(WaitFor(() => Volatile.Read(ref aware) == 1));
        Assert.Equal(0, Volatile.Read(ref plain));

        // A process started: everybody is told, quickly.
        pc.Start(P(9, "opened"));
        monitor.NotifyWindowActivity();
        Assert.True(WaitFor(() => Volatile.Read(ref plain) == 1 && Volatile.Read(ref aware) == 2, KernelNoticeMilliseconds));
    }

    [Fact]
    public void ALookNeverOverlapsAnotherAndAFailingPageDoesNotSilenceTheRest()
    {
        var pc = new FakePc();
        var inside = 0; var worst = 0;
        using var monitor = new LiveProcessMonitor(() => { var now = Interlocked.Increment(ref inside); worst = Math.Max(worst, now); Thread.Sleep(15); Interlocked.Decrement(ref inside); return pc.Read(); }, 5, 1, new ProcessImageCache());
        var heard = 0;
        using var bad = monitor.Subscribe(_ => throw new InvalidOperationException("a page broke"));
        using var good = monitor.Subscribe(_ => Interlocked.Increment(ref heard));
        Assert.True(WaitFor(() => monitor.Looks >= 3));
        pc.Start(P(5, "x"));
        for (var i = 0; i < 20; i++) monitor.NotifyWindowActivity();
        Assert.True(WaitFor(() => Volatile.Read(ref heard) >= 1));
        Assert.Equal(1, worst);
    }

    [Fact]
    public void AClosingProgramIsNoticedAtOnceByTheKernelNotAtTheNextTick()
    {
        var child = TestProcesses.Start(30);
        try
        {
            // The tick is a minute long, so only the kernel wait can be what notices.
            using var monitor = new LiveProcessMonitor(null, 60_000, 30, new ProcessImageCache());
            var gone = new ManualResetEventSlim();
            ProcessSnapshot? last = null;
            using var subscription = monitor.Subscribe(snapshot => { last = snapshot; if (snapshot.Processes.All(x => x.Pid != child.Id)) gone.Set(); });
            Assert.True(WaitFor(() => monitor.Looks >= 1), "no first look");
            monitor.WatchPids(this, [child.Id]);
            Assert.Equal(1, monitor.KernelWaitCount);

            child.Kill();
            Assert.True(gone.Wait(KernelNoticeMilliseconds), "the closing program was not noticed");
            Assert.DoesNotContain(last!.Processes, x => x.Pid == child.Id);
            // The wait ends with its program, and its handle with it.
            Assert.True(WaitFor(() => monitor.KernelWaitCount == 0));
        }
        finally { TestProcesses.Stop(child); }
    }

    [Fact]
    public void AProgramStillListedRightAfterItEndedIsLookedForAgain()
    {
        var child = TestProcesses.Start(30);
        try
        {
            // Windows can signal the exit a moment before the process leaves the list: the first two looks after it still show it.
            var pc = new FakePc();
            pc.Start(P(child.Id, "closing"));
            var stale = 2;
            using var monitor = new LiveProcessMonitor(() =>
            {
                var list = pc.Read();
                if (child.HasExited && Interlocked.Decrement(ref stale) < 0) { pc.End(child.Id); list = pc.Read(); }
                return list;
            }, 60_000, 30, new ProcessImageCache());
            var gone = new ManualResetEventSlim();
            using var subscription = monitor.Subscribe(snapshot => { if (snapshot.Processes.All(x => x.Pid != child.Id)) gone.Set(); });
            Assert.True(WaitFor(() => monitor.Looks >= 1), "no first look");
            monitor.WatchPids(this, [child.Id]);

            child.Kill();
            Assert.True(gone.Wait(KernelNoticeMilliseconds), "the closing program was not looked for again");
        }
        finally { TestProcesses.Stop(child); }
    }
    [Fact]
    public void ARealProgramThatStartsIsFoundByTheLightLook()
    {
        using var monitor = new LiveProcessMonitor(null, 100, 30, new ProcessImageCache());
        var found = new ManualResetEventSlim();
        Process? child = null;
        using var subscription = monitor.Subscribe(snapshot => { var pid = child?.Id; if (pid is not null && snapshot.Processes.Any(x => x.Pid == pid)) found.Set(); });
        Assert.True(WaitFor(() => monitor.Looks >= 1));
        child = TestProcesses.Start(20);
        try { Assert.True(found.Wait(5000), "the new program was not found"); }
        finally { TestProcesses.Stop(child); }
    }

    [Fact]
    public void PausingAndUnsubscribingReleaseEveryHandle()
    {
        var child = TestProcesses.Start(30);
        try
        {
            using var monitor = new LiveProcessMonitor(null, 60_000, 30, new ProcessImageCache());
            var subscription = monitor.Subscribe(_ => { });
            monitor.WatchPids(this, [child.Id, int.MaxValue - 1, 0, 4]);
            Assert.Equal(1, monitor.KernelWaitCount);

            // Hidden: the handles go; shown again: they come back for the same programs.
            monitor.SetVisible(false);
            Assert.Equal(0, monitor.KernelWaitCount);
            monitor.SetVisible(true);
            Assert.Equal(1, monitor.KernelWaitCount);

            // Replacing what an owner watches replaces its handles.
            monitor.WatchPids(this, []);
            Assert.Equal(0, monitor.KernelWaitCount);
            monitor.WatchPids(this, [child.Id]);
            subscription.Dispose();
            Assert.Equal(0, monitor.KernelWaitCount);
            Assert.False(monitor.IsRunning);
        }
        finally { TestProcesses.Stop(child); }
    }

    [Fact]
    public void NoMoreThanSixtyFourProgramsAreWatchedByTheKernel()
    {
        var children = Enumerable.Range(0, 3).Select(_ => TestProcesses.Start(20)).ToList();
        try
        {
            using var monitor = new LiveProcessMonitor(null, 60_000, 30, new ProcessImageCache());
            using var subscription = monitor.Subscribe(_ => { });
            monitor.WatchPids(this, children.Select(x => x.Id));
            Assert.Equal(3, monitor.KernelWaitCount);
            monitor.WatchPids(this, Enumerable.Range(10_000, 500));
            Assert.InRange(monitor.KernelWaitCount, 0, 64);
        }
        finally { foreach (var child in children) TestProcesses.Stop(child); }
    }

    [Fact]
    public void DisposingStopsEverythingAndLaterCallsDoNothing()
    {
        var pc = new FakePc();
        var monitor = Fast(pc);
        var heard = 0;
        var subscription = monitor.Subscribe(_ => Interlocked.Increment(ref heard));
        Assert.True(WaitFor(() => monitor.Looks >= 2));
        monitor.Dispose();
        monitor.Dispose();
        var looks = monitor.Looks;
        pc.Start(P(50, "late"));
        monitor.NotifyWindowActivity();
        monitor.WatchPids(this, [Environment.ProcessId]);
        monitor.SetVisible(false); monitor.SetVisible(true);
        subscription.Dispose();
        using var after = monitor.Subscribe(_ => Interlocked.Increment(ref heard));
        Thread.Sleep(250);
        Assert.Equal(looks, monitor.Looks);
        Assert.Equal(0, heard);
        Assert.Equal(0, monitor.KernelWaitCount);
        Assert.False(monitor.IsRunning);
    }
}

public sealed class ServiceStatusTests
{
    [Fact]
    public void RunningServicesAreListedWithTheirProcessWithoutAdministratorRights()
    {
        var running = ServiceStatusSnapshot.Read();
        Assert.NotEmpty(running);
        // The event log service runs on every Windows PC, as long as Windows does.
        Assert.True(running.TryGetValue("EventLog", out var pid) && pid > 0);
        Assert.True(running.ContainsKey("eventlog"));
        Assert.DoesNotContain("NoSuchServiceAnywhere", running.Keys);
    }

    [Fact]
    public void ASubscriptionWorksWithoutAdministratorRightsAndDisposesCleanly()
    {
        var watcher = new ServiceStatusWatcher(["Dhcp", "EventLog", "Winmgmt", "NoSuchServiceAnywhere", "dhcp"]);
        Assert.InRange(watcher.Watching, 1, 3);
        watcher.Changed += () => { };
        watcher.Dispose();
        watcher.Dispose();
    }

    [Fact]
    public void ManySubscriptionsCanBeMadeAndLetGoOf()
    {
        for (var round = 0; round < 20; round++)
        {
            using var watcher = new ServiceStatusWatcher(ServiceStatusSnapshot.Read().Keys.Take(30));
            Assert.True(watcher.Watching > 0);
        }
        using var empty = new ServiceStatusWatcher([]);
        Assert.Equal(0, empty.Watching);
    }
}

public sealed class LiveProcessesTests
{
    [Fact]
    public void TheStartTimeTheAppsCarryIsTheOneTheFrameworkReports()
    {
        using var self = Process.GetCurrentProcess();
        var record = ProcessSnapshot.Capture().Processes.Single(x => x.Pid == self.Id);
        Assert.Equal(self.StartTime.Ticks, LiveProcesses.TicksOf(record.CreateTime));
        Assert.Equal(0, LiveProcesses.TicksOf(0));
    }

    [Fact]
    public void WindowedAppsHaveNoPhantomWindowsAndAgreeWithPriorityAndSetPriority()
    {
        var live = new LiveProcesses();
        var apps = live.Windowed();
        Assert.DoesNotContain(apps, x => x.Id == Environment.ProcessId);
        // A Store app is listed as itself, never as the host its window sits in, and each app once.
        Assert.DoesNotContain(apps, x => string.Equals(x.Name, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(apps.Count, apps.Select(x => x.Id).Distinct().Count());
        Assert.All(apps, x => Assert.False(string.IsNullOrWhiteSpace(x.Title)));
        foreach (var app in apps.Where(x => x.Priority is not null).Take(10))
        {
            // The same number the list carries finds the same app again, and a different one does not.
            var again = live.Priority(app.Id, app.StartTicks);
            if (again is null) Assert.Throws<ArgumentException>(() => Process.GetProcessById(app.Id).Dispose());
            Assert.Null(live.Priority(app.Id, app.StartTicks + 1));
            Assert.Throws<InvalidOperationException>(() => live.SetPriority(app.Id, app.StartTicks + 1, ProcessPriorityClass.Normal));
        }
    }

    [Fact]
    public void AppsThatCannotBeReadAreStillListedWithNoPriority()
    {
        // Programs run as administrator cannot be opened by a standard account; listing them must not need to.
        var apps = new LiveProcesses().Windowed();
        Assert.All(apps.Where(x => x.Priority is null), x => Assert.True(x.StartTicks > 0));
    }
}
