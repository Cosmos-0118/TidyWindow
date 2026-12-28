using TidyWindow.Next.Core;
using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>What the Installed page shows for each filter, how it describes an update, what "Update all" queues, and what a row offers when it has no update of its own.</summary>
public sealed class InstalledViewsTests
{
    private static ManagedPackage Winget(string id, string name = "App", string version = "1.0", string? available = null) => new(ManagerKind.Winget, id, name, version, available, Source: "winget");
    private static readonly ManagedPackage Git = Winget("Git.Git", "Git", "2.56.0", "2.57.0");
    private static readonly ManagedPackage Current = Winget("Vendor.Current");
    private static readonly ManagedPackage Chrome = Winget(@"ARP\Machine\X86\Google Chrome", "Google Chrome", "142.0", "143.0") with { CatalogId = "Google.Chrome" };
    private static readonly ManagedPackage Plain = Winget(@"ARP\Machine\X64\Tool", "Tool");
    private static readonly ManagedPackage Pinned = Winget("Vendor.Pinned", available: "2.0") with { Held = true };

    [Fact]
    public void EachFilterShowsItsOwnApps()
    {
        var storeInstallable = Winget(@"MSIX\Clip_1.0.0.0_x64__abc123", "Clip", "1.0.0.0") with { StoreVersion = "1.1.0.0", StoreProductId = "9NBLGGH4NNS1" };
        ManagedPackage[] all = [Git, Current, Chrome, Plain, Pinned, storeInstallable];
        string[] Ids(InstalledFilterMode mode) => all.Where(x => InstalledViews.Matches(x, mode)).Select(x => x.Id).ToArray();

        Assert.Equal(6, Ids(InstalledFilterMode.All).Length);
        Assert.Equal(["Git.Git", @"ARP\Machine\X86\Google Chrome", @"MSIX\Clip_1.0.0.0_x64__abc123"], Ids(InstalledFilterMode.Updates));
        Assert.Equal(["Git.Git", "Vendor.Current", @"ARP\Machine\X86\Google Chrome", "Vendor.Pinned", @"MSIX\Clip_1.0.0.0_x64__abc123"], Ids(InstalledFilterMode.Managed));
        Assert.Equal([@"ARP\Machine\X64\Tool"], Ids(InstalledFilterMode.Other));
    }

