using System.Runtime.Versioning;
using System.Xml.Linq;
using Microsoft.Win32;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

internal sealed class LockClock
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    public DateTimeOffset Read() => Now;
    public void Add(TimeSpan span) => Now += span;
}

internal sealed class MemoryLockStore : IStartupLockStore
{
    public List<StartupLockRule> Items = [];
    public Dictionary<string, StartupLockStatus> Kept = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<StartupLockRule> Rules() => [.. Items];
    public void Save(StartupLockRule rule) { Items.RemoveAll(x => string.Equals(x.Id, rule.Id, StringComparison.OrdinalIgnoreCase)); Items.Add(rule); }
    public bool Remove(string id) { Kept.Remove(id); return Items.RemoveAll(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) > 0; }
    public IReadOnlyDictionary<string, StartupLockStatus> Statuses() => new Dictionary<string, StartupLockStatus>(Kept, StringComparer.OrdinalIgnoreCase);
    public int StatusSaves;
    public void SaveStatuses(IReadOnlyCollection<StartupLockStatus> statuses) { StatusSaves++; Kept = statuses.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase); }
}

internal sealed class FakeScheduler : IStartupTaskScheduler
{
    public List<string> Calls = [];
    public bool MachineInstalled;
    public void EnsureUserGuard(string guardExe, string userSid) => Calls.Add($"ensure-user {userSid}");
    public void RemoveUserGuard() => Calls.Add("remove-user");
    public void EnsureMachineGuard(string guardExe, bool periodic) { MachineInstalled = true; Calls.Add($"ensure-machine {(periodic ? "periodic" : "boot")}"); }
    public void RemoveMachineGuard() { MachineInstalled = false; Calls.Add("remove-machine"); }
    public bool MachineGuardInstalled() => MachineInstalled;
    public bool RunMachineGuard() { Calls.Add("run-machine"); return MachineInstalled; }
    public bool RunUserGuard() { Calls.Add("run-user"); return true; }
}

internal sealed class FakeSignal : IStartupGuardSignal
{
    public int Reloads, Stops;
    public void Reload() => Reloads++;
    public void Stop() => Stops++;
}

public sealed class StartupLockEngineTests
{
    private const string Exe = @"C:\Apps\daxon.exe";
    private const string RunId = "run|user|Run|Daxon";

    private static FakeStartupPc Pc()
    {
        var pc = new FakeStartupPc();
        pc.Add(Exe);
        pc.Runs.Add(new(StartupScope.User, false, "Daxon", $"\"{Exe}\""));
        return pc;
    }

    private static StartupLockRule RuleFor(FakeStartupPc pc, string id, bool keepRemoved = false, bool shadow = false)
    {
        var entry = StartupScan.Find(pc, id)!;
        return new(entry.Id, entry.Name, entry.Kind, entry.Scope, entry.Source, entry.Key, entry.ExePath, keepRemoved, shadow, DateTimeOffset.UnixEpoch);
    }

    private static void TurnOff(FakeStartupPc pc, string key = "User|Run|Daxon") => pc.ApprovedState[key] = StartupApproved.Make(false, DateTimeOffset.UnixEpoch);
    private static void ComeBack(FakeStartupPc pc, string key = "User|Run|Daxon") => pc.ApprovedState[key] = StartupApproved.Make(true, DateTimeOffset.UnixEpoch);

    private static StartupLockEngine Engine(FakeStartupPc pc, LockClock clock, StartupLockMode mode = StartupLockMode.User) => new(pc, pc, mode, clock.Read);

    [Fact]
    public void AnItemThatIsAlreadyOffIsNotWrittenTo()
    {
        var pc = Pc(); TurnOff(pc);
        var result = Engine(pc, new()).Enforce(RuleFor(pc, RunId), null);
        Assert.Equal(StartupLockOutcome.Compliant, result.Outcome);
        Assert.Empty(pc.Writes);
        Assert.Equal(0, result.Status.BlockedCount);
    }

    [Fact]
    public void AnItemThatCameBackIsSwitchedOffOnceAndThenLeftAlone()
    {
        var pc = Pc(); TurnOff(pc);
        var clock = new LockClock(); var engine = Engine(pc, clock);
        var rule = RuleFor(pc, RunId);
        ComeBack(pc);

        var first = engine.Enforce(rule, null);

        Assert.Equal(StartupLockOutcome.Blocked, first.Outcome);
        Assert.Equal(["approved User Run Daxon False"], pc.Writes);
        Assert.False(StartupScan.Find(pc, RunId)!.Enabled);
        Assert.Equal((1, clock.Now), (first.Status.BlockedCount, first.Status.LastBlockedUtc!.Value));
        // Its own write is not a comeback: looking again changes nothing, so there is nothing to set it off.
        var second = engine.Enforce(rule, first.Status);
        Assert.Equal(StartupLockOutcome.Compliant, second.Outcome);
        Assert.Single(pc.Writes);
    }

    [Fact]
    public void ARemovedItemThatTurnsUpAgainIsTakenOutAndItsOffRecordIsKept()
    {
        var pc = Pc();
        var rule = RuleFor(pc, RunId, keepRemoved: true);
        // Taken out earlier: the value is gone and the writer forgot Explorer's record, as it does for any removal.
        pc.Runs.Clear();
        Assert.Equal(StartupLockOutcome.Absent, Engine(pc, new()).Enforce(rule, null).Outcome);
        Assert.Empty(pc.Writes);

        // The app writes the value again, without touching Explorer's record.
        pc.Runs.Add(new(StartupScope.User, false, "Daxon", $"\"{Exe}\""));
        var result = Engine(pc, new()).Enforce(rule, null);

        Assert.Equal(StartupLockOutcome.Blocked, result.Outcome);
        // The value goes, and then the 03 record is written back (a removal alone forgets it), in that order.
        Assert.Equal(["remove-run User Run Daxon", "approved User Run Daxon False"], pc.Writes);
        Assert.False(StartupApproved.IsEnabled(pc.ApprovedState["User|Run|Daxon"]));
        Assert.Empty(pc.Runs);
    }

    [Fact]
    public void AValueWrittenBackBehindARetained03RecordIsStillTakenOutAgain()
    {
        var pc = Pc();
        var rule = RuleFor(pc, RunId, keepRemoved: true);
        TurnOff(pc);   // the record Windows would already honour
        var result = Engine(pc, new()).Enforce(rule, null);
        Assert.Equal(StartupLockOutcome.Blocked, result.Outcome);
        Assert.Empty(pc.Runs);
        Assert.Equal(3, pc.ApprovedState["User|Run|Daxon"][0]);
    }

