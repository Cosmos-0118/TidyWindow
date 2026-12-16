using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// Visual Studio's installer outlives the instances it removes, so Windows keeps list entries whose uninstall command still finds the shared installer.
/// Only entries whose instance is certainly gone are called leftovers; everything uncertain is left alone. Nothing here touches the real registry or Visual Studio.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VisualStudioLeftoverTests : IDisposable
{
    private const string Arp = @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\";
    private const string Setup = @"C:\Program Files (x86)\Microsoft Visual Studio\Installer\setup.exe";
    private const string Community = @"C:\Program Files\Microsoft Visual Studio\18\Community";
    private const string Insiders = @"C:\Program Files\Microsoft Visual Studio\18\Insiders";

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-vs-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    /// <summary>An in-memory PC with the shared installer, one live Insiders instance and whatever else a test adds.</summary>
    private sealed class StudioPc : IInstallSystem
    {
        public List<UninstallEntry> Programs = [];
        public HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase) { Setup }, Folders = new(StringComparer.OrdinalIgnoreCase) { Insiders }, MissingDrives = new(StringComparer.OrdinalIgnoreCase);
        public StudioInstances? Studio = StudioInstances.Of([("54c2c78c", Insiders)]);
        public bool Busy, StudioRunning;

        public IReadOnlyList<UninstallEntry> Entries() => [.. Programs];
        public IReadOnlyList<MsiProduct> Products() => [];
        public int ProductState(string code) => InstallRepair.Unknown;
        public bool FileExists(string path) => Files.Contains(path);
        public bool FolderExists(string path) => Folders.Contains(path);
        public bool DriveAvailable(string path) => !MissingDrives.Contains(Path.GetPathRoot(path) ?? "");
        public string? FindOnPath(string fileName) => null;
        public string Expand(string text) => text;
        public bool InstallLockExists() => false;
        public bool InstallerBusy() => Busy;
        public IReadOnlyList<RunningInstaller> Installers() => [];
        public IReadOnlyList<string> PendingRestart() => [];
        public bool EndProcess(int id) => true;
        public StudioInstances? VisualStudioInstances() => Studio;
        public bool VisualStudioBusy() => Busy || StudioRunning;
    }

    /// <summary>Registry keys held in memory: removing one removes the program from the PC's list, and a restore puts it back.</summary>
    private sealed class MemoryKeys(StudioPc pc) : IKeyEditor
    {
        private readonly Dictionary<string, UninstallEntry> removed = new(StringComparer.OrdinalIgnoreCase);
        public bool Exists(string path) => pc.Programs.Any(x => x.Key.Equals(path, StringComparison.OrdinalIgnoreCase));
        public KeyBackup? Snapshot(string path) => Exists(path) ? new(path, [], []) : null;
        public KeyBackup? Delete(string path)
        {
            var entry = pc.Programs.FirstOrDefault(x => x.Key.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return null;
            pc.Programs.Remove(entry);
            removed[path] = entry;
            return new(path, [], []);
        }
        public KeyBackup? DeleteValue(string path, string name) => null;
        public KeyBackup? SetText(string path, string name, string value) => null;
        public void Restore(KeyBackup backup) { if (removed.TryGetValue(backup.Path, out var entry)) pc.Programs.Add(entry); }
        public FootprintPlan Footprint(FootprintRequest request) => FootprintPlan.Empty;
    }

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator => true;
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) => Task.FromResult(ClosedPrograms.None);
        public string ReadHead(string path, int bytes) => "";
    }

    private sealed class NoRunner : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) { Commands.Add(command); return Task.FromResult(new CommandResult(1, "", "")); }
    }

    private static UninstallEntry Studio(string key, string path, string version = "18.13.0", string? location = null, string? icon = null, string name = "Visual Studio Community 2026") =>
        new(Arp + key, name, version, "Microsoft Corporation", $"\"{Setup}\" uninstall --installPath \"{path}\"", "", location ?? path, icon ?? path + @"\Common7\IDE\devenv.exe", false, false, false, false);

    /// <summary>The live Insiders instance's own entry: its folder and devenv.exe are there.</summary>
    private static StudioPc Live()
    {
        var pc = new StudioPc();
        pc.Files.Add(Insiders + @"\Common7\IDE\devenv.exe");
        pc.Programs.Add(Studio("54c2c78c", Insiders, "18.14.0", name: "Visual Studio Community 2026 Insiders"));
        return pc;
    }

    private static IReadOnlyList<RepairFinding> Findings(IInstallSystem pc) => InstallRepair.Scan(pc, shortcuts: false).Findings;

    // ---- Reading the command ----

    [Theory]
    [InlineData(@"""C:\Program Files (x86)\Microsoft Visual Studio\Installer\setup.exe"" uninstall --installPath ""C:\Program Files\Microsoft Visual Studio\18\Community""", Community)]
    [InlineData(@"""C:\Program Files (x86)\Microsoft Visual Studio\Installer\setup.exe"" uninstall --installPath ""C:\Program Files\Microsoft Visual Studio\18\Community"" --force", Community)]
    [InlineData(@"C:\Program Files (x86)\Microsoft Visual Studio\Installer\setup.exe uninstall --installPath C:\VS\One", @"C:\VS\One")]
    [InlineData(@"C:\Program Files (x86)\Microsoft Visual Studio\Installer\setup.exe uninstall --installpath=""C:\VS\Two""", @"C:\VS\Two")]
    [InlineData(@"""D:\Microsoft Visual Studio\Installer\setup.exe"" uninstall --installPath ""D:\VS\Three""", @"D:\VS\Three")]
    [InlineData(@"""C:\Tools\setup.exe"" uninstall --installPath ""C:\VS\Four""", null)]
    [InlineData(@"""C:\Program Files (x86)\Microsoft Visual Studio\Installer\setup.exe"" modify", null)]
    [InlineData(@"MsiExec.exe /X{90140000-0011-0000-0000-0000000FF1CE}", null)]
    [InlineData("", null)]
    public void OnlyTheSharedInstallersUninstallCommandNamesAnInstanceFolder(string command, string? expected) =>
        Assert.Equal(expected, VisualStudioEntries.InstallPath(command));

    [Fact]
    public void TheQuietUninstallCommandIsReadWhenTheOrdinaryOneNamesNothing()
    {
        var entry = Studio("0dbc7732", Community) with { UninstallString = "", QuietUninstallString = $"\"{Setup}\" uninstall --installPath \"{Community}\" --quiet" };
        Assert.Equal(Community, VisualStudioEntries.InstallPath(entry));
    }

    [Fact]
    public void TheInstallerKnowsEachInstanceByItsIdAndItsFolder()
    {
        var records = StudioInstances.Of([("54c2c78c", Insiders)]);
        Assert.True(records.HasInstance("54C2C78C"));
        Assert.False(records.HasInstance("0dbc7732"));
        Assert.True(records.Names(Insiders + @"\"));
        Assert.Equal("54c2c78c", records.OwnerOf(Insiders));
        Assert.Null(records.OwnerOf(Community));
        Assert.True(VisualStudioEntries.IsInstanceId("0dbc7732"));
        Assert.False(VisualStudioEntries.IsInstanceId("{0dbc7732}"));
    }

    // ---- An instance folder that is gone ----

    [Fact]
    public void StalePerUserInstanceFoldersNeverKeepADeadEntryAlive()
    {
        // The live PC's shape: the machine records name only the Insiders instance; the per-user folder still holds an id for every instance ever installed.
        var machine = Path.Combine(folder, "ProgramData", "Packages");
        var user = Path.Combine(folder, "Local", "Packages");
        void Record(string packages, string id, string json)
        {
            var instance = Path.Combine(packages, "_Instances", id);
            Directory.CreateDirectory(instance);
            File.WriteAllText(Path.Combine(instance, "state.json"), json);
        }
        Record(machine, "54c2c78c", "{ \"installationPath\": " + System.Text.Json.JsonSerializer.Serialize(Insiders) + " }");
        Record(user, "0dbc7732", "{}");
        Record(user, "5e9e934b", "{ \"updateDate\": \"2026-10-29\" }");
        Record(user, "a5374e87", "{}");

        var pc = Live();
        pc.Studio = WindowsInstallSystem.VisualStudioRecords([machine], [user]);
        pc.Programs.Add(Studio("0dbc7732", Community));
        pc.Programs.Add(Studio("5e9e934b", Community));
        pc.Programs.Add(Studio("a5374e87", Community));

        var findings = Findings(pc);
        Assert.Equal(3, findings.Count(x => x.Kind == RepairKind.BrokenEntry));
        Assert.All(findings, x => Assert.DoesNotContain("54c2c78c", x.Title + x.Detail + x.Evidence, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AnEntryWhoseInstanceFolderIsGoneAndUnknownToTheInstallerIsAnOrphanEvenThoughTheSharedInstallerStillRuns()
    {
        var pc = Live();
        var orphan = Studio("0dbc7732", Community);
        pc.Programs.Add(orphan);

        var finding = Assert.Single(Findings(pc));

        Assert.Equal(RepairKind.BrokenEntry, finding.Kind);
        Assert.Equal(RepairLevel.Recommended, finding.Level);
        Assert.False(finding.Alive);
        Assert.Equal([orphan.Key], finding.Keys);
        Assert.Equal(orphan.Key, finding.Entry!.Key);
        Assert.Contains("no installation there any more", finding.Detail);
        Assert.Contains("updates that fail", finding.Detail);
        Assert.False(InstallRepair.HasUninstaller(pc, orphan));
        // The live Insiders entry's own uninstaller is fine.
        Assert.True(InstallRepair.HasUninstaller(pc, pc.Programs[0]));
    }

    [Fact]
    public void ThreeLeftoverEntriesAreThreeFindingsAndTheLiveOneIsNeverAmongThem()
    {
        var pc = Live();
        pc.Programs.AddRange([Studio("0dbc7732", Community, "18.11.3"), Studio("5e9e934b", Community, "18.12.1"), Studio("a5374e87", Community, "18.13.0")]);

        var found = Findings(pc);

        Assert.Equal(3, found.Count);
        Assert.DoesNotContain(found, x => x.Keys.Contains(Arp + "54c2c78c"));
    }

    [Fact]
    public void AHealthyEntryIsNotCalledAnOrphan()
    {
        var pc = Live();
        pc.Folders.Add(Community);
        pc.Files.Add(Community + @"\Common7\IDE\devenv.exe");
        pc.Studio = StudioInstances.Of([("54c2c78c", Insiders), ("0dbc7732", Community)]);
        pc.Programs.Add(Studio("0dbc7732", Community));

        Assert.Empty(Findings(pc));
    }

    [Fact]
    public void NothingIsJudgedWhileVisualStudioOrItsInstallerIsRunning()
    {
        foreach (var (busy, running) in new[] { (true, false), (false, true) })
        {
            var pc = Live();
            pc.Busy = busy; pc.StudioRunning = running;
            pc.Programs.Add(Studio("0dbc7732", Community));

            Assert.Empty(Findings(pc));
            Assert.True(InstallRepair.HasUninstaller(pc, pc.Programs[1]));
        }
    }

    [Fact]
    public void AnEntryOnADriveThatIsNotPluggedInIsNotCalledAnOrphan()
    {
        var pc = Live();
        pc.MissingDrives.Add(@"E:\");
        pc.Programs.Add(Studio("0dbc7732", @"E:\VS\Community"));

        Assert.Empty(Findings(pc));
    }

    [Fact]
    public void AnInstanceTheInstallersRecordsNameOrAFolderThatIsStillThereIsNeverAnOrphan()
    {
        // The installer's records name the folder (an instance that is being repaired), or the entry's own id.
        var named = Live();
        named.Studio = StudioInstances.Of([("54c2c78c", Insiders), ("ffffffff", Community)]);
        named.Programs.Add(Studio("0dbc7732", Community));
        Assert.Empty(Findings(named));

        var byId = Live();
        byId.Studio = StudioInstances.Of([("54c2c78c", Insiders), ("0dbc7732", @"C:\Elsewhere")]);
        byId.Programs.Add(Studio("0dbc7732", Community));
        Assert.Empty(Findings(byId));

        // The entry itself says the program is still on the PC: its icon is there.
        var there = Live();
        there.Programs.Add(Studio("0dbc7732", Community, icon: @"C:\Tools\devenv.exe"));
        there.Files.Add(@"C:\Tools\devenv.exe");
        Assert.Empty(Findings(there));

        // Or its install location.
        var located = Live();
        located.Folders.Add(@"C:\Moved");
        located.Programs.Add(Studio("0dbc7732", Community, location: @"C:\Moved"));
        Assert.Empty(Findings(located));
    }

    [Fact]
    public void AMissingFolderStillCountsWhenTheInstallersRecordsCannotBeRead()
    {
        // The folder, the install location and the icon are all gone, which is the entry's own proof; unreadable records are no proof of a program.
        var pc = Live();
        pc.Studio = null;
        pc.Programs.Add(Studio("0dbc7732", Community));

        Assert.Single(Findings(pc));
    }

    // ---- A superseded duplicate at a folder that is still in use ----

    [Fact]
    public void ADuplicateEntryForAFolderAnotherInstanceOwnsIsALeftoverButTheOwnersEntryIsNot()
    {
        var pc = Live();
        var duplicate = Studio("0dbc7732", Insiders);
        pc.Programs.Add(duplicate);

        var finding = Assert.Single(Findings(pc));

        Assert.Equal([duplicate.Key], finding.Keys);
        Assert.False(finding.Alive);
        Assert.Equal(RepairLevel.Recommended, finding.Level);
        Assert.Contains("54c2c78c", finding.Detail);
        Assert.False(InstallRepair.HasUninstaller(pc, duplicate));
        Assert.True(InstallRepair.HasUninstaller(pc, pc.Programs[0]));
    }

    [Theory]
    [InlineData("records")]    // the installer's records cannot be read
    [InlineData("name")]       // the key is not an instance id
    [InlineData("known")]      // the installer keeps an instance under the entry's own id
    [InlineData("unowned")]    // no record says who owns the folder
    [InlineData("busy")]
    public void ADuplicateIsOnlyCalledOneWhenTheInstallersRecordsAreReadableAndSayWhoOwnsTheFolder(string reason)
    {
        var pc = Live();
        var key = reason == "name" ? "{not-an-id}" : "0dbc7732";
        switch (reason)
        {
            case "records": pc.Studio = null; break;
            case "known": pc.Studio = StudioInstances.Of([("54c2c78c", Insiders), ("0dbc7732", @"C:\Elsewhere")]); break;
            case "unowned": pc.Studio = StudioInstances.Of([("54c2c78c", @"C:\Elsewhere")]); break;
            case "busy": pc.Busy = true; break;
        }
        pc.Programs.Add(Studio(key, Insiders));

        Assert.Empty(Findings(pc));
    }

    // ---- Removing them ----

    private RepairService Service(StudioPc pc) => new(pc, new MemoryKeys(pc), new MemoryKeys(pc), _ => Task.CompletedTask, () => { }, new RepairHistory(folder));

    [Fact]
    public async Task ALeftoverEntryIsRemovedCleanlyAndUndoPutsItBack()
    {
        var pc = Live();
        pc.Programs.Add(Studio("0dbc7732", Community));
        var finding = Assert.Single(Findings(pc));
        var service = Service(pc);

        var outcome = await service.FixAsync([finding], "Removed the leftover");

        Assert.Equal(RepairStatus.Fixed, Assert.Single(outcome.Results!).Status);
        Assert.Equal([Arp + "54c2c78c"], pc.Programs.Select(x => x.Key));
        Assert.Empty(Findings(pc));
        Assert.True((await service.UndoAsync(outcome.Batch!)).Complete);
        Assert.Contains(pc.Programs, x => x.Key == Arp + "0dbc7732");
    }

    [Fact]
    public async Task ALeftoverEntryIsRemovedEvenWhenTheRepairMayOnlyRestoreThings()
    {
        var pc = Live();
        pc.Programs.Add(Studio("0dbc7732", Community));

        var outcome = await Service(pc).FixAsync([Assert.Single(Findings(pc))], "Uninstall", options: new RepairOptions(RestoreOnly: true));

        Assert.Equal(RepairStatus.Fixed, Assert.Single(outcome.Results!).Status);
        Assert.Single(pc.Programs);
    }

    // ---- Uninstalling one ----

    private static readonly CommandResult Failed = new(unchecked((int)0x8A150006), "Found Visual Studio Community 2026\nUninstall failed with exit code: 1", "");

    private static UninstallRecovery Recovery(StudioPc pc, RepairService repair) => new(pc, new Host(), new NoRunner(), repair) { Delay = (_, _) => Task.CompletedTask };

    [Fact]
    public async Task UninstallingALeftoverEntryRemovesItsRecordInsteadOfRunningTheInstallerAgain()
    {
        var pc = Live();
        pc.Programs.AddRange([Studio("0dbc7732", Community, "18.11.3"), Studio("a5374e87", Community, "18.13.0")]);
        var runner = new NoRunner();
        var recovery = new UninstallRecovery(pc, new Host(), runner, Service(pc)) { Delay = (_, _) => Task.CompletedTask };
        var app = new ManagedPackage(ManagerKind.Winget, @"ARP\Machine\X86\a5374e87", "Visual Studio Community 2026", "18.13.0");
        var reruns = 0;

        var outcome = await recovery.RecoverAsync(app, Failed, _ => { reruns++; return Task.FromResult(Failed); }, null, default);

        Assert.True(outcome.EntryRemoved);
        Assert.Equal(0, outcome.Result.ExitCode);
        Assert.Equal(0, reruns);
        Assert.Empty(runner.Commands);
        // Only that copy goes: the other leftover and the live instance stay.
        Assert.Equal([Arp + "54c2c78c", Arp + "0dbc7732"], pc.Programs.Select(x => x.Key).Order().Reverse());
    }

    [Fact]
    public async Task UninstallingEveryCopyRemovesEveryLeftoverEntryOfTheSameVisualStudioAndNeverTheLiveOne()
    {
        var pc = Live();
        pc.Programs.AddRange([Studio("0dbc7732", Community, "18.11.3"), Studio("5e9e934b", Community, "18.12.1"), Studio("a5374e87", Community, "18.13.0")]);
        var recovery = Recovery(pc, Service(pc));
        var app = new ManagedPackage(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "Visual Studio Community 2026", "18.13.0", AllCopies: true);

        var outcome = await recovery.RecoverAsync(app, Failed, _ => Task.FromResult(Failed), null, default);

        Assert.True(outcome.EntryRemoved);
        Assert.Equal([Arp + "54c2c78c"], pc.Programs.Select(x => x.Key));
    }

    [Fact]
    public async Task AHealthyVisualStudioIsNeverRemovedByTheRecordRepairEvenWhenEveryCopyIsAsked()
    {
        var pc = Live();
        var recovery = Recovery(pc, Service(pc));
        var app = new ManagedPackage(ManagerKind.Winget, @"ARP\Machine\X86\54c2c78c", "Visual Studio Community 2026", "18.13.0", AllCopies: true);

        await recovery.RecoverAsync(app, Failed, _ => Task.FromResult(Failed), null, default);

        Assert.Equal([Arp + "54c2c78c"], pc.Programs.Select(x => x.Key));
    }

    // ---- In the installed list ----

    private static ManagedPackage Listed(string path, string version = "18.13.0", string id = "Microsoft.VisualStudio.Community") =>
        new(ManagerKind.Winget, id, "Visual Studio Community 2026", version, InstallLocation: path, UninstallString: $"\"{Setup}\" uninstall --installPath \"{path}\"", DisplayIcon: path + @"\Common7\IDE\devenv.exe");

    [Fact]
    public void AListedPackageIsALeftoverOnlyWhenItsInstanceIsGone()
    {
        var pc = Live();
        Assert.True(VisualStudioLeftovers.Check(Listed(Community), pc));
        Assert.False(VisualStudioLeftovers.Check(Listed(Insiders), pc));
        // No folder to go by: nothing is guessed.
        Assert.False(VisualStudioLeftovers.Check(new(ManagerKind.Winget, "Microsoft.VisualStudio.Community", "VS", "18.0"), pc));
        // The same folder as a leftover, but the installer's records cannot be read and the folder is there.
        pc.Studio = null;
        Assert.False(VisualStudioLeftovers.Check(Listed(Insiders), pc));
    }
}
