using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>WinGet's installed packages and updates read from its own files: what is tracked, what the live version says, which update the index offers, pins, copies, and every reason to ask WinGet instead.</summary>
public sealed class WingetDiskInventoryTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-winget-disk-" + Guid.NewGuid().ToString("N"));
    private string State => Path.Combine(folder, "LocalState");
    private string CommunityDb => Path.Combine(State, WingetDiskInventory.CommunitySource, "installed.db");
    private string StoreDb => Path.Combine(State, "StoreEdgeFD", "installed.db");
    private string Index => Path.Combine(folder, "index.db");
    private string Portables => Path.Combine(folder, "Packages");

    public WingetDiskInventoryTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CommunityDb)!);
        Directory.CreateDirectory(Path.GetDirectoryName(StoreDb)!);
        Directory.CreateDirectory(Portables);
    }

    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    // ── Fixtures ───────────────────────────────────────────────────────────────────────────────────────

    private sealed record Tracked(string Id, string Name, string Version, string[]? Codes = null, string[]? Families = null);

    private static string Q(string text) => "'" + text.Replace("'", "''") + "'";

    /// <summary>A tracking database with WinGet's own table layout (the part this reader uses). Several packages may share an id: each is one row of <c>manifest</c>, as WinGet keeps old installs.</summary>
    private static void InstalledDatabase(string path, params Tracked[] packages)
    {
        File.Delete(path);
        using var db = SqliteDb.Create(path);
        db.Execute("""
            CREATE TABLE ids(rowid INTEGER PRIMARY KEY, id TEXT); CREATE TABLE names(rowid INTEGER PRIMARY KEY, name TEXT); CREATE TABLE versions(rowid INTEGER PRIMARY KEY, version TEXT);
            CREATE TABLE manifest(rowid INTEGER PRIMARY KEY, id INT64, name INT64, version INT64);
            CREATE TABLE productcodes(rowid INTEGER PRIMARY KEY, productcode TEXT); CREATE TABLE productcodes_map(manifest INT64, productcode INT64);
            CREATE TABLE pfns(rowid INTEGER PRIMARY KEY, pfn TEXT); CREATE TABLE pfns_map(manifest INT64, pfn INT64);
            """);
        var row = 0;
        foreach (var package in packages)
        {
            row++;
            db.Execute($"INSERT INTO ids VALUES({row}, {Q(package.Id)}); INSERT INTO names VALUES({row}, {Q(package.Name)}); INSERT INTO versions VALUES({row}, {Q(package.Version)});");
            db.Execute($"INSERT INTO manifest VALUES({row}, {row}, {row}, {row});");
            foreach (var code in package.Codes ?? []) db.Execute($"INSERT INTO productcodes(productcode) VALUES({Q(code)}); INSERT INTO productcodes_map VALUES({row}, last_insert_rowid());");
            foreach (var family in package.Families ?? []) db.Execute($"INSERT INTO pfns(pfn) VALUES({Q(family)}); INSERT INTO pfns_map VALUES({row}, last_insert_rowid());");
        }
    }

    private void IndexDatabase(params (string Id, string Latest, string? Min, string? Max)[] packages)
    {
        File.Delete(Index);
        using var db = SqliteDb.Create(Index);
        db.Execute("CREATE TABLE metadata(name TEXT, value TEXT); INSERT INTO metadata VALUES('majorVersion','2'); CREATE TABLE packages(id TEXT, name TEXT, moniker TEXT, latest_version TEXT, arp_min_version TEXT, arp_max_version TEXT);");
        foreach (var (id, latest, min, max) in packages)
            db.Execute($"INSERT INTO packages(id, name, latest_version, arp_min_version, arp_max_version) VALUES({Q(id)}, {Q(id)}, {Q(latest)}, {(min is null ? "NULL" : Q(min))}, {(max is null ? "NULL" : Q(max))});");
    }

    private void Pins(params (string Id, int Type, string? Version)[] pins)
    {
        using var db = SqliteDb.Create(Path.Combine(State, "pinning.db"));
        db.Execute("CREATE TABLE pin(package_id TEXT, source_id TEXT, type INT, version TEXT);");
        foreach (var (id, type, version) in pins) db.Execute($"INSERT INTO pin VALUES({Q(id)}, 'Microsoft.Winget.Source_8wekyb3d8bbwe', {type}, {(version is null ? "NULL" : Q(version))});");
    }

    private WingetDiskInventory Disk(IAppxInventory? appx = null) =>
        new(() => WingetCatalogIndex.Open(Index), appx, State, Portables) { HasCustomSources = _ => false, PolicyKeyExists = _ => false };

    private static ManagedPackage Arp(string key, string name, string version, string? productCode = null, string? catalogId = null, string scope = @"Machine\X64") =>
        new(ManagerKind.Winget, $@"ARP\{scope}\{key}", name, version, ProductCode: productCode, CatalogId: catalogId, VersionUnknown: version.Length == 0);

    private static ManagedPackage Msix(string name, string version, string family) =>
        new(ManagerKind.Winget, $@"MSIX\{name}_{version}_x64__{family.Split('_')[1]}", name, version, PackageFamilyName: family);

    // ── What is installed ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ATrackedProgramIsListedByWingetsIdWithTheVersionWindowsReportsNow()
    {
        InstalledDatabase(CommunityDb, new Tracked("Anysphere.Cursor", "Cursor", "3.33.34", ["{dadadada-adad-adad-adad-adadadadadad}}_is1"]), new Tracked("Git.Git", "Git", "2.50.0", ["git_is1"]));
        IndexDatabase(("Anysphere.Cursor", "3.33.34", null, null), ("Git.Git", "2.56.1", null, null));
        ManagedPackage[] local = [Arp("{DADADADA-ADAD-ADAD-ADAD-ADADADADADAD}}_is1", "Cursor (User)", "3.34.14", scope: @"User\X64"), Arp("Git_is1", "Git", "2.50.0"), Arp("Other", "Something Else", "1.0")];

        var read = Disk().Read(local)!;

        var cursor = Assert.Single(read.Installed, x => x.Id == "Anysphere.Cursor");
        Assert.Equal(("Cursor (User)", "3.34.14", "winget"), (cursor.Name, cursor.Version, cursor.Source));
        Assert.Equal(AppOrigin.Package, cursor.Origin);
        // A program that updated itself since WinGet installed it (Cursor, Chrome, VS Code) is not offered the update it already has; one that is behind is.
        var update = Assert.Single(read.Updates);
        Assert.Equal(("Git.Git", "2.50.0", "2.56.1"), (update.Id, update.Version, update.AvailableVersion));
        Assert.Equal(@"ARP\Machine\X64\Other", Assert.Single(read.Remaining).Id);
    }

    [Fact]
    public void ThePackagesCatalogVersionIsComparedThroughItsWindowsVersionRangeWhenItHasOne()
    {
        InstalledDatabase(CommunityDb, new Tracked("Python.Launcher", "Python Launcher", "3.15.2", ["{E81C7963-7B6A-4296-9368-C4CA4D78470A}"]));
        IndexDatabase(("Python.Launcher", "3.15.3", "3.15.3150.0", "3.15.3150.0"));
        ManagedPackage App(string version) => Arp("{E81C7963-7B6A-4296-9368-C4CA4D78470A}", "Python Launcher", version, productCode: "{E81C7963-7B6A-4296-9368-C4CA4D78470A}");

        // The installer writes 3.15.3150.0 for package version 3.15.3: 3.15.2150.0 is behind, and the package's own number never decides.
        Assert.Equal("3.15.3", Assert.Single(Disk().Read([App("3.15.2150.0")])!.Updates).AvailableVersion);
        Assert.Empty(Disk().Read([App("3.15.3150.0")])!.Updates);
        Assert.Empty(Disk().Read([App("3.16.0.0")])!.Updates);
        // Inside a range (the lowest and highest numbers the installer can write) is the newest too.
        IndexDatabase(("Python.Launcher", "3.15.3", "3.15.3000.0", "3.15.3150.0"));
        Assert.Empty(Disk().Read([App("3.15.3100.0")])!.Updates);
        Assert.Single(Disk().Read([App("3.15.2999.0")])!.Updates);
    }

    [Fact]
    public void APackageInstalledSeveralTimesIsOneRowWithItsCopiesAndIsJudgedByTheHighestOne()
    {
        InstalledDatabase(CommunityDb, new Tracked("Microsoft.VisualStudio.Community", "Visual Studio Community 2026", "18.11.3", ["5e9e934b"]));
        IndexDatabase(("Microsoft.VisualStudio.Community", "18.13.0", null, null));
        ManagedPackage[] local =
        [
            Arp("5e9e934b", "Visual Studio Community 2026", "18.11.3"),
            Arp("aaaa1111", "Visual Studio Community 2026", "18.13.0", catalogId: "Microsoft.VisualStudio.Community"),
            Arp("bbbb2222", "Visual Studio Community 2026", "18.12.1", catalogId: "microsoft.visualstudio.community")
        ];

        var read = Disk().Read(local)!;

        var row = Assert.Single(read.Installed);
        Assert.Equal(("Microsoft.VisualStudio.Community", "18.13.0"), (row.Id, row.Version));
        Assert.Equal(["18.11.3", "18.12.1", "18.13.0"], row.Copies!.Select(x => x.Version).Order().ToArray());
        Assert.Empty(read.Updates);
        Assert.Empty(read.Remaining);
    }

    [Fact]
    public void ALiveVisualStudioCopyStandsForThePackageNotALeftoverEntryOfAHigherVersion()
    {
        const string gone = @"C:\Program Files\Microsoft Visual Studio\18\Community", live = @"C:\Program Files\Microsoft Visual Studio\18\Insiders";
        InstalledDatabase(CommunityDb, new Tracked("Microsoft.VisualStudio.Community", "Visual Studio Community 2026", "18.11.3", ["5e9e934b"]));
        IndexDatabase(("Microsoft.VisualStudio.Community", "18.14.0", null, null));
        ManagedPackage[] local =
        [
            Arp("5e9e934b", "Visual Studio Community 2026", "18.13.0", catalogId: "Microsoft.VisualStudio.Community") with { InstallLocation = gone },
            Arp("aaaa1111", "Visual Studio Community 2026", "18.11.3", catalogId: "Microsoft.VisualStudio.Community") with { InstallLocation = live }
        ];
        var disk = new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Portables) { HasCustomSources = _ => false, PolicyKeyExists = _ => false, IsVisualStudioLeftover = app => app.InstallLocation == gone };

        var row = Assert.Single(disk.Read(local)!.Installed);

        Assert.Equal(("Microsoft.VisualStudio.Community", "18.11.3", live), (row.Id, row.Version, row.InstallLocation));
        Assert.Equal(["18.11.3", "18.13.0"], row.Copies!.Select(x => x.Version).Order().ToArray());
        // Nothing flagged: the highest version still wins, as before.
        var plain = new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Portables) { HasCustomSources = _ => false, PolicyKeyExists = _ => false, IsVisualStudioLeftover = _ => false };
        Assert.Equal("18.13.0", Assert.Single(plain.Read(local)!.Installed).Version);
    }

    [Fact]
    public void AnAppWhoseVersionWindowsDoesNotGiveIsOfferedTheNewestOneButAnOddVersionIsNot()
    {
        InstalledDatabase(CommunityDb, new Tracked("Roblox.Roblox", "Roblox", "0.700", ["roblox-player"]), new Tracked("Odd.Tool", "Odd", "1", ["odd"]));
        IndexDatabase(("Roblox.Roblox", "0.747", null, null), ("Odd.Tool", "2.0", null, null));

        var read = Disk().Read([Arp("roblox-player", "Roblox Player", ""), Arp("odd", "Odd", "Insiders [12504.191]")])!;

        var update = Assert.Single(read.Updates);
        Assert.Equal(("Roblox.Roblox", "0.747", true), (update.Id, update.AvailableVersion, update.VersionUnknown));
        Assert.True(Assert.Single(read.Installed, x => x.Id == "Roblox.Roblox").VersionUnknown);
    }

    [Fact]
    public void AStoreAppIsListedByItsStoreProductIdAndAStoreDesktopAppSendsTheCheckToWinget()
    {
        InstalledDatabase(StoreDb, new Tracked("9P1J8S7CCWWT", "Microsoft Clipchamp", "Unknown", Families: ["clipchamp.clipchamp_yxz26nhyzhsrt"]));
        InstalledDatabase(CommunityDb);
        IndexDatabase();
        var clipchamp = Msix("Clipchamp.Clipchamp", "4.7.10220.0", "Clipchamp.Clipchamp_yxz26nhyzhsrt");

        var row = Assert.Single(Disk().Read([clipchamp])!.Installed);
        Assert.Equal(("9P1J8S7CCWWT", "msstore", "4.7.10220.0"), (row.Id, row.Source, row.Version));

        InstalledDatabase(StoreDb, new Tracked("XPDBZ4MPRKNN30", "Opera GX", "1", ["opera gx"]));
        Assert.Null(Disk().Read([Arp("opera gx", "Opera GX", "136.0")]));
        // The same desktop app is not installed on this PC: nothing to check.
        Assert.NotNull(Disk().Read([Arp("something", "Something", "1.0")]));
    }

    [Fact]
    public void AWingetPortablePackageWithNoEntryInWindowsListIsFoundInItsFolderAtTheHighestTrackedVersion()
    {
        InstalledDatabase(CommunityDb, new Tracked("Vendor.Tool", "Tool", "1.0"), new Tracked("Vendor.Tool", "Tool", "1.5"), new Tracked("Gone.Tool", "Gone", "3.0"));
        IndexDatabase(("Vendor.Tool", "1.5", null, null));
        Directory.CreateDirectory(Path.Combine(Portables, "Vendor.Tool_" + WingetDiskInventory.CommunitySource));

        var read = Disk().Read([Arp("x", "Unrelated", "1")])!;

        var tool = Assert.Single(read.Installed);
        Assert.Equal(("Vendor.Tool", "1.5"), (tool.Id, tool.Version));
        Assert.EndsWith("Vendor.Tool_" + WingetDiskInventory.CommunitySource, tool.InstallLocation);
        Assert.Empty(read.Updates);
    }

    // ── Pins ───────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void APinHoldsAPackageAndAGatingPinOnlyLetsVersionsThatFitThrough()
    {
        InstalledDatabase(CommunityDb, new Tracked("Held.Tool", "Held", "1.0", ["held"]), new Tracked("Gated.Tool", "Gated", "1.0", ["gated"]), new Tracked("Free.Tool", "Free", "1.0", ["free"]));
        IndexDatabase(("Held.Tool", "2.0", null, null), ("Gated.Tool", "2.0", null, null), ("Free.Tool", "2.0", null, null));
        Pins(("Held.Tool", 3, null), ("Gated.Tool", 4, "1.*"));
        ManagedPackage[] local = [Arp("held", "Held", "1.0"), Arp("gated", "Gated", "1.0"), Arp("free", "Free", "1.0")];

        var read = Disk().Read(local)!;

        Assert.True(Assert.Single(read.Installed, x => x.Id == "Held.Tool").Held);
        Assert.False(Assert.Single(read.Installed, x => x.Id == "Gated.Tool").Held);
        Assert.Equal(["Free.Tool"], read.Updates.Select(x => x.Id).ToArray());

        IndexDatabase(("Gated.Tool", "1.9", null, null));
        Assert.Equal("1.9", Assert.Single(Disk().Read(local)!.Updates).AvailableVersion);
        Assert.True(WingetDiskInventory.FitsGate("1.2.*", "1.2.7"));
        Assert.False(WingetDiskInventory.FitsGate("1.2.*", "1.3.0"));
        Assert.True(WingetDiskInventory.FitsGate("1.2", "1.2.0"));
    }

    [Fact]
    public void APinDatabaseThatCannotBeReadSendsTheCheckToWinget()
    {
        InstalledDatabase(CommunityDb);
        IndexDatabase();
        File.WriteAllText(Path.Combine(State, "pinning.db"), "not a database");
        Assert.Null(Disk().Read([Arp("x", "X", "1")]));
    }

    // ── Reasons to ask WinGet instead ──────────────────────────────────────────────────────────────────

    [Fact]
    public void AnythingButPlainCommunityAndStoreSourcesIsLeftToWingetsCommandLine()
    {
        InstalledDatabase(CommunityDb);
        IndexDatabase();
        ManagedPackage[] local = [Arp("x", "X", "1")];
        Assert.NotNull(Disk().Read(local));

        Assert.Null(new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Portables) { HasCustomSources = _ => true }.Read(local));
        Assert.Null(new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Portables) { HasCustomSources = _ => false, Enabled = false }.Read(local));
        // The built-in test for a custom source: a policy key, a folder or a source list WinGet's state holds besides its own.
        var real = new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Portables) { PolicyKeyExists = _ => false };
        Assert.NotNull(real.Read(local));
        Directory.CreateDirectory(Path.Combine(State, "DiagOutputDir"));
        Directory.CreateDirectory(Path.Combine(State, "Settings"));
        Assert.NotNull(real.Read(local));
        Directory.CreateDirectory(Path.Combine(State, "MyPrivateSource_abc"));
        Assert.Null(real.Read(local));
        Directory.Delete(Path.Combine(State, "MyPrivateSource_abc"));
        File.WriteAllText(Path.Combine(State, "Settings", "user_sources"), "Sources: []");
        Assert.Null(real.Read(local));
        File.Delete(Path.Combine(State, "Settings", "user_sources"));
        Assert.Null(new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Portables) { PolicyKeyExists = key => key.EndsWith("AdditionalSources", StringComparison.Ordinal) }.Read(local));
        Assert.Null(new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, State, Portables) { PolicyKeyExists = key => key.EndsWith("AllowedSources", StringComparison.Ordinal) }.Read(local));
    }

    [Fact]
    public void ADamagedOrMissingFileSendsTheCheckToWingetNeverAnEmptyList()
    {
        InstalledDatabase(CommunityDb);
        IndexDatabase();
        ManagedPackage[] local = [Arp("x", "X", "1")];

        File.WriteAllText(Index, "corrupt");
        Assert.Null(Disk().Read(local));
        IndexDatabase();
        Assert.NotNull(Disk().Read(local));

        File.WriteAllText(CommunityDb, "not a database");
        Assert.Null(Disk().Read(local));
        // A tracking database whose tables are not what is expected is not guessed at.
        File.Delete(CommunityDb);
        using (var db = SqliteDb.Create(CommunityDb)) db.Execute("CREATE TABLE other(a TEXT)");
        Assert.Null(Disk().Read(local));
        File.Delete(CommunityDb);
        Assert.NotNull(Disk().Read(local));

        Assert.Null(new WingetDiskInventory(() => WingetCatalogIndex.Open(Index), null, Path.Combine(folder, "no-state"), Portables) { HasCustomSources = _ => false }.Read(local));
    }

    [Fact]
    public void NoDatabaseIsKeptOpenAfterARead()
    {
        InstalledDatabase(CommunityDb, new Tracked("Git.Git", "Git", "2.0", ["git_is1"]));
        InstalledDatabase(StoreDb);
        IndexDatabase(("Git.Git", "3.0", null, null));
        Pins(("Git.Git", 2, null));
        Assert.NotNull(Disk().Read([Arp("git_is1", "Git", "2.0")]));

        // WinGet replaces and rewrites these files: an open handle would be in its way.
        File.Delete(CommunityDb); File.Delete(StoreDb); File.Delete(Path.Combine(State, "pinning.db")); File.Delete(Index);
    }
}