    [Fact]
    public void AStartupFolderShortcutIsKeptRemovedTheSameWay()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\acme.exe");
        pc.Folder.Add(new(StartupScope.User, "Acme.lnk", @"C:\Startup\Acme.lnk", @"C:\Apps\acme.exe", ""));
        var rule = RuleFor(pc, "folder|user|Acme.lnk", keepRemoved: true);
        var result = Engine(pc, new()).Enforce(rule, null);
        Assert.Equal(StartupLockOutcome.Blocked, result.Outcome);
        Assert.Equal(["remove-folder User Acme.lnk", "approved User StartupFolder Acme.lnk False"], pc.Writes);
    }

    [Fact]
    public void ASwitchedOffItemThatIsBrieflyMissingKeepsItsRule()
    {
        var pc = Pc(); TurnOff(pc);
        var rule = RuleFor(pc, RunId);
        var store = new MemoryLockStore(); store.Save(rule);
        // An updater deletes and writes its Run value within milliseconds: a look in between finds nothing.
        pc.Runs.Clear();
        var sweeper = new StartupLockSweeper(Engine(pc, new()), store);
        var result = Assert.Single(sweeper.Sweep());
        Assert.Equal(StartupLockOutcome.Absent, result.Outcome);
        Assert.Single(store.Rules());
        Assert.Empty(pc.Writes);
    }

    [Fact]
    public void ARuleIsCheckedAgainstTheItemItsIdFinds()
    {
        var pc = Pc();
        var good = RuleFor(pc, RunId);
        var edited = good with { Key = "SomethingElse" };
        var result = Engine(pc, new()).Enforce(edited, null);
        Assert.Equal(StartupLockOutcome.Refused, result.Outcome);
        Assert.Empty(pc.Writes);
        Assert.True(StartupScan.Find(pc, RunId)!.Enabled);
    }

    [Fact]
    public void AProtectedItemIsNeverChangedEvenWithARuleForIt()
    {
        var pc = new FakeStartupPc();
        const string path = @"C:\Windows\System32\SecurityHealthSystray.exe";
        pc.Add(path, "Microsoft Corporation");
        pc.Runs.Add(new(StartupScope.Machine, false, "SecurityHealth", path));
        var entry = StartupScan.Find(pc, "run|machine|Run|SecurityHealth")!;
        Assert.False(entry.CanChange);
        // A hand-made rule file naming it, as an edited one could.
        var rule = new StartupLockRule(entry.Id, entry.Name, entry.Kind, entry.Scope, entry.Source, entry.Key, entry.ExePath, false, false, DateTimeOffset.UnixEpoch);
        TurnOff(pc, "Machine|Run|SecurityHealth"); ComeBack(pc, "Machine|Run|SecurityHealth");
        pc.Writes.Clear();

        var result = Engine(pc, new(), StartupLockMode.Machine).Enforce(rule, null);

        Assert.Equal(StartupLockOutcome.Refused, result.Outcome);
        Assert.Empty(pc.Writes);
    }

    [Fact]
    public void AWriteWindowsRefusesIsReportedAndIsNotCountedAsBlocked()
    {
        var pc = Pc(); TurnOff(pc);
        var rule = RuleFor(pc, RunId);
        ComeBack(pc);
        pc.DenyWrites = true;
        var result = Engine(pc, new()).Enforce(rule, null);
        Assert.Equal(StartupLockOutcome.WriteFailed, result.Outcome);
        Assert.Equal(0, result.Status.BlockedCount);
        Assert.Equal(StartupLockState.Active, result.Status.State);
        Assert.Contains("denied", result.Message);
    }

    [Fact]
    public void EveryKindOfItemIsPutBackTheWayItsOwnSwitchWorks()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe"); pc.Add(@"C:\Apps\svc.exe"); pc.Add(@"C:\Apps\acme.exe"); pc.Add(@"C:\Program Files\WindowsApps\Acme\acme.exe");
        pc.Folder.Add(new(StartupScope.User, "Acme.lnk", @"C:\Startup\Acme.lnk", @"C:\Apps\acme.exe", ""));
        pc.TaskList.Add(new(@"\Acme\Sync", "Sync", "", "Acme", true, @"C:\Apps\a.exe", "", true, false, "me"));
        pc.ServiceList.Add(new("Acme", "Acme", "", "\"C:\\Apps\\svc.exe\"", 0x10, 2, true, "LocalSystem", []));
        pc.Store.Add(new("Acme.App_8wekyb3d8bbwe", "StartTask", 2, "Acme.App_1.0_x64__8wekyb3d8bbwe", "Acme App", "Acme", @"C:\Program Files\WindowsApps\Acme\acme.exe"));
        pc.Runs.Add(new(StartupScope.Machine, false, "WideRun", @"C:\Apps\a.exe"));

        var clock = new LockClock();
        var user = Engine(pc, clock);
        var machine = Engine(pc, clock, StartupLockMode.Machine);
        string[] userIds = ["folder|user|Acme.lnk", @"task|user|\Acme\Sync", "store|user|Acme.App_8wekyb3d8bbwe|StartTask"];
        string[] machineIds = ["service|machine|Acme", "run|machine|Run|WideRun"];
        foreach (var id in userIds) Assert.Equal(StartupLockOutcome.Blocked, user.Enforce(RuleFor(pc, id), null).Outcome);
        foreach (var id in machineIds) Assert.Equal(StartupLockOutcome.Blocked, machine.Enforce(RuleFor(pc, id), null).Outcome);

        Assert.Contains("approved User StartupFolder Acme.lnk False", pc.Writes);
        Assert.Contains(@"task \Acme\Sync False", pc.Writes);
        Assert.Contains("store Acme.App_8wekyb3d8bbwe StartTask False", pc.Writes);
        // A service goes to Manual, never Disabled, so Windows can still start it for something that asks.
        Assert.Contains("service Acme 3 False", pc.Writes);
        Assert.Contains("approved Machine Run WideRun False", pc.Writes);
        foreach (var id in userIds.Concat(machineIds)) Assert.False(StartupScan.Find(pc, id)?.Enabled ?? false);
    }

    [Fact]
    public void APersonsWatcherOnlyLooksAtAWindowsWideRuleAndSaysTheSweepHasWorkToDo()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe");
        pc.Runs.Add(new(StartupScope.Machine, false, "WideRun", @"C:\Apps\a.exe"));
        var rule = RuleFor(pc, "run|machine|Run|WideRun");
        var result = Engine(pc, new()).Enforce(rule, null);
        Assert.Equal(StartupLockOutcome.NeedsMachine, result.Outcome);
        Assert.Empty(pc.Writes);
        TurnOff(pc, "Machine|Run|WideRun");
        Assert.Equal(StartupLockOutcome.Compliant, Engine(pc, new()).Enforce(rule, null).Outcome);
    }

    [Fact]
    public void AWindowsWideItemKeptOffForOnePersonOnlyWritesTheirOwnRecord()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe");
        pc.Runs.Add(new(StartupScope.Machine, false, "WideRun", @"C:\Apps\a.exe"));
        var rule = RuleFor(pc, "run|machine|Run|WideRun", shadow: true);
        var engine = Engine(pc, new());
        Assert.True(engine.Writes(rule));
        Assert.False(Engine(pc, new(), StartupLockMode.Machine).Writes(rule));

        var result = engine.Enforce(rule, null);

        Assert.Equal(StartupLockOutcome.Blocked, result.Outcome);
        Assert.Equal(["approved User Run WideRun False"], pc.Writes);
        // The same reading the page uses counts a machine-wide item switched off for this person as off.
        Assert.False(StartupScan.Find(pc, rule.Id)!.Enabled);
    }

    // ---- The circuit breaker ----

    private static (StartupLockResult Result, StartupLockStatus Status) Comeback(StartupLockEngine engine, FakeStartupPc pc, StartupLockRule rule, StartupLockStatus? status, bool final = false)
    {
        ComeBack(pc);
        var result = engine.Enforce(rule, status, final);
        return (result, result.Status);
    }

    [Fact]
    public void ThreeComebacksInAMinuteStartACoolDownAndNothingIsWrittenUntilItEnds()
    {
        var pc = Pc(); TurnOff(pc);
        var clock = new LockClock(); var engine = Engine(pc, clock);
        var rule = RuleFor(pc, RunId);
        StartupLockStatus? status = null;
        StartupLockResult result = null!;
        for (var i = 0; i < 3; i++) { (result, status) = Comeback(engine, pc, rule, status); clock.Add(TimeSpan.FromSeconds(1)); }

        Assert.Equal(StartupLockOutcome.Blocked, result.Outcome);
        Assert.Equal(StartupLockState.CoolingDown, status!.State);
        Assert.Equal(clock.Now - TimeSpan.FromSeconds(1) + TimeSpan.FromMinutes(1), status.RetryAfterUtc);
        Assert.Equal(3, status.BlockedCount);
        var writes = pc.Writes.Count;

        clock.Add(TimeSpan.FromSeconds(20));
        (result, status) = Comeback(engine, pc, rule, status);
        Assert.Equal(StartupLockOutcome.Paused, result.Outcome);
        Assert.Equal(writes, pc.Writes.Count);
        Assert.True(StartupScan.Find(pc, RunId)!.Enabled);

        // Once the minute is over, the next look puts it right again.
        clock.Add(TimeSpan.FromMinutes(1));
        (result, status) = Comeback(engine, pc, rule, status);
        Assert.Equal(StartupLockOutcome.Blocked, result.Outcome);
        Assert.Equal(StartupLockState.Active, status.State);
        Assert.False(StartupScan.Find(pc, RunId)!.Enabled);
    }

    [Fact]
    public void SixComebacksInHalfAnHourPauseTheRuleUntilTheyPressResume()
    {
        var pc = Pc(); TurnOff(pc); pc.Running.Add(Exe);
        var clock = new LockClock(); var engine = Engine(pc, clock);
        var rule = RuleFor(pc, RunId);
        StartupLockStatus? status = null;
        StartupLockResult result = null!;
        // The comebacks of the first minute, then three more just after the cool-down.
        foreach (var gap in new[] { 1, 1, 60, 1, 1 }) { (result, status) = Comeback(engine, pc, rule, status); clock.Add(TimeSpan.FromSeconds(gap)); }
        Assert.Equal(StartupLockState.Active, status!.State);
        var writes = pc.Writes.Count;

        (result, status) = Comeback(engine, pc, rule, status);

        Assert.Equal(StartupLockOutcome.Conflict, result.Outcome);
        Assert.Equal(StartupLockState.Conflict, status.State);
        Assert.True(status.RunningWhenPaused);
        Assert.Equal(5, status.BlockedCount);
        Assert.Equal(writes, pc.Writes.Count);
        Assert.Contains("Daxon", status.Note);
        Assert.Contains("6 times", status.Note);
        Assert.Contains("Daxon", StartupLockText.Conflict("Daxon", status));
        Assert.Contains("Resume", StartupLockText.Conflict("Daxon", status));
        Assert.True(StartupScan.Find(pc, RunId)!.Enabled);

        // Hours later it is still paused, and nothing is written.
        clock.Add(TimeSpan.FromHours(3));
        (result, status) = Comeback(engine, pc, rule, status);
        Assert.Equal(StartupLockOutcome.Paused, result.Outcome);
        Assert.Equal(writes, pc.Writes.Count);

        // The last look before sign-out goes through the pause once and counts nothing.
        (result, var afterFinal) = Comeback(engine, pc, rule, status, final: true);
        Assert.Equal(StartupLockOutcome.Blocked, result.Outcome);
        Assert.Equal(StartupLockState.Conflict, afterFinal.State);
        Assert.Equal(status.BlockedCount + 1, afterFinal.BlockedCount);
        Assert.False(StartupScan.Find(pc, RunId)!.Enabled);

        // Resume forgets everything it counted.
        var resumed = StartupLockEngine.Resume(afterFinal, rule.Id);
        Assert.Equal((StartupLockState.Active, 0, 0, ""), (resumed.State, resumed.Reverts.Count, resumed.Backoff, resumed.Note));
        Assert.Equal(afterFinal.BlockedCount, resumed.BlockedCount);
        (result, _) = Comeback(engine, pc, rule, resumed);
        Assert.Equal(StartupLockOutcome.Blocked, result.Outcome);
    }

    [Fact]
    public void EachCoolDownIsLongerThanTheLastAndAQuietHalfHourStartsOverAtOneMinute()
    {
        var pc = Pc(); TurnOff(pc);
        var clock = new LockClock(); var engine = Engine(pc, clock);
        var rule = RuleFor(pc, RunId);
        StartupLockStatus? status = null;
        for (var i = 0; i < 3; i++) { (_, status) = Comeback(engine, pc, rule, status); clock.Add(TimeSpan.FromSeconds(1)); }
        Assert.Equal(TimeSpan.FromMinutes(1), status!.RetryAfterUtc - (clock.Now - TimeSpan.FromSeconds(1)));

        // One comeback near the end of the half hour keeps the earlier ones from being forgotten entirely, then a second burst.
        clock.Add(TimeSpan.FromMinutes(28));
        (_, status) = Comeback(engine, pc, rule, status);
        clock.Add(TimeSpan.FromMinutes(2));
        for (var i = 0; i < 3; i++) { (_, status) = Comeback(engine, pc, rule, status); clock.Add(TimeSpan.FromSeconds(1)); }
        Assert.Equal(StartupLockState.CoolingDown, status!.State);
        Assert.Equal(TimeSpan.FromMinutes(5), status.RetryAfterUtc - (clock.Now - TimeSpan.FromSeconds(1)));

        // A quiet half hour forgets the comebacks and the steps.
        clock.Add(TimeSpan.FromHours(1));
        TurnOff(pc);
        var quiet = engine.Enforce(rule, status);
        Assert.Equal(StartupLockOutcome.Compliant, quiet.Outcome);
        Assert.Equal((StartupLockState.Active, 0, 0), (quiet.Status.State, quiet.Status.Reverts.Count, quiet.Status.Backoff));
    }

    [Fact]
    public void TheCoolDownStepsAndLimitsAreWhatTheDesignSays()
    {
        Assert.Equal([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)], StartupLockEngine.CoolDowns);
        Assert.Equal((3, TimeSpan.FromSeconds(60), 6, TimeSpan.FromMinutes(30)), (StartupLockEngine.BurstReverts, StartupLockEngine.BurstWindow, StartupLockEngine.ConflictReverts, StartupLockEngine.ConflictWindow));
    }

    [Fact]
    public void ASweepSavesWhatItDidOnlyWhenSomethingChanged()
    {
        var pc = Pc(); TurnOff(pc);
        var store = new MemoryLockStore(); store.Save(RuleFor(pc, RunId));
        var sweeper = new StartupLockSweeper(Engine(pc, new()), store);
        sweeper.Sweep();
        Assert.Equal(1, store.StatusSaves);   // the first status is new
        sweeper.Sweep(); sweeper.Sweep();
        Assert.Equal(1, store.StatusSaves);
        ComeBack(pc);
        sweeper.Sweep();
        Assert.Equal(2, store.StatusSaves);
        Assert.Equal(1, store.Kept[RunId].BlockedCount);
    }

    [Fact]
    public void ASweepAlsoReportsMachineRulesItCanOnlyLookAt()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe");
        pc.Runs.Add(new(StartupScope.Machine, false, "WideRun", @"C:\Apps\a.exe"));
        var wide = new MemoryLockStore(); wide.Save(RuleFor(pc, "run|machine|Run|WideRun"));
        var mine = new MemoryLockStore();
        var results = new StartupLockSweeper(Engine(pc, new()), mine, wide).Sweep();
        Assert.Equal(StartupLockOutcome.NeedsMachine, Assert.Single(results).Outcome);
        Assert.Empty(wide.Kept);   // what the SYSTEM sweep keeps is not touched from here
        Assert.Empty(pc.Writes);
    }
}

