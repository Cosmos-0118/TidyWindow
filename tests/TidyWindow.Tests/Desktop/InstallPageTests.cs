using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Install page's curated essentials, its source choices, and the rows that carry the ticks for installing several apps at once.</summary>
public sealed class InstallPageTests
{
    // ---- the curated list ----

    [Fact]
    public void EveryStarterAppIsAnInstallableWingetPackageOrStoreProduct()
    {
        Assert.InRange(StarterCatalog.Apps.Count, 25, 45);
        foreach (var app in StarterCatalog.Apps)
        {
            Assert.True(PackageOutputParser.IsSafeId(app.Id), $"{app.Id} is not a safe id.");
            Assert.False(string.IsNullOrWhiteSpace(app.Name), $"{app.Id} has no name.");
            Assert.Contains(app.Category, StarterCatalog.Categories);
            Assert.Contains(app.Source, new[] { "winget", "msstore" });
            // A WinGet id is Publisher.Package; a Store product id is twelve or fourteen letters and digits.
            if (app.Source == "msstore") Assert.True(ManagedPackage.IsStoreProductId(app.Id), $"{app.Id} is not a Store product id.");
            else Assert.Contains('.', app.Id);
        }
    }

    [Fact]
    public void NoAppIsListedTwiceAndEveryCategoryHasApps()
    {
        Assert.Equal(StarterCatalog.Apps.Count, StarterCatalog.Apps.Select(x => x.Id.ToUpperInvariant()).Distinct().Count());
        Assert.Equal(StarterCatalog.Apps.Count, StarterCatalog.Apps.Select(x => x.Name.ToUpperInvariant()).Distinct().Count());
        Assert.Equal(["Browsers", "Utilities", "Media", "Developer", "Communication", "Store essentials"], StarterCatalog.Categories.ToArray());
        foreach (var category in StarterCatalog.Categories) Assert.True(StarterCatalog.Apps.Count(x => x.Category == category) >= 4, $"{category} is thin.");
    }

    [Fact]
    public void TheEssentialsTheRequestNamedAreThere()
    {
        string[] wanted = ["Google.Chrome", "Mozilla.Firefox", "Brave.Brave", "7zip.7zip", "voidtools.Everything", "Microsoft.PowerToys", "VideoLAN.VLC", "ShareX.ShareX", "Notepad++.Notepad++",
            "Microsoft.VisualStudioCode", "Git.Git", "Microsoft.WindowsTerminal", "Python.Python.3.13", "Discord.Discord", "9NKSQGP7F2NH", "9NBLGGH516XP"];
        var ids = StarterCatalog.Apps.Select(x => x.Id).ToHashSet();
        Assert.All(wanted, id => Assert.Contains(id, ids));
        Assert.Equal("msstore", StarterCatalog.Apps.Single(x => x.Id == "9NKSQGP7F2NH").Source);
    }

    [Fact]
    public void ACategoryNarrowsTheListAndAnythingElseShowsEverything()
    {
        Assert.Equal(StarterCatalog.Apps.Count, StarterCatalog.Packages().Count);
        Assert.Equal(StarterCatalog.Apps.Count, StarterCatalog.Packages("No such category").Count);
        var browsers = StarterCatalog.Packages(StarterCatalog.Browsers);
        Assert.Contains(browsers, x => x.Id == "Google.Chrome");
        Assert.DoesNotContain(browsers, x => x.Id == "Git.Git");
        Assert.All(StarterCatalog.Packages(StarterCatalog.Store), x => Assert.Equal("msstore", x.Source));
    }

    [Fact]
    public void AStarterAppIsTheSamePackageASearchWouldGiveSoItInstallsTheSameWay()
    {
        var service = new PackageService(new NoRunner(), new Locator());
        var manager = new ManagerStatus(ManagerDefinition.All[0], ManagerHealth.Ready, "1.0", "winget.exe", "Ready");
        var chrome = StarterCatalog.Packages().Single(x => x.Id == "Google.Chrome");
        Assert.Equal(("Winget:Google.Chrome", "winget", "WinGet"), (chrome.Key, chrome.Source, chrome.SourceName));
        Assert.Contains("winget", service.InstallCommand(manager, chrome).Arguments);
        var whatsapp = StarterCatalog.Packages().Single(x => x.Id == "9NKSQGP7F2NH");
        Assert.Equal("Microsoft Store", whatsapp.SourceName);
        Assert.Contains("msstore", service.InstallCommand(manager, whatsapp).Arguments);
    }

    [Fact]
    public void AStarterAppAlreadyOnThePcIsRecognizedByItsCatalogIdOrItsName()
    {
        var inventory = new InstalledInventory(
        [
            new InstalledApp(ManagerKind.Winget, @"ARP\User\X64\Microsoft VS Code", "Microsoft Visual Studio Code (User)", "1.149", CatalogId: "Microsoft.VisualStudioCode"),
            new InstalledApp(ManagerKind.Winget, @"MSIX\5319275A.WhatsAppDesktop_2.1.0.0_x64__cv1g1gvanyjgm", "WhatsApp", "2.1.0.0")
        ]);
        var installed = StarterCatalog.Packages().Where(x => inventory.Find(x) is not null).Select(x => x.Id).ToArray();
        Assert.Equal(["Microsoft.VisualStudioCode", "9NKSQGP7F2NH"], installed);
    }

