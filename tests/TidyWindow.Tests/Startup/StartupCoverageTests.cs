using System.Diagnostics;
using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;
using Xunit.Abstractions;

namespace TidyWindow.Next.Tests;

/// <summary>The startup places added on top of the first ten, and how each is listed, taken out and put back.</summary>
public sealed class StartupNewRunKeyTests
{
    private static StartupEntry Only(FakeStartupPc pc) => Assert.Single(StartupScan.Run(pc).Entries);

    [Theory]
    [InlineData("PolicyRun32", "User", StartupRisk.Careful)]
    [InlineData("PolicyRun32", "Machine", StartupRisk.Careful)]
    [InlineData("TerminalServerRun", "Machine", StartupRisk.Optional)]
    [InlineData("TerminalServerRunOnce", "Machine", StartupRisk.Optional)]
    [InlineData("RunOnceEx", "User", StartupRisk.Optional)]
    [InlineData("RunOnceEx32", "Machine", StartupRisk.Optional)]
    public void TheNewKeysAreListedAsRemovableOnlyAndComeBackExactlyAsTheyWere(string source, string scopeName, StartupRisk risk)
    {
        var scope = Enum.Parse<StartupScope>(scopeName);
        var runOnceEx = StartupLocations.IsRunOnceEx(source);
        var name = runOnceEx ? @"0001\Setup" : "Setup";
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\setup.exe");
        pc.Runs.Add(new(scope, StartupLocations.IsWow64(source), name, runOnceEx ? @"||C:\Apps\setup.exe /go" : @"C:\Apps\setup.exe /go", source, Expandable: true));

        var entry = Only(pc);

        Assert.Equal($"run|{scopeName.ToLowerInvariant()}|{source}|{name}", entry.Id);
        Assert.Equal(source, entry.Source);
        Assert.Equal(@"C:\Apps\setup.exe", entry.ExePath);
        Assert.True(entry.Enabled);
        Assert.False(entry.CanToggle);
        Assert.True(entry.CanRemove);
        Assert.Equal(risk, entry.Risk);
        if (runOnceEx) Assert.Equal("setup", entry.Name);

        var changer = new LocalStartupChanger(pc, pc);
        Assert.False(changer.Change(new(entry.Id, false)).Ok);
        var removed = changer.Change(new(entry.Id, false, Action: StartupAction.Remove));
        Assert.True(removed.Ok, removed.Error);
        Assert.Empty(pc.Runs);
        Assert.Null(StartupScan.Find(pc, entry.Id));

        var restored = changer.Change(new(entry.Id, true, Action: StartupAction.Restore, Vault: removed.Vault));
        Assert.True(restored.Ok, restored.Error);
        var back = Assert.Single(pc.Runs);
        Assert.Equal((scope, name, source, true), (back.Scope, back.Name, back.Where, back.Expandable));
        Assert.Equal(entry.Id, Only(pc).Id);
    }

    [Theory]
    [InlineData("||C:\\Apps\\setup.exe /go", "C:\\Apps\\setup.exe /go")]
    [InlineData("C:\\Apps\\lib.dll|Install|arg", "C:\\Apps\\lib.dll")]
    [InlineData("|||C:\\Apps\\a.dll|Func", "C:\\Apps\\a.dll")]
    [InlineData("  C:\\Apps\\plain.exe  ", "C:\\Apps\\plain.exe")]
    public void ARunOnceExCommandNamesItsProgramBeforeTheFirstBar(string command, string program) =>
        Assert.Equal(program, StartupScan.RunOnceExProgram(command));

