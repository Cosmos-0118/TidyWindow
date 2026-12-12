using System.Net;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>
/// The Installed page's progressive read of WinGet: the list, then the updates the PC can know at once (WinGet's files, fresh answers), then the live feeds' final word. No WinGet process is started when its files can be read.
/// </summary>
public sealed class TwoStageUpdatesTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-two-stage-" + Guid.NewGuid().ToString("N"));
    private string State => Path.Combine(folder, "LocalState");
    private string Index => Path.Combine(folder, "index.db");

    public TwoStageUpdatesTests()
    {
        Directory.CreateDirectory(Path.Combine(State, WingetDiskInventory.CommunitySource));
        Directory.CreateDirectory(Path.Combine(State, "StoreEdgeFD"));
        using (var db = SqliteDb.Create(Path.Combine(State, WingetDiskInventory.CommunitySource, "installed.db")))
            db.Execute("""
                CREATE TABLE ids(rowid INTEGER PRIMARY KEY, id TEXT); CREATE TABLE names(rowid INTEGER PRIMARY KEY, name TEXT); CREATE TABLE versions(rowid INTEGER PRIMARY KEY, version TEXT);
                CREATE TABLE manifest(rowid INTEGER PRIMARY KEY, id INT64, name INT64, version INT64);
                CREATE TABLE productcodes(rowid INTEGER PRIMARY KEY, productcode TEXT); CREATE TABLE productcodes_map(manifest INT64, productcode INT64);
                CREATE TABLE pfns(rowid INTEGER PRIMARY KEY, pfn TEXT); CREATE TABLE pfns_map(manifest INT64, pfn INT64);
                INSERT INTO ids VALUES(1, 'Roblox.Roblox'), (2, 'Git.Git'); INSERT INTO names VALUES(1, 'Roblox'), (2, 'Git'); INSERT INTO versions VALUES(1, '0.700'), (2, '2.0');
                INSERT INTO manifest VALUES(1, 1, 1, 1), (2, 2, 2, 2);
                INSERT INTO productcodes VALUES(1, 'roblox-player'), (2, 'git_is1'); INSERT INTO productcodes_map VALUES(1, 1), (2, 2);
                """);
        using (var db = SqliteDb.Create(Path.Combine(State, "StoreEdgeFD", "installed.db")))
            db.Execute("""
                CREATE TABLE ids(rowid INTEGER PRIMARY KEY, id TEXT); CREATE TABLE names(rowid INTEGER PRIMARY KEY, name TEXT); CREATE TABLE versions(rowid INTEGER PRIMARY KEY, version TEXT);
                CREATE TABLE manifest(rowid INTEGER PRIMARY KEY, id INT64, name INT64, version INT64);
                CREATE TABLE productcodes(rowid INTEGER PRIMARY KEY, productcode TEXT); CREATE TABLE productcodes_map(manifest INT64, productcode INT64);
                CREATE TABLE pfns(rowid INTEGER PRIMARY KEY, pfn TEXT); CREATE TABLE pfns_map(manifest INT64, pfn INT64);
                """);
        using (var db = SqliteDb.Create(Index))
            db.Execute("""
                CREATE TABLE metadata(name TEXT, value TEXT); INSERT INTO metadata VALUES('majorVersion','2');
                CREATE TABLE packages(id TEXT, name TEXT, moniker TEXT, latest_version TEXT, arp_min_version TEXT, arp_max_version TEXT);
                INSERT INTO packages(id, name, latest_version) VALUES ('Roblox.Roblox', 'Roblox', '1.6.3.172'), ('Git.Git', 'Git', '2.60.0');
                """);
    }

    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private sealed class Recording : ICommandRunner
    {
        public List<string> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default)
        {
            lock (Commands) Commands.Add(string.Join(' ', command.Arguments));
            return Task.FromResult(new CommandResult(0, "", ""));
        }
    }

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "winget.exe";
        public string PowerShell => "powershell.exe";
    }

    private sealed class Feed(string version) : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"version":"{{version}}"}""", Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Collect : IProgress<ManagedInventory>
    {
        public List<string> Events { get; }
        private readonly string name;
        public ManagedInventory? Last;
        public Collect(string name, List<string> events) { this.name = name; Events = events; }
        public void Report(ManagedInventory value) { Last = value; lock (Events) Events.Add(name); }
    }

    private static readonly ManagerStatus Winget = new(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Ready, "1.0", "winget.exe", "Ready");

    private LocalInventory Local() => new(null, () => WingetCatalogIndex.Open(Index))
    {
        ScanPortable = false,
        Epic = null,
        ReadRegistry = () => ([new(null, null, "Roblox Player", "0.749.0.7491426", Publisher: "Roblox Corporation", ArpId: @"ARP\User\X64\roblox-player"),
                               new(null, null, "Git", "2.50.0", Publisher: "The Git Development Community", ArpId: @"ARP\Machine\X64\Git_is1")], [])
    };

    private InstallationService Service(Recording runner, VendorUpdateCheck? vendor, WingetDiskInventory? disk = null, WingetWebsiteLookup? websites = null)
    {
        disk ??= new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Path.Combine(folder, "Packages")) { HasCustomSources = _ => false };
        return new(new PackageService(runner, new Locator()), runner, new Locator(), local: Local(), vendor: vendor, websites: websites, disk: disk) { UseDiskReaders = false };
    }

    [Fact]
    public async Task TheListThenTheUpdatesThePcKnowsAtOnceThenTheLiveAnswerAndNoWingetProcessAtAll()
    {
        var runner = new Recording();
        var feed = new Feed("0.750.0.7502041");
        using var vendor = new VendorUpdateCheck(feed);
        var events = new List<string>();
        var installed = new Collect("installed", events); var updates = new Collect("updates", events);

        var final = await Service(runner, vendor).ReadAsync(Winget, installedReady: installed, updatesReady: updates);
        events.Add("final");

        Assert.Equal(["installed", "updates", "final"], events);
        Assert.Empty(runner.Commands);
        // The list comes first with no update information at all (the contract the page relies on to show it unverified).
        Assert.All(installed.Last!.Packages, x => Assert.Null(x.AvailableVersion));
        Assert.False(updates.Last!.LocalOnly);
        // Stage one: WinGet's own files and the index. Git is behind. Roblox is not shown the index's 1.6.3.172, a number from another scheme, because Roblox's own feed is the final word on it and has not been asked yet.
        Assert.Equal("2.60.0", Assert.Single(updates.Last.Packages, x => x.Id == "Git.Git").AvailableVersion);
        Assert.Null(Assert.Single(updates.Last.Packages, x => x.Id == "Roblox.Roblox").AvailableVersion);
        // Stage two: the live feed.
        Assert.Equal("0.750.0.7502041", Assert.Single(final.Packages, x => x.Id == "Roblox.Roblox").AvailableVersion);
        Assert.Equal("2.60.0", Assert.Single(final.Packages, x => x.Id == "Git.Git").AvailableVersion);
        Assert.Null(final.UpdateError);
    }

    [Fact]
    public async Task AFreshVendorAnswerIsShownInTheFirstStageAndARefreshAsksTheFeedAgain()
    {
        var cache = Path.Combine(folder, "vendor.json");
        var first = new Feed("0.750.0.7502041");
        using (var warm = new VendorUpdateCheck(first) { CachePath = cache }) await Service(new Recording(), warm).ReadAsync(Winget);
        Assert.Equal(1, first.Requests);

        var second = new Feed("0.760");
        using var vendor = new VendorUpdateCheck(second) { CachePath = cache };
        var stage = new Collect("updates", []);
        var final = await Service(new Recording(), vendor).ReadAsync(Winget, updatesReady: stage);

        // The answer the vendor gave a moment ago is in the first stage already, so the update can be acted on while the live feeds are asked.
        Assert.Equal("0.750.0.7502041", Assert.Single(stage.Last!.Packages, x => x.Id == "Roblox.Roblox").AvailableVersion);
        Assert.Equal(0, second.Requests);
        Assert.Equal("0.750.0.7502041", Assert.Single(final.Packages, x => x.Id == "Roblox.Roblox").AvailableVersion);

        var forced = await Service(new Recording(), vendor).ReadAsync(Winget, forceNetwork: true);
        Assert.Equal(1, second.Requests);
        Assert.Equal("0.760", Assert.Single(forced.Packages, x => x.Id == "Roblox.Roblox").AvailableVersion);
    }

    [Fact]
    public async Task WhenWingetsFilesCannotBeReadItsCommandLineIsAskedAsBefore()
    {
        var runner = new Recording();
        var disk = new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Path.Combine(folder, "Packages")) { HasCustomSources = _ => true };
        var updates = new Collect("updates", []);

        var final = await Service(runner, vendor: null, disk).ReadAsync(Winget, updatesReady: updates);

        Assert.Null(updates.Last);
        Assert.Contains(runner.Commands, x => x.StartsWith("list", StringComparison.Ordinal));
        Assert.Contains(runner.Commands, x => x.StartsWith("upgrade", StringComparison.Ordinal));
        Assert.NotEmpty(final.Packages);
    }

    [Fact]
    public async Task ReadingForTheVerificationOfAnActionStillAsksWingetItself()
    {
        var runner = new Recording();
        await Service(runner, vendor: null).ReadAsync(Winget, checkUpdates: false);
        Assert.Contains(runner.Commands, x => x.StartsWith("list", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.Commands, x => x.StartsWith("upgrade", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheWebsiteOfAPackageIsNeverWaitedForByTheCheckForUpdates()
    {
        var requests = 0;
        var handler = new CountingManifest(() => requests++);
        using var websites = new WingetWebsiteLookup(() => WingetCatalogIndex.Open(Index), handler);
        var service = Service(new Recording(), vendor: null, websites: websites);

        var final = await service.ReadAsync(Winget);
        Assert.Equal(0, requests);

        var found = await service.FindWebsitesAsync(final.Packages);
        Assert.True(requests > 0);
        Assert.NotNull(found);
    }

    [Fact]
    public async Task AnArpRangeUpdateSurvivesReconcileWhenThePackagesVersionNumberLooksSmallerThanWindowsVersion()
    {
        using (var db = SqliteDb.Create(Path.Combine(State, WingetDiskInventory.CommunitySource, "installed.db")))
            db.Execute("""
                INSERT INTO ids VALUES(3, 'Python.Launcher'); INSERT INTO names VALUES(3, 'Python Launcher'); INSERT INTO versions VALUES(3, '3.15.2');
                INSERT INTO manifest VALUES(3, 3, 3, 3);
                INSERT INTO productcodes VALUES(3, '{python-launcher}'); INSERT INTO productcodes_map VALUES(3, 3);
                """);
        using (var db = SqliteDb.Create(Index))
            db.Execute("INSERT INTO packages(id, name, latest_version, arp_min_version, arp_max_version) VALUES ('Python.Launcher', 'Python Launcher', '3.15.3', '3.15.3150.0', '3.15.3150.0');");

        var local = new LocalInventory(null, () => WingetCatalogIndex.Open(Index))
        {
            ScanPortable = false,
            Epic = null,
            ReadRegistry = () => ([new(null, null, "Python Launcher", "3.15.2150.0", Publisher: "Python Software Foundation", ProductCode: "{python-launcher}", ArpId: @"ARP\Machine\X64\{python-launcher}")], [])
        };
        var runner = new Recording();
        var disk = new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Path.Combine(folder, "Packages")) { HasCustomSources = _ => false };
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), local: local, disk: disk);
        var updates = new Collect("updates", []);

        var final = await service.ReadAsync(Winget, updatesReady: updates);

        Assert.Empty(runner.Commands);
        Assert.Equal("3.15.3", Assert.Single(updates.Last!.Packages, x => x.Id == "Python.Launcher").AvailableVersion);
        Assert.Equal("3.15.3", Assert.Single(final.Packages, x => x.Id == "Python.Launcher").AvailableVersion);
    }

    private sealed class CountingManifest(Action asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            asked();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
