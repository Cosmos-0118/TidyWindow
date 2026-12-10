using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Install page's Microsoft Store source, how a Store app is installed, and how an app that is already installed is recognized however it got there.</summary>
public sealed class StoreSearchAndInstalledTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-store-" + Guid.NewGuid().ToString("N"));

    public StoreSearchAndInstalledTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private static ManagerStatus Ready(ManagerKind kind, string? executable = null) => new(ManagerDefinition.All.Single(x => x.Kind == kind), ManagerHealth.Ready, "1.0", executable ?? kind + ".exe", "Ready");

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => manager + ".exe";
        public string PowerShell => "powershell.exe";
    }

    private sealed class Runner(Func<CommandSpec, Task<CommandResult>> handler) : ICommandRunner
    {
        public Runner(Func<CommandSpec, CommandResult> handler) : this(command => Task.FromResult(handler(command))) { }
        /// <summary>A runner that fails the test when it is asked to run anything.</summary>
        public static Runner Forbidden(string why) => new((Func<CommandSpec, CommandResult>)(_ => throw new InvalidOperationException(why)));
        public List<CommandSpec> Commands { get; } = [];
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) { lock (Commands) Commands.Add(command); return handler(command); }
    }

    // WinGet's own output for `winget search --source msstore`: the Store lists no version.
    private const string StoreTable = "Name                                       Id             Version\n-------------------------------------------------------------------\nWhatsApp                                   9NKSQGP7F2NH   Unknown\nTranslucentTB - Taskbar Customization Tool 9PF4KZ2VN4W9   Unknown\nBlip                                       XP9KHM4BK9FZ7Q\n";

    // ---- reading the Store's answer ----

    [Fact]
    public void AStoreRowKeepsItsSourceItsProductIdAndHasNoVersionToRequire()
    {
        var found = PackageOutputParser.Parse(ManagerKind.Winget, StoreTable, source: "msstore");
        Assert.Equal(["9NKSQGP7F2NH", "9PF4KZ2VN4W9", "XP9KHM4BK9FZ7Q"], found.Select(x => x.Id).ToArray());
        Assert.All(found, x => Assert.Equal("msstore", x.Source));
        Assert.Equal("WhatsApp", found[0].Name);
        Assert.Equal("TranslucentTB - Taskbar Customization Tool", found[1].Name);
        Assert.All(found, x => Assert.True(PackageOutputParser.IsSafeId(x.Id)));
        // The same table read as WinGet's own catalog needs a version, as it always did.
        Assert.DoesNotContain(PackageOutputParser.Parse(ManagerKind.Winget, StoreTable), x => x.Id == "XP9KHM4BK9FZ7Q");
    }

    [Fact]
    public void ARowThatNamesItsSourceKeepsIt()
    {
        const string table = "Name     Id           Version Source\n-------------------------------------\nWhatsApp 9NKSQGP7F2NH Unknown msstore\nGit      Git.Git      2.57.0  winget\n";
        var found = PackageOutputParser.Parse(ManagerKind.Winget, table);
        Assert.Equal([("9NKSQGP7F2NH", "msstore"), ("Git.Git", "winget")], found.Select(x => (x.Id, x.Source)).ToArray());
        // WinGet's own Match column is not a source.
        var matched = PackageOutputParser.Parse(ManagerKind.Winget, "Name Id Version Match\n--------------------------------\nGit Git.Git 2.57.0 Moniker: git\n");
        Assert.Equal("winget", Assert.Single(matched).Source);
    }

    [Fact]
    public void AStoreSourceShowsAsTheMicrosoftStoreAndANormalOneAsItsManager()
    {
        Assert.Equal("Microsoft Store", new Package(ManagerKind.Winget, "9NKSQGP7F2NH", "WhatsApp", "", "msstore").SourceName);
        Assert.Equal("Microsoft Store", new Package(ManagerKind.Winget, "9NKSQGP7F2NH", "WhatsApp", "", "MSSTORE").SourceName);
        Assert.Equal("WinGet", new Package(ManagerKind.Winget, "Git.Git", "Git", "1", "winget").SourceName);
        Assert.Equal("Chocolatey", new Package(ManagerKind.Chocolatey, "git", "git", "1", "chocolatey").SourceName);
        Assert.Equal("Scoop", new Package(ManagerKind.Scoop, "main/git", "git", "1", "main").SourceName);
    }

    // ---- searching the Store through WinGet ----

    [Fact]
    public async Task TheStoreIsSearchedThroughWingetsMsstoreSource()
    {
        var runner = new Runner(_ => new CommandResult(0, StoreTable, ""));
        var service = new PackageService(runner, new Locator());
        var result = await service.SearchStoreAsync(Ready(ManagerKind.Winget), "whatsapp");
        Assert.Null(result.Error);
        Assert.Equal("Microsoft Store", result.Label);
        Assert.Equal(ManagerKind.Winget, result.Manager);
        Assert.Equal(3, result.Packages.Count);
        Assert.All(result.Packages, x => Assert.Equal(("msstore", ManagerKind.Winget), (x.Source, x.Manager)));
        var command = Assert.Single(runner.Commands);
        Assert.Equal(["search", "--query", "whatsapp", "--source", "msstore", "--count", "30", "--accept-source-agreements", "--disable-interactivity"], command.Arguments.ToArray());
    }

    [Fact]
    public void TheStoreAndTheCatalogAreDistinctSourcesEvenForTheSameApp()
    {
        var store = new Package(ManagerKind.Winget, "9NCBCSZSJRSB", "Spotify - Music and Podcasts", "", "msstore");
        var catalog = new Package(ManagerKind.Winget, "Spotify.Spotify", "Spotify", "1.3", "winget");
        Assert.NotEqual(store.Key, catalog.Key);
        var ranked = PackageRanker.Rank([store, catalog, store], "spotify");
        Assert.Equal(2, ranked.Count);
    }

    [Fact]
    public async Task NoStoreMatchesIsAnEmptyAnswerAndAFailureIsAnErrorNamedAfterTheStore()
    {
        var none = new PackageService(new Runner(_ => new CommandResult(unchecked((int)0x8A150014), "No package found matching input criteria.", "")), new Locator());
        var empty = await none.SearchStoreAsync(Ready(ManagerKind.Winget), "zzzzzz");
        Assert.Null(empty.Error);
        Assert.Empty(empty.Packages);

        var failing = new PackageService(new Runner(_ => new CommandResult(unchecked((int)0x8A15000F), "", "Failed when searching source: msstore")), new Locator());
        var failed = await failing.SearchStoreAsync(Ready(ManagerKind.Winget), "whatsapp");
        Assert.Contains("msstore", failed.Error);
        Assert.Equal("Microsoft Store", failed.Label);
        Assert.Empty(failed.Packages);

        var thrown = await new PackageService(Runner.Forbidden("boom"), new Locator()).SearchStoreAsync(Ready(ManagerKind.Winget), "whatsapp");
        Assert.Equal("boom", thrown.Error);
    }

    [Fact]
    public async Task OnlyAReadyWingetIsAskedAndTheQueryIsCheckedLikeAnyOther()
    {
        var runner = new Runner(_ => new CommandResult(0, StoreTable, ""));
        var service = new PackageService(runner, new Locator());
        var choco = await service.SearchStoreAsync(Ready(ManagerKind.Chocolatey), "whatsapp");
        Assert.NotNull(choco.Error);
        var missing = await service.SearchStoreAsync(Ready(ManagerKind.Winget) with { Health = ManagerHealth.Missing, Executable = null }, "whatsapp");
        Assert.NotNull(missing.Error);
        Assert.Empty(runner.Commands);
        await Assert.ThrowsAsync<ArgumentException>(() => service.SearchStoreAsync(Ready(ManagerKind.Winget), "x"));
    }

    [Fact]
    public async Task WingetsCommandLineReadsAreTakenOneAtATime()
    {
        // The catalog's fallback and the Store search both read WinGet's database: two at once can see it half-written.
        var running = 0; var worst = 0;
        var runner = new Runner(async _ =>
        {
            worst = Math.Max(worst, Interlocked.Increment(ref running));
            await Task.Delay(40);
            Interlocked.Decrement(ref running);
            return new CommandResult(0, StoreTable, "");
        });
        var service = new PackageService(runner, new Locator());
        await Task.WhenAll(service.SearchStoreAsync(Ready(ManagerKind.Winget), "whatsapp"), service.SearchAsync(Ready(ManagerKind.Winget), "whatsapp"), service.SearchStoreAsync(Ready(ManagerKind.Winget), "netflix"));
        Assert.Equal(1, worst);
    }

    // ---- installing ----

    [Fact]
    public void AStoreAppIsInstalledFromTheMsstoreSourceByItsProductId()
    {
        var service = new PackageService(new Runner(_ => new CommandResult(0, "", "")), new Locator());
        var whatsapp = new Package(ManagerKind.Winget, "9NKSQGP7F2NH", "WhatsApp", "", "msstore");
        var command = service.InstallCommand(Ready(ManagerKind.Winget), whatsapp);
        Assert.Equal(["install", "--id", "9NKSQGP7F2NH", "--exact", "--source", "msstore", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"], command.Arguments.ToArray());
        Assert.False(command.Elevate);
        Assert.Equal([.. command.Arguments, "--interactive"], service.InstallCommand(Ready(ManagerKind.Winget), whatsapp, interactive: true).Arguments.ToArray());
        Assert.Equal("winget install --id 9NKSQGP7F2NH --exact --source msstore --accept-package-agreements --accept-source-agreements --disable-interactivity", PackageService.DisplayInstallCommand(whatsapp));
        // The source is case-insensitive, and the Store's longer desktop product ids are as safe as the short ones.
        Assert.Contains("msstore", service.InstallCommand(Ready(ManagerKind.Winget), new(ManagerKind.Winget, "XP9KHM4BK9FZ7Q", "Blip", "", "MsStore")).Arguments);
    }

    [Fact]
    public void ACatalogPackageIsStillInstalledFromWingetsOwnSource()
    {
        var service = new PackageService(new Runner(_ => new CommandResult(0, "", "")), new Locator());
        var git = new Package(ManagerKind.Winget, "Git.Git", "Git", "2.57.0", "winget");
        Assert.Equal(["install", "--id", "Git.Git", "--exact", "--source", "winget", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"], service.InstallCommand(Ready(ManagerKind.Winget), git).Arguments.ToArray());
        // A starter app has no version and no source named: it is WinGet's own.
        Assert.Contains("winget", service.InstallCommand(Ready(ManagerKind.Winget), git with { Source = "" }).Arguments);
        Assert.Contains("--source=https://community.chocolatey.org/api/v2/", service.InstallCommand(Ready(ManagerKind.Chocolatey), new(ManagerKind.Chocolatey, "git", "git", "1", "chocolatey")).Arguments);
    }

    // ---- knowing what is installed, fast ----

    [Fact]
    public void AnAppIsFoundByTheCatalogPackageItWasProvenToBe()
    {
        // Chrome installed by hand has no WinGet identity of its own; the catalog proved it is Google.Chrome.
        var installed = new InstalledApp(ManagerKind.Winget, @"ARP\Machine\X64\Google Chrome", "Google Chrome", "158.0", CatalogId: "Google.Chrome");
        var inventory = new InstalledInventory([installed]);
        Assert.Same(installed, inventory.Find(new Package(ManagerKind.Winget, "Google.Chrome", "Chrome Browser", "", "winget")));
        Assert.Same(installed, inventory.Find(new Package(ManagerKind.Winget, "google.chrome", "Something Else Entirely", "", "winget")));
        // Another manager's package of the same id is not that program; neither is a different catalog id.
        Assert.Null(inventory.Find(new Package(ManagerKind.Chocolatey, "Google.Chrome", "Chrome Browser", "1", "chocolatey")));
        Assert.Null(inventory.Find(new Package(ManagerKind.Winget, "Google.Chrome.Beta", "Chrome Browser Beta", "", "winget")));
    }

    [Fact]
    public void AStoreAppIsFoundByItsProductIdOrItsFamilyName()
    {
        var byProduct = new InstalledApp(ManagerKind.Winget, @"MSIX\5319275A.WhatsAppDesktop_2.2600.1.0_x64__cv1g1gvanyjgm", "WhatsApp", "2.2600.1.0", StoreProductId: "9NKSQGP7F2NH");
        var byFamily = new InstalledApp(ManagerKind.Winget, @"MSIX\SomeApp_1.0.0.0_x64__abc", "Their App", "1.0", PackageFamilyName: "SomeApp_abc");
        var inventory = new InstalledInventory([byProduct, byFamily]);
        Assert.Same(byProduct, inventory.Find(new Package(ManagerKind.Winget, "9NKSQGP7F2NH", "A different title", "", "msstore")));
        Assert.Same(byFamily, inventory.Find(new Package(ManagerKind.Winget, "SomeApp_abc", "Unrelated", "", "winget")));
        Assert.Null(inventory.Find(new Package(ManagerKind.Winget, "9NBLGGH516XP", "EarTrumpet", "", "msstore")));
    }

    [Fact]
    public void AnExactIdStillWinsOverAnAliasAndNamesStillMatchExactly()
    {
        var exact = new InstalledApp(ManagerKind.Winget, "Git.Git", "Git", "2.56");
        var alias = new InstalledApp(ManagerKind.Winget, @"ARP\Machine\X64\Other", "Another Program", "1", CatalogId: "Git.Git");
        Assert.Same(exact, new InstalledInventory([alias, exact]).Find(new Package(ManagerKind.Winget, "Git.Git", "Git", "", "winget")));
        // "Git" is not "GitHub", with or without aliases.
        Assert.Null(new InstalledInventory([new InstalledApp(null, null, "GitHub Desktop", "3")]).Find(new Package(ManagerKind.Winget, "Git.Git", "Git", "", "winget")));
    }

    private static string ScoopApp(string root, string name, string version)
    {
        var current = Path.Combine(root, "apps", name, "current");
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(current, "manifest.json"), $"{{\"version\":\"{version}\"}}");
        File.WriteAllText(Path.Combine(current, "install.json"), "{\"bucket\":\"main\"}");
        return Path.Combine(root, "shims", "scoop.exe");
    }

    [Fact]
    public async Task ScoopAndChocolateyAreReadFromDiskWithoutStartingThem()
    {
        var scoop = Path.Combine(folder, "scoop");
        var scoopExe = ScoopApp(scoop, "git", "2.50.0");
        Directory.CreateDirectory(Path.Combine(scoop, "shims"));
        var choco = Path.Combine(folder, "choco");
        Directory.CreateDirectory(Path.Combine(choco, "bin"));
        Directory.CreateDirectory(Path.Combine(choco, "lib", "7zip"));
        File.WriteAllText(Path.Combine(choco, "lib", "7zip", "7zip.nuspec"), "<package><metadata><id>7zip</id><version>26.1.0</version></metadata></package>");
        var runner = Runner.Forbidden("No command line should be needed.");
        var service = new PackageService(runner, new Locator()) { ScoopGlobal = null };

        var inventory = await service.GetInstalledAsync([Ready(ManagerKind.Scoop, scoopExe), Ready(ManagerKind.Chocolatey, Path.Combine(choco, "bin", "choco.exe"))]);

        Assert.Empty(runner.Commands);
        Assert.DoesNotContain(inventory.Errors, x => x.Contains("Scoop") || x.Contains("Chocolatey"));
        // Scoop's own search names a package by its bucket (main/git); the installed list on disk knows the bucket too, so the id matches whatever the app is called.
        Assert.Equal("2.50.0", inventory.Find(new Package(ManagerKind.Scoop, "main/git", "Some other title", "2.51", "main"))!.Version);
        Assert.Equal("26.1.0", inventory.Find(new Package(ManagerKind.Chocolatey, "7zip", "7zip", "26.2", "chocolatey"))!.Version);
    }

    [Fact]
    public async Task ScoopAndChocolateyWithNoReadableFilesAreAskedThroughTheirCommandLines()
    {
        var runner = new Runner(command => new CommandResult(0, command.FileName.Contains("choco") ? "git|2.50.0\n" : "", ""));
        var service = new PackageService(runner, new Locator());
        var inventory = await service.GetInstalledAsync([Ready(ManagerKind.Chocolatey, "choco.exe")]);
        Assert.Equal("2.50.0", inventory.Find(new Package(ManagerKind.Chocolatey, "git", "git", "2.51", "chocolatey"))!.Version);
        Assert.NotEmpty(runner.Commands);
        // Turned off, the files are not trusted at all.
        var scoop = Path.Combine(folder, "scoop2");
        var exe = ScoopApp(scoop, "git", "2.50.0");
        var asked = new Runner(_ => new CommandResult(1, "There aren't any apps installed.", ""));
        await new PackageService(asked, new Locator()) { UseDiskReaders = false, ScoopGlobal = null }.GetInstalledAsync([Ready(ManagerKind.Scoop, exe)]);
        Assert.NotEmpty(asked.Commands);
    }

    [Fact]
    public async Task AnAppInstalledOutsideAnyManagerIsRecognizedByTheCatalogPackageItIs()
    {
        var path = Path.Combine(folder, "index.db");
        using (var db = SqliteDb.Create(path))
            db.Execute("""
                CREATE TABLE metadata(name TEXT, value TEXT); INSERT INTO metadata VALUES('majorVersion','2');
                CREATE TABLE packages(id TEXT, name TEXT, moniker TEXT, latest_version TEXT, arp_min_version TEXT, arp_max_version TEXT);
                INSERT INTO packages(id,name,latest_version) VALUES ('Google.Chrome','Google Chrome','158.0');
                CREATE TABLE norm_names2(norm_name TEXT, package INTEGER); INSERT INTO norm_names2 VALUES('googlechrome',1);
                CREATE TABLE norm_publishers2(norm_publisher TEXT, package INTEGER); INSERT INTO norm_publishers2 VALUES('google',1);
                CREATE TABLE productcodes2(productcode TEXT, package INTEGER); CREATE TABLE upgradecodes2(upgradecode TEXT, package INTEGER); CREATE TABLE pfns2(pfn TEXT, package INTEGER);
                """);
        var registry = new InstalledApp(null, null, "Google Chrome", "157.0", Publisher: "Google LLC", ArpId: @"ARP\Machine\X64\Google Chrome");
        var local = new LocalInventory(null, () => WingetCatalogIndex.Open(path), new PortableAppScanner { LocalAppData = Path.Combine(folder, "none"), StartMenuFolders = [] })
        { ReadRegistry = () => ([registry], []), Epic = null };
        var service = new PackageService(Runner.Forbidden("No manager is asked."), new Locator(), local: local);

        var inventory = await service.GetInstalledAsync([]);

        // A search result named differently from the program's own display name is still the installed app, by the id the catalog proved.
        var found = inventory.Find(new Package(ManagerKind.Winget, "Google.Chrome", "Chrome Web Browser", "", "winget"));
        Assert.NotNull(found);
        Assert.Equal("157.0", found.Version);
        Assert.Null(inventory.Find(new Package(ManagerKind.Winget, "Brave.Brave", "Brave", "", "winget")));
    }

    [Fact]
    public async Task WhatNeedsNoWingetIsReportedBeforeWingetsOwnListArrives()
    {
        var release = new TaskCompletionSource();
        var early = new TaskCompletionSource<InstalledInventory>();
        var runner = new Runner(async command =>
        {
            await release.Task;
            return new CommandResult(0, "Name Id      Version Source\n-----------------------------\nGit  Git.Git 2.56.0  winget\n", "");
        });
        var scoop = Path.Combine(folder, "scoop");
        var scoopExe = ScoopApp(scoop, "git", "2.50.0");
        // Windows' own list is stubbed empty: the real one scans this machine's registry, Store apps and launchers, which on a cold CI runner can outlast the wait below.
        var local = new LocalInventory(null, () => WingetCatalogIndex.Empty, new PortableAppScanner { LocalAppData = Path.Combine(folder, "none"), StartMenuFolders = [] })
        { ReadRegistry = () => ([], []), Epic = null, ScanPortable = false };
        var service = new PackageService(runner, new Locator(), local: local) { ScoopGlobal = null };
        var pending = service.GetInstalledAsync([Ready(ManagerKind.Winget), Ready(ManagerKind.Scoop, scoopExe)], early: new Progress<InstalledInventory>(value => early.TrySetResult(value)));

        var first = await early.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pending.IsCompleted);
        Assert.NotNull(first.Find(new Package(ManagerKind.Scoop, "main/git", "Some other title", "", "main")));
        Assert.Null(first.Find(new Package(ManagerKind.Winget, "Git.Git", "Git Again", "", "winget")));

        release.SetResult();
        var final = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(final.Find(new Package(ManagerKind.Winget, "Git.Git", "Git Again", "", "winget")));
        Assert.NotNull(final.Find(new Package(ManagerKind.Scoop, "main/git", "Some other title", "", "main")));
    }
}