    [Theory]
    [InlineData(@"0001\Dependency", true)]
    [InlineData(@"0001\Title", false)]
    [InlineData(@"0001\flags", false)]
    [InlineData(@"..\Run", false)]
    [InlineData(@"0001\..", false)]
    [InlineData(@"0001\sub\value", false)]
    [InlineData(@"Plain", false)]
    [InlineData(@"\value", false)]
    [InlineData(@"0001\", false)]
    [InlineData("0001/a\\b", false)]
    public void ARunOnceExNameMustBeASubkeyAndAValueAndNothingThatLeavesTheKey(string name, bool ok) =>
        Assert.Equal(ok, StartupLocations.SplitRunOnceEx(name) is not null);

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheWriterRefusesRunOnceExNamesThatCouldLeaveTheKeyAndTerminalServerKeysForAPerson()
    {
        if (!OperatingSystem.IsWindows()) return;
        var writer = new WindowsStartupWriter();
        foreach (var name in new[] { @"0001\..\x", @"..\..\Run\x", @"0001\Title", "NoSubkey", @"a\b\c" })
        {
            Assert.Throws<InvalidOperationException>(() => writer.RemoveRun(StartupScope.User, "RunOnceEx", name));
            Assert.Throws<InvalidOperationException>(() => writer.RestoreRun(StartupScope.User, "RunOnceEx32", name, "C:\\a.exe", false));
        }
        Assert.Throws<InvalidOperationException>(() => writer.RemoveRun(StartupScope.User, "TerminalServerRun", "x"));
        Assert.Throws<InvalidOperationException>(() => writer.RestoreRun(StartupScope.User, "TerminalServerRunOnce", "x", "C:\\a.exe", false));
        Assert.Throws<InvalidOperationException>(() => writer.RemoveRun(StartupScope.Machine, "Run", @"a\b"));
    }

    [Fact]
    public void TheNewKeysHaveTheirOwnPlacesAndNoneIsExplorersSwitch()
    {
        Assert.EndsWith(@"WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run", StartupLocations.PathFor("PolicyRun32"));
        Assert.EndsWith(@"Terminal Server\Install\Software\Microsoft\Windows\CurrentVersion\Run", StartupLocations.PathFor("TerminalServerRun"));
        Assert.EndsWith(@"Terminal Server\Install\Software\Microsoft\Windows\CurrentVersion\RunOnce", StartupLocations.PathFor("TerminalServerRunOnce"));
        Assert.EndsWith(@"CurrentVersion\RunOnceEx", StartupLocations.PathFor("RunOnceEx"));
        Assert.EndsWith(@"WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnceEx", StartupLocations.PathFor("RunOnceEx32"));
        foreach (var source in new[] { "PolicyRun32", "TerminalServerRun", "TerminalServerRunOnce", "RunOnceEx", "RunOnceEx32" })
        {
            Assert.Contains(source, StartupLocations.NoSwitchSources);
            Assert.Null(StartupLocations.ApprovedKey(source));
        }
        Assert.False(StartupLocations.Exists("TerminalServerRun", StartupScope.User));
        Assert.True(StartupLocations.Exists("TerminalServerRun", StartupScope.Machine));
    }

    [Fact]
    public void AUsersCommandProcessorAutoRunIsShownAndCanBeClearedAndPutBack()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\hook.exe");
        pc.Settings.Add(new("User.CommandProcessor.AutoRun", "Command run with every command prompt (AutoRun)", @"C:\Apps\hook.exe", "", @"HKCU\...\Command Processor", StartupScope.User));

        var entry = Only(pc);

        Assert.Equal("setting|user|User.CommandProcessor.AutoRun", entry.Id);
        Assert.Equal(StartupRisk.Careful, entry.Risk);
        Assert.True(entry.CanRemove);
        Assert.Contains("command prompt", entry.Reason);
        Assert.NotNull(StartupLocations.SettingFor("User.CommandProcessor.AutoRun"));

        var changer = new LocalStartupChanger(pc, pc);
        var removed = changer.Change(new(entry.Id, false, Action: StartupAction.Remove));
        Assert.True(removed.Ok, removed.Error);
        Assert.Empty(pc.Settings);
        Assert.True(changer.Change(new(entry.Id, true, Action: StartupAction.Restore, Vault: removed.Vault)).Ok);
        Assert.Equal(@"C:\Apps\hook.exe", Assert.Single(pc.Settings).Value);
    }

    [Fact]
    public void TheMachineWideAutoRunAndShellSettingsStayLocked()
    {
        var pc = new FakeStartupPc();
        pc.Settings.Add(new("Windows.AppInit32", "Libraries loaded into every 32-bit program", @"C:\x.dll", "", "HKLM"));
        pc.Settings.Add(new("Policies.System.Shell", "Desktop program set by policy", @"C:\y.exe", "", "HKLM"));
        var entries = StartupScan.Run(pc).Entries;
        Assert.Equal(2, entries.Count);
        Assert.All(entries, x => { Assert.Equal(StartupRisk.Protected, x.Risk); Assert.False(x.CanRemove); });
        Assert.Null(StartupLocations.SettingFor("Policies.System.Shell"));
        Assert.Null(StartupLocations.SettingFor("Windows.AppInit32"));
    }
}

public sealed class StartupNamesAndMarkersTests
{
    [Theory]
    [InlineData("!Setup", "Setup")]
    [InlineData("*Setup", "Setup")]
    [InlineData("!*Setup", "Setup")]
    [InlineData("Setup", "Setup")]
    [InlineData("Discord_ABCDEF0123456789", "Discord")]
    [InlineData("!Discord_ABCDEF0123456789", "Discord")]
    [InlineData("!", "!")]
    [InlineData("*!", "*!")]
    public void RunOncePrefixesAndHashTailsAreLeftOutOfTheShownName(string valueName, string shown) => Assert.Equal(shown, StartupScan.CleanName(valueName));

    [Fact]
    public void ThePrefixIsOnlyLeftOutOfTheNameAndNeverOutOfTheKeyThatChangesTheItem()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe");
        pc.Runs.Add(new(StartupScope.User, false, "!Setup", @"C:\Apps\a.exe", "RunOnce"));
        var entry = Assert.Single(StartupScan.Run(pc).Entries);
        Assert.Equal("Setup", entry.Name);
        Assert.Equal("!Setup", entry.Key);
        Assert.Equal("run|user|RunOnce|!Setup", entry.Id);
    }

    [Theory]
    [InlineData(@"GoogleUpdaterTaskSystem{B9AFFC65-5F84-4C78-8115-E3D10D6603E5}", "GoogleUpdaterTaskSystem")]
    [InlineData(@"MicrosoftEdgeUpdateTaskMachineUA-{B9AFFC65-5F84-4C78-8115-E3D10D6603E5}", "MicrosoftEdgeUpdateTaskMachineUA")]
    [InlineData(@"OneDrive Reporting Task-S-1-5-21-111-222-333-1001", "OneDrive Reporting Task")]
    [InlineData(@"{B9AFFC65-5F84-4C78-8115-E3D10D6603E5}", "{B9AFFC65-5F84-4C78-8115-E3D10D6603E5}")]
    [InlineData(@"Plain task", "Plain task")]
    public void ATasksTrailingAccountIdOrGuidIsLeftOutOfItsShownNameAsLongAsSomethingIsLeft(string task, string shown) => Assert.Equal(shown, StartupScan.TaskName(task));

