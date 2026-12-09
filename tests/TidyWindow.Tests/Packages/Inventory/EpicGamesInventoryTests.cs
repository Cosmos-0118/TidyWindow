using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Epic Games Launcher keeps each installed game as a small <c>.item</c> manifest and registers nothing in Windows' uninstall list, so the Installed page reads them itself.</summary>
public sealed class EpicGamesInventoryTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-epic-" + Guid.NewGuid().ToString("N"));
    private string Manifests => Path.Combine(folder, "Manifests");
    private string Games => Path.Combine(folder, "Games");

    public EpicGamesInventoryTests() { Directory.CreateDirectory(Manifests); Directory.CreateDirectory(Games); }
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private string Game(string name)
    {
        var path = Path.Combine(Games, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private void Item(string file, string appName, string displayName, string location, string? main = null, bool incomplete = false, string version = "1.2.3")
    {
        var json = $$"""
            {
              "FormatVersion": 0,
              "bIsIncompleteInstall": {{(incomplete ? "true" : "false")}},
              "AppVersionString": "{{version}}",
              "LaunchExecutable": "Game.exe",
              "InstallLocation": "{{location.Replace("\\", "\\\\")}}",
              "DisplayName": "{{displayName}}",
              "AppName": "{{appName}}",
              "CatalogItemId": "0123456789abcdef",
              "MainGameAppName": "{{main ?? appName}}"
            }
            """;
        File.WriteAllText(Path.Combine(Manifests, file), json);
    }

    private EpicGamesInventory Inventory() => new() { ManifestFolder = Manifests };

    [Fact]
    public void AGameManifestIsReadAsAnInstalledGameWithAStableId()
    {
        Item("A1.item", "Fortnite", "Fortnite", Game("Fortnite"), version: "29.10");
        var game = Assert.Single(Inventory().Read());
        Assert.Equal(("Fortnite", "Fortnite", "29.10", Game("Fortnite")), (game.AppName, game.Name, game.Version, game.Folder));
        Assert.Equal(@"EPIC\Fortnite", game.Id);
        Assert.True(PackageOutputParser.IsWindowsId(game.Id));
        Assert.True(PackageOutputParser.IsSafeInstalledId(game.Id));
    }

    [Fact]
    public void AnUnfinishedInstallIsNotAnInstalledGame()
    {
        Item("A1.item", "Half", "Half Done", Game("Half"), incomplete: true);
        Item("A2.item", "Whole", "Whole Game", Game("Whole"));
        Assert.Equal(["Whole"], Inventory().Read().Select(x => x.AppName).ToArray());
    }

    [Fact]
    public void AnAddOnBelongsToItsGameAndIsNotListedItself()
    {
        Item("A1.item", "Base", "Base Game", Game("Base"));
        Item("A2.item", "BaseDLC", "Base Game: Expansion", Game("Base"), main: "Base");
        Assert.Equal(["Base"], Inventory().Read().Select(x => x.AppName).ToArray());
    }

    [Fact]
    public void AGameWhoseFolderIsGoneIsNotListed()
    {
        Item("A1.item", "Gone", "Gone Game", Path.Combine(Games, "Deleted"));
        Item("A2.item", "Here", "Here Game", Game("Here"));
        Assert.Equal(["Here"], Inventory().Read().Select(x => x.AppName).ToArray());
        // A folder that is not a full path is never trusted either.
        Item("A3.item", "Relative", "Relative", @"Games\Relative");
        Assert.DoesNotContain(Inventory().Read(), x => x.AppName == "Relative");
    }

    [Fact]
    public void MalformedUnreadableAndForeignFilesAreIgnored()
    {
        File.WriteAllText(Path.Combine(Manifests, "bad.item"), "{ not json");
        File.WriteAllText(Path.Combine(Manifests, "array.item"), "[1,2,3]");
        File.WriteAllText(Path.Combine(Manifests, "empty.item"), "");
        File.WriteAllText(Path.Combine(Manifests, "noname.item"), "{\"AppName\":\"X\"}");
        File.WriteAllText(Path.Combine(Manifests, "other.json"), "{\"AppName\":\"Y\",\"DisplayName\":\"Y\",\"InstallLocation\":\"" + Game("Y").Replace("\\", "\\\\") + "\"}");
        File.WriteAllText(Path.Combine(Manifests, "wrongtype.item"), "{\"AppName\":5,\"DisplayName\":true,\"InstallLocation\":null}");
        Item("good.item", "Good", "Good Game", Game("Good"));
        Assert.Equal(["Good"], Inventory().Read().Select(x => x.AppName).ToArray());
    }

    [Fact]
    public void NoLauncherMeansNoGamesAndNoError() =>
        Assert.Empty(new EpicGamesInventory { ManifestFolder = Path.Combine(folder, "NoSuchFolder") }.Read());

    [Fact]
    public void TheSameGameInTwoManifestsIsListedOnceAndTheListIsInNameOrder()
    {
        Item("A.item", "Zed", "Zed Game", Game("Zed"));
        Item("B.item", "Alpha", "alpha game", Game("Alpha"));
        Item("C.item", "Alpha", "alpha game copy", Game("Alpha"));
        Assert.Equal(["Alpha", "Zed"], Inventory().Read().Select(x => x.AppName).ToArray());
    }

    [Theory]
    [InlineData("Fortnite", @"EPIC\Fortnite")]
    [InlineData("a1b2c3d4e5f6", @"EPIC\a1b2c3d4e5f6")]
    [InlineData("Game: The \"Sequel\" <2>", @"EPIC\Game_ The _Sequel_ _2_")]
    public void AnAppNameBecomesAnIdWindowsIdsAccept(string appName, string expected)
    {
        var id = new EpicGame(appName, appName, "1", @"C:\Games\x").Id;
        Assert.Equal(expected, id);
        Assert.True(PackageOutputParser.IsWindowsId(id));
    }

    [Theory]
    [InlineData(@"EPIC\Fortnite")]
    [InlineData(@"epic\Fortnite")]
    public void TheLauncherUpdatesWhatItInstalled(string id) => Assert.Equal("Epic Games Launcher", LauncherGames.UpdatedBy(id));

    [Theory]
    [InlineData(@"EPIC\")]
    [InlineData("EPICENTER")]
    [InlineData(@"ARP\Machine\X64\Epic Games Launcher")]
    public void TheLauncherItselfAndLookAlikesAreNotEpicGames(string id) => Assert.Null(LauncherGames.UpdatedBy(id));

    [Fact]
    public void AnEpicGameIsLikeAPortableAppItHasNoUninstallerAndNoPackageManagerUpdate()
    {
        var game = new ManagedPackage(ManagerKind.Winget, @"EPIC\Fortnite", "Fortnite", "1.0", InstallLocation: @"C:\Games\Fortnite");
        Assert.Equal(AppOrigin.Portable, game.Origin);
        Assert.False(game.Updatable);
        Assert.False(game.CanQueueUpdate);

        var manager = new ManagerStatus(ManagerDefinition.All[0], ManagerHealth.Ready, "1.0", @"C:\winget.exe", "");
        var service = new InstallationService(new PackageService(new NoRunner(), new NoLocator()), new NoRunner(), new NoLocator());
        var error = Assert.Throws<InvalidOperationException>(() => service.ActionCommand(manager, game, PackageAction.Uninstall));
        Assert.Contains("Epic Games Launcher", error.Message);
        Assert.Throws<InvalidOperationException>(() => service.ActionCommand(manager, game, PackageAction.Update));
    }

    [Fact]
    public void TheInstalledPageSaysTheLauncherUpdatesItAndOffersItsFolder()
    {
        var game = new ManagedPackage(ManagerKind.Winget, @"EPIC\Fortnite", "Fortnite", "29.10", InstallLocation: @"C:\Games\Fortnite");
        Assert.Equal("Updated by Epic Games Launcher. Open Epic Games Launcher to update it.", InstalledViews.UpdatePath(game));
        Assert.Equal(["folder", "copy"], InstalledViews.Fallbacks(game).Select(x => x.Id).ToArray());
        Assert.False(InstalledViews.Matches(game, InstalledFilterMode.Managed));
        Assert.True(InstalledViews.Matches(game, InstalledFilterMode.Other));
        Assert.Empty(InstalledViews.Updatable([game with { AvailableVersion = "30.0" }]));
    }

    // ---- joining the Installed page's first layer ----

    private LocalInventory Local(IReadOnlyList<InstalledApp>? registry = null, WingetCatalogIndex? catalog = null) =>
        new(null, () => catalog ?? WingetCatalogIndex.Empty, new PortableAppScanner { LocalAppData = Path.Combine(folder, "none"), StartMenuFolders = [] })
        { ReadRegistry = () => (registry ?? [], []), Epic = Inventory() };

    [Fact]
    public void EpicGamesJoinTheInstalledListAfterWhatWindowsLists()
    {
        Item("A.item", "Fortnite", "Fortnite", Game("Fortnite"), version: "29.10");
        var program = new InstalledApp(null, null, "Some Tool", "1.0", ArpId: @"ARP\Machine\X64\SomeTool");
        var apps = Local([program]).Read().Apps;
        Assert.Equal([@"ARP\Machine\X64\SomeTool", @"EPIC\Fortnite"], apps.Select(x => x.Id).ToArray());
        var game = apps[1];
        Assert.Equal(("Fortnite", "29.10", Game("Fortnite"), AppOrigin.Portable), (game.Name, game.Version, game.InstallLocation, game.Origin));
        Assert.Null(game.CatalogId);
    }

    [Fact]
    public void AGameWindowsAlsoListsIsShownOnceByNameOrByFolder()
    {
        Item("A.item", "Registered", "Registered Game", Game("Registered"));
        Item("B.item", "Moved", "Another Title", Game("Moved"));
        Item("C.item", "Own", "Own Game", Game("Own"));
        var registry = new[]
        {
            new InstalledApp(null, null, "Registered Game", "1", ArpId: @"ARP\Machine\X64\Registered_is1"),
            new InstalledApp(null, null, "Moved (shortcut name)", "1", InstallLocation: Game("Moved") + @"\", ArpId: @"ARP\Machine\X64\Moved")
        };
        var ids = Local(registry).Read().Apps.Select(x => x.Id).ToArray();
        Assert.Equal([@"ARP\Machine\X64\Registered_is1", @"ARP\Machine\X64\Moved", @"EPIC\Own"], ids);
    }

    [Fact]
    public void AnEpicGameIsNeverTiedToACatalogPackageThatSharesItsName()
    {
        // A catalog package called "Fortnite" with the launcher's own publisher: still not the game the launcher installed.
        var index = Path.Combine(folder, "index.db");
        using (var db = SqliteDb.Create(index))
            db.Execute("""
                CREATE TABLE metadata(name TEXT, value TEXT); INSERT INTO metadata VALUES('majorVersion','2');
                CREATE TABLE packages(id TEXT, name TEXT, moniker TEXT, latest_version TEXT, arp_min_version TEXT, arp_max_version TEXT);
                INSERT INTO packages(id,name,latest_version) VALUES ('Vendor.Fortnite','Fortnite','9.9');
                CREATE TABLE norm_names2(norm_name TEXT, package INTEGER); INSERT INTO norm_names2 VALUES('fortnite',1);
                CREATE TABLE norm_publishers2(norm_publisher TEXT, package INTEGER); INSERT INTO norm_publishers2 VALUES('epicgames',1);
                CREATE TABLE productcodes2(productcode TEXT, package INTEGER); CREATE TABLE upgradecodes2(upgradecode TEXT, package INTEGER); CREATE TABLE pfns2(pfn TEXT, package INTEGER);
                """);
        Item("A.item", "Fortnite", "Fortnite", Game("Fortnite"));
        using var catalog = WingetCatalogIndex.Open(index);
        var game = Assert.Single(Local(catalog: catalog).Read().Apps);
        Assert.Equal(@"EPIC\Fortnite", game.Id);
        Assert.Null(game.CatalogId);
        Assert.Null(game.AvailableVersion);
        using var second = WingetCatalogIndex.Open(index);
        Assert.Equal("Vendor.Fortnite", second.Correlate(new("Fortnite", "Epic Games, Inc."))!.Id);
        Assert.Null(second.Correlate(new("Fortnite", "Epic Games, Inc.", RegistryKey: @"EPIC\Fortnite")));
    }

    [Fact]
    public void TurningTheScanOffLeavesEpicGamesOut()
    {
        Item("A.item", "Fortnite", "Fortnite", Game("Fortnite"));
        var local = new LocalInventory(null, () => WingetCatalogIndex.Empty, new PortableAppScanner { LocalAppData = Path.Combine(folder, "none"), StartMenuFolders = [] })
        { ReadRegistry = () => ([], []), Epic = Inventory(), ScanPortable = false };
        Assert.Empty(local.Read().Apps);
        Assert.Empty(new LocalInventory(null, () => WingetCatalogIndex.Empty, new PortableAppScanner { LocalAppData = Path.Combine(folder, "none"), StartMenuFolders = [] })
        { ReadRegistry = () => ([], []), Epic = null }.Read().Apps);
    }

    private sealed class NoRunner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No command should run.");
    }

    private sealed class NoLocator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => null;
        public string PowerShell => "powershell.exe";
    }
}