public sealed class StartupSweepDebounceTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ABurstBecomesOneSweepOnceThingsAreQuiet()
    {
        var debounce = new StartupSweepDebounce();
        Assert.Null(debounce.Due(T));
        for (var i = 0; i < 5; i++) debounce.Signal(T + TimeSpan.FromMilliseconds(i * 100));
        Assert.Equal(TimeSpan.FromMilliseconds(250), debounce.Due(T + TimeSpan.FromMilliseconds(400)));
        Assert.False(debounce.Take(T + TimeSpan.FromMilliseconds(500)));
        Assert.True(debounce.Take(T + TimeSpan.FromMilliseconds(650)));
        Assert.False(debounce.Take(T + TimeSpan.FromSeconds(5)));
        Assert.False(debounce.Pending);
    }

    [Fact]
    public void AnAppThatNeverStopsWritingCannotHoldTheSweepOffForever()
    {
        var debounce = new StartupSweepDebounce();
        for (var i = 0; i < 100; i++) debounce.Signal(T + TimeSpan.FromMilliseconds(i * 100));
        Assert.True(debounce.Take(T + TimeSpan.FromSeconds(2.05)));
    }
}

public sealed class StartupLockStoreTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-lock-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private static StartupLockRule Rule(string id, bool removed = false) => new(id, "Daxon", StartupKind.RunKey, StartupScope.User, "Run", "Daxon", @"C:\Apps\daxon.exe", removed, false, DateTimeOffset.UnixEpoch);

    [Fact]
    public void APersonsRulesAndStatusAreKeptInTheirOwnFilesAndTheStatusGoesWithTheRule()
    {
        var store = new FileStartupLockStore(Path.Combine(folder, "user"));
        Assert.Empty(store.Rules());
        store.Save(Rule("run|user|Run|Daxon")); store.Save(Rule("run|user|Run|Daxon", removed: true));
        store.SaveStatuses([new("run|user|Run|Daxon", StartupLockState.CoolingDown, 4, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1), true, "note", [DateTimeOffset.UnixEpoch], 1)]);

        var again = new FileStartupLockStore(Path.Combine(folder, "user"));
        Assert.True(Assert.Single(again.Rules()).KeepRemoved);
        var status = again.Statuses()["run|user|Run|Daxon"];
        Assert.Equal((StartupLockState.CoolingDown, 4, true, 1), (status.State, status.BlockedCount, status.RunningWhenPaused, status.Backoff));
        Assert.Single(status.Reverts);
        Assert.True(File.Exists(Path.Combine(folder, "user", "locked-off.json")));
        Assert.True(File.Exists(Path.Combine(folder, "user", "guard-status.json")));
        Assert.Empty(Directory.GetFiles(Path.Combine(folder, "user"), "*.tmp"));

        Assert.True(again.Remove("run|user|Run|Daxon"));
        Assert.Empty(again.Rules());
        Assert.Empty(again.Statuses());
        Assert.False(again.Remove("run|user|Run|Daxon"));
    }

    [Fact]
    public void AnUnreadableFileIsTreatedAsNoRules()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "locked-off.json"), "{ not json");
        Assert.Empty(new FileStartupLockStore(folder).Rules());
    }

    [Fact]
    public void WindowsWideRulesLiveInTheProtectedStoreAndNeverMixWithAPersonsOwn()
    {
        var mine = new FileStartupLockStore(Path.Combine(folder, "user"));
        var wide = new ProtectedStartupLockStore(new ProtectedStore("startup-lock", folder, enforce: false), new ProtectedStore("startup-lock-status", folder, enforce: false));
        mine.Save(Rule("run|user|Run|Mine"));
        wide.Save(Rule("run|machine|Run|Wide") with { Scope = StartupScope.Machine, Key = "Wide" });
        wide.SaveStatuses([new("run|machine|Run|Wide", BlockedCount: 2)]);

        Assert.Equal("run|user|Run|Mine", Assert.Single(mine.Rules()).Id);
        Assert.Equal("run|machine|Run|Wide", Assert.Single(wide.Rules()).Id);
        Assert.Equal(2, wide.Statuses()["run|machine|Run|Wide"].BlockedCount);
        Assert.True(Directory.Exists(Path.Combine(folder, "startup-lock")));
        Assert.True(Directory.Exists(Path.Combine(folder, "startup-lock-status")));

        // A file that does not belong to the rule it says it holds (copied or renamed by somebody) is not read.
        var file = Directory.GetFiles(Path.Combine(folder, "startup-lock"), "*.json").Single();
        File.Copy(file, Path.Combine(folder, "startup-lock", "copy.json"));
        Assert.Single(wide.Rules());

        Assert.True(wide.Remove("run|machine|Run|Wide"));
        Assert.Empty(wide.Rules());
        Assert.Empty(wide.Statuses());
    }

    [Fact]
    public void TheProtectedStoreNeedsLoadAllToSkipWhatItCannotRead()
    {
        var store = new ProtectedStore("startup-lock", folder, enforce: false);
        Directory.CreateDirectory(store.Folder);
        File.WriteAllText(Path.Combine(store.Folder, "bad.json"), "nonsense");
        store.Save("a", Rule("a"));
        Assert.Equal("a", Assert.Single(store.LoadAll<StartupLockRule>()).Id);
    }
}

public sealed class StartupLockTaskTests
{
    private const string Guard = @"C:\Program Files\TidyWindow\CleanHost\TidyWindow.Guard.exe";
    private static readonly XNamespace Ns = StartupGuard.TaskNamespace;

    [Fact]
    public void ThePersonsWatcherStartsAtTheirSignInHiddenWithTheirOwnRightsAndNeverTwice()
    {
        var task = XDocument.Parse(StartupGuardTasks.UserTaskXml(Guard, "S-1-5-21-1-2-3-1001")).Root!;
        var principal = task.Descendants(Ns + "Principal").Single();
        Assert.Equal("InteractiveToken", principal.Element(Ns + "LogonType")!.Value);
        Assert.Equal("LeastPrivilege", principal.Element(Ns + "RunLevel")!.Value);
        Assert.Equal("S-1-5-21-1-2-3-1001", principal.Element(Ns + "UserId")!.Value);
        var logon = Assert.Single(task.Descendants(Ns + "LogonTrigger"));
        Assert.Equal("S-1-5-21-1-2-3-1001", logon.Element(Ns + "UserId")!.Value);
        Assert.Equal("IgnoreNew", task.Descendants(Ns + "MultipleInstancesPolicy").Single().Value);
        Assert.Equal("true", task.Descendants(Ns + "Hidden").Single().Value);
        Assert.Equal(Guard, task.Descendants(Ns + "Command").Single().Value);
        Assert.Equal("--watch-user", task.Descendants(Ns + "Arguments").Single().Value);
    }