    [Fact]
    public void NewPeripheralCompanionsCarryTheHardwareWarningButStayChangeable()
    {
        foreach (var name in new[] { "HyperX NGENUITY", "NZXT CAM", "Armoury Crate", "iCUE", "Razer Synapse", "Logitech G HUB", "DisplayLink Core", "Elgato Wave Link", "Dolby Access", "Waves MaxxAudio" })
        {
            var (risk, reason) = StartupGuard.Judge(StartupKind.RunKey, name, @"C:\Apps\x\companion.exe", @"C:\Apps\x\companion.exe", name, StartupTrust.Verified, false,
                new StartupPlaces(@"C:\Windows", @"C:\Users\me", []));
            Assert.Equal(StartupRisk.Careful, risk);
            Assert.Contains("hardware", reason);
        }
    }
}

/// <summary>An on/off record under HKCU can switch off an HKLM item for one person; the scan sees it and a re-enable undoes it without asking for administrator rights.</summary>
public sealed class StartupCrossHiveTests
{
    private static readonly byte[] Off = [3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8];
    private static readonly byte[] On = [2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    private sealed class MachineDenied(FakeStartupPc pc) : IStartupWriter
    {
        public void SetApproved(StartupScope scope, string subKey, string name, bool enabled)
        {
            if (scope == StartupScope.Machine) throw new UnauthorizedAccessException("denied");
            pc.SetApproved(scope, subKey, name, enabled);
        }
        public void SetTask(string path, bool enabled) => pc.SetTask(path, enabled);
        public void SetService(string name, int start, bool delayed) => pc.SetService(name, start, delayed);
        public void SetStoreTask(string family, string taskId, bool enabled) => pc.SetStoreTask(family, taskId, enabled);
        public void RemoveRun(StartupScope scope, string source, string name) => pc.RemoveRun(scope, source, name);
        public void RestoreRun(StartupScope scope, string source, string name, string command, bool expandable) => pc.RestoreRun(scope, source, name, command, expandable);
        public byte[] RemoveFolderItem(StartupScope scope, string fileName) => pc.RemoveFolderItem(scope, fileName);
        public void RestoreFolderItem(StartupScope scope, string fileName, byte[] contents) => pc.RestoreFolderItem(scope, fileName, contents);
        public string RemoveTask(string path) => pc.RemoveTask(path);
        public void RestoreTask(string path, string xml) => pc.RestoreTask(path, xml);
        public (string Value, bool Expandable) ClearSetting(string id) => pc.ClearSetting(id);
        public void RestoreSetting(string id, string value, bool expandable) => pc.RestoreSetting(id, value, expandable);
    }

    private static FakeStartupPc MachineRun(string source = "Run")
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe");
        pc.Runs.Add(new(StartupScope.Machine, source == "Run32", "A", @"C:\Apps\a.exe", source));
        return pc;
    }

    [Theory]
    [InlineData("Run")]
    [InlineData("Run32")]
    public void AnHklmRunItemThatThisUserSwitchedOffIsReportedOff(string source)
    {
        var pc = MachineRun(source);
        Assert.True(Assert.Single(StartupScan.Run(pc).Entries).Enabled);
        pc.ApprovedState[$"User|{source}|A"] = Off;
        Assert.False(Assert.Single(StartupScan.Run(pc).Entries).Enabled);
        Assert.False(StartupScan.Find(pc, $"run|machine|{source}|A")!.Enabled);
        // A user override that says on changes nothing, and the machine-wide record still decides when it says off.
        pc.ApprovedState[$"User|{source}|A"] = On;
        Assert.True(Assert.Single(StartupScan.Run(pc).Entries).Enabled);
        pc.ApprovedState[$"Machine|{source}|A"] = Off;
        Assert.False(Assert.Single(StartupScan.Run(pc).Entries).Enabled);
    }

    [Fact]
    public void ThePersonsOwnItemOfTheSameNameKeepsTheUserRecordForItself()
    {
        var pc = MachineRun();
        pc.Runs.Add(new(StartupScope.User, false, "A", @"C:\Apps\a.exe"));
        pc.ApprovedState["User|Run|A"] = Off;

        var entries = StartupScan.Run(pc).Entries;

        Assert.True(entries.Single(x => x.Scope == StartupScope.Machine).Enabled);
        Assert.False(entries.Single(x => x.Scope == StartupScope.User).Enabled);
        Assert.True(StartupScan.Find(pc, "run|machine|Run|A")!.Enabled);
    }

    [Fact]
    public void AMachineStartupFolderItemSwitchedOffForThisUserIsReportedOff()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe");
        pc.Folder.Add(new(StartupScope.Machine, "A.lnk", @"C:\Startup\A.lnk", @"C:\Apps\a.exe", ""));
        pc.ApprovedState["User|StartupFolder|A.lnk"] = Off;
        Assert.False(Assert.Single(StartupScan.Run(pc).Entries).Enabled);
        Assert.False(StartupScan.Find(pc, "folder|machine|A.lnk")!.Enabled);
        pc.Folder.Add(new(StartupScope.User, "A.lnk", @"C:\Users\me\Startup\A.lnk", @"C:\Apps\a.exe", ""));
        Assert.True(StartupScan.Run(pc).Entries.Single(x => x.Scope == StartupScope.Machine).Enabled);
        Assert.True(StartupScan.Find(pc, "folder|machine|A.lnk")!.Enabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SwitchingItBackOnNeedsNoAdministratorRightsWhenOnlyThisUserSwitchedItOff(bool folder)
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe");
        string id, key;
        if (folder)
        {
            pc.Folder.Add(new(StartupScope.Machine, "A.lnk", @"C:\Startup\A.lnk", @"C:\Apps\a.exe", ""));
            (id, key) = ("folder|machine|A.lnk", "StartupFolder|A.lnk");
        }
        else
        {
            pc.Runs.Add(new(StartupScope.Machine, false, "A", @"C:\Apps\a.exe"));
            (id, key) = ("run|machine|Run|A", "Run|A");
        }
        pc.ApprovedState["User|" + key] = Off;
        var changer = new LocalStartupChanger(pc, new MachineDenied(pc));
        Assert.False(StartupScan.Find(pc, id)!.Enabled);

        var outcome = changer.Change(new(id, true));

        Assert.True(outcome.Ok, outcome.Error);
        Assert.True(outcome.Entry!.Enabled);
        // Only the person's own record was written; the machine-wide one was never touched.
        Assert.Equal([$"approved User {key.Replace('|', ' ')} True"], pc.Writes);
    }

