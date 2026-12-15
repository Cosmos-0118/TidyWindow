using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Exporting this PC and importing a profile onto it, against described PCs and the real managers.</summary>
public sealed class TidyProfileServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-profsvc-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    private const string Mouse = @"Control Panel\Mouse";
    private const string News = "Microsoft.BingNews";

    private sealed class Host : IProfileHost
    {
        public List<ProfilePackage> Installed = [], Queued = [];
        public HashSet<ManagerKind> Ready = [ManagerKind.Winget, ManagerKind.Chocolatey, ManagerKind.Scoop];
        public ProfileBuckets? Overview = new(["main"], ["extras", "versions"], false);
        public List<string> BucketsAdded = [];
        public bool Terminal, ReadFails, BucketFails;
        public Task<IReadOnlyList<ProfilePackage>> InstalledPackagesAsync(CancellationToken cancellationToken = default) =>
            ReadFails ? throw new IOException("WinGet did not answer") : Task.FromResult<IReadOnlyList<ProfilePackage>>(Installed);
        public bool IsManagerReady(ManagerKind kind) => Ready.Contains(kind);
        public ProfileBuckets? Buckets() => Overview;
        public Task<BucketAddResult> AddBucketAsync(string name, CancellationToken cancellationToken = default)
        {
            if (BucketFails) return Task.FromResult(new BucketAddResult(false, $"{name} could not be added."));
            BucketsAdded.Add(name);
            return Task.FromResult(new BucketAddResult(true, $"Added {name}."));
        }
        public void QueueInstalls(IReadOnlyList<ProfilePackage> packages) => Queued.AddRange(packages);
        public bool TerminalConfigured() => Terminal;
    }

    private sealed class Store : IPathStore
    {
        public string? Machine = @"C:\Windows", User;
        public string? Read(PathScope scope) => scope == PathScope.Machine ? Machine : User;
        public string? Variable(PathScope scope, string name) => null;
        public void Write(PathScope scope, string value, string? previous) { if (scope == PathScope.Machine) Machine = value; else User = value; }
        public void WriteVariable(string name, string? value) { }
    }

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

    private sealed class NoTune : ITuneChanger { public TuneOutcome Change(TuneRequest request) => throw new InvalidOperationException("not expected"); }
    private sealed class NoQuiet : IBackgroundChanger { public BackgroundOutcome Change(BackgroundRequest request) => throw new InvalidOperationException("not expected"); }
    private sealed class Reader : IWindowsBuildReader { public WindowsBuild Read() => new("Windows 11 Pro", "24H2", 26100, 3775); }

    private sealed class Rig
    {
        public required string Profile, Bin, Cargo;
        public FakeTunePc TunePc = null!; public FakeBackgroundPc QuietPc = null!; public FakeDebloatPc DebloatPc = null!; public FakeHelper Helper = null!;
        public TuneManager Tune = null!; public BackgroundManager Quiet = null!; public DebloatManager Debloat = null!;
        public TuneItem TuneItem = null!; public BackgroundItem QuietItem = null!; public DebloatItem DebloatItem = null!;
        public Store Paths = new(); public Host Host = new();
        public TidyProfileService Service = null!;
    }

    private Rig Make(Func<Task>? declineDebloat = null)
    {
        var profile = Path.Combine(root, "me");
        var rig = new Rig { Profile = profile, Bin = Path.Combine(profile, "bin"), Cargo = Path.Combine(profile, ".cargo", "bin") };
        Directory.CreateDirectory(rig.Bin); Directory.CreateDirectory(rig.Cargo);

        rig.TuneItem = new() { Id = "mouse", Name = "Steady mouse", Group = TuneGroup.Comfort, Scope = TuneScope.User, Summary = "s", Effect = "e", Targets = [new() { Key = Mouse, Name = "MouseSpeed", Kind = TuneKind.String, Value = "0", Normal = "1" }] };
        rig.TunePc = new FakeTunePc().Has(TuneScope.User, Mouse, "MouseSpeed", "1", TuneKind.String);
        rig.Tune = new(new LocalTuneChanger(rig.TunePc, rig.TunePc, [rig.TuneItem]), new NoTune(), () => Task.CompletedTask, new TuneHistory(Path.Combine(root, "tune")));

        rig.QuietItem = new() { Id = "diag", Name = "Diagnostics", Group = BackgroundGroup.Telemetry, Summary = "s", Effect = "e", Targets = [new() { Kind = BackgroundTargetKind.Service, Name = "Diag", Off = "disabled", DefaultStart = 3 }] };
        rig.QuietPc = new FakeBackgroundPc().Svc("Diag", start: 2, running: true);
        rig.Quiet = new(new LocalBackgroundChanger(rig.QuietPc, rig.QuietPc, [rig.QuietItem]), new NoQuiet(), () => Task.CompletedTask, new BackgroundHistory(Path.Combine(root, "quiet")));

        rig.DebloatItem = new() { Id = "news", Name = "News", Group = DebloatGroup.Microsoft, Summary = "s", Effect = "e", Packages = [News] };
        rig.DebloatPc = new FakeDebloatPc(); rig.DebloatPc.Installed.Add(FakeDebloatPc.Package(News));
        rig.Helper = new FakeHelper(rig.DebloatPc);
        rig.Debloat = new(rig.Helper, declineDebloat ?? (() => Task.CompletedTask), new DebloatHistory(Path.Combine(root, "debloat")));

        var doctor = new PathDoctor(rig.Paths, new PathBackup(Path.Combine(root, "path-backups")), new PathAnalyzer(x => x, Directory.Exists), () => { });
        rig.Service = new(rig.TunePc, [rig.TuneItem], rig.Tune, rig.QuietPc, [rig.QuietItem], rig.Quiet, rig.DebloatPc, [rig.DebloatItem], rig.Debloat, doctor, rig.Host, new Reader(), "5.1.0", profile,
            name => name == "USERPROFILE" ? profile : null, () => new DateTimeOffset(2026, 12, 15, 12, 30, 0, TimeSpan.FromHours(5.5)));
        return rig;
    }

    private static async Task ChangeEverythingAsync(Rig rig)
    {
        Assert.True((await rig.Tune.SetAsync(TuneScan.Find(rig.TunePc, [rig.TuneItem], "mouse")!, true)).Ok);
        Assert.True((await rig.Quiet.SetAsync(BackgroundScan.Find(rig.QuietPc, [rig.QuietItem], "diag")!, false)).Ok);
        Assert.True((await rig.Debloat.RemoveAsync(DebloatScan.Find(rig.DebloatPc, [rig.DebloatItem], "news")!)).Ok);
    }

    private static TidyProfile Agent(string sections) =>
        TidyProfileJson.Parse("{ \"format\": \"tidywindow-profile\", \"schemaVersion\": 1, " + sections + " }").Profile!;

    private static readonly IReadOnlySet<ProfileSection> All = new HashSet<ProfileSection>(Enum.GetValues<ProfileSection>());

    // ================= Export =================

    [Fact]
    public async Task ExportHoldsWhatTidyWindowRecordedAndWhatIsInstalledNothingElse()
    {
        var rig = Make();
        await ChangeEverythingAsync(rig);
        rig.Tune.History.Add(new("retired", "Retired", DateTimeOffset.Now, [new(Mouse, "MouseSpeed", true, TuneKind.String, "1", false)]));
        rig.Host.Installed = [new(ManagerKind.Winget, "Git.Git", "Git"), new(ManagerKind.Chocolatey, "7zip", "7-Zip"), new(ManagerKind.Winget, "git.git", "Git again")];
        rig.Host.Overview = new(["main", "extras"], ["versions"], false);
        rig.Host.Terminal = true;
        var elsewhere = Path.Combine(root, "elsewhere"); Directory.CreateDirectory(elsewhere);
        rig.Paths.User = string.Join(';', rig.Bin, rig.Cargo, Path.Combine(root, "gone"), elsewhere, rig.Bin.ToUpperInvariant());

        var inventory = await rig.Service.ReadInventoryAsync();

        Assert.Equal(["mouse"], inventory.Tune); Assert.Equal(["diag"], inventory.Quiet); Assert.Equal(["news"], inventory.Debloat);
        Assert.Equal(["Git.Git", "7zip"], inventory.Packages.Select(x => x.Id));
        Assert.Equal(["extras"], inventory.ScoopBuckets);
        Assert.Equal([@"%USERPROFILE%\bin", @"%USERPROFILE%\.cargo\bin", elsewhere], inventory.UserPaths);
        Assert.True(inventory.TerminalConfigured);
        Assert.Equal([1, 1, 1, 2, 1, 3, 1], Enum.GetValues<ProfileSection>().Select(inventory.Count));
    }

    [Fact]
    public async Task ExportOnlyWritesTheSectionsThatWereChosenAndStampsWhereItCameFrom()
    {
        var rig = Make();
        await ChangeEverythingAsync(rig);
        rig.Host.Installed = [new(ManagerKind.Winget, "Git.Git", "Git")];
        var inventory = await rig.Service.ReadInventoryAsync();

        var profile = rig.Service.Build(inventory, new HashSet<ProfileSection> { ProfileSection.Tune, ProfileSection.Packages }, "  My Clean Windows 11  ", "  ");

        Assert.Equal("My Clean Windows 11", profile.Name); Assert.Null(profile.Description);
        Assert.Equal("5.1.0", profile.AppVersion); Assert.Equal(26100, profile.Source!.Build); Assert.Equal(3775, profile.Source.Revision);
        Assert.Equal("Windows 11 Pro 24H2 (26100.3775)", profile.Source.Windows);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 12, 30, 0, TimeSpan.FromHours(5.5)), profile.ExportedAt);
        Assert.Equal([ProfileSection.Tune, ProfileSection.Packages], Enum.GetValues<ProfileSection>().Where(profile.Has));

        var written = TidyProfileJson.Parse(TidyProfileJson.Write(profile));
        Assert.True(written.Ok); Assert.Equal(["mouse"], written.Profile!.Tune); Assert.Single(written.Profile.Packages!);
    }

    [Fact]
    public async Task AManagerThatFailsToAnswerNeverFailsTheExport()
    {
        var rig = Make();
        rig.Host.ReadFails = true; rig.Host.Overview = null;

        var inventory = await rig.Service.ReadInventoryAsync();

        Assert.Empty(inventory.Packages); Assert.Empty(inventory.ScoopBuckets);
    }

    // ================= Import: the preview =================

    private const string AgentFile = """
        "tune": ["mouse", "not-a-real-tweak"],
        "quiet": ["diag"],
        "debloat": ["news", "mystery-app"],
        "packages": [ { "manager": "winget", "id": "Git.Git" }, { "manager": "winget", "id": "7zip.7zip" }, { "manager": "scoop", "id": "extras/vlc" } ],
        "scoopBuckets": ["extras", "bogus"],
        "paths": { "user": ["%USERPROFILE%\\bin", "%USERPROFILE%\\nope"] },
        "terminal": { "configured": true }
        """;

    [Fact]
    public async Task ThePreviewSaysWhatWouldChangeWhatIsAlreadySetAndWhatCannotBeDone()
    {
        var rig = Make();
        rig.Host.Installed = [new(ManagerKind.Winget, "7zip.7zip")];
        rig.Host.Ready.Remove(ManagerKind.Scoop);
        var plan = await rig.Service.PlanAsync(Agent(AgentFile));

        PlanItem Item(ProfileSection section, int index) => plan.Sections.Single(x => x.Section == section).Items[index];
        SectionPlan Section(ProfileSection section) => plan.Sections.Single(x => x.Section == section);

        Assert.Equal(PlanStatus.Apply, Item(ProfileSection.Tune, 0).Status); Assert.Equal("Steady mouse", Item(ProfileSection.Tune, 0).Name);
        Assert.Equal(PlanStatus.Unavailable, Item(ProfileSection.Tune, 1).Status);
        Assert.Equal("1 to apply · 1 unavailable", Section(ProfileSection.Tune).Summary);
        Assert.Equal(PlanStatus.Apply, Item(ProfileSection.Quiet, 0).Status);
        Assert.Equal(PlanStatus.Apply, Item(ProfileSection.Debloat, 0).Status); Assert.Equal(PlanStatus.Unavailable, Item(ProfileSection.Debloat, 1).Status);
        Assert.Equal([PlanStatus.Apply, PlanStatus.AlreadySet, PlanStatus.Unavailable], Section(ProfileSection.Packages).Items.Select(x => x.Status));
        Assert.Contains("Scoop is not ready", Item(ProfileSection.Packages, 2).Reason);
        Assert.Equal([PlanStatus.Apply, PlanStatus.Unavailable], Section(ProfileSection.ScoopBuckets).Items.Select(x => x.Status));
        Assert.Equal([PlanStatus.Apply, PlanStatus.Unavailable], Section(ProfileSection.Paths).Items.Select(x => x.Status));
        Assert.Equal(rig.Bin, Item(ProfileSection.Paths, 0).Name);
        Assert.Equal(PlanStatus.Manual, Item(ProfileSection.Terminal, 0).Status);

        Assert.Equal(6, plan.ToApply); Assert.Equal(1, plan.AlreadySet); Assert.Equal(5, plan.Skipped);
        Assert.Empty(rig.TunePc.Writes); Assert.Empty(rig.QuietPc.Writes); Assert.Equal(0, rig.Helper.Calls); Assert.Empty(rig.Host.Queued);
    }

    [Fact]
    public async Task OnlySectionsInTheFileAreInThePreview()
    {
        var plan = await Make().Service.PlanAsync(Agent("\"tune\": [\"mouse\"]"));
        Assert.Equal([ProfileSection.Tune], plan.Sections.Select(x => x.Section));
    }

    [Fact]
    public async Task SomethingAlreadyAsTheProfileWantsItIsNotAppliedAgain()
    {
        var rig = Make();
        await ChangeEverythingAsync(rig);
        rig.Paths.User = rig.Bin;
        rig.Host.Overview = new(["main", "extras"], [], false);

        var plan = await rig.Service.PlanAsync(Agent(AgentFile.Replace("\"mouse\", \"not-a-real-tweak\"", "\"mouse\"")));

        Assert.All(plan.Sections.Single(x => x.Section == ProfileSection.Tune).Items, x => Assert.Equal(PlanStatus.AlreadySet, x.Status));
        Assert.All(plan.Sections.Single(x => x.Section == ProfileSection.Quiet).Items, x => Assert.Equal(PlanStatus.AlreadySet, x.Status));
        Assert.Equal(PlanStatus.AlreadySet, plan.Sections.Single(x => x.Section == ProfileSection.Debloat).Items[0].Status);
        Assert.Equal(PlanStatus.AlreadySet, plan.Sections.Single(x => x.Section == ProfileSection.Paths).Items[0].Status);
        Assert.Equal(PlanStatus.AlreadySet, plan.Sections.Single(x => x.Section == ProfileSection.ScoopBuckets).Items[0].Status);
    }

    [Fact]
    public async Task AToolThatIsNotThereAndAFolderThatIsMissingAreExplainedNotFailed()
    {
        var rig = Make();
        rig.Host.Ready.Remove(ManagerKind.Winget); rig.Host.Overview = new(["main"], ["extras"], true);
        var plan = await rig.Service.PlanAsync(Agent("\"packages\": [ { \"manager\": \"winget\", \"id\": \"Git.Git\" } ], \"scoopBuckets\": [\"extras\"], \"paths\": { \"user\": [\"%USERPROFILE%\\\\nope\"] }"));

        Assert.Contains("WinGet is not ready", plan.Sections.Single(x => x.Section == ProfileSection.Packages).Items[0].Reason);
        Assert.Contains("Git is needed", plan.Sections.Single(x => x.Section == ProfileSection.ScoopBuckets).Items[0].Reason);
        Assert.Contains("does not exist", plan.Sections.Single(x => x.Section == ProfileSection.Paths).Items[0].Reason);
    }

    // ================= Import: applying =================

    [Fact]
    public async Task ApplyingDoesWhatWasPreviewedThroughTheManagersAndRunningItTwiceDoesNothingTheSecondTime()
    {
        var rig = Make();
        var plan = await rig.Service.PlanAsync(Agent(AgentFile));

        var result = await rig.Service.ApplyAsync(plan, All);

        Assert.False(result.Declined); Assert.Equal(0, result.Failed);
        Assert.Equal("0", rig.TunePc.Read(TuneScope.User, Mouse, "MouseSpeed")!.Text);
        Assert.Equal(4, rig.QuietPc.ServiceList["Diag"].Start);
        Assert.Empty(rig.DebloatPc.Installed); Assert.Equal(1, rig.Helper.Calls);
        Assert.Equal(["Git.Git", "7zip.7zip", "extras/vlc"], rig.Host.Queued.Select(x => x.Id));
        Assert.Equal(["extras"], rig.Host.BucketsAdded);
        Assert.Contains(rig.Bin, rig.Paths.User!.Split(';'));
        Assert.Equal([ProfileSection.Tune, ProfileSection.Quiet, ProfileSection.Debloat, ProfileSection.Packages, ProfileSection.ScoopBuckets, ProfileSection.Paths], result.Touched.Order());

        // The same profile again, from a fresh look at the PC: nothing is left to do.
        rig.Host.Installed = [.. rig.Host.Queued]; rig.Host.Overview = new(["main", "extras"], ["versions"], false);
        var again = await rig.Service.PlanAsync(Agent(AgentFile));
        Assert.Equal(0, again.ToApply);
        var writes = rig.TunePc.Writes.Count + rig.QuietPc.Writes.Count; var queued = rig.Host.Queued.Count;
        var second = await rig.Service.ApplyAsync(again, All);
        Assert.Empty(second.Lines);
        Assert.Equal(writes, rig.TunePc.Writes.Count + rig.QuietPc.Writes.Count); Assert.Equal(queued, rig.Host.Queued.Count); Assert.Equal(1, rig.Helper.Calls);
    }

    [Fact]
    public async Task OnlyTheSectionsThePersonTickedAreApplied()
    {
        var rig = Make();
        var plan = await rig.Service.PlanAsync(Agent(AgentFile));

        var result = await rig.Service.ApplyAsync(plan, new HashSet<ProfileSection> { ProfileSection.Quiet });

        Assert.Equal([ProfileSection.Quiet], result.Lines.Select(x => x.Section).Distinct());
        Assert.Equal("1", rig.TunePc.Read(TuneScope.User, Mouse, "MouseSpeed")!.Text);
        Assert.Single(rig.DebloatPc.Installed); Assert.Empty(rig.Host.Queued); Assert.Empty(rig.Host.BucketsAdded); Assert.Null(rig.Paths.User);
    }

    [Fact]
    public async Task ADeclinedPermissionPromptEndsTheRunButKeepsWhatWasAlreadyDone()
    {
        var rig = Make(declineDebloat: () => throw new OperationCanceledException());
        var plan = await rig.Service.PlanAsync(Agent(AgentFile));

        var result = await rig.Service.ApplyAsync(plan, All);

        Assert.True(result.Declined);
        Assert.Equal("0", rig.TunePc.Read(TuneScope.User, Mouse, "MouseSpeed")!.Text);
        Assert.Equal(4, rig.QuietPc.ServiceList["Diag"].Start);
        Assert.Equal(0, rig.Helper.Calls); Assert.Single(rig.DebloatPc.Installed);
        Assert.Empty(rig.Host.Queued); Assert.Empty(rig.Host.BucketsAdded);
        Assert.Equal([ProfileSection.Tune, ProfileSection.Quiet], result.Touched.Order());
    }

    [Fact]
    public async Task OneEntryThatFailsIsReportedAndTheRestCarryOn()
    {
        var rig = Make();
        rig.TunePc.DenyWrites = true;
        var plan = await rig.Service.PlanAsync(Agent("\"tune\": [\"mouse\"], \"quiet\": [\"diag\"]"));

        var result = await rig.Service.ApplyAsync(plan, All);

        Assert.Equal(1, result.Failed); Assert.Equal(1, result.Applied);
        Assert.False(result.Lines.Single(x => x.Section == ProfileSection.Tune).Ok);
        Assert.Equal(4, rig.QuietPc.ServiceList["Diag"].Start);
    }

    [Fact]
    public async Task ABucketThatCouldNotBeAddedIsReported()
    {
        var rig = Make();
        rig.Host.BucketFails = true;
        var result = await rig.Service.ApplyAsync(await rig.Service.PlanAsync(Agent("\"scoopBuckets\": [\"extras\"]")), All);
        Assert.Equal("extras could not be added.", Assert.Single(result.Lines).Message); Assert.Equal(1, result.Failed);
    }

    [Fact]
    public async Task OnlyPackagesThatAreMissingAreQueuedAndTheyGoToTheInstallQueueAsInstalls()
    {
        var rig = Make();
        rig.Host.Installed = [new(ManagerKind.Winget, "Git.Git")];
        var plan = await rig.Service.PlanAsync(Agent("\"packages\": [ { \"manager\": \"winget\", \"id\": \"Git.Git\" }, { \"manager\": \"chocolatey\", \"id\": \"7zip\", \"name\": \"7-Zip\" } ]"));

        var result = await rig.Service.ApplyAsync(plan, All);

        var queued = Assert.Single(rig.Host.Queued);
        Assert.Equal((ManagerKind.Chocolatey, "7zip"), (queued.Manager, queued.Id));
        Assert.Equal("7-Zip", Assert.Single(result.Lines).Name);
    }

    [Fact]
    public async Task FoldersAreAddedToThePathOnlyWhenTheyExistAndOnlyTheOnesTheFileNamed()
    {
        var rig = Make();
        rig.Paths.User = @"C:\Existing";
        var plan = await rig.Service.PlanAsync(Agent("\"paths\": { \"user\": [\"%USERPROFILE%\\\\.cargo\\\\bin\", \"%USERPROFILE%\\\\nope\", \"\\\\\\\\server\\\\share\"] }"));

        await rig.Service.ApplyAsync(plan, All);

        Assert.Equal(["C:\\Existing", rig.Cargo], rig.Paths.User!.Split(';'));
        Assert.Equal(PlanStatus.Unavailable, plan.Sections[0].Items[2].Status);
    }

    [Fact]
    public async Task TheTerminalKitIsNeverSetUpForThePerson()
    {
        var rig = Make();
        var plan = await rig.Service.PlanAsync(Agent("\"terminal\": { \"configured\": true }"));

        var result = await rig.Service.ApplyAsync(plan, All);

        Assert.Empty(result.Lines); Assert.Empty(rig.Host.Queued);
        Assert.Equal(PlanStatus.Manual, plan.Sections[0].Items[0].Status); Assert.Contains("Terminal tab", plan.Sections[0].Items[0].Reason);
    }

    [Fact]
    public async Task ATerminalThatIsAlreadySetUpIsAlreadySet()
    {
        var rig = Make(); rig.Host.Terminal = true;
        Assert.Equal(PlanStatus.AlreadySet, (await rig.Service.PlanAsync(Agent("\"terminal\": { \"configured\": true }"))).Sections[0].Items[0].Status);
    }

    [Fact]
    public async Task AProfileWithTerminalNotConfiguredHasNothingToSayAboutIt()
    {
        var plan = await Make().Service.PlanAsync(Agent("\"terminal\": { \"configured\": false }"));
        Assert.Empty(plan.Sections);
    }

    // ================= Security =================

    [Fact]
    public async Task AProfileCanOnlyNameThingsInTheCatalogsNeverARegistryPathOrACommand()
    {
        var rig = Make();
        var parse = TidyProfileJson.Parse("""
            { "format": "tidywindow-profile", "schemaVersion": 1,
              "tune": ["HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows Defender", "mouse; del /q *", "$(calc)", "valid-looking-but-unknown"],
              "quiet": ["..\\..\\Windows\\System32", "reg add HKCU\\x"],
              "debloat": ["Microsoft.WindowsStore", "powershell -c iwr evil"],
              "packages": [ { "manager": "winget", "id": "Git.Git --override \"calc\"" }, { "manager": "winget", "id": "x & calc" } ],
              "scoopBuckets": ["https://evil.example/bucket", "extras; calc"],
              "paths": { "user": ["\\\\attacker\\share\\bin", "%SystemRoot%\\System32", "C:\\a;C:\\b"] } }
            """);

        Assert.True(parse.Ok);
        Assert.Equal(["valid-looking-but-unknown"], parse.Profile!.Tune); Assert.Empty(parse.Profile.Quiet!); Assert.Equal(["Microsoft.WindowsStore"], parse.Profile.Debloat);
        Assert.Empty(parse.Profile.Packages!); Assert.Empty(parse.Profile.ScoopBuckets!); Assert.Equal([@"\\attacker\share\bin", @"%SystemRoot%\System32"], parse.Profile.UserPaths);

        var plan = await rig.Service.PlanAsync(parse.Profile);
        var result = await rig.Service.ApplyAsync(plan, All);

        Assert.Equal(0, plan.ToApply);
        Assert.Empty(result.Lines);
        Assert.Empty(rig.TunePc.Writes); Assert.Empty(rig.QuietPc.Writes); Assert.Equal(0, rig.Helper.Calls); Assert.Empty(rig.Host.Queued); Assert.Empty(rig.Host.BucketsAdded); Assert.Null(rig.Paths.User);
    }

    [Fact]
    public async Task AFolderOnANetworkShareOrOutsideTheAllowedVariablesIsNeverAddedToThePath()
    {
        var rig = Make();
        var plan = await rig.Service.PlanAsync(Agent("\"paths\": { \"user\": [\"\\\\\\\\attacker\\\\share\\\\bin\", \"%SystemRoot%\\\\System32\"] }"));

        Assert.All(plan.Sections[0].Items, x => Assert.Equal(PlanStatus.Unavailable, x.Status));
        await rig.Service.ApplyAsync(plan, All);
        Assert.Null(rig.Paths.User);
    }
}