    [Fact]
    public void TheMachineSweepRunsAsSystemAtBootAndOnUnlockAndOnlyRepeatsWhenAScheduledTaskIsKeptOff()
    {
        var plain = XDocument.Parse(StartupGuardTasks.MachineTaskXml(Guard, periodic: false)).Root!;
        Assert.Equal("S-1-5-18", plain.Descendants(Ns + "Principal").Single().Element(Ns + "UserId")!.Value);
        Assert.Single(plain.Descendants(Ns + "BootTrigger"));
        Assert.Equal("SessionUnlock", plain.Descendants(Ns + "SessionStateChangeTrigger").Single().Element(Ns + "StateChange")!.Value);
        Assert.Empty(plain.Descendants(Ns + "TimeTrigger"));
        Assert.Equal("IgnoreNew", plain.Descendants(Ns + "MultipleInstancesPolicy").Single().Value);
        Assert.Equal("true", plain.Descendants(Ns + "AllowStartOnDemand").Single().Value);
        Assert.Equal("--enforce-machine", plain.Descendants(Ns + "Arguments").Single().Value);

        var periodic = XDocument.Parse(StartupGuardTasks.MachineTaskXml(Guard, periodic: true)).Root!;
        Assert.Equal("PT15M", periodic.Descendants(Ns + "TimeTrigger").Single().Descendants(Ns + "Interval").Single().Value);
        // Anyone signed in can start it, and only SYSTEM and administrators can change or delete it.
        Assert.Equal("D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;AU)", StartupGuardTasks.MachineTaskSecurity);
        Assert.Equal(@"\TidyWindow\Startup Guard", StartupGuardTasks.UserTaskPath);
        Assert.Equal(@"\TidyWindow\Startup Guard (Machine)", StartupGuardTasks.MachineTaskPath);
    }

    [Theory]
    [InlineData(@"\\server\share\TidyWindow.Guard.exe")]
    [InlineData(@"relative\TidyWindow.Guard.exe")]
    [InlineData(@"C:\Tools\evil.exe")]
    public void NoTaskIsMadeForAProgramThatIsNotTheGuardAtAFullLocalPath(string path)
    {
        Assert.Throws<InvalidOperationException>(() => StartupGuardTasks.UserTaskXml(path, "S-1-5-21-1"));
        Assert.Throws<InvalidOperationException>(() => StartupGuardTasks.MachineTaskXml(path, false));
    }

    [Fact]
    public void AnAccountNameThatCouldCarryAnythingButAnIdIsRefused()
    {
        Assert.Throws<InvalidOperationException>(() => StartupGuardTasks.UserTaskXml(Guard, "</UserId><x/>"));
        Assert.Throws<InvalidOperationException>(() => StartupGuardTasks.UserTaskXml(Guard, ""));
    }
}

public sealed class StartupWatchPlanTests
{
    private static StartupLockRule Rule(StartupKind kind, StartupScope scope, string source, string key, bool shadow = false) =>
        new($"{kind}|{key}", key, kind, scope, source, key, "", false, shadow, DateTimeOffset.UnixEpoch);

    [Fact]
    public void AScheduledTaskIsTheOnlyThingThatNeedsATimer()
    {
        var user = StartupWatchPlan.For([Rule(StartupKind.RunKey, StartupScope.User, "Run", "Daxon")], @"C:\U\Startup", "");
        Assert.False(user.NeedsTimer);
        Assert.Contains(user.Keys, x => x.Hive == StartupScope.User && x.Path.EndsWith(@"\Run") && !x.Subtree);
        Assert.Contains(user.Keys, x => x.Path.EndsWith("StartupApproved") && x.Subtree);

        var task = StartupWatchPlan.For([Rule(StartupKind.ScheduledTask, StartupScope.User, "Task", @"\Acme\Sync")], @"C:\U\Startup", "");
        Assert.True(task.NeedsTimer);
        Assert.Empty(task.Keys);
        Assert.False(StartupWatchPlan.For([], "", "").NeedsTimer);
    }

    [Fact]
    public void AStoreAppIsWatchedByItsOwnKeyAndNeverByTheStoreRootWithASubtree()
    {
        var plan = StartupWatchPlan.For([Rule(StartupKind.StoreApp, StartupScope.User, "Store", "Acme.App_8wekyb3d8bbwe|StartTask")], "", "");
        var key = Assert.Single(plan.Keys);
        Assert.EndsWith(@"SystemAppData\Acme.App_8wekyb3d8bbwe\StartTask", key.Path);
        Assert.False(key.Subtree);
        Assert.DoesNotContain(plan.Keys, x => x.Subtree && x.Path.Contains("SystemAppData", StringComparison.Ordinal));
        // A name that could climb out of the key is not watched at all.
        Assert.Empty(StartupWatchPlan.For([Rule(StartupKind.StoreApp, StartupScope.User, "Store", @"..\x|StartTask")], "", "").Keys);
    }

    [Fact]
    public void AServiceAndAWindowsWideFolderAreWatchedOnlyWhereTheRuleIs()
    {
        var plan = StartupWatchPlan.For([Rule(StartupKind.Service, StartupScope.Machine, "Service", "Acme"), Rule(StartupKind.StartupFolder, StartupScope.Machine, "StartupFolder", "Wide.lnk")], @"C:\U\Startup", @"C:\ProgramData\Startup");
        Assert.Contains(plan.Keys, x => x.Hive == StartupScope.Machine && x.Path == @"SYSTEM\CurrentControlSet\Services\Acme" && !x.Subtree);
        Assert.Equal([@"C:\ProgramData\Startup"], plan.Folders);
        // A shadow of a Windows-wide shortcut is the person's own record, so their folder and HKCU are what to watch, never HKLM.
        var shadow = StartupWatchPlan.For([Rule(StartupKind.StartupFolder, StartupScope.Machine, "StartupFolder", "Wide.lnk", shadow: true)], @"C:\U\Startup", "");
        Assert.Equal([@"C:\U\Startup"], shadow.Folders);
    }

    [Fact]
    public void ThePageWatchesTheRunKeysAndEveryListedServiceAndStoreApp()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\svc.exe");
        pc.ServiceList.Add(new("Acme", "Acme", "", "\"C:\\Apps\\svc.exe\"", 0x10, 2, true, "LocalSystem", []));
        var plan = StartupWatchPlan.ForPage(StartupScan.Run(pc).Entries, @"C:\U\Startup", @"C:\ProgramData\Startup");
        Assert.Contains(plan.Keys, x => x.Hive == StartupScope.Machine && x.Path == @"SYSTEM\CurrentControlSet\Services\Acme");
        Assert.Contains(plan.Keys, x => x.Hive == StartupScope.User && x.Path.EndsWith(@"\Run"));
        Assert.Equal(2, plan.Folders.Count);
        Assert.False(plan.NeedsTimer);
    }
}

public sealed class StartupLockTextTests
{
    [Fact]
    public void TheBadgeSaysHowOftenTheItemWasStopped()
    {
        Assert.Equal("Kept off", StartupLockText.Badge(null));
        Assert.Equal("Kept off", StartupLockText.Badge(new("x")));
        Assert.Equal("Kept off · stopped it once", StartupLockText.Badge(new("x", BlockedCount: 1)));
        Assert.Equal("Kept off · stopped it 3 times", StartupLockText.Badge(new("x", BlockedCount: 3)));
        Assert.StartsWith("Keep off paused", StartupLockText.Badge(new("x", StartupLockState.Conflict, 6)));
    }

    [Fact]
    public void TheTooltipExplainsKeepOffAndKeepsTheCount()
    {
        const string why = "If this switches itself back on, TidyWindow switches it off again.";
        Assert.Equal(why, StartupLockText.Tip(null));
        Assert.Equal(why, StartupLockText.Tip(new("x")));
        Assert.Equal("Kept off · stopped it once. " + why, StartupLockText.Tip(new("x", BlockedCount: 1)));
        Assert.Equal("Kept off · stopped it 3 times. " + why, StartupLockText.Tip(new("x", BlockedCount: 3)));
        Assert.Equal("Kept off, resting briefly. " + why, StartupLockText.Tip(new("x", StartupLockState.CoolingDown)));
    }

    [Fact]
    public void ThePausedWarningNamesTheAppCountsAndSaysWhatToDo()
    {
        var recent = Enumerable.Range(0, 6).Select(i => DateTimeOffset.UnixEpoch.AddSeconds(i)).ToList();
        var text = StartupLockText.Conflict("Daxon", new("x", StartupLockState.Conflict, 5, RunningWhenPaused: true, Recent: recent))!;
        Assert.Contains("Daxon turned itself back on 6 times", text);
        Assert.Contains("own settings", text);
        Assert.Contains("close it", text);
        Assert.Contains("Resume", text);
        Assert.Contains("running right now", text);
        Assert.Null(StartupLockText.Conflict("Daxon", new("x")));
    }

    [Theory]
    [InlineData(StartupKind.ScheduledTask)]
    [InlineData(StartupKind.Service)]
    public void ThePausedWarningForTasksAndServicesDoesNotPointAtSettings(StartupKind kind)
    {
        var text = StartupLockText.Conflict("Daxon", new("x", StartupLockState.Conflict, RunningWhenPaused: true), kind)!;
        Assert.Contains("Another program", text);
        Assert.DoesNotContain("own settings", text);
        Assert.DoesNotContain("running right now", text);
    }