    [Fact]
    public void WhenTheMachineWideRecordIsOffToo_BothAreFixedAndOnlyTheSecondNeedsAdministratorRights()
    {
        var pc = MachineRun();
        pc.ApprovedState["User|Run|A"] = Off;
        pc.ApprovedState["Machine|Run|A"] = Off;

        Assert.Throws<UnauthorizedAccessException>(() => new LocalStartupChanger(pc, new MachineDenied(pc)).Change(new("run|machine|Run|A", true)));
        Assert.Equal(["approved User Run A True"], pc.Writes);

        // The helper then finishes the job with the rights it has.
        var outcome = new LocalStartupChanger(pc, pc).Change(new("run|machine|Run|A", true));
        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal("approved Machine Run A True", pc.Writes[^1]);
    }

    [Fact]
    public void AnItemSwitchedOffEverywhereStillTurnsOffNormally()
    {
        var pc = MachineRun();
        var outcome = new LocalStartupChanger(pc, pc).Change(new("run|machine|Run|A", false));
        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal(["approved Machine Run A False"], pc.Writes);
    }

    [Fact]
    public void AFullScanAsksForEachApprovalKeyOnceAndGivesTheSameAnswersAsAskingOneByOne()
    {
        var pc = new FakeStartupPc();
        for (var i = 0; i < 6; i++)
        {
            pc.Add($@"C:\Apps\a{i}.exe");
            pc.Runs.Add(new(i % 2 == 0 ? StartupScope.User : StartupScope.Machine, false, $"A{i}", $@"C:\Apps\a{i}.exe"));
        }
        pc.ApprovedState["User|Run|A0"] = Off;
        pc.ApprovedState["User|Run|A3"] = Off;
        pc.ApprovedState["Machine|Run|A5"] = Off;
        var oneByOne = StartupScan.Run(pc).Entries;

        pc.BatchApproved = true; pc.ApprovedReads = 0;
        var batch = StartupScan.Run(pc).Entries;

        Assert.Equal(oneByOne, batch);
        Assert.Equal(0, pc.ApprovedReads);
        Assert.Equal(2, pc.BatchReads); // the user key and the machine key, once each
        // Reading one item always asks Windows, never an earlier snapshot.
        pc.BatchReads = 0;
        Assert.False(StartupScan.Find(pc, "run|user|Run|A0")!.Enabled);
        Assert.Equal(0, pc.BatchReads);
        pc.ApprovedState["User|Run|A0"] = On;
        Assert.True(StartupScan.Find(pc, "run|user|Run|A0")!.Enabled);
    }
}

public sealed class StartupScheduledTaskScanTests
{
    [Fact]
    public void UnlockAndScheduleTasksAreListedWithPlainWords()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe", "Acme");
        pc.TaskList.Add(new(@"\Unlock", "Unlock", "", "Acme", true, @"C:\Apps\a.exe", "", false, false, "me", AtUnlock: true));
        pc.TaskList.Add(new(@"\GoogleUpdaterTaskUser{B9AFFC65-5F84-4C78-8115-E3D10D6603E5}", @"GoogleUpdaterTaskUser{B9AFFC65-5F84-4C78-8115-E3D10D6603E5}", "", "Google", true, @"C:\Apps\a.exe", "/ua", false, false, "me", Recurring: true));
        pc.TaskList.Add(new(@"\Both", "Both", "", "Acme", true, @"C:\Apps\a.exe", "", true, true, "me", Recurring: true));
        pc.TaskList.Add(new(@"\Never", "Never", "", "Acme", true, @"C:\Apps\a.exe", "", false, false, "me"));

        var entries = StartupScan.Run(pc).Entries.ToDictionary(x => x.Name);

        Assert.Equal(3, entries.Count);
        Assert.Equal("Scheduled task, runs when you unlock", entries["Unlock"].Location);
        Assert.Equal("Scheduled task, runs on a schedule", entries["GoogleUpdaterTaskUser"].Location);
        Assert.Equal("Scheduled task, runs at startup, sign-in and on a schedule", entries["Both"].Location);
        Assert.All(entries.Values, x => Assert.Equal(StartupKind.ScheduledTask, x.Kind));
        Assert.Equal(StartupRisk.Optional, entries["GoogleUpdaterTaskUser"].Risk);
    }

    [Fact]
    public void ARecurringTaskIsFoundAgainByItsIdLikeAnyOther()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\a.exe", "Acme");
        pc.TaskList.Add(new(@"\Edge Update", "Edge Update", "", "Microsoft", true, @"C:\Apps\a.exe", "/ua", false, false, "me", Recurring: true));
        var full = Assert.Single(StartupScan.Run(pc).Entries);
        Assert.Equal(full, StartupScan.Find(pc, full.Id));
    }
}

