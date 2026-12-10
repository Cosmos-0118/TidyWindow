using System.Net;
using System.Text;
using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>What keeps the Installed page quick and calm: the checks that run side by side, the lists that are read once, and the rows that are matched and updated in place instead of replaced.</summary>
public sealed class InstalledSmoothnessTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-smooth-" + Guid.NewGuid().ToString("N"));

    public InstalledSmoothnessTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private const string Codex = """TIDYWINDOW_JSON:[{"Name":"OpenAI.Codex","PackageFamilyName":"OpenAI.Codex_2p2nqsd0c76g0","Version":"26.1103.3517.0"}]""";
    private const string ChatGptListed = "Name    Id             Version        Source\r\n---------------------------------------------\r\nChatGPT OpenAI.ChatGPT 26.1103.3517.0 winget\r\n";
    private const int NoUpgrades = unchecked((int)0x8A15002B);

    private static ManagerStatus Ready(ManagerKind kind = ManagerKind.Winget) => new(ManagerDefinition.All.Single(x => x.Kind == kind), ManagerHealth.Ready, "1", "winget.exe", "Ready");
    private static ManagedPackage Winget(string id, string name, string version) => new(ManagerKind.Winget, id, name, version, Source: "winget");
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "winget.exe";
        public string PowerShell => "powershell.exe";
    }

    private sealed class AsyncRunner(Func<CommandSpec, Task<CommandResult>> answer) : ICommandRunner
    {
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            lock (Commands) Commands.Add(command);
            return answer(command);
        }
    }

    private sealed class Network(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request);
    }

    private static bool IsPowerShell(CommandSpec command) => command.FileName.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase);

    private static string Catalog(string product, string family, params string[] versions)
    {
        var name = family.Split('_')[0]; var publisher = family.Split('_')[1];
        var packages = string.Join(",", versions.Select(v => $$"""{"PackageFullName":"{{name}}_{{v}}_x64__{{publisher}}","PackageFamilyName":"{{family}}"}"""));
        return "{\"Products\":[{\"ProductId\":\"" + product + "\",\"DisplaySkuAvailabilities\":[{\"Sku\":{\"Properties\":{\"Packages\":[" + packages + "]}}}]}]}";
    }

    private static Network Store(Action? asked = null) => new(request =>
    {
        asked?.Invoke();
        var url = request.RequestUri!.AbsoluteUri;
        if (url.Contains("/products/lookup")) return Task.FromResult(Json("""{"Products":[{"ProductId":"9PLM9XGG6VKS"}]}"""));
        if (url.Contains("/products?bigIds=9PLM9XGG6VKS")) return Task.FromResult(Json(Catalog("9PLM9XGG6VKS", "OpenAI.Codex_2p2nqsd0c76g0", "26.1103.4239.0", "26.1103.3517.0")));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    });

    // ---- the Store's catalog and the update check run side by side ----

    [Fact]
    public async Task TheStoreCatalogIsAskedForSeveralBatchesAtOnceButNeverMoreThanFour()
    {
        var apps = Enumerable.Range(0, 70).Select(i => new ManagedPackage(ManagerKind.Winget, "9N" + i.ToString("D10"), "App " + i, "1.0", Source: "msstore")).ToArray();
        int inFlight = 0, peak = 0, requests = 0;
        var network = new Network(async _ =>
        {
            var now = Interlocked.Increment(ref inFlight);
            Interlocked.Increment(ref requests);
            lock (this) peak = Math.Max(peak, now);
            await Task.Delay(100);
            Interlocked.Decrement(ref inFlight);
            return Json("""{"Products":[]}""");
        });
        var runner = new AsyncRunner(_ => Task.FromResult(new CommandResult(0, "TIDYWINDOW_JSON:[]", "")));
        using var check = new StoreUpdateCheck(runner, network);

        await check.NewerAsync(apps);

        Assert.Equal(4, requests);   // 70 products, 20 to a batch
        Assert.InRange(peak, 2, 4);
    }

    [Fact]
    public async Task TheStoreIsAskedWhileWingetStillWorksOutItsUpdatesAndWhenWingetHasNoneItsAnswerStillCounts()
    {
        var storeAsked = new TaskCompletionSource();
        var askedBeforeUpgradeEnded = false;
        var runner = new AsyncRunner(async command =>
        {
            if (IsPowerShell(command)) return new CommandResult(0, Codex, "");
            if (!command.Arguments.Contains("--include-unknown")) return new CommandResult(0, ChatGptListed, "");
            await Task.WhenAny(storeAsked.Task, Task.Delay(5000));
            askedBeforeUpgradeEnded = storeAsked.Task.IsCompleted;
            return new CommandResult(NoUpgrades, "", "");
        });
        using var check = new StoreUpdateCheck(runner, Store(() => storeAsked.TrySetResult()));
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), store: check);

        var inventory = await service.ReadAsync(Ready());

        Assert.True(askedBeforeUpgradeEnded);
        Assert.Null(inventory.UpdateError);
        var app = Assert.Single(inventory.Packages);
        // WinGet said "no upgrades" and returned early before: the Store's newer version was never looked for.
        Assert.Equal("26.1103.4239.0", app.StoreVersion);
        Assert.Equal("9PLM9XGG6VKS", app.StoreProductId);
    }

    [Fact]
    public async Task AnUpdateWingetOffersIsNotAlsoOfferedFromTheStoreAndAFailedWingetCheckKeepsTheListWithoutHangingOnTheStore()
    {
        var offered = new AsyncRunner(command => Task.FromResult(
            IsPowerShell(command) ? new CommandResult(0, Codex, "")
            : command.Arguments.Contains("--include-unknown") ? new CommandResult(0, "Name    Id             Version        Available Source\r\n------------------------------------------------------------\r\nChatGPT OpenAI.ChatGPT 26.1103.3517.0 27.0      winget\r\n", "")
            : new CommandResult(0, ChatGptListed, "")));
        using var check = new StoreUpdateCheck(offered, Store());
        var service = new InstallationService(new PackageService(offered, new Locator()), offered, new Locator(), store: check);
        var app = Assert.Single((await service.ReadAsync(Ready())).Packages);
        Assert.Equal("27.0", app.AvailableVersion);
        Assert.Null(app.StoreVersion);

        var failing = new AsyncRunner(command => Task.FromResult(
            IsPowerShell(command) ? new CommandResult(0, Codex, "")
            : command.Arguments.Contains("--include-unknown") ? new CommandResult(1, "boom", "")
            : new CommandResult(0, ChatGptListed, "")));
        using var other = new StoreUpdateCheck(failing, Store());
        var broken = await new InstallationService(new PackageService(failing, new Locator()), failing, new Locator(), store: other).ReadAsync(Ready()).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(broken.UpdateError);
        Assert.Single(broken.Packages);
    }

    // ---- WinGet's list is read once ----

    private static string ListedGit => "Name  Id       Version  Source\r\n---------------------------------\r\nGit   Git.Git  2.56.0   winget\r\n";

    private static (AsyncRunner Runner, PackageService Packages, ManagerHealthService Health) Health()
    {
        var runner = new AsyncRunner(command => Task.FromResult(command.Arguments[0] == "--version" ? new CommandResult(0, "v1.11.0", "") : new CommandResult(0, ListedGit, "")));
        var packages = new PackageService(runner, new Locator());
        return (runner, packages, new ManagerHealthService(packages, runner, new Locator(), (_, _) => null));
    }

    [Fact]
    public async Task TheListTheHealthCheckReadIsReusedInsteadOfRunningWingetListAgain()
    {
        var (runner, packages, health) = Health();
        var (status, installed) = await health.CheckWithInventoryAsync(ManagerKind.Winget);
        Assert.Equal(ManagerHealth.Ready, status.Health);
        Assert.Equal("Git.Git", Assert.Single(installed!.Apps).Id);
        int Lists() { lock (runner.Commands) return runner.Commands.Count(x => x.Arguments[0] == "list"); }
        Assert.Equal(1, Lists());

        var reused = await packages.GetInstalledAsync([status], prefetched: new Dictionary<ManagerKind, InventoryResult> { [ManagerKind.Winget] = installed });
        Assert.Equal(1, Lists());
        Assert.Equal("2.56.0", reused.Find(new Package(ManagerKind.Winget, "Git.Git", "Git", "2.57", "winget"))!.Version);

        // A list that failed to read is never reused, and without one the list is read as before.
        await packages.GetInstalledAsync([status], prefetched: new Dictionary<ManagerKind, InventoryResult> { [ManagerKind.Winget] = new(ManagerKind.Winget, [], "broken") });
        Assert.Equal(2, Lists());
        await packages.GetInstalledAsync([status]);
        Assert.Equal(3, Lists());
    }

    [Fact]
    public async Task CheckAsyncStillAnswersWithTheStatusAlone()
    {
        var (_, _, health) = Health();
        Assert.Equal(ManagerHealth.Ready, (await health.CheckAsync(ManagerKind.Winget)).Health);
    }

    // ---- the first answer carries no update nobody has confirmed ----

    private string ChromeIndex()
    {
        var path = Path.Combine(folder, "chrome.db");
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

    private InstallationService ChromeService(AsyncRunner runner)
    {
        var chrome = new InstalledApp(null, null, "Google Chrome", "142.0.7444.60", Publisher: "Google LLC", InstallLocation: @"C:\Chrome", ArpId: @"ARP\Machine\X86\Google Chrome");
        var index = ChromeIndex();
        var local = new LocalInventory(null, () => WingetCatalogIndex.Open(index)) { ReadRegistry = () => ([chrome], []), ScanPortable = false };
        return new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), local: local);
    }

    private sealed class Reports : IProgress<ManagedInventory>
    {
        public List<ManagedInventory> All { get; } = [];
        public void Report(ManagedInventory value) { lock (All) All.Add(value); }
    }

    [Fact]
    public async Task WhatThePcAloneReportsIsToldWithoutTheCatalogsUnverifiedUpdateAndIsMarkedLocalOnly()
    {
        // WinGet's list is slow, so what the PC itself reports is told first.
        var runner = new AsyncRunner(async command =>
        {
            if (command.Arguments[0] == "list") { await Task.Delay(400); return new CommandResult(0, "Name  Id  Version  Source\r\n------------------------\r\n", ""); }
            return new CommandResult(unchecked((int)0x8A150014), "", "");
        });
        var reports = new Reports();

        var final = await ChromeService(runner).ReadAsync(Ready(), installedReady: reports);

        var early = reports.All[0];
        Assert.True(early.LocalOnly);
        var chrome = Assert.Single(early.Packages, x => x.Name == "Google Chrome");
        Assert.Null(chrome.AvailableVersion);                       // the catalog's version is from an earlier look: not shown until it is confirmed
        Assert.Equal("Google.Chrome", chrome.CatalogId);            // but the match with the catalog stays
        Assert.All(reports.All.Skip(1), x => Assert.False(x.LocalOnly));
        Assert.False(final.LocalOnly);
    }

    [Fact]
    public async Task WithoutAWorkingWingetTheCatalogsUpdateIsKeptBecauseNothingWillConfirmOrReplaceIt()
    {
        var runner = new AsyncRunner(_ => Task.FromResult(new CommandResult(1, "", "")));
        var missing = new ManagerStatus(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Missing, "", null, "Not installed");
        var reports = new Reports();

        var final = await ChromeService(runner).ReadAsync(missing, installedReady: reports);

        Assert.Equal("143.0.7500.1", Assert.Single(final.Packages, x => x.Name == "Google Chrome").AvailableVersion);
        Assert.All(reports.All, x => Assert.False(x.LocalOnly));
    }

    // ---- what the page does with an answer ----

    private static ManagedPackage Chrome(string version, string? available = null) => new(ManagerKind.Winget, "Google.Chrome", "Google Chrome", version, available, Source: "winget");

    [Fact]
    public void AnUpdateTheInstalledVersionHasCaughtUpWithIsNotCarriedOntoTheNextAnswer()
    {
        var before = Chrome("142.0", "143.0") with { StoreVersion = "1.2.3.0", StoreProductId = "9PLM9XGG6VKS", ExternalVersion = "5.0", ExternalReleaseUrl = "https://example.com/r" };

        // Still behind: everything stays until the real answer.
        var behind = InstalledViews.CarryUpdates(before, Chrome("142.0"));
        Assert.Equal("143.0", behind.AvailableVersion);

        // The person just installed it: nothing flashes while the check runs.
        var caughtUp = InstalledViews.CarryUpdates(before, Chrome("143.0"));
        Assert.Null(caughtUp.AvailableVersion);
        Assert.Null(caughtUp.StoreVersion);
        Assert.Null(caughtUp.StoreProductId);
        Assert.Null(caughtUp.ExternalVersion);
        Assert.Null(caughtUp.ExternalReleaseUrl);

        // Each kind of update is judged on its own.
        var store = InstalledViews.CarryUpdates(before with { AvailableVersion = null }, Chrome("1.2.0.0"));
        Assert.Equal(("1.2.3.0", "9PLM9XGG6VKS"), (store.StoreVersion, store.StoreProductId));
        Assert.Equal("5.0", store.ExternalVersion);
        Assert.Equal("https://example.com/r", store.ExternalReleaseUrl);
    }

    [Fact]
    public void AnAppThatWasPinnedOrNotedStaysSoUntilTheRealAnswer()
    {
        var carried = InstalledViews.CarryUpdates(Chrome("1.0") with { Held = true, Note = "pinned by you" }, Chrome("1.0"));
        Assert.True(carried.Held);
        Assert.Equal("pinned by you", carried.Note);
    }

    [Fact]
    public void ANoteIsCarriedOnlyWhileTheInstalledVersionIsTheOneItWasWrittenAbout()
    {
        var before = Chrome("1.0") with { Note = "Held back.", NoteKind = PackageNoteKind.UpdateInApp };

        var same = InstalledViews.CarryUpdates(before, Chrome("1.0"));
        Assert.Equal(("Held back.", PackageNoteKind.UpdateInApp), (same.Note, same.NoteKind));

        // The person updated it meanwhile: the old explanation no longer applies.
        var newer = InstalledViews.CarryUpdates(before, Chrome("2.0"));
        Assert.Equal(("", PackageNoteKind.None), (newer.Note, newer.NoteKind));
    }

    [Fact]
    public void ASavedRowDropsTheNoteOfAnEarlierRunButTheSavedFileKeepsIt()
    {
        var saved = Chrome("1.0") with { Note = "Old pre-release note.", NoteKind = PackageNoteKind.PreRelease };
        var shown = InstalledViews.WithoutUpdates(saved);
        Assert.Equal(("", PackageNoteKind.None), (shown.Note, shown.NoteKind));

        var path = Path.Combine(folder, "noted.json");
        var snapshot = new InstalledSnapshot(path);
        snapshot.Save([saved]);
        var loaded = Assert.Single(new InstalledSnapshot(path).Load());
        Assert.Equal(("Old pre-release note.", PackageNoteKind.PreRelease), (loaded.Note, loaded.NoteKind));
    }

    [Fact]
    public void ASavedRowShowsNoUpdateFromAnEarlierRunButTheSavedFileKeepsThem()
    {
        var saved = Chrome("142.0", "143.0") with { StoreVersion = "2.0.0.0", StoreProductId = "9PLM9XGG6VKS", ExternalVersion = "5.0", ExternalReleaseUrl = "https://example.com/r" };
        var shown = InstalledViews.WithoutUpdates(saved);
        Assert.False(shown.HasUpdateInfo);
        Assert.Equal(("Google.Chrome", "142.0"), (shown.Id, shown.Version));

        var path = Path.Combine(folder, "apps.json");
        var snapshot = new InstalledSnapshot(path);
        snapshot.Save([saved]);
        Assert.Equal(saved, Assert.Single(snapshot.Load()));
    }

    [Fact]
    public void ARowIsRecognisedByItsKeyThenByWingetsIdForARegistryIdAndBackThenByAnUnsharedName()
    {
        var registry = Winget(@"ARP\Machine\X64\Discord", "Discord", "1.0") with { CatalogId = "Discord.Discord" };
        var chrome = Winget(@"ARP\Machine\X86\Chrome", "Google Chrome", "1.0") with { CatalogId = "Google.Chrome" };
        var git = Winget("Git.Git", "Git", "2.0");
        var tool = Winget(@"ARP\User\X64\Tool", "Some Tool", "1.0");
        var previous = new[] { registry, chrome, git, tool };

        var incoming = new[]
        {
            Winget("Discord.Discord", "Discord", "1.0"),                       // WinGet's name for what the registry called ARP\...\Discord
            Winget("Google.Chrome", "Chrome", "1.0"),                          // the same, with a different display name
            git with { Version = "2.1" },                                      // the very same key
            Winget("Contoso.Tool", "Some Tool", "1.0"),                        // no id in common, one app of that name on each side
            Winget("New.App", "New App", "1.0")
        };

        var matched = InstalledViews.MatchPrevious(previous, incoming, _ => true);

        Assert.Equal([0, 1, 2, 3, -1], matched);

        // The other way round: the registry id arrives after WinGet's.
        Assert.Equal([0], InstalledViews.MatchPrevious([Winget("Discord.Discord", "Discord", "1.0")], [registry], _ => true));

        // By name only when allowed, and never when the name is shared or the row is already taken.
        Assert.Equal([-1], InstalledViews.MatchPrevious([tool], [Winget("Contoso.Tool", "Some Tool", "1.0")], _ => false));
        Assert.Equal([-1, -1], InstalledViews.MatchPrevious([tool], [Winget("A.Tool", "Some Tool", "1.0"), Winget("B.Tool", "Some Tool", "1.0")], _ => true));
        Assert.Equal([-1], InstalledViews.MatchPrevious([tool, tool with { Id = @"ARP\User\X86\Tool" }], [Winget("A.Tool", "Some Tool", "1.0")], _ => true));
        // Each existing row is matched once: a second app with the same key is a new row.
        Assert.Equal([0, -1], InstalledViews.MatchPrevious([git], [git, git], _ => true));
    }

    [Fact]
    public void AStoreAppMovesBetweenItsMsixIdAndItsStoreProductIdWithoutLosingItsRow()
    {
        const string family = "RealtekSemiconductorCorp.RealtekAudioControl_dt26b99r8h8gj";
        var msix = new ManagedPackage(ManagerKind.Winget, @"MSIX\RealtekSemiconductorCorp.RealtekAudioControl_1.54.398.0_x64__dt26b99r8h8gj", "Realtek Audio Control", "1.54.398.0", StoreProductId: "9P2B8MCSVPLN");
        var listed = Winget("9P2B8MCSVPLN", "Realtek Audio Control", "1.54.399.0") with { Source = "msstore" };
        var other = Winget("Git.Git", "Git", "2.0");

        // WinGet lists the Store product with nothing from Windows: only the product id the row knew ties them.
        Assert.Equal([0, -1], InstalledViews.MatchPrevious([msix], [listed, other], _ => false));
        // The other way round: the first answer names the Store product, the next one the MSIX id with the same product id on it.
        Assert.Equal([0], InstalledViews.MatchPrevious([listed], [msix], _ => false));
        // With Windows' list merged in, the family name ties them whatever the product id says, and a different app's family does not.
        Assert.Equal([0], InstalledViews.MatchPrevious([msix with { StoreProductId = null }], [listed with { PackageFamilyName = family }], _ => false));
        Assert.Equal([-1], InstalledViews.MatchPrevious([msix with { StoreProductId = null }], [listed with { PackageFamilyName = "Other.App_abc" }], _ => false));
        // The family name an MSIX id carries counts too: the product listed first, the MSIX id after.
        Assert.Equal([0], InstalledViews.MatchPrevious([listed with { PackageFamilyName = family }], [msix with { StoreProductId = null }], _ => false));
        // Each row is matched once.
        Assert.Equal([0, -1], InstalledViews.MatchPrevious([msix], [listed, listed with { Id = "9P2B8MCSVPLN", Name = "Realtek Audio Control 2" }], _ => false));
    }

    private static QueueEntry Entry(QueueItemState state, ActionOutcome? outcome = null, PackageOperationKind kind = PackageOperationKind.Update, ManagedPackage? updated = null)
    {
        var app = Winget("A.App", "App", "1.0");
        var result = outcome is { } o ? new PackageActionResult(o, "done", "detail", updated) : null;
        return new(Guid.NewGuid(), PackageOperation.Manage(app, kind == PackageOperationKind.Update ? PackageAction.Update : PackageAction.Uninstall), state, result);
    }

    [Theory]
    [InlineData(QueueItemState.Waiting, null, QueueMark.Queued, false)]
    [InlineData(QueueItemState.Running, null, QueueMark.Working, false)]
    [InlineData(QueueItemState.Finished, ActionOutcome.Completed, QueueMark.Updated, false)]
    [InlineData(QueueItemState.Finished, ActionOutcome.Unverified, QueueMark.CheckResult, false)]
    [InlineData(QueueItemState.Finished, ActionOutcome.RestartRequired, QueueMark.RestartRequired, false)]
    [InlineData(QueueItemState.Finished, ActionOutcome.Failed, QueueMark.Failed, false)]
    // A full read that began after the entry finished has seen its result: the row shows what the read found. A failure and a pending restart are still true afterwards.
    [InlineData(QueueItemState.Finished, ActionOutcome.Completed, QueueMark.None, true)]
    [InlineData(QueueItemState.Finished, ActionOutcome.Unverified, QueueMark.None, true)]
    [InlineData(QueueItemState.Finished, ActionOutcome.RestartRequired, QueueMark.RestartRequired, true)]
    [InlineData(QueueItemState.Finished, ActionOutcome.Failed, QueueMark.Failed, true)]
    [InlineData(QueueItemState.Cancelled, null, QueueMark.None, false)]
    public void WhatTheQueueDidToAnAppIsShownOnItsRowUntilAFullReadHasSeenIt(QueueItemState state, ActionOutcome? outcome, QueueMark expected, bool readSince)
    {
        var entry = Entry(state, outcome, updated: Winget("A.App", "App", "2.0"));
        Assert.Equal(expected, InstalledViews.MarkOf(entry, readSince));
    }

    [Fact]
    public void AnUpdateThatWentThroughOrWasNotNeededOrAnUninstallEachSayWhatHappened()
    {
        Assert.Equal(QueueMark.Updated, InstalledViews.MarkOf(Entry(QueueItemState.Finished, ActionOutcome.Completed, updated: Winget("A.App", "App", "2.0")), false));
        // Completed with no verified package: the app was already current.
        Assert.Equal(QueueMark.UpToDate, InstalledViews.MarkOf(Entry(QueueItemState.Finished, ActionOutcome.Completed), false));
        Assert.Equal(QueueMark.Uninstalled, InstalledViews.MarkOf(Entry(QueueItemState.Finished, ActionOutcome.Completed, PackageOperationKind.Uninstall), false));
        Assert.Equal(QueueMark.None, InstalledViews.MarkOf(null, false));
    }

    [Fact]
    public void ARowThatWasJustUpdatedOrNeedsALookCannotBeUpdatedAgainByAccident()
    {
        var blocked = new[] { QueueMark.Updated, QueueMark.UpToDate, QueueMark.Uninstalled, QueueMark.RestartRequired, QueueMark.CheckResult };
        Assert.All(Enum.GetValues<QueueMark>(), mark => Assert.Equal(blocked.Contains(mark), InstalledViews.BlocksUpdate(mark)));
        // A failed try can be retried, and a waiting or running one is already in the queue's hands.
        Assert.False(InstalledViews.BlocksUpdate(QueueMark.Failed));
        // Only what is still going on, or needs a look at its result, opens the queue; a failure opens the Logs.
        Assert.Equal([QueueMark.Queued, QueueMark.Working, QueueMark.RestartRequired, QueueMark.CheckResult], Enum.GetValues<QueueMark>().Where(InstalledViews.LinksToQueue));
        Assert.Equal("", InstalledViews.StatusText(QueueMark.None));
        Assert.All(Enum.GetValues<QueueMark>().Where(x => x != QueueMark.None), mark => Assert.NotEqual("", InstalledViews.StatusText(mark)));
    }

    [Fact]
    public void AnUpdatedAppShowsTheVerifiedVersionKeepsWhatOnlyThisPageKnewAndOffersNoUpdate()
    {
        var before = new ManagedPackage(ManagerKind.Winget, @"MSIX\Realtek_1.0_x64__abc", "Realtek", "1.0", AvailableVersion: null, StoreVersion: "2.0", StoreProductId: "9P2B8MCSVPLN",
            Publisher: "Realtek", InstallLocation: @"C:\Apps\Realtek", DisplayIcon: "icon.ico", PackageFamilyName: "Realtek_abc", UpdateUrl: "https://example.invalid/realtek", Note: "Check the Store");
        var listed = Winget("9P2B8MCSVPLN", "Realtek", "2.0") with { Source = "msstore", ExternalVersion = "3.0", Note = "stale" };

        var after = InstalledViews.AfterUpdate(before, listed);

        Assert.Equal(("9P2B8MCSVPLN", "2.0", "msstore"), (after.Id, after.Version, after.Source));
        Assert.Equal(("Realtek", @"C:\Apps\Realtek", "icon.ico", "Realtek_abc", "https://example.invalid/realtek"), (after.Publisher, after.InstallLocation, after.DisplayIcon, after.PackageFamilyName, after.UpdateUrl));
        Assert.False(after.HasUpdateInfo);
        Assert.Equal(("", PackageNoteKind.None), (after.Note, after.NoteKind));
        Assert.Null(after.StoreProductId);
        // What the verified list itself says wins over what the page knew.
        Assert.Equal("New", InstalledViews.AfterUpdate(before, listed with { Publisher = "New" }).Publisher);
        // Doing it again changes nothing.
        Assert.Equal(after, InstalledViews.AfterUpdate(after, listed));

        // No verified package (the app was already current): it only stops offering an update.
        var current = InstalledViews.AfterUpdate(before with { AvailableVersion = "1.1", Note = "keep" }, null);
        Assert.False(current.HasUpdateInfo);
        Assert.Equal(("Realtek", "keep", "1.0"), (current.Publisher, current.Note, current.Version));
    }

    [Fact]
    public void ARowUpdatedInPlaceIsTheSameItemSoTheListHasNothingToRebuild()
    {
        var rows = new BulkObservableCollection<object>();
        var (a, b, c) = (new object(), new object(), new object());
        rows.Reset([a, b, c]);
        var events = 0;
        rows.CollectionChanged += (_, _) => events++;

        Assert.False(rows.Sync([a, b, c]));
        Assert.Equal(0, events);
        Assert.True(rows.Sync([a, c]));
        Assert.Equal(1, events);
    }
}