    [Fact]
    public void TasksAreGroupedByTheirFolderAndNothingElseIs()
    {
        Assert.Equal(@"\Microsoft\Office", StartupLockText.GroupFolder(StartupKind.ScheduledTask, @"\Microsoft\Office\Office Feature Updates"));
        Assert.Null(StartupLockText.GroupFolder(StartupKind.ScheduledTask, @"\Daxon"));
        Assert.Null(StartupLockText.GroupFolder(StartupKind.Service, @"a\b"));
        Assert.Equal("Office: 5 tasks keep being switched back on", StartupLockText.GroupTitle(@"\Microsoft\Office", 5));
    }

    [Fact]
    public void TheConflictBannerNamesAppsAndGivesAnActionableHintBeforeResuming()
    {
        Assert.Equal("", StartupLockText.ConflictBannerTitle([]));
        Assert.Equal("Daxon keeps turning itself back on", StartupLockText.ConflictBannerTitle(["Daxon"]));
        Assert.Equal("2 items keep turning themselves back on (Daxon, Spotify)", StartupLockText.ConflictBannerTitle(["Daxon", "Spotify"]));
        Assert.Equal("4 items keep turning themselves back on (A, B, C and 1 more)", StartupLockText.ConflictBannerTitle(["A", "B", "C", "D"]));

        Assert.Equal("", StartupLockText.ConflictBannerNote(0));
        var one = StartupLockText.ConflictBannerNote(1);
        Assert.Contains("Close the app", one);
        Assert.Contains("auto-start", one);
        var many = StartupLockText.ConflictBannerNote(2);
        Assert.Contains("Close those apps", many);
        Assert.Contains("auto-start", many);
    }
}

public sealed class StartupLockServiceTests
{
    private const string Guard = @"C:\Program Files\TidyWindow\CleanHost\TidyWindow.Guard.exe";
    private readonly LockClock clock = new();
    private readonly MemoryLockStore mine = new(), wide = new();
    private readonly FakeScheduler scheduler = new();
    private readonly FakeSignal signal = new();
    private int unlocks;

    private StartupLockService Service(FakeStartupPc pc, string? problem = null, ProtectedStore? vault = null)
    {
        pc.Add(Guard);
        var changer = new LocalStartupLockChanger(pc, pc, wide, vault, scheduler, Guard, _ => problem, clock.Read);
        return new(pc, pc, mine, wide, changer, () => { unlocks++; return Task.CompletedTask; }, scheduler, signal, Guard, _ => problem, clock.Read);
    }

