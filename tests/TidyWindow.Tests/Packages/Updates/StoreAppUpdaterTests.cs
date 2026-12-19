using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// A Store (MSIX) app is updated through Windows' own Store install service when it can be, and through WinGet otherwise. The service is a test double here: nothing is installed on this PC.
/// The real case is HEVC Video Extensions from Device Manufacturer (9N4WGH0Z6VHQ), which the Store offers but WinGet's msstore source cannot see (0x8A150014).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StoreAppUpdaterTests : IDisposable
{
    private const string Family = "Microsoft.HEVCVideoExtension_8wekyb3d8bbwe";
    private const string OldFull = "Microsoft.HEVCVideoExtension_2.5.48.0_x64__8wekyb3d8bbwe";
    private const string HevcName = "HEVC Video Extensions from Device Manufacturer";
    private const string HevcFolder = @"C:\Packages\" + OldFull;

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-store-api-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private static ManagerStatus Ready() => new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Ready, "1", "winget.exe", "Ready");
    private static ManagerStatus Missing() => new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Missing, "", null, "Not installed on this device");

    private static ManagedPackage Hevc() => new(ManagerKind.Winget, @"MSIX\" + OldFull, HevcName, "2.5.48.0", StoreVersion: "2.5.55.0", StoreProductId: "9N4WGH0Z6VHQ");

    /// <summary>The installed version of the HEVC extensions, which the Store double moves when it "updates" them.</summary>
    private sealed class Pc { public string Version = "2.5.48.0"; public string FullName => $"Microsoft.HEVCVideoExtension_{Version}_x64__8wekyb3d8bbwe"; }

    private sealed class Locator(bool winget = true) : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => winget ? "winget.exe" : null;
        public string PowerShell => "powershell.exe";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }

    /// <summary>A WinGet that lists one app and answers every upgrade or install from a script. By default it must not be started for a change.</summary>
    private sealed class Winget : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Func<(string Id, string Name, string Version, string Source)> Row = () => ("Vendor.App", "App", "1.0.0.0", "winget");
        public Func<CommandSpec, CommandResult> Change = _ => throw new InvalidOperationException("WinGet must not be started to change anything.");
        public List<CommandSpec> Changes => [.. Commands.Where(x => x.Arguments.Count > 0 && x.Arguments[0] is "upgrade" or "install")];

        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            if (command.Arguments.Count > 0 && command.Arguments[0] == "list")
            {
                var (id, name, version, source) = Row();
                return Task.FromResult(new CommandResult(0, Table(name, id, version, source), ""));
            }
            if (command.Arguments.Count > 0 && command.Arguments[0] == "source") return Task.FromResult(new CommandResult(0, "Done", ""));
            return Task.FromResult(Change(command));
        }
    }

    private static string Table(string name, string id, string version, string source)
    {
        string[] head = ["Name", "Id", "Version", "Source"], row = [name, id, version, source];
        var widths = head.Select((h, i) => Math.Max(h.Length, row[i].Length) + 2).ToArray();
        string Line(string[] cells) => string.Concat(cells.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd();
        return Line(head) + "\n" + new string('-', widths.Sum()) + "\n" + Line(row) + "\n";
    }

    private static Winget HevcWinget(Pc pc) => new() { Row = () => (@"MSIX\" + pc.FullName, HevcName, pc.Version, "") };

    private sealed class Store(Func<StoreAppUpdateRequest, int, CommandResult?> answer) : IStoreAppUpdater
    {
        public List<StoreAppUpdateRequest> Requests { get; } = [];
        public Task<CommandResult?> UpdateAsync(StoreAppUpdateRequest request, IProgress<CommandOutput>? progress = null, CancellationToken token = default)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request, Requests.Count));
        }
    }

    private sealed class Host : IUninstallHost
    {
        public bool IsAdministrator { get; set; }
        public Func<string, ClosedPrograms> Closing = _ => ClosedPrograms.None;
        public List<string> ClosedIn = [];
        public Func<IReadOnlyList<string>, RunningBlockers> Inspecting = _ => RunningBlockers.None;
        public RunningBlockers InspectBlockers(IReadOnlyList<string> folders, IReadOnlyList<string> packageFullNames) => Inspecting(folders);
        public Task<ClosedPrograms> CloseProgramsInAsync(string folder, CancellationToken token) { ClosedIn.Add(folder); return Task.FromResult(Closing(folder)); }
        public string ReadHead(string path, int bytes) => "";
    }

    private sealed class Appx(Pc pc) : IAppxInventory
    {
        public IReadOnlyList<AppxPackageInfo> Read() =>
            [new("Microsoft.HEVCVideoExtension", HevcName, "Microsoft", Family, pc.FullName, pc.Version, true, false)];
    }

    private UpdateRecovery Recovery(Winget runner, Host host) => new(new FakePc { Folders = { HevcFolder } }, host, runner)
    {
        Delay = (_, _) => Task.CompletedTask,
        NetworkRetryDelay = TimeSpan.Zero,
        PackageFolder = name => name == OldFull ? HevcFolder : null
    };

    private InstallationService Service(Winget runner, IStoreAppUpdater? store, UpdateRecovery? recovery = null, SkippedUpdates? skipped = null, LocalInventory? local = null, bool wingetPresent = true) =>
        new(new PackageService(runner, new Locator(wingetPresent)), runner, new Locator(wingetPresent), skipped ?? new SkippedUpdates(Path.Combine(folder, "skipped.json")), null, null, recovery, local, storeUpdater: store)
        { VerifyDelays = [], LateVerifyDelays = [] };

    private static LocalInventory LocalOf(Pc pc) => new(new Appx(pc), () => WingetCatalogIndex.Empty) { ScanPortable = false, ReadRegistry = () => ([], []) };

    private static CommandResult Updated(Pc pc) { pc.Version = "2.5.55.0"; return new(0, "Updated through the Microsoft Store.", ""); }

    // ---- The Store install service does the update ----

    [Fact]
    public async Task AnMsixStoreUpdateWinGetCannotSeeIsDoneByTheStoreInstallServiceAndVerifiedByFamily()
    {
        var pc = new Pc(); var runner = HevcWinget(pc);
        var store = new Store((_, _) => Updated(pc));

        var result = await Service(runner, store).RunAsync(Ready(), Hevc(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        var request = Assert.Single(store.Requests);
        Assert.Equal((HevcName, "9N4WGH0Z6VHQ", Family, false), (request.Name, request.ProductId, request.PackageFamilyName, request.AllowForcedRestart));
        Assert.Empty(runner.Changes);
        Assert.Contains("Updated through the Microsoft Store’s install service.", result.Detail);
        // The new MSIX id carries the new version; only the package family ties it to the one that was queued.
        Assert.Equal(("2.5.55.0", Family), (result.UpdatedPackage?.Version, result.UpdatedPackage?.StoreFamily));
    }

    [Fact]
    public async Task WhenTheStoreInstallServiceCannotBeUsedWinGetIsAskedAsBefore()
    {
        var pc = new Pc(); var runner = HevcWinget(pc);
        runner.Change = command => command.Arguments[0] == "upgrade" ? new(unchecked((int)0x8A15002B), "No available upgrade found.\r\n", "") : Updated(pc);
        var store = new Store((_, _) => null);

        var result = await Service(runner, store).RunAsync(Ready(), Hevc(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Single(store.Requests);
        Assert.Equal(["upgrade", "install"], runner.Changes.Select(x => x.Arguments[0]));
        var install = runner.Changes[1].Arguments;
        Assert.Equal(["install", "--id", "9N4WGH0Z6VHQ"], install.Take(3));
        Assert.Contains("msstore", install);
        Assert.Contains("--force", install);
    }

    [Fact]
    public async Task WinGetsCannotSeeAnswerIsAskedOfTheStoreInstallServiceWhenTheStoreDidNotComeFirst()
    {
        // An OEM package WinGet lists by its catalog id (with a version, from the winget source): the Store service is not the first try, but WinGet's 0x8A150014 sends it there.
        var pc = new Pc { Version = "1.0.0.0" };
        var runner = new Winget { Row = () => ("Vendor.Oem", "Oem Tool", pc.Version, "winget"), Change = _ => new(unchecked((int)0x8A150014), "No package found matching input criteria.", "") };
        var store = new Store((_, _) => { pc.Version = "2.0.0.0"; return new(0, "Updated through the Microsoft Store.", ""); });
        var app = new ManagedPackage(ManagerKind.Winget, "Vendor.Oem", "Oem Tool", "1.0.0.0", "2.0.0.0", Source: "winget", PackageFamilyName: "Vendor.Oem_abc123");

        var result = await Service(runner, store).RunAsync(Ready(), app, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        var request = Assert.Single(store.Requests);
        Assert.Equal((null, "Vendor.Oem_abc123"), (request.ProductId, request.PackageFamilyName));
        Assert.Single(runner.Changes);
    }

    [Fact]
    public async Task AnAppInUseIsClosedAndTheStoreInstallServiceIsAskedAgainNotWinGet()
    {
        var pc = new Pc(); var runner = HevcWinget(pc);
        var host = new Host { Inspecting = _ => new([], ["hevchelper.exe"], [], []), Closing = _ => new(["hevchelper.exe"], []) };
        var store = new Store((_, attempt) => attempt == 1 ? new(unchecked((int)0x80073D02), "", "The app is in use.") : Updated(pc));

        var result = await Service(runner, store, Recovery(runner, host)).RunAsync(Ready(), Hevc(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(2, store.Requests.Count);
        Assert.Equal([HevcFolder], host.ClosedIn);
        Assert.Empty(runner.Changes);
        Assert.Contains("hevchelper.exe", result.Detail);
    }

    [Theory]
    [InlineData(0x80072EE7u)]
    [InlineData(0x80072EFDu)]
    public async Task ANetworkErrorFromTheStoreInstallServiceIsRetriedThroughItAndNeverThroughWinGet(uint code)
    {
        var pc = new Pc(); var runner = HevcWinget(pc);
        var store = new Store((_, attempt) => attempt == 1 ? new(unchecked((int)code), "", "network") : Updated(pc));

        var result = await Service(runner, store, Recovery(runner, new Host())).RunAsync(Ready(), Hevc(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Equal(2, store.Requests.Count);
        Assert.Empty(runner.Changes);
        Assert.Contains("network problem", result.Detail);
    }

    [Fact]
    public async Task AnUpdateTheStoreOffersNoUpdateForSkipsThatVersionWithoutAskingWinGet()
    {
        var pc = new Pc(); var runner = HevcWinget(pc);
        var skipped = new SkippedUpdates(Path.Combine(folder, "skipped-store.json"));
        var store = new Store((_, _) => new(unchecked((int)0x8A15002B), "No applicable update found in the Microsoft Store.", ""));

        var result = await Service(runner, store, Recovery(runner, new Host()), skipped).RunAsync(Ready(), Hevc(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Single(store.Requests);
        Assert.Empty(runner.Changes);
        Assert.True(skipped.IsSkipped(Hevc(), InstallationService.StoreServiceSkip("2.5.55.0")));
        Assert.Contains("no update for this PC (0x8A15002B)", result.Detail);
        Assert.Contains("didn’t offer version 2.5.55.0", result.Detail);
    }

    [Fact]
    public async Task APreviousWinGetSkipDoesNotHideAStoreUpdateOnceTheStoreInstallServiceIsAvailable()
    {
        var pc = new Pc(); var runner = HevcWinget(pc);
        runner.Change = _ => new(0, "", "");
        var skipped = new SkippedUpdates(Path.Combine(folder, "legacy-skip.json"));
        skipped.Skip(Hevc(), "2.5.55.0");
        using var storeCheck = new StoreUpdateCheck(runner, new FakeStoreCatalog(),
            new FakeAppx([new("Microsoft.HEVCVideoExtension", HevcName, "Microsoft Corporation", Family, OldFull, "2.5.48.0", StoreSigned: true, SystemSigned: false)]),
            (_, _) => Task.FromResult<bool?>(true));
        var store = new Store((_, _) => Updated(pc));
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), skipped, null, storeCheck, storeUpdater: store) { VerifyDelays = [] };

        var listed = await service.ReadAsync(Ready(), checkUpdates: true);
        var row = Assert.Single(listed.Packages);
        Assert.Equal("2.5.55.0", row.StoreVersion);
        Assert.Equal("9N4WGH0Z6VHQ", row.StoreProductId);
        Assert.True(row.CanUpdateFromStore);

        // Once the Store install service itself skips that version, the product id is cleared as before.
        skipped.Skip(Hevc(), InstallationService.StoreServiceSkip("2.5.55.0"));
        var afterStoreSkip = await service.ReadAsync(Ready(), checkUpdates: true);
        var skippedRow = Assert.Single(afterStoreSkip.Packages);
        Assert.Equal("2.5.55.0", skippedRow.StoreVersion);
        Assert.Null(skippedRow.StoreProductId);
        Assert.False(skippedRow.CanUpdateFromStore);
    }

    private sealed class FakeAppx(IReadOnlyList<AppxPackageInfo> packages) : IAppxInventory { public IReadOnlyList<AppxPackageInfo> Read() => packages; }

    private sealed class FakeStoreCatalog : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var json = url.Contains("/products/lookup", StringComparison.OrdinalIgnoreCase)
                ? "{\"Products\":[{\"ProductId\":\"9N4WGH0Z6VHQ\"}]}"
                : "{\"Products\":[{\"ProductId\":\"9N4WGH0Z6VHQ\",\"DisplaySkuAvailabilities\":[{\"Sku\":{\"Properties\":{\"Packages\":[{\"PackageFamilyName\":\"" + Family + "\",\"PackageFullName\":\"Microsoft.HEVCVideoExtension_2.5.55.0_neutral_~_8wekyb3d8bbwe\"}]}}}]}]}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")) });
        }
    }
    [Fact]
    public async Task APolicyBlockFromTheStoreInstallServiceIsReportedAndWinGetIsNotTried()
    {
        var pc = new Pc(); var runner = HevcWinget(pc);
        var store = new Store((_, _) => new(unchecked((int)0x8A150052), "", $"{HevcName} is blocked by Windows policy."));

        var result = await Service(runner, store).RunAsync(Ready(), Hevc(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Empty(runner.Changes);
        Assert.Contains("blocked by Windows policy", result.Detail);
    }

    [Fact]
    public async Task AnAdministratorRequestFromTheStoreInstallServiceIsHandedToElevatedWinGet()
    {
        var pc = new Pc(); var runner = HevcWinget(pc);
        runner.Change = command => command.Elevate ? Updated(pc) : new(1, "", "unexpected plain run");
        var store = new Store((_, _) => new(unchecked((int)0x80073D28), "", "Administrator rights are required."));

        var result = await Service(runner, store, Recovery(runner, new Host())).RunAsync(Ready(), Hevc(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Single(store.Requests);
        Assert.True(Assert.Single(runner.Changes).Elevate);
    }

    // ---- What is left to WinGet ----

    [Fact]
    public async Task AStoreListedDesktopAppWithAFourteenCharacterIdStaysWithWinGetsMsstoreSource()
    {
        var version = "1.0.0.0";
        var runner = new Winget { Row = () => ("XP9KHM4BK9FZ7Q", "Store Desktop App", version, "msstore"), Change = _ => { version = "1.0.1.0"; return new(0, "Successfully installed", ""); } };
        var store = new Store((_, _) => throw new InvalidOperationException("The Store install service must not be asked about a desktop app."));
        var app = new ManagedPackage(ManagerKind.Winget, "XP9KHM4BK9FZ7Q", "Store Desktop App", "1.0.0.0", StoreVersion: "1.0.1.0", StoreProductId: "XP9KHM4BK9FZ7Q", Source: "msstore");

        var result = await Service(runner, store).RunAsync(Ready(), app, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Empty(store.Requests);
        var args = Assert.Single(runner.Changes).Arguments;
        Assert.Contains("XP9KHM4BK9FZ7Q", args);
        Assert.Contains("msstore", args);
    }

    [Fact]
    public async Task ACommunityWinGetUpdateNeverGoesThroughTheStoreInstallService()
    {
        var version = "2.0.0.0";
        var runner = new Winget { Row = () => ("Git.Git", "Git", version, "winget"), Change = _ => { version = "2.1.0.0"; return new(0, "Successfully installed", ""); } };
        var store = new Store((_, _) => throw new InvalidOperationException("The Store install service must not be asked about a WinGet community package."));
        var app = new ManagedPackage(ManagerKind.Winget, "Git.Git", "Git", "2.0.0.0", "2.1.0.0", Source: "winget", PackageFamilyName: "Git.Git_abc");

        var result = await Service(runner, store).RunAsync(Ready(), app, PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Empty(store.Requests);
        Assert.Single(runner.Changes);
    }

    // ---- A PC without WinGet ----

    [Fact]
    public async Task AnMsixStoreUpdateWorksWithoutWingetWhenTheStoreInstallServiceIsThere()
    {
        var pc = new Pc(); var runner = new Winget { Change = _ => throw new InvalidOperationException("WinGet must not be started") };
        runner.Row = () => throw new InvalidOperationException("WinGet must not be started");
        var store = new Store((_, _) => Updated(pc));

        var result = await Service(runner, store, local: LocalOf(pc), wingetPresent: false).RunAsync(Missing(), Hevc(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Completed, result.Outcome);
        Assert.Single(store.Requests);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task WithoutWingetAndWithoutTheStoreInstallServiceTheUpdateFailsClearly()
    {
        var pc = new Pc(); var runner = new Winget();
        var store = new Store((_, _) => null);

        var result = await Service(runner, store, local: LocalOf(pc), wingetPresent: false).RunAsync(Missing(), Hevc(), PackageAction.Update);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Contains("WinGet is not installed", result.Detail);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task TheQueueRunsAnMsixStoreUpdateOnAPcWithoutWingetOnlyWhenTheStoreInstallServiceIsWired()
    {
        var pc = new Pc(); var runner = new Winget();
        var store = new Store((_, _) => Updated(pc));
        var withStore = Service(runner, store, local: LocalOf(pc), wingetPresent: false);
        var withoutStore = Service(runner, null, local: LocalOf(pc), wingetPresent: false);
        Assert.True(withStore.HasStoreUpdater);
        Assert.False(withoutStore.HasStoreUpdater);
        var operation = PackageOperation.Manage(Hevc(), PackageAction.Update);

        var done = await new PackageOperationExecutor(new PackageService(runner, new Locator(false)), withStore, new Locator(false)).ExecuteAsync(operation, CancellationToken.None);
        var refused = await new PackageOperationExecutor(new PackageService(runner, new Locator(false)), withoutStore, new Locator(false)).ExecuteAsync(operation, CancellationToken.None);

        Assert.Equal(ActionOutcome.Completed, done.Outcome);
        Assert.Single(store.Requests);
        Assert.Equal(ActionOutcome.Failed, refused.Outcome);
        Assert.Contains("no longer installed", refused.Detail);
    }

    // ---- Which apps qualify ----

    [Theory]
    [InlineData("9N4WGH0Z6VHQ", true)]
    [InlineData("9nblggh4nns1", true)]
    [InlineData("XP9KHM4BK9FZ7Q", false)]
    [InlineData("9N4WGH0Z6VH", false)]
    [InlineData("9N4WGH0Z6V-Q", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyTwelveCharacterStoreProductIdsAreMsixProducts(string? id, bool expected) => Assert.Equal(expected, ManagedPackage.IsMsixStoreProductId(id));

    [Fact]
    public void OnlyAStoreUpdateOfAnMsixPackageQualifiesForTheStoreInstallService()
    {
        Assert.True(ManagedPackage.CanUpdateViaStoreApi(Hevc()));
        // A Store row WinGet lists by product id, with a version from the msstore source.
        Assert.True(ManagedPackage.CanUpdateViaStoreApi(new(ManagerKind.Winget, "9NBLGGH4NNS1", "Blip", "1.0.0.0", "1.1.0.0", Source: "msstore")));
        // A desktop app, or a Store update with nothing to name the package by.
        Assert.False(ManagedPackage.CanUpdateViaStoreApi(new(ManagerKind.Winget, "XP9KHM4BK9FZ7Q", "Desk", "1.0", StoreVersion: "1.1", StoreProductId: "XP9KHM4BK9FZ7Q", Source: "msstore")));
        Assert.False(ManagedPackage.CanUpdateViaStoreApi(new(ManagerKind.Winget, @"MSIX\Short_1.0", "Odd", "1.0", StoreVersion: "1.1", StoreProductId: "XP9KHM4BK9FZ7Q")));
        // WinGet's own catalog update, and another manager.
        Assert.False(ManagedPackage.CanUpdateViaStoreApi(new(ManagerKind.Winget, "Git.Git", "Git", "1", "2", Source: "winget", PackageFamilyName: "Git.Git_abc")));
        Assert.False(ManagedPackage.CanUpdateViaStoreApi(Hevc() with { Manager = ManagerKind.Chocolatey }));
    }

    // ---- What the person reads ----

    [Theory]
    [InlineData(0x80073D02u, "still running")]
    [InlineData(0x80073D28u, "Administrator rights")]
    [InlineData(0x80073CF6u, "register the updated app package")]
    [InlineData(0x80070422u, "install service is disabled")]
    [InlineData(0x803F6107u, "verify the license")]
    [InlineData(0x8A150051u, "Microsoft Store is blocked by Windows policy")]
    [InlineData(0x8A150052u, "This Microsoft Store app is blocked by Windows policy")]
    [InlineData(0x80070005u, "Access was denied")]
    public void TheStoreAndPackageErrorsAreExplainedInPlainLanguage(uint code, string expected) =>
        Assert.Contains(expected, InstallFailure.Explain(new(unchecked((int)code), "", ""))!);

    [Fact]
    public void ATopLevelStoreCodeIsRecognizedAsAnAppInUseOrAnAdministratorRequest()
    {
        Assert.True(InstallFailure.AppIsRunning(new(unchecked((int)0x80073D02), "", "")));
        Assert.False(InstallFailure.AppIsRunning(new(unchecked((int)0x80073D28), "", "")));
        Assert.True(InstallFailure.NeedsAdministrator(new(unchecked((int)0x80073D28), "", "")));
        Assert.False(InstallFailure.NeedsAdministrator(new(unchecked((int)0x80073D02), "", "")));
    }
}
