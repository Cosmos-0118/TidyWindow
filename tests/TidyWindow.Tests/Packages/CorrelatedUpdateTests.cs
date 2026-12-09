using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Programs WinGet never tied to a package (ARP\…) that the catalog on disk identified: they are updated by their own updater or by WinGet, verified against Windows' own list, and not offered in a loop.</summary>
[SupportedOSPlatform("windows")]
public sealed class CorrelatedUpdateTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-correlated-" + Guid.NewGuid().ToString("N")[..8]);
    public CorrelatedUpdateTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private const string ChromeId = @"ARP\Machine\X86\Google Chrome";
    private static ManagerStatus Ready() => new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Ready, "1", "winget.exe", "Ready");

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "winget.exe";
        public string PowerShell => "powershell.exe";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator => true;
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) => Task.FromResult(ClosedPrograms.None);
        public string ReadHead(string path, int bytes) => "";
    }

    /// <summary>WinGet with an empty list (it knows none of these programs), an update table, and a script for what it is told to run.</summary>
    private sealed class Wingeted(Func<CommandSpec, CommandResult?> script) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public string ListTable = "Name  Id  Version  Source\r\n--------------------------\r\n";
        public string UpgradeTable = "";
        public IEnumerable<CommandSpec> Of(string verb) => Commands.Where(x => x.FileName == "winget.exe" && x.Arguments.Count > 0 && x.Arguments[0] == verb);
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            if (script(command) is { } scripted) return Task.FromResult(scripted);
            var verb = command.Arguments.Count > 0 ? command.Arguments[0] : "";
            if (verb == "list") return Task.FromResult(new CommandResult(0, ListTable, ""));
            if (verb == "upgrade" && !command.Arguments.Contains("--id")) return Task.FromResult(new CommandResult(0, UpgradeTable, ""));
            if (verb == "source") return Task.FromResult(new CommandResult(0, "Done", ""));
            return Task.FromResult(new CommandResult(1, "unexpected command", ""));
        }
    }

    private string Catalog()
    {
        var path = Path.Combine(folder, "index.db");
        if (File.Exists(path)) return path;
        using var db = SqliteDb.Create(path);
        db.Execute("""
            CREATE TABLE metadata(name TEXT, value TEXT); INSERT INTO metadata VALUES('majorVersion','2');
            CREATE TABLE packages(id TEXT, name TEXT, moniker TEXT, latest_version TEXT, arp_min_version TEXT, arp_max_version TEXT);
            INSERT INTO packages(id,name,latest_version) VALUES ('Google.Chrome','Google Chrome','143.0.7500.1');
            CREATE TABLE productcodes2(productcode TEXT, package INTEGER); CREATE TABLE upgradecodes2(upgradecode TEXT, package INTEGER); CREATE TABLE pfns2(pfn TEXT, package INTEGER);
            CREATE TABLE norm_names2(norm_name TEXT, package INTEGER); INSERT INTO norm_names2 VALUES('googlechrome',1);
            CREATE TABLE norm_publishers2(norm_publisher TEXT, package INTEGER); INSERT INTO norm_publishers2 VALUES('google',1);
            """);
        return path;
    }

    /// <summary>Windows' own list with Chrome in it at a version the test can change, as an update would.</summary>
    private sealed class ChromePc { public string Version = "142.0.7444.60"; }

    private LocalInventory LocalWith(ChromePc pc, params InstalledApp[] others) =>
        new(null, () => WingetCatalogIndex.Open(Catalog())) { ScanPortable = false,
            ReadRegistry = () => ([new InstalledApp(null, null, "Google Chrome", pc.Version, Publisher: "Google LLC", ArpId: ChromeId), .. others], []) };

    private InstallationService Service(Wingeted runner, LocalInventory local, UpdateRecovery? recovery = null, UnknownVersionTracker? applied = null) =>
        new(new PackageService(runner, new Locator()), runner, new Locator(), new SkippedUpdates(Path.Combine(folder, "skipped.json")), null, null, recovery, local, applied) { VerifyDelays = [], LateVerifyDelays = [] };

    private async Task<ManagedPackage> ChromeRowAsync(InstallationService service)
    {
        var inventory = await service.ReadAsync(Ready());
        return inventory.Packages.Single(x => x.Id == ChromeId);
    }

    [Fact]
    public async Task AProgramWingetNeverTiedToAPackageIsOfferedTheCatalogsUpdateAndCanBeQueued()
    {
        var pc = new ChromePc();
        var service = Service(new Wingeted(_ => null), LocalWith(pc));

        var chrome = await ChromeRowAsync(service);

        Assert.Equal(AppOrigin.WindowsProgram, chrome.Origin);
        Assert.Equal(("Google.Chrome", "143.0.7500.1"), (chrome.CatalogId, chrome.AvailableVersion));
        Assert.True(chrome.Updatable);
        Assert.True(chrome.CanQueueUpdate);
        // The command is WinGet's own upgrade of the verified package, not of the registry path.
        var command = service.ActionCommand(Ready(), chrome, PackageAction.Update);
        Assert.Equal(["upgrade", "--id", "Google.Chrome", "--exact", "--source", "winget", "--include-unknown", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"], command.Arguments);
        // And the same program without a verified package is still not updatable.
        Assert.False((chrome with { CatalogId = null, AvailableVersion = null }).Updatable);
        Assert.Throws<InvalidOperationException>(() => service.ActionCommand(Ready(), chrome with { CatalogId = null }, PackageAction.Update));
    }

    [Fact]
    public async Task ChromesOwnUpdaterIsUsedForAChromeWingetNeverTiedToAPackage()
    {
        var pc = new ChromePc();
        var programFiles = Path.Combine(folder, "pf86");
        var updater = Path.Combine(programFiles, "Google", "Update", "GoogleUpdate.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(updater)!);
        File.WriteAllText(updater, "x");
        var runner = new Wingeted(command => command.FileName == updater ? FinishUpdate(pc) : null);
        var native = new NativeUpdate(runner, new Host()) { ProgramFilesX86 = programFiles, ProtectedProblem = _ => null };
        var service = Service(runner, LocalWith(pc), new UpdateRecovery(new FakePc(), new Host(), runner, null, native) { Delay = (_, _) => Task.CompletedTask });
        var chrome = await ChromeRowAsync(service);

        var result = await service.RunAsync(Ready(), chrome, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Contains("Google Chrome’s own updater", result.Detail);
        // Only the page's own check for updates ran; no package was upgraded or installed.
        Assert.DoesNotContain(runner.Of("upgrade"), x => x.Arguments.Contains("--id"));
        Assert.Empty(runner.Of("install"));
    }

    private static CommandResult FinishUpdate(ChromePc pc) { pc.Version = "143.0.7500.1"; return new(0, "", ""); }

    private async Task<(ActionOutcome Outcome, string Detail, bool UpdaterRan, RecordedProgress Progress)> UpdateChromeAsync(ChromePc pc, Func<string, string, IOmahaBundle> open)
    {
        var programFiles = Path.Combine(folder, "pf86");
        var updater = Path.Combine(programFiles, "Google", "Update", "GoogleUpdate.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(updater)!);
        File.WriteAllText(updater, "x");
        var ran = false;
        var runner = new Wingeted(command => { if (command.FileName != updater) return null; ran = true; return FinishUpdate(pc); });
        var native = new NativeUpdate(runner, new Host()) { ProgramFilesX86 = programFiles, ProtectedProblem = _ => null, IsOmaha4 = _ => false, ClientRegistered = (_, _, _) => true, OpenOmaha = open, OmahaPoll = TimeSpan.FromMilliseconds(1) };
        var service = Service(runner, LocalWith(pc), new UpdateRecovery(new FakePc(), new Host(), runner, null, native) { Delay = (_, _) => Task.CompletedTask });
        var progress = new RecordedProgress();
        var result = await service.RunAsync(Ready(), await ChromeRowAsync(service), PackageAction.Update, progress: progress);
        return (result.Outcome, result.Detail, ran, progress);
    }

    [Fact]
    public async Task ChromeIsUpdatedThroughItsUpdaterInterfaceAndItsCommandLineIsNotRun()
    {
        var pc = new ChromePc();
        var bundle = new FakeOmahaBundle(new(3), new(4, "143.0.7500.1"), new(14, "143.0.7500.1")) { OnInstall = () => pc.Version = "143.0.7500.1" };

        var (outcome, detail, ran, progress) = await UpdateChromeAsync(pc, (_, _) => bundle);

        Assert.Equal(ActionOutcome.Completed, outcome);
        Assert.False(ran);
        Assert.Equal(1, bundle.Installs);
        Assert.Contains("through its COM interface", detail);
        Assert.Contains(progress.Lines, x => x.Text == "Checking for updates…");
    }

    [Fact]
    public async Task ChromesCommandLineRunsWhenTheUpdaterInterfaceIsNotAvailable()
    {
        var pc = new ChromePc();

        var (outcome, detail, ran, _) = await UpdateChromeAsync(pc, (_, _) => throw new InvalidOperationException("REGDB_E_CLASSNOTREG"));

        Assert.Equal(ActionOutcome.Completed, outcome);
        Assert.True(ran);
        Assert.Contains("COM interface was not available", detail);
    }

    [Fact]
    public async Task AnUpdaterThatOffersNothingYetIsNotCalledASuccessfulUpdate()
    {
        var pc = new ChromePc();

        var (outcome, detail, ran, _) = await UpdateChromeAsync(pc, (_, _) => new FakeOmahaBundle(new(3), new(16)));

        Assert.Equal(ActionOutcome.Unverified, outcome);
        Assert.False(ran);
        Assert.Contains("no update is available", detail);
    }

    [Fact]
    public async Task WhenWingetSaysNothingIsInstalledTheVerifiedPackageIsInstalledOverItAndTheTrailSaysSo()
    {
        var pc = new ChromePc();
        var runner = new Wingeted(command =>
            command.Arguments.Count > 0 && command.Arguments[0] == "upgrade" && command.Arguments.Contains("--id") ? new(unchecked((int)0x8A150014), "No installed package found matching input criteria.", "")
            : command.Arguments.Count > 0 && command.Arguments[0] == "install" ? FinishUpdate(pc)
            : null);
        var service = Service(runner, LocalWith(pc));
        var chrome = await ChromeRowAsync(service);

        var result = await service.RunAsync(Ready(), chrome, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        var install = Assert.Single(runner.Of("install"));
        Assert.Equal(["install", "--id", "Google.Chrome", "--exact", "--source", "winget", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"], install.Arguments);
        Assert.Equal("Google.Chrome", runner.Of("upgrade").Single(x => x.Arguments.Contains("--id")).Arguments[2]);
        Assert.Contains("0x8A150014", result.Detail);
        Assert.Contains("winget install Google.Chrome", result.Detail);
        // Verified against Windows' own list, which WinGet's id lookup could not do.
        Assert.Contains("updated", result.Message);
    }

    [Fact]
    public async Task AnUpdateIsNotConfirmedByWingetsExitCodeAloneWhenWindowsStillShowsTheOldVersion()
    {
        var pc = new ChromePc();
        var runner = new Wingeted(command => command.Arguments.Count > 0 && command.Arguments[0] == "upgrade" && command.Arguments.Contains("--id") ? new(0, "Successfully installed", "") : null);
        var service = Service(runner, LocalWith(pc));
        var result = await service.RunAsync(Ready(), await ChromeRowAsync(service), PackageAction.Update);
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Contains("no version change", result.Message);
    }

    // ---- an installed version WinGet cannot read ----

    private const string RobloxList = "Name    Id              Version  Source\r\n-----------------------------------------\r\nRoblox  Roblox.Roblox   Unknown  winget\r\n";
    private const string RobloxUpgrade = "Name    Id              Version  Available  Source\r\n------------------------------------------------------\r\nRoblox  Roblox.Roblox   Unknown  0.747      winget\r\n";

    private LocalInventory RegistryWith(string? robloxVersion) =>
        new(null, () => WingetCatalogIndex.Empty) { ScanPortable = false,
            ReadRegistry = () => (robloxVersion is null ? [] : [new InstalledApp(null, null, "Roblox", robloxVersion, Publisher: "Roblox Corporation", ArpId: @"ARP\User\X64\Roblox")], []) };

    [Fact]
    public async Task AnUnknownVersionIsTakenFromWindowsOwnRecordAndAnUpdateItAlreadyHasIsNotOffered()
    {
        var runner = new Wingeted(_ => null) { ListTable = RobloxList, UpgradeTable = RobloxUpgrade };
        // Windows says 0.745: the update to 0.747 is real, and the version is no longer unknown.
        var behind = (await Service(runner, RegistryWith("0.745")).ReadAsync(Ready())).Packages.Single();
        Assert.Equal(("Roblox.Roblox", "0.745", "0.747", false), (behind.Id, behind.Version, behind.AvailableVersion, behind.VersionUnknown));
        // Windows says 0.747 already: nothing to offer, though WinGet could not tell.
        var current = (await Service(runner, RegistryWith("0.747")).ReadAsync(Ready())).Packages.Single();
        Assert.Null(current.AvailableVersion);
        // Windows has no record at all: WinGet's own answer stands, flagged as unknown.
        var unknown = (await Service(runner, RegistryWith(null)).ReadAsync(Ready())).Packages.Single();
        Assert.Equal(("0.747", true), (unknown.AvailableVersion, unknown.VersionUnknown));
    }

    [Fact]
    public async Task AnAppWhoseVersionStaysUnknownIsNotOfferedTheSameUpdateAgainAfterItWasApplied()
    {
        var runner = new Wingeted(command => command.Arguments.Count > 0 && command.Arguments[0] == "upgrade" && command.Arguments.Contains("--id") ? new(0, "Successfully installed", "") : null)
        { ListTable = RobloxList, UpgradeTable = RobloxUpgrade };
        var service = Service(runner, RegistryWith(null), applied: new UnknownVersionTracker());
        var app = (await service.ReadAsync(Ready())).Packages.Single();
        Assert.Equal("0.747", app.AvailableVersion);

        var result = await service.RunAsync(Ready(), app, PackageAction.Update);

        // The version cannot be read before or after, so the change cannot be confirmed; that is said, and the update is remembered.
        Assert.Equal(ActionOutcome.Unverified, result.Outcome);
        Assert.Contains("--include-unknown", string.Join(' ', runner.Of("upgrade").Single(x => x.Arguments.Contains("--id")).Arguments));
        var again = (await service.ReadAsync(Ready())).Packages.Single();
        Assert.Null(again.AvailableVersion);
        // A newer release than the one applied is offered again.
        runner.UpgradeTable = RobloxUpgrade.Replace("0.747", "0.800");
        Assert.Equal("0.800", (await service.ReadAsync(Ready())).Packages.Single().AvailableVersion);
    }

    // ---- WinGet that is not there, and WinGet that is busy ----

    [Fact]
    public async Task WithoutWingetThePageStillListsWhatWindowsReportsAndSaysUpdatesCouldNotBeChecked()
    {
        var pc = new ChromePc();
        var runner = new Wingeted(_ => throw new InvalidOperationException("WinGet must not be started"));
        var service = Service(runner, LocalWith(pc));
        var missing = new ManagerStatus(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Missing, "", null, "Not installed on this device");

        var inventory = await service.ReadAsync(missing);

        Assert.Null(inventory.Error);
        Assert.Contains("unavailable", inventory.UpdateError);
        var chrome = Assert.Single(inventory.Packages);
        // The catalog on disk still knows what the update would be.
        Assert.Equal("143.0.7500.1", chrome.AvailableVersion);
    }

    [Fact]
    public async Task WingetsReadOnlyCommandsNeverRunAtTheSameTime()
    {
        var running = 0; var most = 0;
        var runner = new Overlap(() => { var now = Interlocked.Increment(ref running); most = Math.Max(most, now); Thread.Sleep(30); Interlocked.Decrement(ref running); });
        var packages = new PackageService(runner, new Locator());
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => packages.ReadInstalledAsync(Ready(), windowsApps: true)));
        Assert.Equal(1, most);
    }

    private sealed class Overlap(Action work) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) =>
            Task.Run(() => { work(); return new CommandResult(0, "Name  Id  Version  Source\r\n-------------------\r\n", ""); }, cancellationToken);
    }
}