    private static FakeStartupPc UserRunPc(bool off = true)
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\daxon.exe");
        pc.Runs.Add(new(StartupScope.User, false, "Daxon", "\"C:\\Apps\\daxon.exe\""));
        if (off) pc.ApprovedState["User|Run|Daxon"] = StartupApproved.Make(false, DateTimeOffset.UnixEpoch);
        return pc;
    }

    private static FakeStartupPc WidePc(StartupKind kind = StartupKind.RunKey)
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe"); pc.Add(@"C:\Apps\svc.exe");
        if (kind == StartupKind.RunKey) { pc.Runs.Add(new(StartupScope.Machine, false, "WideRun", @"C:\Apps\a.exe")); pc.ApprovedState["Machine|Run|WideRun"] = StartupApproved.Make(false, DateTimeOffset.UnixEpoch); }
        if (kind == StartupKind.Service) pc.ServiceList.Add(new("Acme", "Acme", "", "\"C:\\Apps\\svc.exe\"", 0x10, 3, false, "LocalSystem", []));
        if (kind == StartupKind.ScheduledTask) pc.TaskList.Add(new(@"\Acme\Wide", "Wide", "", "Acme", false, @"C:\Apps\a.exe", "", false, true, "SYSTEM"));
        return pc;
    }

    private static StartupEntry Entry(FakeStartupPc pc, string id) => StartupScan.Find(pc, id)!;

    [Fact]
    public async Task APersonsOwnItemIsKeptOffWithNoPromptAndTheirWatcherIsStarted()
    {
        var pc = UserRunPc();
        var service = Service(pc);

        var outcome = await service.KeepOffAsync(Entry(pc, "run|user|Run|Daxon"));

        Assert.True(outcome.Ok);
        Assert.Equal(0, unlocks);
        Assert.Equal("run|user|Run|Daxon", Assert.Single(mine.Rules()).Id);
        Assert.Empty(wide.Rules());
        Assert.Equal(["ensure-user " + pc.UserId, "run-user"], scheduler.Calls);
        Assert.Equal(1, signal.Reloads);
        Assert.True(service.IsLocked("run|user|Run|Daxon"));
        Assert.Equal(StartupLockState.Active, service.StatusOf("run|user|Run|Daxon")!.State);
        Assert.Single(service.Snapshot());
    }

    [Fact]
    public async Task OnlyAnItemThatIsOffCanBeKeptOffAndNeverAProtectedOne()
    {
        var pc = UserRunPc(off: false);
        var service = Service(pc);
        var on = await service.KeepOffAsync(Entry(pc, "run|user|Run|Daxon"));
        Assert.False(on.Ok);
        Assert.Contains("Turn it off first", on.Error);

        var guarded = new FakeStartupPc();
        guarded.Add(@"C:\Windows\System32\SecurityHealthSystray.exe", "Microsoft Corporation");
        guarded.Runs.Add(new(StartupScope.Machine, false, "SecurityHealth", @"C:\Windows\System32\SecurityHealthSystray.exe"));
        var protectedOutcome = await Service(guarded).KeepOffAsync(Entry(guarded, "run|machine|Run|SecurityHealth"));
        Assert.False(protectedOutcome.Ok);
        Assert.Empty(mine.Rules()); Assert.Empty(wide.Rules());
        Assert.Empty(scheduler.Calls);
    }

    [Fact]
    public async Task TheWatcherLivesExactlyAsLongAsThereIsARule()
    {
        var pc = UserRunPc();
        pc.Folder.Add(new(StartupScope.User, "Acme.lnk", @"C:\Startup\Acme.lnk", @"C:\Apps\daxon.exe", ""));
        pc.ApprovedState["User|StartupFolder|Acme.lnk"] = StartupApproved.Make(false, DateTimeOffset.UnixEpoch);
        var service = Service(pc);
        await service.KeepOffAsync(Entry(pc, "run|user|Run|Daxon"));
        await service.KeepOffAsync(Entry(pc, "folder|user|Acme.lnk"));
        scheduler.Calls.Clear(); signal.Stops = 0;

        await service.ClearAsync("run|user|Run|Daxon");
        Assert.DoesNotContain("remove-user", scheduler.Calls);   // one rule is left
        Assert.Equal(0, signal.Stops);

        await service.ClearAsync("folder|user|Acme.lnk");
        Assert.Contains("remove-user", scheduler.Calls);
        Assert.Equal(1, signal.Stops);
        Assert.Empty(mine.Rules());
    }

    [Fact]
    public async Task ClearingAnItemWithNoRuleAsksForNothing()
    {
        var pc = WidePc();
        var service = Service(pc);
        var outcome = await service.ClearAsync("run|machine|Run|WideRun");
        Assert.True(outcome.Ok);
        Assert.Equal(0, unlocks);
        Assert.Empty(scheduler.Calls);
    }

    [Fact]
    public async Task AWindowsWideItemIsKeptOffByTheHelperInAnAllUsersInstall()
    {
        var pc = WidePc();
        var service = Service(pc);

        var outcome = await service.KeepOffAsync(Entry(pc, "run|machine|Run|WideRun"));

        Assert.True(outcome.Ok);
        Assert.Empty(mine.Rules());
        var rule = Assert.Single(wide.Rules());
        Assert.False(rule.UserShadowMachine);
        // The SYSTEM task is registered (without the 15-minute trigger), and the person's watcher exists to notice what the task alone could only find later.
        Assert.Contains("ensure-machine boot", scheduler.Calls);
        Assert.Contains("ensure-user " + pc.UserId, scheduler.Calls);
    }

    [Fact]
    public async Task TheFifteenMinuteTriggerExistsOnlyWhileAWindowsWideScheduledTaskIsKeptOff()
    {
        var pc = WidePc(StartupKind.ScheduledTask);
        pc.Add(@"C:\Apps\svc.exe");
        pc.ServiceList.Add(new("Acme", "Acme", "", "\"C:\\Apps\\svc.exe\"", 0x10, 3, false, "LocalSystem", []));
        var service = Service(pc);
        var task = Entry(pc, @"task|machine|\Acme\Wide");
        Assert.False(task.Enabled);

        await service.KeepOffAsync(task);
        Assert.Contains("ensure-machine periodic", scheduler.Calls);

        await service.KeepOffAsync(Entry(pc, "service|machine|Acme"));
        scheduler.Calls.Clear();
        await service.ClearAsync(task.Id);
        Assert.Equal(["ensure-machine boot"], scheduler.Calls.Where(x => x.StartsWith("ensure-machine") || x.StartsWith("remove-machine")).ToList());

        await service.ClearAsync("service|machine|Acme");
        Assert.Contains("remove-machine", scheduler.Calls);
        Assert.Empty(wide.Rules());
    }

    [Fact]
    public async Task AnInstallThatCannotRunAnUnattendedTaskRefusesAWindowsWideServiceAndSaysWhy()
    {
        var pc = WidePc(StartupKind.Service);
        var service = Service(pc, problem: "The folder can be changed by ordinary accounts.");

        var outcome = await service.KeepOffAsync(Entry(pc, "service|machine|Acme"));

        Assert.False(outcome.Ok);
        Assert.Equal(StartupLockState.UnsupportedInstall, outcome.Lock!.State);
        Assert.Contains("all users", outcome.Error);
        Assert.Contains("Program Files", outcome.Error);
        Assert.Empty(mine.Rules()); Assert.Empty(wide.Rules());
        Assert.Equal(0, unlocks);
        // No SYSTEM task of any kind, and nothing else registered.
        Assert.DoesNotContain(scheduler.Calls, x => x.StartsWith("ensure-machine"));
        Assert.Empty(scheduler.Calls);
    }

    [Fact]
    public async Task APortableInstallKeepsAWindowsWideRunValueOffForThePersonOnlyAndRegistersNoMachineTask()
    {
        var pc = WidePc();
        var service = Service(pc, problem: "Not in Program Files.");

        var outcome = await service.KeepOffAsync(Entry(pc, "run|machine|Run|WideRun"));

        Assert.True(outcome.Ok);
        var rule = Assert.Single(mine.Rules());
        Assert.True(rule.UserShadowMachine);
        Assert.Empty(wide.Rules());
        Assert.Equal(0, unlocks);
        Assert.DoesNotContain(scheduler.Calls, x => x.StartsWith("ensure-machine"));
        Assert.Contains("ensure-user " + pc.UserId, scheduler.Calls);
    }

    [Fact]
    public async Task APortableInstallDoesNotShadowAnItemThePersonAlsoOwnsUnderTheSameName()
    {
        var pc = WidePc();
        pc.Runs.Add(new(StartupScope.User, false, "WideRun", @"C:\Apps\mine.exe"));
        var service = Service(pc, problem: "Not in Program Files.");
        var outcome = await service.KeepOffAsync(Entry(pc, "run|machine|Run|WideRun"));
        Assert.False(outcome.Ok);
        Assert.Equal(StartupLockState.UnsupportedInstall, outcome.Lock!.State);
        Assert.Empty(mine.Rules());
    }

    [Fact]
    public async Task ResumeForgetsTheCountAndTellsTheWatcher()
    {
        var pc = UserRunPc();
        var service = Service(pc);
        await service.KeepOffAsync(Entry(pc, "run|user|Run|Daxon"));
        mine.SaveStatuses([new("run|user|Run|Daxon", StartupLockState.Conflict, 5, Note: "paused", Recent: [DateTimeOffset.UnixEpoch], Backoff: 2)]);
        signal.Reloads = 0;

        var outcome = await service.ResumeAsync("run|user|Run|Daxon");

        Assert.True(outcome.Ok);
        var status = mine.Kept["run|user|Run|Daxon"];
        Assert.Equal((StartupLockState.Active, 0, 0), (status.State, status.Reverts.Count, status.Backoff));
        Assert.Equal(1, signal.Reloads);
        Assert.False((await service.ResumeAsync("run|user|Run|Nobody")).Ok);
    }

    // ---- What the helper itself checks ----

    [Fact]
    public void TheHelperRefusesWhatIsNotAnOffWindowsWideItemAndKeepsNothing()
    {
        var pc = WidePc();
        var changer = new LocalStartupLockChanger(pc, pc, wide, null, scheduler, Guard, _ => null, clock.Read);

        Assert.False(changer.Change(new("run|machine|Run|Nobody", StartupLockAction.Set)).Ok);
        pc.ApprovedState.Clear();   // switched on
        Assert.Contains("Turn it off first", changer.Change(new("run|machine|Run|WideRun", StartupLockAction.Set)).Error);
        var person = UserRunPc();
        var forPerson = new LocalStartupLockChanger(person, person, wide, null, scheduler, Guard, _ => null, clock.Read);
        Assert.Contains("one person", forPerson.Change(new("run|user|Run|Daxon", StartupLockAction.Set)).Error);
        Assert.Empty(wide.Rules());
        Assert.Empty(scheduler.Calls);
    }

    [Fact]
    public void TheHelperRegistersNoSystemTaskWhenTheGuardIsNotInAProtectedFolder()
    {
        var pc = WidePc();
        var changer = new LocalStartupLockChanger(pc, pc, wide, null, scheduler, Guard, _ => "Ordinary accounts can change that folder.", clock.Read);
        var outcome = changer.Change(new("run|machine|Run|WideRun", StartupLockAction.Set));
        Assert.False(outcome.Ok);
        Assert.Equal(StartupLockState.UnsupportedInstall, outcome.Lock!.State);
        Assert.Empty(wide.Rules());
        Assert.Empty(scheduler.Calls);
        // A rule that already exists is not left running under a SYSTEM task once the install is no longer a protected one.
        wide.Save(new("run|machine|Run|WideRun", "WideRun", StartupKind.RunKey, StartupScope.Machine, "Run", "WideRun", "", false, false, DateTimeOffset.UnixEpoch));
        changer.Change(new("run|machine|Run|WideRun", StartupLockAction.Resume));
        Assert.DoesNotContain("run-machine", scheduler.Calls);
        changer.Change(new("run|machine|Run|Other", StartupLockAction.Remove));
        Assert.Contains("remove-machine", scheduler.Calls);
        Assert.DoesNotContain(scheduler.Calls, x => x.StartsWith("ensure-machine"));
    }

    [Fact]
    public void AKeptRemovedWindowsWideItemNeedsTheHelpersOwnCopyAndWritesTheOffRecordAtOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "tw-lock-vault-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pc = WidePc(); pc.ApprovedState.Clear();
            var vault = new ProtectedStore("startup", root, enforce: false);
            var changer = new LocalStartupLockChanger(pc, pc, wide, vault, scheduler, Guard, _ => null, clock.Read);
            const string id = "run|machine|Run|WideRun";
            pc.Runs.Clear();   // taken out earlier

            // Whatever the request claims, there is no copy of this item in the helper's own store.
            Assert.Contains("no protected copy", changer.Change(new(id, StartupLockAction.Set, KeepRemoved: true)).Error);

            vault.Save(id, new StartupVault(StartupKind.RunKey, StartupScope.Machine, "Run", "WideRun", @"C:\Apps\a.exe"));
            var outcome = changer.Change(new(id, StartupLockAction.Set, KeepRemoved: true));

            Assert.True(outcome.Ok);
            Assert.True(Assert.Single(wide.Rules()).KeepRemoved);
            Assert.Contains("approved Machine Run WideRun False", pc.Writes);

            // A copy kept for another item, or for a person's own item, is refused.
            vault.Save("run|machine|Run|Other", new StartupVault(StartupKind.RunKey, StartupScope.Machine, "Run", "WideRun", @"C:\Apps\a.exe"));
            Assert.False(changer.Change(new("run|machine|Run|Other", StartupLockAction.Set, KeepRemoved: true)).Ok);
            vault.Save("run|user|Run|Mine", new StartupVault(StartupKind.RunKey, StartupScope.User, "Run", "Mine", @"C:\Apps\a.exe"));
            Assert.False(changer.Change(new("run|user|Run|Mine", StartupLockAction.Set, KeepRemoved: true)).Ok);
            Assert.Single(wide.Rules());
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    // ---- The person's last word wins ----

    private (StartupService Service, StartupLockService Locks) Everything(FakeStartupPc pc, string? problem = null, string? historyFolder = null)
    {
        var locks = Service(pc, problem);
        var folder = historyFolder ?? Path.Combine(Path.GetTempPath(), "tw-lock-hist-" + Guid.NewGuid().ToString("N"));
        return (new StartupService(new LocalStartupChanger(pc, pc), new LocalStartupChanger(pc, pc), () => { unlocks++; return Task.CompletedTask; }, new(folder), locks: locks), locks);
    }

    [Fact]
    public async Task TurningAnItemBackOnEndsItsRuleFirstSoTheWatcherNeverFightsThePerson()
    {
        var pc = UserRunPc();
        var (service, locks) = Everything(pc);
        await locks.KeepOffAsync(Entry(pc, "run|user|Run|Daxon"));

        var outcome = await service.SetAsync(Entry(pc, "run|user|Run|Daxon"), true);

        Assert.True(outcome.Ok);
        Assert.Empty(mine.Rules());
        Assert.Contains("remove-user", scheduler.Calls);
        Assert.True(StartupScan.Find(pc, "run|user|Run|Daxon")!.Enabled);
    }

    [Fact]
    public async Task ARuleOnAWindowsWideItemEndsInTheSamePermissionPromptAsTheChange()
    {
        var pc = WidePc();
        var (service, locks) = Everything(pc);
        await locks.KeepOffAsync(Entry(pc, "run|machine|Run|WideRun"));
        Assert.Single(wide.Rules());
        unlocks = 0;

        var outcome = await service.SetAsync(Entry(pc, "run|machine|Run|WideRun"), true);

        Assert.True(outcome.Ok);
        Assert.Empty(wide.Rules());
        Assert.Contains("remove-machine", scheduler.Calls);
    }

    [Fact]
    public async Task PuttingBackAKeptRemovedItemEndsItsRuleSoItIsNotTakenOutAgain()
    {
        var pc = UserRunPc(off: false);
        var folder = Path.Combine(Path.GetTempPath(), "tw-lock-hist-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (service, locks) = Everything(pc, historyFolder: folder);
            var entry = Entry(pc, "run|user|Run|Daxon");
            var removed = await service.RemoveAsync(entry);
            Assert.True(removed.Ok);
            var change = Assert.Single(service.History.All());
            Assert.True((await locks.KeepRemovedAsync(change)).Ok);
            Assert.True(Assert.Single(mine.Rules()).KeepRemoved);

            var back = await service.RestoreAsync(change);

            Assert.True(back.Ok);
            Assert.Empty(mine.Rules());
            Assert.Empty(service.History.All());
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task OnlyARunKeyOrStartupFolderItemCanBeKeptRemoved()
    {
        var pc = WidePc(StartupKind.ScheduledTask);
        var service = Service(pc);
        var change = new StartupChange(@"task|machine|\Acme\Wide", "Wide", StartupKind.ScheduledTask, StartupScope.Machine, DateTimeOffset.UnixEpoch, Removed: true,
            Vault: new(StartupKind.ScheduledTask, StartupScope.Machine, "Task", @"\Acme\Wide", "", false, "<Task/>"));
        Assert.False((await service.KeepRemovedAsync(change)).Ok);
        Assert.False((await service.KeepRemovedAsync(change with { Removed = false })).Ok);
        Assert.Empty(mine.Rules()); Assert.Empty(wide.Rules());
    }

    [Fact]
    public async Task AKeptRemovedItemOfThePersonsOwnIsWatchedWithItsOffRecordInPlace()
    {
        var pc = UserRunPc(off: false);
        var service = Service(pc);
        var change = new StartupChange("run|user|Run|Daxon", "Daxon", StartupKind.RunKey, StartupScope.User, DateTimeOffset.UnixEpoch, Removed: true,
            Vault: new(StartupKind.RunKey, StartupScope.User, "Run", "Daxon", "\"C:\\Apps\\daxon.exe\""));
        pc.Runs.Clear();

        var outcome = await service.KeepRemovedAsync(change);

        Assert.True(outcome.Ok);
        Assert.Contains("approved User Run Daxon False", pc.Writes);
        Assert.Equal("Daxon", Assert.Single(mine.Rules()).Key);
    }
}

public sealed class StartupLockHostTests
{
    private sealed class Quiet : IStartupChanger { public StartupOutcome Change(StartupRequest request) => new(true); }

    private sealed class Recorder(List<StartupLockRequest> seen) : IStartupLockChanger
    {
        public StartupOutcome Change(StartupLockRequest request) { seen.Add(request); return new(true, null, null, null, new(request.Id, StartupLockState.Active, 2)); }
    }

    private static StartupSession Session(List<StartupLockRequest> seen, bool admin = true) =>
        new(pipe => StartupHost.RunAsync([StartupHost.Command, pipe], new Quiet(), () => admin, TimeSpan.FromSeconds(20), new Recorder(seen)));

    [Theory]
    [InlineData(StartupLockAction.Set)]
    [InlineData(StartupLockAction.Remove)]
    [InlineData(StartupLockAction.Resume)]
    public async Task EachKeepOffOperationReachesTheHelperAndComesBackWithWhereTheRuleStands(StartupLockAction action)
    {
        var seen = new List<StartupLockRequest>();
        using var session = Session(seen);
        await session.OpenAsync();

        var outcome = ((IStartupLockChanger)session).Change(new("run|machine|Run|Acme", action, KeepRemoved: action == StartupLockAction.Set));

        Assert.True(outcome.Ok);
        Assert.Equal(2, outcome.Lock!.BlockedCount);
        var request = Assert.Single(seen);
        // The operation named on the wire is what decides the action, and the id is all the request names.
        Assert.Equal((action, "run|machine|Run|Acme"), (request.Action, request.Id));
    }

    [Fact]
    public async Task AHelperThatIsNotAdministratorNeverRunsAKeepOffOperation()
    {
        var seen = new List<StartupLockRequest>();
        using var session = Session(seen, admin: false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.OpenAsync());
        Assert.Empty(seen);
    }
}

/// <summary>
/// The service wired straight to a real, not yet opened <see cref="StartupSession"/> (a real pipe and the real host loop): the first Windows-wide change has to open the helper itself.
/// </summary>
public sealed class StartupLockSessionTests
{
    private const string Guard = @"C:\Program Files\TidyWindow\CleanHost\TidyWindow.Guard.exe";
    private const string Id = "run|machine|Run|WideRun";
    private readonly LockClock clock = new();
    private readonly MemoryLockStore mine = new(), wide = new();
    private readonly FakeScheduler scheduler = new();
    private readonly FakeSignal signal = new();
    private readonly List<Task> helpers = [];
    private int launches, unlocks;

    private sealed class Flaky(IStartupLockChanger inner, int failures, Action broken) : IStartupLockChanger
    {
        public int Calls;
        public StartupOutcome Change(StartupLockRequest request)
        {
            if (++Calls <= failures) { broken(); throw new IOException("The administrator helper stopped. Try again."); }
            return inner.Change(request);
        }
    }

    private static FakeStartupPc Pc(bool off = true)
    {
        var pc = new FakeStartupPc();
        pc.Add(Guard); pc.Add(@"C:\Apps\a.exe");
        pc.Runs.Add(new(StartupScope.Machine, false, "WideRun", @"C:\Apps\a.exe"));
        if (off) pc.ApprovedState["Machine|Run|WideRun"] = StartupApproved.Make(false, DateTimeOffset.UnixEpoch);
        return pc;
    }

    private static StartupEntry Entry(FakeStartupPc pc) => StartupScan.Find(pc, Id)!;

    private static StartupLockRule Seeded() => new(Id, "WideRun", StartupKind.RunKey, StartupScope.Machine, "Run", "WideRun", "", false, false, DateTimeOffset.UnixEpoch);

    /// <summary>A helper started on demand over a real pipe. The first one leaves after <paramref name="firstIdle"/> if it is given.</summary>
    private StartupSession Session(FakeStartupPc pc, ProtectedStore? vault = null, TimeSpan? firstIdle = null) => new(pipe =>
    {
        var idle = launches++ == 0 && firstIdle is { } short1 ? short1 : TimeSpan.FromSeconds(20);
        var run = StartupHost.RunAsync([StartupHost.Command, pipe], new LocalStartupChanger(pc, pc), () => true, idle,
            new LocalStartupLockChanger(pc, pc, wide, vault, scheduler, Guard, _ => null, clock.Read));
        lock (helpers) helpers.Add(run);
        return run;
    });

    private StartupLockService Locks(FakeStartupPc pc, IStartupLockChanger machine, StartupSession session) =>
        new(pc, pc, mine, wide, machine, () => { unlocks++; return session.OpenAsync(); }, scheduler, signal, Guard, _ => null, clock.Read);

    [Fact]
    public async Task KeepingOffOpensTheHelperOnDemandAndLaterChangesReuseIt()
    {
        var pc = Pc();
        using var session = Session(pc);
        var locks = Locks(pc, session, session);
        Assert.False(session.IsOpen);

        var outcome = await locks.KeepOffAsync(Entry(pc));

        Assert.True(outcome.Ok);
        Assert.Equal((1, 1), (launches, unlocks));
        Assert.True(session.IsOpen);
        Assert.False(Assert.Single(wide.Rules()).UserShadowMachine);
        Assert.Contains("ensure-machine boot", scheduler.Calls);

        // Open already: asked again, but no second helper and no second permission prompt.
        Assert.True((await locks.ResumeAsync(Id)).Ok);
        Assert.True((await locks.ClearAsync(Id)).Ok);
        Assert.Empty(wide.Rules());
        Assert.Equal((1, 3), (launches, unlocks));
    }

    [Fact]
    public async Task KeepingARemovedItemOffOpensTheHelperOnDemand()
    {
        var root = Path.Combine(Path.GetTempPath(), "tw-lock-vault-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pc = Pc(off: false);
            var vault = new ProtectedStore("startup", root, enforce: false);
            var copy = new StartupVault(StartupKind.RunKey, StartupScope.Machine, "Run", "WideRun", @"C:\Apps\a.exe");
            vault.Save(Id, copy);
            pc.Runs.Clear();   // taken out earlier
            using var session = Session(pc, vault);
            var locks = Locks(pc, session, session);
            var change = new StartupChange(Id, "WideRun", StartupKind.RunKey, StartupScope.Machine, DateTimeOffset.UnixEpoch, Removed: true, Vault: copy);

            var outcome = await locks.KeepRemovedAsync(change);

            Assert.True(outcome.Ok);
            Assert.Equal((1, 1), (launches, unlocks));
            Assert.True(Assert.Single(wide.Rules()).KeepRemoved);
            Assert.Contains("approved Machine Run WideRun False", pc.Writes);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task ReleasingAWindowsWideRuleOpensTheHelperOnDemand()
    {
        var pc = Pc();
        wide.Save(Seeded());
        using var session = Session(pc);
        var locks = Locks(pc, session, session);

        var outcome = await locks.ClearAsync(Id);

        Assert.True(outcome.Ok);
        Assert.Equal((1, 1), (launches, unlocks));
        Assert.Empty(wide.Rules());
        Assert.Contains("remove-machine", scheduler.Calls);
    }

    [Fact]
    public async Task ResumingAWindowsWideRuleOpensTheHelperOnDemand()
    {
        var pc = Pc();
        wide.Save(Seeded());
        wide.SaveStatuses([new(Id, StartupLockState.Conflict, 5, Note: "paused", Recent: [DateTimeOffset.UnixEpoch], Backoff: 2)]);
        using var session = Session(pc);
        var locks = Locks(pc, session, session);

        var outcome = await locks.ResumeAsync(Id);

        Assert.True(outcome.Ok);
        Assert.Equal((1, 1), (launches, unlocks));
        Assert.Single(wide.Rules());
        Assert.Equal(StartupLockState.Active, wide.Kept[Id].State);
    }

    [Fact]
    public async Task AHelperThatLeftAfterBeingIdleIsStartedAgainAndTheChangeStillGoesThrough()
    {
        var pc = Pc();
        using var session = Session(pc, firstIdle: TimeSpan.FromMilliseconds(300));
        var locks = Locks(pc, session, session);
        Assert.True((await locks.KeepOffAsync(Entry(pc))).Ok);
        Task first; lock (helpers) first = helpers[0];
        await first.WaitAsync(TimeSpan.FromSeconds(10));   // the first helper has gone, as it does after its idle minutes
        Assert.Equal(1, launches);

        var outcome = await locks.ClearAsync(Id);

        Assert.True(outcome.Ok);
        Assert.Empty(wide.Rules());
        Assert.Equal(2, launches);
    }

    [Fact]
    public async Task AHelperThatStopsOnTheFirstSendIsAskedForAgainOnceAndThenSucceeds()
    {
        var pc = Pc();
        using var session = Session(pc);
        var flaky = new Flaky(session, failures: 1, session.Close);
        var locks = Locks(pc, flaky, session);

        var outcome = await locks.KeepOffAsync(Entry(pc));

        Assert.True(outcome.Ok);
        Assert.Equal(2, flaky.Calls);
        Assert.Equal((2, 2), (launches, unlocks));
        Assert.Single(wide.Rules());
    }

    [Fact]
    public async Task AHelperThatStopsAgainOnTheRetryIsReportedAndLeavesNoRule()
    {
        var pc = Pc();
        using var session = Session(pc);
        var locks = Locks(pc, new Flaky(session, failures: 2, session.Close), session);

        await Assert.ThrowsAsync<IOException>(() => locks.KeepOffAsync(Entry(pc)));

        Assert.Equal(2, unlocks);
        Assert.Empty(wide.Rules());
        Assert.DoesNotContain(scheduler.Calls, x => x.StartsWith("ensure"));
    }

    [Fact]
    public async Task ADeclinedPermissionPromptStopsCleanlyAndLeavesNoRuleBehind()
    {
        var pc = Pc();
        using var session = new StartupSession(_ => throw new OperationCanceledException("declined"));
        var locks = Locks(pc, session, session);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => locks.KeepOffAsync(Entry(pc)));
        Assert.Equal(1, unlocks);
        Assert.False(session.IsOpen);
        Assert.Empty(wide.Rules()); Assert.Empty(mine.Rules()); Assert.Empty(scheduler.Calls);

        // A rule that exists stays exactly as it was when the person says no to ending it.
        wide.Save(Seeded());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => locks.ClearAsync(Id));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => locks.ResumeAsync(Id));
        Assert.Single(wide.Rules());
        Assert.Empty(scheduler.Calls);
    }

    [Fact]
    public async Task TurningAKeptOffWindowsWideItemBackOnEndsItsRuleAndEnablesItInOneHelperLaunch()
    {
        var pc = Pc();
        wide.Save(Seeded());
        var folder = Path.Combine(Path.GetTempPath(), "tw-lock-hist-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var session = Session(pc);
            var locks = Locks(pc, session, session);
            var service = new StartupService(new LocalStartupChanger(pc, pc, isAdministrator: () => false), session, () => session.OpenAsync(), new(folder), locks: locks);
            Assert.False(session.IsOpen);
            Assert.False(Entry(pc).Enabled);

            var outcome = await service.SetAsync(Entry(pc), true);

            Assert.True(outcome.Ok);
            Assert.Empty(wide.Rules());                  // the rule is gone, so the watcher cannot turn it straight back off
            Assert.Contains("remove-machine", scheduler.Calls);
            Assert.True(Entry(pc).Enabled);
            Assert.Equal(1, launches);                   // one permission prompt for both
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }
}

[SupportedOSPlatform("windows")]
public sealed class StartupWriterRegistryTests : IDisposable
{
    private readonly string scratch = @"Software\TidyWindowTests\" + Guid.NewGuid().ToString("N");
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-writer-" + Guid.NewGuid().ToString("N"));
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private const string Family = "TidyWindowTest.Fake_8wekyb3d8bbwe";

    public StartupWriterRegistryTests()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var root = Registry.CurrentUser.CreateSubKey(scratch);
        root.CreateSubKey("User").Dispose(); root.CreateSubKey("Machine").Dispose();
        Directory.CreateDirectory(Path.Combine(folder, "User")); Directory.CreateDirectory(Path.Combine(folder, "Machine"));
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows()) Registry.CurrentUser.DeleteSubKeyTree(scratch, throwOnMissingSubKey: false);
        try { Directory.Delete(folder, true); } catch (IOException) { }
    }

    // Everything the writer touches lands under a scratch key and folder of its own, never on this PC's real startup items.
    private WindowsStartupWriter Writer() => new(() => DateTimeOffset.UnixEpoch.AddDays(1), scope => Registry.CurrentUser.OpenSubKey($@"{scratch}\{scope}", writable: true)!, scope => Path.Combine(folder, scope.ToString()));

    private object? Value(StartupScope scope, string path, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{scratch}\{scope}\{path}");
        return key?.GetValue(name);
    }

    private int StoreValue(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{scratch}\User\{WindowsStartupSystem.StoreRoot}\{Family}\StartTask");
        return (int)key!.GetValue(name)!;
    }

    private void MakeStoreTask(int state)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"{scratch}\User\{WindowsStartupSystem.StoreRoot}\{Family}\StartTask");
        key.SetValue("State", state, RegistryValueKind.DWord);
    }

    [Fact]
    public void ASwitchedOffStoreAppIsGivenStateOneAndSwitchedOnStateTwoNeverThree()
    {
        if (!OperatingSystem.IsWindows()) return;
        MakeStoreTask(2);
        var writer = Writer();

        writer.SetStoreTask(Family, "StartTask", false);
        Assert.Equal(1, StoreValue("State"));
        using (var key = Registry.CurrentUser.OpenSubKey($@"{scratch}\User\{WindowsStartupSystem.StoreRoot}\{Family}\StartTask"))
        {
            Assert.Equal(RegistryValueKind.QWord, key!.GetValueKind("LastDisabledTime"));
            Assert.Equal(RegistryValueKind.DWord, key.GetValueKind("State"));
        }

        writer.SetStoreTask(Family, "StartTask", true);
        Assert.Equal(2, StoreValue("State"));
        Assert.Equal(1, StoreValue("UserEnabledStartupOnce"));
    }

    [Fact]
    public void APutBackRunValueStartsOutOnBecauseTheStaleOffRecordIsCleared()
    {
        if (!OperatingSystem.IsWindows()) return;
        var writer = Writer();
        writer.SetApproved(StartupScope.User, "Run", "Daxon", false);
        Assert.Equal(3, ((byte[])Value(StartupScope.User, Approved + @"\Run", "Daxon")!)[0]);

        writer.RestoreRun(StartupScope.User, "Run", "Daxon", @"C:\Apps\daxon.exe", false);

        Assert.Equal(@"C:\Apps\daxon.exe", Value(StartupScope.User, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "Daxon"));
        Assert.Null(Value(StartupScope.User, Approved + @"\Run", "Daxon"));
    }

    [Fact]
    public void APutBackWindowsWideValueAlsoClearsTheRecordSwitchingItOffForThisPersonOnly()
    {
        if (!OperatingSystem.IsWindows()) return;
        var writer = Writer();
        writer.SetApproved(StartupScope.Machine, "Run", "Wide", false);
        writer.SetApproved(StartupScope.User, "Run", "Wide", false);

        writer.RestoreRun(StartupScope.Machine, "Run", "Wide", @"C:\Apps\wide.exe", false);

        Assert.Null(Value(StartupScope.Machine, Approved + @"\Run", "Wide"));
        Assert.Null(Value(StartupScope.User, Approved + @"\Run", "Wide"));
    }

    [Fact]
    public void ARunOnceValueHasNoOffRecordToClear()
    {
        if (!OperatingSystem.IsWindows()) return;
        var writer = Writer();
        writer.RestoreRun(StartupScope.User, "RunOnce", "Once", @"C:\Apps\once.exe", false);
        Assert.Equal(@"C:\Apps\once.exe", Value(StartupScope.User, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", "Once"));
    }

    [Fact]
    public void APutBackShortcutStartsOutOnBecauseTheStaleOffRecordIsCleared()
    {
        if (!OperatingSystem.IsWindows()) return;
        var writer = Writer();
        writer.SetApproved(StartupScope.User, "StartupFolder", "Daxon.lnk", false);

        writer.RestoreFolderItem(StartupScope.User, "Daxon.lnk", [1, 2, 3]);

        Assert.True(File.Exists(Path.Combine(folder, "User", "Daxon.lnk")));
        Assert.Null(Value(StartupScope.User, Approved + @"\StartupFolder", "Daxon.lnk"));
    }

    [Fact]
    public void AnOrdinaryRemovalForgetsTheOffRecordAndTheLockWritesItBackAfterwards()
    {
        if (!OperatingSystem.IsWindows()) return;
        var writer = Writer();
        writer.RestoreRun(StartupScope.User, "Run", "Daxon", @"C:\Apps\daxon.exe", false);
        writer.SetApproved(StartupScope.User, "Run", "Daxon", false);

        writer.RemoveRun(StartupScope.User, "Run", "Daxon");
        Assert.Null(Value(StartupScope.User, Approved + @"\Run", "Daxon"));     // an ordinary removal forgets it

        writer.SetApproved(StartupScope.User, "Run", "Daxon", false);            // what the lock engine does for a kept-removed item
        Assert.Equal(3, ((byte[])Value(StartupScope.User, Approved + @"\Run", "Daxon")!)[0]);
    }

    [Fact]
    public void AShortcutRemovedByTheLockKeepsItsOffRecordToo()
    {
        if (!OperatingSystem.IsWindows()) return;
        var writer = Writer();
        File.WriteAllBytes(Path.Combine(folder, "User", "Daxon.lnk"), [1, 2, 3]);
        writer.SetApproved(StartupScope.User, "StartupFolder", "Daxon.lnk", false);
        writer.RemoveFolderItem(StartupScope.User, "Daxon.lnk");
        Assert.Null(Value(StartupScope.User, Approved + @"\StartupFolder", "Daxon.lnk"));
        writer.SetApproved(StartupScope.User, "StartupFolder", "Daxon.lnk", false);
        Assert.Equal(3, ((byte[])Value(StartupScope.User, Approved + @"\StartupFolder", "Daxon.lnk")!)[0]);
        Assert.False(File.Exists(Path.Combine(folder, "User", "Daxon.lnk")));
    }
}