public sealed class StartupBatchTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-startup-batch-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private sealed class Changer(Func<StartupRequest, StartupOutcome> run) : IStartupChanger
    {
        public int Calls;
        public StartupOutcome Change(StartupRequest request) { Interlocked.Increment(ref Calls); return run(request); }
    }

    private static FakeStartupPc Pc(params (StartupScope Scope, string Name)[] items)
    {
        var pc = new FakeStartupPc();
        foreach (var (scope, name) in items)
        {
            pc.Add($@"C:\Apps\{name}.exe");
            pc.Runs.Add(new(scope, false, name, $@"C:\Apps\{name}.exe"));
        }
        return pc;
    }

    [Fact]
    public void RemoveManyForgetsSeveralItemsWithOneWriteAndLeavesTheRest()
    {
        var history = new StartupHistory(folder);
        foreach (var name in new[] { "A", "B", "C", "D" })
            history.Add(new($"run|user|Run|{name}", name, StartupKind.RunKey, StartupScope.User, DateTimeOffset.Now));
        var file = Path.Combine(folder, "turned-off.json");
        var before = File.GetLastWriteTimeUtc(file);

        history.RemoveMany(["run|user|Run|B", "RUN|USER|RUN|C", "run|user|Run|Missing"]);

        Assert.Equal(["run|user|Run|A", "run|user|Run|D"], history.All().Select(x => x.Id).Order());
        Assert.Equal(["run|user|Run|A", "run|user|Run|D"], new StartupHistory(folder).All().Select(x => x.Id).Order());
        Assert.True(File.GetLastWriteTimeUtc(file) >= before);

        // Nothing to forget means nothing is written.
        File.SetLastWriteTimeUtc(file, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        history.RemoveMany([]);
        history.RemoveMany(["run|user|Run|Missing"]);
        Assert.Equal(new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(file));
    }

    [Fact]
    public async Task SetManyTurnsEveryItemOffAndRemembersThemAll()
    {
        var pc = Pc((StartupScope.User, "A"), (StartupScope.User, "B"), (StartupScope.User, "C"));
        var service = new StartupService(new LocalStartupChanger(pc, pc), new Changer(_ => new(true)), () => Task.CompletedTask, new(folder));
        var entries = StartupScan.Run(pc).Entries;

        var (results, declined) = await service.SetManyAsync(entries, false);

        Assert.False(declined);
        Assert.Equal(3, results.Count);
        Assert.All(results, x => { Assert.True(x.Outcome.Ok); Assert.False(x.Outcome.Entry!.Enabled); });
        Assert.Equal(3, service.History.All().Count);
    }

    [Fact]
    public async Task OneItemFailingIsThatItemsFailureAndTheBatchCarriesOn()
    {
        var pc = Pc((StartupScope.User, "A"), (StartupScope.User, "B"));
        var entries = StartupScan.Run(pc).Entries;
        var user = new Changer(r => r.Id.EndsWith("|A") ? throw new InvalidOperationException("broken") : new LocalStartupChanger(pc, pc).Change(r));
        var service = new StartupService(user, new Changer(_ => new(true)), () => Task.CompletedTask, new(folder));

        var (results, declined) = await service.SetManyAsync(entries, false);

        Assert.False(declined);
        Assert.Equal(2, results.Count);
        Assert.Equal("broken", results.Single(x => x.Entry.Name == "A").Outcome.Error);
        Assert.True(results.Single(x => x.Entry.Name == "B").Outcome.Ok);
    }

    [Fact]
    public async Task DecliningTheAdministratorPromptStopsTheMachineItemsAndStillFinishesTheOnesThatNeedNoPrompt()
    {
        var pc = Pc((StartupScope.User, "A"), (StartupScope.Machine, "B"), (StartupScope.Machine, "C"), (StartupScope.User, "D"));
        var entries = StartupScan.Run(pc).Entries.OrderBy(x => x.Name).ToList();
        var user = new Changer(r => r.Id.StartsWith("run|machine") ? throw new UnauthorizedAccessException("denied") : new LocalStartupChanger(pc, pc).Change(r));
        var unlocks = 0;
        var service = new StartupService(user, new Changer(_ => new(true)), () => { unlocks++; throw new OperationCanceledException(); }, new(folder));

        var (results, declined) = await service.SetManyAsync(entries, false);

        Assert.True(declined);
        Assert.Equal(1, unlocks); // asked once; the second machine item is not asked about again
        Assert.Equal(["A", "D"], results.Select(x => x.Entry.Name));
        Assert.All(results, x => Assert.True(x.Outcome.Ok));
        Assert.Equal(["A", "D"], service.History.All().Select(x => x.Name).Order());
    }

    [Fact]
    public async Task EveryMachineItemInABatchGoesToTheHelper()
    {
        var pc = Pc((StartupScope.Machine, "B"), (StartupScope.Machine, "C"));
        var entries = StartupScan.Run(pc).Entries;
        var user = new Changer(_ => throw new UnauthorizedAccessException("denied"));
        var helper = new Changer(r => new LocalStartupChanger(pc, pc).Change(r));
        var service = new StartupService(user, helper, () => Task.CompletedTask, new(folder));

        var (results, declined) = await service.SetManyAsync(entries, false);

        Assert.False(declined);
        Assert.Equal(2, results.Count(x => x.Outcome.Ok));
        Assert.Equal(2, helper.Calls);
    }
}

/// <summary>The real PC's side: how a Task Scheduler definition becomes a record, how a signature is judged, and how shortcuts are read.</summary>
public sealed class StartupWindowsReadingTests(ITestOutputHelper output)
{
    private const string Ns = StartupGuard.TaskNamespace;