    // ---- the source box ----

    [Theory]
    [InlineData(0, SearchScope.All)]
    [InlineData(1, SearchScope.WinGet)]
    [InlineData(2, SearchScope.MicrosoftStore)]
    [InlineData(3, SearchScope.Chocolatey)]
    [InlineData(4, SearchScope.Scoop)]
    [InlineData(-1, SearchScope.All)]
    [InlineData(9, SearchScope.All)]
    public void TheSourceBoxPositionIsTheScope(int index, SearchScope expected) => Assert.Equal(expected, SearchScopes.FromIndex(index));

    [Fact]
    public void EachScopeAsksTheSourcesItNames()
    {
        (SearchScope Scope, bool Winget, bool Store, bool Choco, bool Scoop)[] expected =
        [
            (SearchScope.All, true, true, true, true),
            (SearchScope.WinGet, true, false, false, false),
            (SearchScope.MicrosoftStore, false, true, false, false),
            (SearchScope.Chocolatey, false, false, true, false),
            (SearchScope.Scoop, false, false, false, true)
        ];
        foreach (var (scope, winget, store, choco, scoop) in expected)
        {
            Assert.Equal(winget, scope.IncludesWinget());
            Assert.Equal(store, scope.IncludesStore());
            Assert.Equal(winget || store, scope.Includes(ManagerKind.Winget));
            Assert.Equal(choco, scope.Includes(ManagerKind.Chocolatey));
            Assert.Equal(scoop, scope.Includes(ManagerKind.Scoop));
        }
    }

    // ---- what a row shows, and the ticks ----

    [Theory]
    [InlineData("Unknown", "Latest")]
    [InlineData("unknown", "Latest")]
    [InlineData("", "Latest")]
    [InlineData("2.57.0", "2.57.0")]
    public void ARowNamesAVersionOnlyWhenOneIsKnown(string version, string expected) =>
        Assert.Equal(expected, new Package(ManagerKind.Winget, "Git.Git", "Git", version, "winget").DisplayVersion);

    private static Package App(string id) => new(ManagerKind.Winget, id, id, "", "winget");

    [Fact]
    public void TicksAreKeptInTheOrderTheyWereMadeAndTickingTwiceCountsOnce()
    {
        var selection = new InstallSelection();
        selection.Set(App("B.App"), true);
        selection.Set(App("A.App"), true);
        selection.Set(App("B.App"), true);
        selection.Set(App("C.App"), true);
        selection.Set(App("A.App"), false);
        selection.Set(App("A.App"), false);
        Assert.Equal(2, selection.Count);
        Assert.True(selection.Contains("Winget:B.App"));
        Assert.False(selection.Contains("Winget:A.App"));
        Assert.Equal(["B.App", "C.App"], selection.Installable(_ => false).Select(x => x.Id).ToArray());
        selection.Clear();
        Assert.Equal(0, selection.Count);
        Assert.Empty(selection.Installable(_ => false));
    }

    [Fact]
    public void WhatIsAlreadyInstalledOrQueuedIsLeftOutOfTheBatchAndAppsTheListNoLongerShowsAreCountedHidden()
    {
        var selection = new InstallSelection();
        foreach (var id in new[] { "A.App", "B.App", "C.App", "D.App" }) selection.Set(App(id), true);
        // B is installed now and C is already waiting in the queue.
        Assert.Equal(["A.App", "D.App"], selection.Installable(x => x.Id is "B.App" or "C.App").Select(x => x.Id).ToArray());
        Assert.Equal(3, selection.Hidden(["Winget:A.App"]));
        Assert.Equal(0, selection.Hidden(["Winget:A.App", "Winget:B.App", "Winget:C.App", "Winget:D.App", "Winget:Other"]));
        Assert.Equal(1, selection.Prune(x => x.Id == "B.App"));
        Assert.Equal(3, selection.Count);
        Assert.Equal(0, selection.Prune(_ => false));
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(5, 0, false)]
    [InlineData(5, 5, true)]
    [InlineData(5, 2, null)]
    [InlineData(1, 1, true)]
    public void TheSelectAllTickIsAllNoneOrSome(int selectable, int ticked, bool? expected) => Assert.Equal(expected, InstallSelection.TickState(selectable, ticked));

    [Fact]
    public void TheCategoryButtonsStartOnAllAndEachNamesItsCategory()
    {
        var chip = new CategoryChip(null, "All");
        Assert.True(chip.IsActive);
        Assert.False(new CategoryChip("Media", "Media").IsActive);
        Assert.Equal("Show Media apps", new CategoryChip("Media", "Media").Name);
    }

    private sealed class NoRunner : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No command should run.");
    }

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => null;
        public string PowerShell => "powershell.exe";
    }
}
