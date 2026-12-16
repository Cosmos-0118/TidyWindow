using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// A program WinGet never installed (<c>ARP\…</c>) is listed under its registry id on the Installed page (WinGet's files only know what WinGet installed), while the <c>winget list</c> that checks an action ties it
/// to its package (<c>Roblox.Roblox</c>). The queued row and the fresh row then have different keys, and the action must still find, run on and verify the right app.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MergedIdentityTests : IDisposable
{
    private const string Arp = @"ARP\User\X64\roblox-player";
    private const string Package = "Roblox.Roblox";
    private const string Old = "0.749.0.7491426", New = "0.750.0.7502041";

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-merged-" + Guid.NewGuid().ToString("N")[..8]);
    private string State => Path.Combine(folder, "LocalState");
    private string Index => Path.Combine(folder, "index.db");

    public MergedIdentityTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private static ManagerStatus Ready() => new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Ready, "1", "winget.exe", "Ready");

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "winget.exe";
        public string PowerShell => "powershell.exe";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }

    /// <summary>What this PC has: Roblox at a version (null: not installed), a second copy of the package, and whether WinGet's commands change that.</summary>
    private sealed class Pc
    {
        public string? Roblox = Old;
        public bool SecondCopy;
        public bool UpgradeApplies = true, UninstallApplies = true;
    }

    private sealed class FakeWinget(Pc pc) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public IEnumerable<CommandSpec> Of(string verb) => Commands.Where(x => x.Arguments.Count > 0 && x.Arguments[0] == verb);

        private static string Row(string name, string id, string version) => name.PadRight(22) + id.PadRight(16) + version.PadRight(20) + "winget\r\n";
        private string ListTable()
        {
            var table = "Name                  Id              Version             Source\r\n" + new string('-', 64) + "\r\n";
            if (pc.Roblox is not null) table += Row("Roblox Player", Package, pc.Roblox);
            if (pc.Roblox is not null && pc.SecondCopy) table += Row("Roblox Player Beta", Package, "0.700.0.1");
            return table;
        }

        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            var verb = command.Arguments.Count > 0 ? command.Arguments[0] : "";
            switch (verb)
            {
                case "list": return Task.FromResult(new CommandResult(0, ListTable(), ""));
                case "upgrade" when command.Arguments.Contains("--id"):
                    if (pc.UpgradeApplies) pc.Roblox = New;
                    return Task.FromResult(new CommandResult(0, "Successfully installed", ""));
                case "upgrade": return Task.FromResult(new CommandResult(0, "Name  Id  Version  Available  Source\r\n------------------------------\r\n", ""));
                case "uninstall":
                    if (pc.UninstallApplies) pc.Roblox = null;
                    return Task.FromResult(new CommandResult(0, "Successfully uninstalled", ""));
                case "source": return Task.FromResult(new CommandResult(0, "Done", ""));
                default: return Task.FromResult(new CommandResult(1, "unexpected command", ""));
            }
        }
    }

    private void Databases(bool verifiedByCatalog)
    {
        // WinGet installed nothing here: its own files track no package, so Roblox stays an ARP\ row on the first read.
        Directory.CreateDirectory(Path.Combine(State, WingetDiskInventory.CommunitySource));
        Directory.CreateDirectory(Path.Combine(State, "StoreEdgeFD"));
        const string Tracking = """
            CREATE TABLE ids(rowid INTEGER PRIMARY KEY, id TEXT); CREATE TABLE names(rowid INTEGER PRIMARY KEY, name TEXT); CREATE TABLE versions(rowid INTEGER PRIMARY KEY, version TEXT);
            CREATE TABLE manifest(rowid INTEGER PRIMARY KEY, id INT64, name INT64, version INT64);
            CREATE TABLE productcodes(rowid INTEGER PRIMARY KEY, productcode TEXT); CREATE TABLE productcodes_map(manifest INT64, productcode INT64);
            CREATE TABLE pfns(rowid INTEGER PRIMARY KEY, pfn TEXT); CREATE TABLE pfns_map(manifest INT64, pfn INT64);
            """;
        using (var db = SqliteDb.Create(Path.Combine(State, WingetDiskInventory.CommunitySource, "installed.db"))) db.Execute(Tracking);
        using (var db = SqliteDb.Create(Path.Combine(State, "StoreEdgeFD", "installed.db"))) db.Execute(Tracking);
        using (var db = SqliteDb.Create(Index))
            db.Execute("""
                CREATE TABLE metadata(name TEXT, value TEXT); INSERT INTO metadata VALUES('majorVersion','2');
                CREATE TABLE packages(id TEXT, name TEXT, moniker TEXT, latest_version TEXT, arp_min_version TEXT, arp_max_version TEXT);
                INSERT INTO packages(id,name,latest_version) VALUES ('Roblox.Roblox','Roblox Player','1.6.3.172');
                CREATE TABLE productcodes2(productcode TEXT, package INTEGER); CREATE TABLE upgradecodes2(upgradecode TEXT, package INTEGER); CREATE TABLE pfns2(pfn TEXT, package INTEGER);
                CREATE TABLE norm_names2(norm_name TEXT, package INTEGER); CREATE TABLE norm_publishers2(norm_publisher TEXT, package INTEGER);
                """ + (verifiedByCatalog ? "INSERT INTO norm_names2 VALUES('robloxplayer',1); INSERT INTO norm_publishers2 VALUES('roblox',1);" : ""));
    }

    private (InstallationService Service, FakeWinget Runner, SkippedUpdates Skipped, UnknownVersionTracker Applied) Setup(Pc pc, bool verifiedByCatalog)
    {
        Databases(verifiedByCatalog);
        var runner = new FakeWinget(pc);
        var local = new LocalInventory(null, () => WingetCatalogIndex.Open(Index))
        {
            ScanPortable = false, Epic = null,
            ReadRegistry = () => (pc.Roblox is null ? [] : [new InstalledApp(null, null, "Roblox Player", pc.Roblox, Publisher: "Roblox Corporation", ArpId: Arp)], [])
        };
        var disk = new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Path.Combine(folder, "Packages")) { HasCustomSources = _ => false };
        var skipped = new SkippedUpdates(); var applied = new UnknownVersionTracker();
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), skipped, null, null, null, local, applied, disk: disk) { UseDiskReaders = false, VerifyDelays = [], LateVerifyDelays = [] };
        return (service, runner, skipped, applied);
    }

    /// <summary>The row the Installed page shows after its first read: from WinGet's files, which do not track this program.</summary>
    private static async Task<ManagedPackage> PageRowAsync(InstallationService service, FakeWinget runner)
    {
        var inventory = await service.ReadAsync(Ready(), checkUpdates: true);
        Assert.Empty(runner.Of("list"));
        return inventory.Packages.Single(x => x.Id == Arp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnArpRowWingetCorrelatesToItsPackageIsUpdatedAndVerifiedUnderThePackage(bool verifiedByCatalog)
    {
        var (service, runner, _, _) = Setup(new Pc(), verifiedByCatalog);
        var row = await PageRowAsync(service, runner);
        Assert.Equal(verifiedByCatalog ? Package : null, row.CatalogId);
        Assert.Equal(AppOrigin.WindowsProgram, row.Origin);

        var result = await service.RunAsync(Ready(), row with { AvailableVersion = New }, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(Package, Assert.Single(runner.Of("upgrade"), x => x.Arguments.Contains("--id")).Arguments[2]);
        Assert.Equal((Package, New), (result.UpdatedPackage!.Id, result.UpdatedPackage.Version));
        // The package remembers the registry id it was folded together with, so the page can keep the row.
        Assert.Contains(Arp, result.UpdatedPackage.MergedIds!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUpdateThatChangedNothingIsNotReportedAsDone(bool verifiedByCatalog)
    {
        var (service, runner, _, _) = Setup(new Pc { UpgradeApplies = false }, verifiedByCatalog);
        var row = await PageRowAsync(service, runner);

        var result = await service.RunAsync(Ready(), row with { AvailableVersion = New }, PackageAction.Update);

        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Null(result.UpdatedPackage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUninstallOfAnArpRowThatIsStillListedUnderItsPackageIsNotReportedAsGone(bool verifiedByCatalog)
    {
        var (service, runner, _, _) = Setup(new Pc { UninstallApplies = false }, verifiedByCatalog);
        var row = await PageRowAsync(service, runner);

        var result = await service.RunAsync(Ready(), row, PackageAction.Uninstall);

        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Contains("still listed", result.Message);
        Assert.Equal(Package, Assert.Single(runner.Of("uninstall")).Arguments[2]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUninstallOfAnArpRowThatIsReallyGoneIsCompleted(bool verifiedByCatalog)
    {
        var (service, runner, _, _) = Setup(new Pc(), verifiedByCatalog);
        var row = await PageRowAsync(service, runner);

        var result = await service.RunAsync(Ready(), row, PackageAction.Uninstall);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(Package, Assert.Single(runner.Of("uninstall")).Arguments[2]);
    }

    [Fact]
    public async Task AnArpRowThatNoLongerExistsAnywhereIsStillReportedAsNotListed()
    {
        var pc = new Pc();
        var (service, runner, _, _) = Setup(pc, verifiedByCatalog: false);
        var row = await PageRowAsync(service, runner);
        pc.Roblox = null;

        var result = await service.RunAsync(Ready(), row, PackageAction.Uninstall);

        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Equal("This app is no longer listed", result.Message);
        Assert.Empty(runner.Of("uninstall"));
    }

    [Fact]
    public async Task OneArpEntryOfAPackageInstalledTwiceRemovesOnlyItsOwnCopy()
    {
        var (service, runner, _, _) = Setup(new Pc { SecondCopy = true, UninstallApplies = false }, verifiedByCatalog: true);
        var row = await PageRowAsync(service, runner);
        Assert.False(row.HasCopies);

        var result = await service.RunAsync(Ready(), row, PackageAction.Uninstall);

        var uninstall = Assert.Single(runner.Of("uninstall"));
        Assert.DoesNotContain("--all-versions", uninstall.Arguments);
        Assert.Equal(Old, uninstall.Arguments[uninstall.Arguments.ToList().IndexOf("--version") + 1]);
        // The other copy is still listed: only the chosen one counted, and it did not go in this run.
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
    }

    [Fact]
    public async Task OneArpEntryOfAPackageInstalledTwiceNeverRunsAnUnscopedUninstallWhenItsCopyCannotBeTold()
    {
        var (service, runner, _, _) = Setup(new Pc { SecondCopy = true }, verifiedByCatalog: true);
        var row = await PageRowAsync(service, runner);

        var result = await service.RunAsync(Ready(), row with { Version = "Unknown" }, PackageAction.Uninstall);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Empty(runner.Of("uninstall"));
    }

    [Fact]
    public async Task AFailedUpdateIsRememberedUnderTheQueuedKeyAndThePackagesKey()
    {
        var pc = new Pc();
        var (service, runner, skipped, _) = Setup(pc, verifiedByCatalog: true);
        var row = await PageRowAsync(service, runner) with { AvailableVersion = New };
        // WinGet itself answers "no applicable update": the version is skipped for this app.
        var failing = new FakeWinget(pc);
        var rejecting = new InstallationService(new PackageService(new Rejecting(failing), new Locator()), new Rejecting(failing), new Locator(), skipped, null, null, null,
            new LocalInventory(null, () => WingetCatalogIndex.Open(Index)) { ScanPortable = false, Epic = null, ReadRegistry = () => ([new InstalledApp(null, null, "Roblox Player", Old, Publisher: "Roblox Corporation", ArpId: Arp)], []) },
            disk: null) { UseDiskReaders = false, VerifyDelays = [], LateVerifyDelays = [] };

        var result = await rejecting.RunAsync(Ready(), row, PackageAction.Update);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.True(skipped.IsSkipped(row, New));
        Assert.True(skipped.IsSkipped(row with { Id = Package, CatalogId = null }, New));
    }

    /// <summary>WinGet answers every upgrade with "no applicable upgrade" (it can never apply the update), and lists normally.</summary>
    private sealed class Rejecting(FakeWinget inner) : ICommandRunner
    {
        public async Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            if (command.Arguments.Count > 0 && command.Arguments[0] == "upgrade" && command.Arguments.Contains("--id"))
                return new CommandResult(unchecked((int)0x8A15008E), "The newer version installs a different way.", "");
            return await inner.RunAsync(command, cancellationToken);
        }
    }

    [Fact]
    public async Task AnAppliedVersionOfAnAppWithNoReadableVersionIsRememberedUnderBothKeys()
    {
        var pc = new Pc { Roblox = "Unknown" };
        var (service, runner, _, applied) = Setup(pc, verifiedByCatalog: true);
        var row = await PageRowAsync(service, runner) with { AvailableVersion = New };

        var result = await service.RunAsync(Ready(), row, PackageAction.Update);

        Assert.NotEqual(ActionOutcome.Failed, result.Outcome);
        Assert.True(applied.WasApplied(row, New));
        Assert.True(applied.WasApplied(row with { Id = Package }, New));
    }

    // ── The lookups themselves ───────────────────────────────────────────────────────────────────

    private static ManagedPackage Winget(string id, string name = "Roblox Player", string version = Old) => new(ManagerKind.Winget, id, name, version, Source: "winget");

    [Fact]
    public void AQueuedRowIsFoundByKeyThenByMergedIdsThenByVerifiedIdentity()
    {
        var package = Winget(Package) with { MergedIds = [Arp] };
        var other = Winget("Other.App", "Other");

        Assert.Same(package, InstallationService.FindBefore([other, package], Winget(Package)));
        Assert.Same(package, InstallationService.FindBefore([other, package], Winget(Arp)));
        Assert.Same(package, InstallationService.FindBefore([other, package], Winget(@"ARP\Other", "Other") with { MergedIds = [Package] }));
        // A catalog id proved the registry entry to be the package, in either direction.
        var plain = Winget(Package);
        Assert.Same(plain, InstallationService.FindBefore([other, plain], Winget(Arp) with { CatalogId = Package }));
        var registry = Winget(Arp) with { CatalogId = Package };
        Assert.Same(registry, InstallationService.FindBefore([other, registry], Winget(Package)));
        // The product code and the Store family are identities too.
        var coded = registry with { ProductCode = "{ABC}" };
        Assert.Same(coded, InstallationService.FindBefore([other, coded], Winget(@"ARP\Other\{ABC}") with { ProductCode = "{abc}" }));
        var store = Winget("9NBLGGH4NNS1") with { PackageFamilyName = "Fam_abc" };
        Assert.Same(store, InstallationService.FindBefore([other, store], Winget(@"MSIX\Clip_1.0_x64__abc") with { PackageFamilyName = "fam_ABC" }));
        Assert.Null(InstallationService.FindBefore([other], Winget(Arp)));
    }

    [Fact]
    public void AnAmbiguousRowIsNeverGuessed()
    {
        var first = Winget("Roblox.One") with { MergedIds = [Arp] };
        var second = Winget("Roblox.Two") with { MergedIds = [Arp] };
        Assert.Null(InstallationService.FindBefore([first, second], Winget(Arp)));

        var one = Winget("Roblox.One") with { ProductCode = "{ABC}" };
        var two = Winget("Roblox.Two") with { ProductCode = "{ABC}" };
        Assert.Null(InstallationService.FindBefore([one, two], Winget(@"ARP\X") with { ProductCode = "{ABC}" }));
        // Rows of another manager or scope are never the same app.
        Assert.Null(InstallationService.FindBefore([new ManagedPackage(ManagerKind.Chocolatey, Package, "Roblox", Old) with { MergedIds = [Arp] }], Winget(Arp)));
        Assert.Null(InstallationService.FindBefore([Winget(Package) with { MergedIds = [Arp], Global = true }], Winget(Arp)));
    }

    [Fact]
    public void FoldingARegistryRowIntoAPackageRemembersItsIdOnce()
    {
        var local = new ManagedPackage(ManagerKind.Winget, Arp, "Roblox Player", Old) with { MergedIds = [@"ARP\Machine\X64\old", Package] };
        var merged = Assert.Single(InstallationOutput.MergeWindowsApps([Winget(Package)], [local]));
        Assert.Equal(Package, merged.Id);
        Assert.Equal([Arp, @"ARP\Machine\X64\old"], merged.MergedIds);
        // The same id again changes nothing, and a row that merges nothing keeps none.
        var again = Assert.Single(InstallationOutput.MergeWindowsApps([merged], [local with { Id = Arp.ToLowerInvariant() }]));
        Assert.Equal(2, again.MergedIds!.Count);
        Assert.Null(Assert.Single(InstallationOutput.MergeWindowsApps([Winget(Package)], [])).MergedIds);
    }
}