    private static string TaskXml(string triggers, string settings = "", string principal = "<UserId>me</UserId>", string actions = "<Exec><Command>C:\\Apps\\a.exe</Command><Arguments>/go</Arguments></Exec>") =>
        $"<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"{Ns}\"><RegistrationInfo><Author>Acme</Author><Description>Does a thing</Description></RegistrationInfo>" +
        $"<Triggers>{triggers}</Triggers><Principals><Principal id=\"Author\">{principal}</Principal></Principals><Settings>{settings}</Settings><Actions Context=\"Author\">{actions}</Actions></Task>";

    private static ScheduledStartup? Read(string path, string triggers, string settings = "", string principal = "<UserId>me</UserId>", string actions = "<Exec><Command>C:\\Apps\\a.exe</Command><Arguments>/go</Arguments></Exec>") =>
        OperatingSystem.IsWindows() ? WindowsStartupSystem.ReadTaskXml(path, TaskXml(triggers, settings, principal, actions)) : null;

    [Fact]
    public void ALogonTriggerMakesATaskStartAtSignInAndTheDetailsAreRead()
    {
        if (!OperatingSystem.IsWindows()) return;
        var task = Read(@"\Acme\Sync", "<LogonTrigger><Enabled>true</Enabled></LogonTrigger>", "<Enabled>true</Enabled>");
        Assert.NotNull(task);
        Assert.Equal((@"\Acme\Sync", "Sync", "Does a thing", "Acme", true, @"C:\Apps\a.exe", "/go", "me"), (task.Path, task.Name, task.Description, task.Author, task.Enabled, task.Program, task.Arguments, task.RunAs));
        Assert.True(task.AtLogon); Assert.False(task.AtBoot); Assert.False(task.AtUnlock); Assert.False(task.Recurring);
    }

    [Fact]
    public void ABootTriggerAndADisabledTaskAreRead()
    {
        if (!OperatingSystem.IsWindows()) return;
        var task = Read(@"\Boot", "<BootTrigger />", "<Enabled>false</Enabled>", "<UserId>S-1-5-18</UserId>");
        Assert.NotNull(task);
        Assert.True(task.AtBoot); Assert.False(task.AtLogon); Assert.False(task.Enabled);
        Assert.Equal("S-1-5-18", task.RunAs);
        // A group is named when there is no user.
        Assert.Equal("Users", Read(@"\G", "<LogonTrigger/>", principal: "<GroupId>Users</GroupId>")!.RunAs);
    }

    [Theory]
    [InlineData("ConsoleConnect", true, false)]
    [InlineData("RemoteConnect", true, false)]
    [InlineData("SessionUnlock", false, true)]
    [InlineData("SessionLock", false, false)]
    [InlineData("ConsoleDisconnect", false, false)]
    [InlineData("RemoteDisconnect", false, false)]
    public void SessionChangesCountAsSignInOrUnlockOnlyForTheOnesThatMeanIt(string change, bool logon, bool unlock)
    {
        if (!OperatingSystem.IsWindows()) return;
        var task = Read(@"\Session", $"<SessionStateChangeTrigger><Enabled>true</Enabled><StateChange>{change}</StateChange></SessionStateChangeTrigger>");
        if (!logon && !unlock) { Assert.Null(task); return; }
        Assert.NotNull(task);
        Assert.Equal((logon, unlock, false, false), (task.AtLogon, task.AtUnlock, task.AtBoot, task.Recurring));
    }