    [Fact]
    public void UpdateAllQueuesEveryUpdateTidyWindowCanInstallAndNothingElse()
    {
        var storeOnly = Winget(@"MSIX\Blip_1.2.8.0_x64__abc123", "Blip", "1.2.8.0") with { StoreVersion = "1.2.9.0" };            // no product id: the Store's own page only
        var storeInstallable = Winget(@"MSIX\Clip_1.0.0.0_x64__abc123", "Clip", "1.0.0.0") with { StoreVersion = "1.1.0.0", StoreProductId = "9NBLGGH4NNS1" };
        var uncorrelated = Plain with { AvailableVersion = "9" };                                                                 // no verified package: cannot be queued
        var updatable = InstalledViews.Updatable([Git, Current, Chrome, Plain, Pinned, storeOnly, storeInstallable, uncorrelated]);
        Assert.Equal(["Git.Git", @"ARP\Machine\X86\Google Chrome", @"MSIX\Clip_1.0.0.0_x64__abc123"], updatable.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void TheAvailableColumnSaysAVersionOrInAWordWhyThereIsNone()
    {
        Assert.Equal(("—", null), (InstalledViews.AvailableStatus(Current), InstalledViews.AvailableTooltip(Current)));
        Assert.Equal(("2.57.0", "Update to 2.57.0 using WinGet"), (InstalledViews.AvailableStatus(Git), InstalledViews.AvailableTooltip(Git)));
        Assert.Equal(("Pinned", "Pinned in package manager"), (InstalledViews.AvailableStatus(Pinned), InstalledViews.AvailableTooltip(Pinned)));

        var store = Winget(@"MSIX\Clip_1.0.0.0_x64__abc123", "Clip", "1.0.0.0") with { StoreVersion = "1.1.0.0", StoreProductId = "9NBLGGH4NNS1" };
        Assert.Equal("1.1.0.0", InstalledViews.AvailableStatus(store));
        Assert.Contains("Microsoft Store", InstalledViews.AvailableTooltip(store));

        var external = Winget("Vendor.Ext") with { ExternalVersion = "5.0", ExternalReleaseUrl = "https://github.com/vendor/ext/releases/tag/5.0" };
        Assert.Equal("5.0", InstalledViews.AvailableStatus(external));
        Assert.Contains("5.0", InstalledViews.AvailableTooltip(external));
    }

    [Theory]
    [InlineData("Valve.Steam", "Steam updates itself automatically when opened.")]
    [InlineData("MSYS2.MSYS2", "MSYS2 is a rolling release updated with pacman -Syu, not its installer.")]
    public void AnAppThatUpdatesItselfIsNotFlaggedAndExplainsHowItUpdates(string id, string note)
    {
        var app = Winget(id, "Env") with { Note = note, NoteKind = PackageNoteKind.SelfManaged };
        Assert.Equal(("Updates itself", note), (InstalledViews.AvailableStatus(app), InstalledViews.AvailableTooltip(app)));
        // Even a saved row that lost its note (see WithoutUpdates) is recognized at once.
        var saved = InstalledViews.WithoutUpdates(app);
        Assert.Equal(("Updates itself", note), (InstalledViews.AvailableStatus(saved), InstalledViews.AvailableTooltip(saved)));
    }

    [Fact]
    public void APreReleaseAndAnUpdateOnlyTheAppCanApplyHaveTheirOwnWordsAndExplanation()
    {
        var pre = Winget("Vendor.Nightly", "Nightly", "0.1.15-nightly.1") with { Note = "0.1.15-nightly.1 is a pre-release build, so TidyWindow does not offer the older release 0.1.15.", NoteKind = PackageNoteKind.PreRelease };
        Assert.Equal(("Pre-release", pre.Note), (InstalledViews.AvailableStatus(pre), InstalledViews.AvailableTooltip(pre)));

        var inApp = Winget("Vendor.Tool") with { Note = "WinGet can’t apply the 2.0 update. Update it from the app itself.", NoteKind = PackageNoteKind.UpdateInApp };
        Assert.Equal(("Update in app", inApp.Note), (InstalledViews.AvailableStatus(inApp), InstalledViews.AvailableTooltip(inApp)));
    }

    [Fact]
    public void OnlyARealProblemTheManagerReportedNeedsAttention()
    {
        var failed = new ManagedPackage(ManagerKind.Scoop, "tool", "tool", "1.0", Note: "Install failed", NoteKind: PackageNoteKind.Attention);
        Assert.Equal(("Needs attention", "Install failed"), (InstalledViews.AvailableStatus(failed), InstalledViews.AvailableTooltip(failed)));
        var healthy = new ManagedPackage(ManagerKind.Scoop, "tool", "tool", "1.0", Global: true);
        Assert.Equal(("—", null), (InstalledViews.AvailableStatus(healthy), InstalledViews.AvailableTooltip(healthy)));
    }

    [Fact]
    public void TheUpdatePathSaysWhoUpdatesTheApp()
    {
        Assert.Equal("Update to 2.57.0 using WinGet", InstalledViews.UpdatePath(Git));
        Assert.Equal("Update to 143.0 with the app’s own updater, matched to WinGet’s Google.Chrome", InstalledViews.UpdatePath(Chrome));
        Assert.Equal("Update to 5 using WinGet, matched to its catalog package Vendor.Other", InstalledViews.UpdatePath(Plain with { CatalogId = "Vendor.Other", AvailableVersion = "5" }));
        Assert.Equal("Update to 11.2609 using WinGet and the Microsoft Store", InstalledViews.UpdatePath(Winget("9MSMLRH6LZF3", "Notepad", "11.2607", "11.2609") with { Source = "msstore" }));
        Assert.Equal("Pinned in package manager", InstalledViews.UpdatePath(Pinned));
        Assert.Equal("", InstalledViews.UpdatePath(Current));
        Assert.Contains("Microsoft Store", InstalledViews.UpdatePath(Winget(@"MSIX\Clip_1.0.0.0_x64__abc123") with { StoreVersion = "1.1.0.0", StoreProductId = "9NBLGGH4NNS1" }));
    }

    [Fact]
    public void AnAppWithNoUpdateOfItsOwnStillGetsAWayForward()
    {
        // Chrome keeps itself current: its own updater can be run even when no newer version was found.
        var chrome = Chrome with { AvailableVersion = null, InstallLocation = @"C:\Program Files\Google\Chrome", UpdateUrl = "https://www.google.com/chrome/" };
        Assert.Equal(["run-updater", "website", "folder", "copy"], InstalledViews.Fallbacks(chrome).Select(x => x.Id).ToArray());
        // A Store app has its page.
        Assert.Contains(InstalledViews.Fallbacks(Winget(@"MSIX\Clip_1.0.0.0_x64__abc123", "Clip")), x => x.Id == "store");
        // A portable app has its folder, and no uninstaller.
        var portable = Winget(@"PORTABLE\Tool_1234ABCD", "Tool") with { InstallLocation = @"C:\Users\x\AppData\Local\Programs\Tool" };
        Assert.Equal(["folder", "copy"], InstalledViews.Fallbacks(portable).Select(x => x.Id).ToArray());
        // A plain, up-to-date package has nothing to add: no menu.
        Assert.Empty(InstalledViews.Fallbacks(Current));
        // A package with a known folder can always open it; one with nothing known stays without a menu.
        Assert.Equal(["folder", "copy"], InstalledViews.Fallbacks(Git with { InstallLocation = @"C:\Program Files\Git" }).Select(x => x.Id).ToArray());
        Assert.Empty(InstalledViews.Fallbacks(Current with { InstallLocation = @"relative\folder" }));
        // A website that is not a web address is never offered.
        Assert.DoesNotContain(InstalledViews.Fallbacks(chrome with { UpdateUrl = "file:///C:/Windows/System32/calc.exe" }), x => x.Id == "website");
    }

    [Fact]
    public void AWingetStoreProductIsOfferedItsStorePageEvenThoughWingetListsItAsAPackage()
    {
        var product = Winget("9P1J8S7CCWWT", "Clipchamp", "4.0") with { Source = "msstore" };
        Assert.Equal(AppOrigin.Package, product.Origin);
        Assert.True(InstalledViews.IsStoreApp(product));
        Assert.Equal(["store", "copy"], InstalledViews.Fallbacks(product).Select(x => x.Id).ToArray());
        // Its product id alone says it is a Store product, whatever source the list gave.
        Assert.True(InstalledViews.IsStoreApp(Winget("9WZDNCRFJBMP")));
        Assert.True(InstalledViews.IsStoreApp(Current with { StoreProductId = "9NBLGGH4NNS1" }));
        Assert.False(InstalledViews.IsStoreApp(Current));
        // A Store update WinGet can install itself needs no Store page.
        Assert.DoesNotContain(InstalledViews.Fallbacks(product with { StoreVersion = "5.0", StoreProductId = "9P1J8S7CCWWT" }), x => x.Id == "store");
    }

    [Fact]
    public void TheWebsiteAndFolderAreOfferedBesideAnUpdate()
    {
        var updatable = Git with { UpdateUrl = "https://git-scm.com", InstallLocation = @"C:\Program Files\Git" };
        Assert.True(updatable.CanQueueUpdate);
        Assert.Equal(["website", "folder", "copy"], InstalledViews.Fallbacks(updatable).Select(x => x.Id).ToArray());
    }

    [Fact]
    public void ARefreshedRowKeepsItsWebsiteWhileTheBackgroundLookupRuns()
    {
        var before = Git with { UpdateUrl = "https://git-scm.com" };
        Assert.Equal("https://git-scm.com", InstalledViews.CarryUpdates(before, Git with { AvailableVersion = null }).UpdateUrl);
        // What the new read found wins.
        Assert.Equal("https://example.invalid", InstalledViews.CarryUpdates(before, Git with { UpdateUrl = "https://example.invalid" }).UpdateUrl);
    }

    [Fact]
    public void StoreLinkPrefersTheProductIdThenTheIdThenTheFamilyThenASearch()
    {
        Assert.Equal("ms-windows-store://pdp/?ProductId=9NBLGGH4NNS1", InstalledViews.StoreLink(Current with { StoreProductId = "9NBLGGH4NNS1" }, "App"));
        Assert.Equal("ms-windows-store://pdp/?ProductId=9P1J8S7CCWWT", InstalledViews.StoreLink(Winget("9P1J8S7CCWWT") with { Source = "msstore" }, "App"));
        Assert.Equal("ms-windows-store://pdp/?PFN=Contoso.Clip_abc123", InstalledViews.StoreLink(Winget(@"MSIX\Contoso.Clip_1.0.0.0_x64__abc123", "Clip"), "Clip"));
        Assert.Equal("ms-windows-store://pdp/?PFN=Contoso.Clip_abc123", InstalledViews.StoreLink(Current with { PackageFamilyName = "Contoso.Clip_abc123" }, "App"));
        Assert.Equal("ms-windows-store://search/?query=App", InstalledViews.StoreLink(Current, "App"));
    }

    private const string Release = "https://github.com/o/Parley/releases/tag/v1.4.0";
    private static readonly ManagedPackage Parley = Winget(@"ARP\User\X64\Parley", "Parley", "1.3.0") with { UpdateUrl = "https://github.com/o/Parley", ExternalVersion = "1.4.0", ExternalReleaseUrl = Release };

    [Fact]
    public void AGitHubReleaseIsShownWithAGetUpdateLinkButNeverQueued()
    {
        Assert.True(Parley.HasUpdateInfo);
        Assert.False(Parley.CanQueueUpdate);
        Assert.Equal(Release, Parley.ExternalLink);
        Assert.True(InstalledViews.Matches(Parley, InstalledFilterMode.Updates));
        Assert.DoesNotContain(Parley, InstalledViews.Updatable([Parley, Git]));
        Assert.Equal(["release", "website", "copy"], InstalledViews.Fallbacks(Parley).Select(x => x.Id).ToArray());
        var path = InstalledViews.UpdatePath(Parley);
        Assert.Contains("1.4.0", path);
        Assert.Contains("Get update", path);
        // A pinned app, or one that WinGet or the Store does know an update for, shows those instead.
        Assert.False((Parley with { Held = true }).HasUpdateInfo);
        Assert.False((Parley with { AvailableVersion = "1.5.0" }).HasExternalUpdate);
        // Only a web address is ever offered.
        Assert.Null((Parley with { ExternalReleaseUrl = "file:///C:/Windows/System32/calc.exe" }).ExternalLink);
        Assert.DoesNotContain(InstalledViews.Fallbacks(Parley with { ExternalReleaseUrl = "javascript:alert(1)" }), x => x.Id == "release");
    }

    [Fact]
    public void OnlyAGitHubReleaseIsSaidToBeOutOnGitHub()
    {
        Assert.Contains("is out on GitHub", InstalledViews.UpdatePath(Parley));
        var vendor = Parley with { ExternalReleaseUrl = "https://example.invalid/downloads/parley" };
        var path = InstalledViews.UpdatePath(vendor);
        Assert.DoesNotContain("GitHub", path);
        Assert.Contains("Version 1.4.0 is available from the vendor.", path);
        Assert.Contains("Get update", path);
    }

    [Fact]
    public void RobloxWithANewerVersionIsQueuedAndUpdatedByItsOwnUpdater()
    {
        var roblox = Winget("Roblox.Roblox", "Roblox Player", "0.749.0.7491426", "0.750.0.7502041");
        Assert.True(roblox.CanQueueUpdate);
        Assert.Contains(roblox, InstalledViews.Updatable([roblox]));
        Assert.Contains("own updater", InstalledViews.UpdatePath(Winget(@"ARP\User\X64\roblox-player", "Roblox Player", "0.749.0.7491426", "0.750.0.7502041")));
        // The same app with nothing newer still has its updater in the menu.
        Assert.Contains(InstalledViews.Fallbacks(Winget(@"ARP\User\X64\roblox-player", "Roblox Player", "0.749.0.7491426")), x => x.Id == "run-updater");
    }

    [Theory]
    [InlineData(@"ARP\Machine\X86\Steam App 730", "Steam")]
    [InlineData(@"ARP\Machine\X86\Riot Game valorant.live", "Riot Client")]
    [InlineData(@"ARP\Machine\X64\Riot Game league_of_legends.live", "Riot Client")]
    public void AGameALauncherInstallsIsUpdatedByThatLauncher(string id, string launcher)
    {
        var game = Winget(id, "Some Game", "1.0");
        Assert.Equal(launcher, LauncherGames.UpdatedBy(id));
        Assert.Equal($"Updated by {launcher}. Open {launcher} to update it.", InstalledViews.UpdatePath(game));
        Assert.False(game.Updatable);
    }

    [Theory]
    [InlineData(@"ARP\Machine\X64\Steam")]
    [InlineData(@"ARP\Machine\X64\Steam App Helper")]
    [InlineData(@"ARP\Machine\X64\Riot Client")]
    [InlineData("Valve.Steam")]
    [InlineData("")]
    public void TheLaunchersThemselvesAndEverythingElseAreNotLauncherGames(string id) => Assert.Null(LauncherGames.UpdatedBy(id));

    [Fact]
    public void GogAndBattleNetGamesAreUpdatedByTheirLaunchersToo()
    {
        var gog = Winget(@"ARP\Machine\X86\1207658924_is1", "The Witcher 3", "4.0") with { Publisher = "GOG.com" };
        var battle = Winget(@"ARP\Machine\X86\World of Warcraft", "World of Warcraft", "11.0") with { UninstallString = @"""C:\ProgramData\Battle.net\Agent\Blizzard Uninstaller.exe"" --uid=wow" };
        Assert.Equal("Updated by GOG Galaxy. Open GOG Galaxy to update it.", InstalledViews.UpdatePath(gog));
        Assert.Equal("Updated by Battle.net. Open Battle.net to update it.", InstalledViews.UpdatePath(battle));
        // Another Inno Setup program is not a game.
        Assert.DoesNotContain("Updated by", InstalledViews.UpdatePath(Winget(@"ARP\Machine\X86\1207658924_is1", "Tool", "1.0") with { Publisher = "Somebody" }));
    }

    [Fact]
    public void AnEnvironmentThatUpdatesItselfSaysHowAndOffersTheCommandToCopyNeverUpdateAll()
    {
        var msys = Winget(@"ARP\User\X64\{4F7D}", "MSYS2", "20260611", "20260927") with { CatalogId = "MSYS2.MSYS2", InstallLocation = @"C:\msys64" };
        Assert.Equal("MSYS2 is a rolling release updated with pacman -Syu, not its installer.", InstalledViews.UpdatePath(msys));
        Assert.DoesNotContain(msys, InstalledViews.Updatable([msys, Git]));
        var actions = InstalledViews.Fallbacks(msys);
        Assert.Contains(actions, x => x.Id == "copy-update-cmd" && x.Label == "Copy “pacman -Syu”");
        Assert.Contains(actions, x => x.Id == "folder");
        Assert.Equal("copy", actions[^1].Id);

        var rustup = Winget("Rustlang.Rustup", "Rustup", "1.27.0");
        Assert.Contains(InstalledViews.Fallbacks(rustup), x => x.Id == "copy-update-cmd" && x.Label == "Copy “rustup update”");
        // An environment with no command to copy (Cygwin) has none offered.
        Assert.DoesNotContain(InstalledViews.Fallbacks(Winget("Cygwin.Cygwin", "Cygwin", "3.5") with { InstallLocation = @"C:\cygwin64" }), x => x.Id == "copy-update-cmd");
    }

    [Fact]
    public void CopyDetailsHoldsWhatHelpsFindTheApp()
    {
        var text = InstalledViews.Details(Chrome with { Publisher = "Google LLC", InstallLocation = @"C:\Chrome", ProductCode = "{X}" });
        foreach (var part in new[] { "Google Chrome", @"ARP\Machine\X86\Google Chrome", "Version: 142.0", "Available: 143.0", "WinGet package: Google.Chrome", "Publisher: Google LLC", @"Folder: C:\Chrome", "Product code: {X}" })
            Assert.Contains(part, text);
    }

    // ---- An app's own release, and what the person decides about updates ----

    private static readonly ManagedPackage FromRelease = Parley with { Release = new("github:o/parley", "github.com/o/Parley", "Parley-setup.exe", NeedsApproval: true) };

    private static string[] Menu(ManagedPackage package) => [.. InstalledViews.Menu(package).Select(x => (x.StartsGroup ? "| " : "") + x.Id)];

    [Fact]
    public void AReleaseThatCanBeInstalledIsAnUpdateLikeAnyOther()
    {
        Assert.True(InstalledViews.Matches(FromRelease, InstalledFilterMode.Updates) && InstalledViews.Matches(FromRelease, InstalledFilterMode.Managed));
        Assert.Single(InstalledViews.Updatable([FromRelease]));
        Assert.Contains("github.com/o/Parley", InstalledViews.UpdatePath(FromRelease));
        Assert.NotEqual(InstalledViews.UpdatePath(FromRelease), InstalledViews.UpdatePath(FromRelease with { Release = FromRelease.Release! with { NeedsApproval = false } }));
        // Its page is behind "What's new"; only a release that cannot be installed has to be fetched there.
        Assert.DoesNotContain(Menu(FromRelease), x => x.EndsWith("release"));
        Assert.Contains(Menu(Parley), x => x.EndsWith("release"));
        // Neither the saved list nor a finished update keeps offering it; a list being read again does not lose it.
        Assert.Null(InstalledViews.WithoutUpdates(FromRelease).Release);
        Assert.Null(InstalledViews.AfterUpdate(FromRelease, null).Release);
        Assert.Equal(FromRelease.Release, InstalledViews.CarryUpdates(FromRelease, FromRelease.WithoutUpdates()).Release);
    }

    [Fact]
    public void TheMenuOffersWhatCanBeDecidedAndTheWayBack()
    {
        Assert.Equal(["whats-new", "skip", "ignore", "source", "| website", "copy"], Menu(FromRelease));
        // A package's source is its package manager, and with nothing offered there is nothing to skip.
        Assert.Equal(["ignore"], Menu(Current));
        foreach (var kind in new[] { PackageNoteKind.Skipped, PackageNoteKind.UpdatesOff })
        {
            var silenced = Current with { NoteKind = kind, Note = "x" };
            Assert.Equal(["resume"], Menu(silenced));
            Assert.True(InstalledViews.Matches(silenced, InstalledFilterMode.Silenced));
            Assert.NotEqual("Needs attention", InstalledViews.AvailableStatus(silenced));
        }
        Assert.False(InstalledViews.Matches(Current, InstalledFilterMode.Silenced));
        Assert.DoesNotContain(Menu(Winget(@"ARP\Machine\X64\Steam App 730", "Game")), x => x.EndsWith("source"));
        Assert.Empty(Menu(Current with { Held = true }));
    }

    [Fact]
    public void TheListIsOrderedAsAskedAndWhatIsNotKnownComesLast()
    {
        ManagedPackage a = Winget("a", "Alpha") with { SizeKb = 10 }, b = Winget("b", "Beta") with { SizeKb = 5_000_000, InstalledOn = new(2025, 1, 1) }, c = Winget("c", "Gamma", "1.0", "2.0") with { InstalledOn = new(2026, 12, 28) };
        string Order(InstalledSort sort) => string.Concat(InstalledViews.Sort([c, a, b], x => x, sort).Select(x => x.Id));
        Assert.Equal(("cab", "abc", "bac", "cba"), (Order(InstalledSort.Updates), Order(InstalledSort.Name), Order(InstalledSort.Size), Order(InstalledSort.Installed)));
        Assert.Equal("", InstalledViews.Footprint(c, InstalledSort.Size));
        Assert.Equal(InstalledViews.Footprint(b, InstalledSort.Size), InstalledViews.Footprint(b, InstalledSort.Updates));
        Assert.NotEqual(InstalledViews.Footprint(b, InstalledSort.Size), InstalledViews.Footprint(b, InstalledSort.Installed));
    }
}