    [Fact]
    public void AWinlogonEventTriggerCountsAsSignInAndOtherEventsDoNot()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string winlogon = "&lt;QueryList&gt;&lt;Query Id=\"0\" Path=\"System\"&gt;&lt;Select Path=\"System\"&gt;*[System[Provider[@Name='Microsoft-Windows-Winlogon'] and EventID=7001]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;";
        const string other = "&lt;QueryList&gt;&lt;Query Id=\"0\" Path=\"System\"&gt;&lt;Select Path=\"System\"&gt;*[System[Provider[@Name='Disk'] and EventID=11]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;";
        Assert.True(Read(@"\Evt", $"<EventTrigger><Subscription>{winlogon}</Subscription></EventTrigger>")!.AtLogon);
        Assert.Null(Read(@"\Evt", $"<EventTrigger><Subscription>{other}</Subscription></EventTrigger>"));
    }

    [Theory]
    [InlineData("<CalendarTrigger><StartBoundary>2024-01-01T09:00:00</StartBoundary><ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay></CalendarTrigger>")]
    [InlineData("<CalendarTrigger><ScheduleByWeek><WeeksInterval>1</WeeksInterval></ScheduleByWeek></CalendarTrigger>")]
    [InlineData("<CalendarTrigger><ScheduleByMonth><Months><January/></Months></ScheduleByMonth></CalendarTrigger>")]
    [InlineData("<TimeTrigger><StartBoundary>2024-01-01T09:00:00</StartBoundary><Repetition><Interval>PT1H</Interval></Repetition></TimeTrigger>")]
    [InlineData("<TimeTrigger><StartBoundary>2024-01-01T09:00:00</StartBoundary></TimeTrigger>")]
    [InlineData("<IdleTrigger><Enabled>true</Enabled></IdleTrigger>")]
    public void AnUpdaterOnAScheduleOutsideWindowsIsRecurring(string trigger)
    {
        if (!OperatingSystem.IsWindows()) return;
        var task = Read(@"\GoogleUpdater", trigger);
        Assert.NotNull(task);
        Assert.True(task.Recurring);
        Assert.False(task.AtLogon || task.AtBoot || task.AtUnlock);
        // The same task kept under Office's folder is still an ordinary program's task.
        Assert.True(Read(@"\Microsoft\Office\Feature Updates", trigger)!.Recurring);
    }

    [Theory]
    [InlineData("<CalendarTrigger><ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay></CalendarTrigger>")]
    [InlineData("<TimeTrigger><Repetition><Interval>PT1H</Interval></Repetition></TimeTrigger>")]
    [InlineData("<IdleTrigger/>")]
    public void WindowsOwnMaintenanceTasksAreNeverRecurringAndAreNotPulledIn(string trigger)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Null(Read(@"\Microsoft\Windows\Defrag\ScheduledDefrag", trigger));
        // Sign-in and boot triggers inside Windows' folder are still read, so a foreign program hiding there is still checked.
        var hidden = Read(@"\Microsoft\Windows\Odd\Helper", trigger + "<LogonTrigger/>");
        Assert.NotNull(hidden);
        Assert.True(hidden.AtLogon);
        Assert.False(hidden.Recurring);
    }

    [Fact]
    public void ATriggerThatIsSwitchedOffNeverCounts()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Null(Read(@"\Off", "<LogonTrigger><Enabled>false</Enabled></LogonTrigger><BootTrigger><Enabled>false</Enabled></BootTrigger><CalendarTrigger><Enabled>false</Enabled></CalendarTrigger>"));
        var task = Read(@"\Mixed", "<LogonTrigger><Enabled>false</Enabled></LogonTrigger><BootTrigger><Enabled>true</Enabled></BootTrigger>");
        Assert.NotNull(task);
        Assert.True(task.AtBoot); Assert.False(task.AtLogon);
    }

    [Fact]
    public void ATaskWithNoTriggersOrAnythingThatIsNotAProgramIsHandledQuietly()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Null(Read(@"\None", ""));
        // A COM handler names no program; the task is still listed, with nothing to run.
        // A COM handler at sign-in is still read, with no program; one that only runs on a schedule (such as Windows' SoftLanding tasks) is not listed as a scheduled program.
        var handler = Read(@"\Com", "<LogonTrigger/>", actions: "<ComHandler><ClassId>{B9AFFC65-5F84-4C78-8115-E3D10D6603E5}</ClassId></ComHandler>");
        Assert.NotNull(handler);
        Assert.Equal(("", ""), (handler.Program, handler.Arguments));
        Assert.Null(Read(@"\SoftLanding\S-1-5-21-1\ActionCenterDeferralTask", "<TimeTrigger><StartBoundary>2026-01-01T00:00:00</StartBoundary></TimeTrigger>", actions: "<ComHandler><ClassId>{B9AFFC65-5F84-4C78-8115-E3D10D6603E5}</ClassId></ComHandler>"));
        var two = Read(@"\Two", "<LogonTrigger/>", actions: "<Exec><Command>first.exe</Command></Exec><Exec><Command>second.exe</Command><Arguments>x</Arguments></Exec>");
        Assert.Equal(("first.exe", ""), (two!.Program, two.Arguments));
    }

    [Fact]
    public void ADocumentTypeDefinitionIsRefusedAndNothingIsFetched()
    {
        if (!OperatingSystem.IsWindows()) return;
        var xml = "<?xml version=\"1.0\"?><!DOCTYPE Task [<!ENTITY x SYSTEM \"file:///C:/Windows/win.ini\">]>" + TaskXml("<LogonTrigger/>").Split("?>", 2)[1].Replace("Does a thing", "&x;");
        Assert.Null(WindowsStartupSystem.ReadTaskXml(@"\Evil", xml));
        Assert.Null(WindowsStartupSystem.ReadTaskXml(@"\Bad", "<Task><LogonTrigger>"));
        Assert.Null(WindowsStartupSystem.ReadTaskXml(@"\Big", TaskXml("<LogonTrigger/>") + new string(' ', StartupGuard.LargestTaskDefinition)));
    }

    [Fact]
    public void AnInternetShortcutNamesItsTargetOrOnlyItsAddress()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(("", "steam://rungameid/730"), WindowsStartupSystem.InternetShortcutTarget(["[InternetShortcut]", "URL=steam://rungameid/730", "IconIndex=0"]));
        Assert.Equal((@"C:\Apps\Tool.exe", ""), WindowsStartupSystem.InternetShortcutTarget(["[InternetShortcut]", "URL=file:///C:/Apps/Tool.exe"]));
        Assert.Equal(("", ""), WindowsStartupSystem.InternetShortcutTarget(["[Other]", "URL=https://x.example", "[InternetShortcut]", "Foo=bar"]));
        Assert.Equal(("", "https://x.example"), WindowsStartupSystem.InternetShortcutTarget(["[Other]", "URL=nope", "[InternetShortcut]", "url=https://x.example"]));
    }

    [Fact]
    public void AShortcutIsReadThroughTheShellLinkAndAnAdvertisedOneDoesNotCrashIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(Path.GetTempPath(), "tw-lnk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var target = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            var link = Path.Combine(folder, "Notepad.lnk");
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null) return;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic made = shell.CreateShortcut(link);
            made.TargetPath = target;
            made.Arguments = "/a \"b c\"";
            made.Save();

            var (path, arguments) = WindowsStartupSystem.Shortcut(link);

            Assert.Equal(target, path, ignoreCase: true);
            Assert.Equal("/a \"b c\"", arguments);
            Assert.Equal(("", ""), WindowsStartupSystem.Shortcut(Path.Combine(folder, "missing.lnk")));
            File.WriteAllText(Path.Combine(folder, "bad.lnk"), "not a shortcut");
            Assert.Equal(("", ""), WindowsStartupSystem.Shortcut(Path.Combine(folder, "bad.lnk")));
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    [Fact]
    public void AFileSignedThroughAWindowsCatalogIsVerifiedAndAFileWithNoSignatureIsNot()
    {
        if (!OperatingSystem.IsWindows()) return;
        var health = Path.Combine(Environment.SystemDirectory, "SecurityHealthSystray.exe");
        var candidates = new[] { health, Path.Combine(Environment.SystemDirectory, "notepad.exe"), Path.Combine(Environment.SystemDirectory, "cmd.exe") }.Where(File.Exists).ToList();
        Assert.NotEmpty(candidates);
        foreach (var file in candidates)
        {
            var (trust, signer) = WindowsStartupSystem.Verify(file);
            output.WriteLine($"{file}: {trust} / {signer}");
            Assert.Equal(StartupTrust.Verified, trust);
            Assert.Contains("Microsoft", signer);
        }
        if (File.Exists(health)) Assert.Equal(StartupTrust.Verified, new WindowsStartupSystem().Describe(health).Trust);

        var plain = Path.Combine(Path.GetTempPath(), "tw-unsigned-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(plain, [0x4D, 0x5A, 0x90, 0, 3, 0, 0, 0]);
        try
        {
            var (trust, signer) = WindowsStartupSystem.Verify(plain);
            Assert.NotEqual(StartupTrust.Verified, trust);
            Assert.Equal("", signer);
        }
        finally { File.Delete(plain); }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheWholeTaskListAndASingleLookupNeverDisagree()
    {
        if (!OperatingSystem.IsWindows()) return;
        var system = new WindowsStartupSystem();
        var (tasks, owned) = system.Tasks();
        output.WriteLine($"{tasks.Count} startup-capable tasks listed, {owned} left out as Windows' own.");
        Assert.True(tasks.Count + owned > 20, "Task Scheduler should list well over twenty tasks on any Windows PC.");
        Assert.All(tasks.Take(25), listed => Assert.Equal(listed, system.TaskAt(listed.Path)));
        Assert.Null(system.TaskAt(@"\Definitely\Not\A Task " + Guid.NewGuid().ToString("N")));
        Assert.Null(system.TaskAt(@"\"));
    }

    [Fact]
    public void ALiveScanFindsEverythingAndEachItemIsFoundAgainByItsId()
    {
        if (!OperatingSystem.IsWindows()) return;
        var system = new WindowsStartupSystem();
        var scan = StartupScan.Run(system);
        output.WriteLine($"{scan.Entries.Count} items, {scan.WindowsTasks} Windows tasks and {scan.WindowsServices} Windows services left out.");
        Assert.NotEmpty(scan.Entries);
        // Items of every kind that has any on this PC are found again by the quick path and come out the same.
        foreach (var group in scan.Entries.GroupBy(x => x.Kind))
            foreach (var entry in group.Take(4))
                Assert.Equal(entry with { Running = false }, StartupScan.Find(system, entry.Id)! with { Running = false });
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void StoreStartupTasksAreReadAndEachIsFoundAgainByItsFamilyAndTask()
    {
        if (!OperatingSystem.IsWindows()) return;
        var system = new WindowsStartupSystem();
        var tasks = system.StoreTasks();
        output.WriteLine($"{tasks.Count} Store startup tasks: {string.Join(", ", tasks.Take(8).Select(x => $"{x.DisplayName} ({x.TaskId}, state {x.State})"))}");
        Assert.All(tasks, x => { Assert.NotEmpty(x.Family); Assert.NotEmpty(x.TaskId); });
        Assert.All(tasks.Take(12), listed => Assert.Equal(listed, system.StoreTaskFor(listed.Family, listed.TaskId)));
        Assert.Null(system.StoreTaskFor("Nobody.NoApp_0000000000000", "None"));
    }

    [Fact]
    public void ReadingTheRunKeysAndSettingsOfThisPcDoesNotFail()
    {
        if (!OperatingSystem.IsWindows()) return;
        var system = new WindowsStartupSystem();
        Assert.NotNull(system.RunValues());
        Assert.NotNull(system.WindowsSettings());
        Assert.NotNull(system.FolderItems());
        var user = system.ApprovedAll(StartupScope.User, "Run");
        Assert.NotNull(user);
        foreach (var (name, data) in user.Take(10)) Assert.Equal(data, system.Approved(StartupScope.User, "Run", name));
        Assert.NotNull(system.InstalledPrograms());
        Assert.Same(system.InstalledPrograms(), system.InstalledPrograms());
        Assert.NotNull(system.FindOnPath("cmd.exe"));
        Assert.Null(system.FindOnPath("definitely-not-a-program-" + Guid.NewGuid().ToString("N")));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ScanTimingsOnThisPc()
    {
        if (!OperatingSystem.IsWindows()) return;
        var system = new WindowsStartupSystem();
        Time("Tasks (cold)", () => system.Tasks());
        Time("Tasks (warm)", () => system.Tasks());
        Time("Store tasks (cold)", () => system.StoreTasks());
        Time("Store tasks (warm)", () => system.StoreTasks());
        Time("Full scan (cold)", () => StartupScan.Run(system));
        Time("Full scan (warm)", () => StartupScan.Run(system));
        var entry = StartupScan.Run(system).Entries.FirstOrDefault(x => x.Kind == StartupKind.RunKey);
        if (entry is not null) Time("Find one item", () => StartupScan.Find(system, entry.Id));
    }

    private void Time(string what, Action run)
    {
        var watch = Stopwatch.StartNew();
        run();
        output.WriteLine($"{what}: {watch.ElapsedMilliseconds} ms");
    }
}
