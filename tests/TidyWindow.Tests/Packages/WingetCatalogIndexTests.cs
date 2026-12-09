using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>WinGet's version 2 package index, built here as a small real SQLite file with the same tables, so the reader is tested against the real thing (winsqlite3.dll) and not a fake.</summary>
public sealed class WingetCatalogIndexTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-index-" + Guid.NewGuid().ToString("N"));

    public WingetCatalogIndexTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    // rowid is the order of the inserts: 1 Chrome, 2 Chrome Beta, 3 Discord, 4 MSYS2, 5 Git, 6 PowerToys, 7 and 8 share a name, 9 another Discord.
    private string Build(string major = "2")
    {
        var path = Path.Combine(folder, "index.db");
        using var db = SqliteDb.Create(path);
        db.Execute($$"""
            CREATE TABLE metadata(name TEXT, value TEXT);
            INSERT INTO metadata VALUES('majorVersion','{{major}}');
            CREATE TABLE packages(id TEXT, name TEXT, moniker TEXT, latest_version TEXT, arp_min_version TEXT, arp_max_version TEXT);
            INSERT INTO packages(id,name,latest_version) VALUES
              ('Google.Chrome','Google Chrome','143.0.7500.1'),
              ('Google.Chrome.Beta','Google Chrome Beta','144.0.7510.2'),
              ('Discord.Discord','Discord','1.0.9272'),
              ('MSYS2.MSYS2','MSYS2','20260927'),
              ('Git.Git','Git','2.57.0'),
              ('Microsoft.PowerToys','PowerToys (Preview)','0.99.1'),
              ('Vendor.AppOne','Shared Name','1.0'),
              ('Vendor.AppTwo','Shared Name','2.0'),
              ('Other.Discord','Discord','9.9'),
              ('Discord.Discord.x86','Discord (x86)','1.0.9059'),
              ('Discord.Discord.arm64','Discord (arm64)','1.0.64'),
              ('Roblox.Roblox','Roblox Player','0.747'),
              ('Discord.Discord.PTB','Discord PTB','1.0.1236');
            CREATE TABLE productcodes2(productcode TEXT, package INTEGER);
            INSERT INTO productcodes2 VALUES('{GIT-PRODUCT}',5);
            CREATE TABLE upgradecodes2(upgradecode TEXT, package INTEGER);
            INSERT INTO upgradecodes2 VALUES('{GIT-UPGRADE}',5);
            CREATE TABLE pfns2(pfn TEXT, package INTEGER);
            INSERT INTO pfns2 VALUES('Microsoft.PowerToys_8wekyb3d8bbwe',6);
            CREATE TABLE norm_names2(norm_name TEXT, package INTEGER);
            INSERT INTO norm_names2 VALUES('googlechrome',1),('googlechrome',2),('googlechromebeta',2),('discord',3),('msys2installer',4),('git',5),('powertoys',6),
              ('sharedname',7),('sharedname',8),('discord',9),('discord',10),('discord',11),('robloxplayer',12),('discord',13);
            CREATE TABLE norm_publishers2(norm_publisher TEXT, package INTEGER);
            INSERT INTO norm_publishers2 VALUES('google',1),('google',2),('discord',3),('themsys2developers',4),('thegitdevelopmentcommunity',5),('microsoft',6),
              ('vendor',7),('vendor',8),('otherco',9),('discord',10),('discord',11),('roblox',12),('discord',13);
            """);
        return path;
    }

    [Fact]
    public void AProductCodeUpgradeCodeOrPackageFamilyNamesTheExactPackage()
    {
        using var index = WingetCatalogIndex.Open(Build());
        Assert.True(index.IsAvailable);
        var byProduct = index.Correlate(new("Git", ProductCode: "{git-product}"));
        Assert.Equal(("Git.Git", "ProductCode"), (byProduct!.Id, byProduct.Tier));
        var byUpgrade = index.Correlate(new("Git for Windows", "The Git Development Community", UpgradeCode: "{GIT-UPGRADE}"));
        Assert.Equal(("Git.Git", "UpgradeCode"), (byUpgrade!.Id, byUpgrade.Tier));
        var byFamily = index.Correlate(new("PowerToys", PackageFamilyName: "Microsoft.PowerToys_8wekyb3d8bbwe"));
        Assert.Equal(("Microsoft.PowerToys", "PackageFamily", "0.99.1"), (byFamily!.Id, byFamily.Tier, byFamily.LatestVersion));
    }

    [Theory]
    [InlineData(@"ARP\Machine\X86\Steam App 730")]
    [InlineData(@"ARP\Machine\X86\Riot Game valorant.live")]
    public void AGameALauncherInstallsIsNeverTiedToACatalogPackageThatSharesItsName(string registryKey)
    {
        using var index = WingetCatalogIndex.Open(Build());
        // Without the launcher's key the same name and publisher is a proven match; with it, it is only a coincidence.
        Assert.Equal("Roblox.Roblox", index.Correlate(new("Roblox Player", "Roblox Corporation"))!.Id);
        Assert.Null(index.Correlate(new("Roblox Player", "Roblox Corporation", RegistryKey: registryKey)));
        var many = index.CorrelateMany([new("Roblox Player", "Roblox Corporation", RegistryKey: registryKey), new("Roblox Player", "Roblox Corporation", RegistryKey: @"ARP\User\X64\roblox-player")]);
        Assert.Null(many[0]);
        Assert.Equal("Roblox.Roblox", many[1]!.Id);
    }

    [Theory]
    [InlineData("Uplay Install 1234", null, null)]
    [InlineData("123456_is1", @"D:\GOG Galaxy\Games\Roblox", null)]
    [InlineData("Blizzard Game", null, @"C:\ProgramData\Battle.net\Agent\Blizzard Uninstaller.exe --uid=wow")]
    public void GamesFromUbisoftGogAndBattleNetAreNeverTiedToACatalogPackageEither(string key, string? location, string? uninstall)
    {
        using var index = WingetCatalogIndex.Open(Build());
        // The game shares a proven name and publisher with a catalog package; only the launcher's own details say it is not that program.
        var game = new InstalledProgramRecord("Roblox Player", "Roblox Corporation", RegistryKey: key, InstallLocation: location, UninstallString: uninstall);
        Assert.Null(index.Correlate(game));
        Assert.Null(index.CorrelateMany([game])[0]);
        Assert.Equal("Roblox.Roblox", index.Correlate(game with { InstallLocation = null, UninstallString = null, RegistryKey = @"ARP\User\X64\roblox-player" })!.Id);
    }

    [Fact]
    public void AProductCodeAForkSharesWithAnotherProgramIsNotEnoughWithoutAMatchingPublisherOrName()
    {
        using var index = WingetCatalogIndex.Open(Build());
        // Another program built from the same installer script has the same product code and nothing else in common: not Git.
        Assert.Null(index.Correlate(new("Grok Build (User)", "xAI", "3.33.34", ProductCode: "{GIT-PRODUCT}")));
        Assert.Null(index.Correlate(new("Grok Build (User)", ProductCode: "{GIT-PRODUCT}")));
        // The same code with the program's own name or publisher is Git.
        Assert.Equal("Git.Git", index.Correlate(new("Git version 2.56", "Somebody Else", ProductCode: "{GIT-PRODUCT}"))!.Id);
    }

    [Fact]
    public void ANormalizedNameWithAnAgreeingPublisherFindsThePackage()
    {
        using var index = WingetCatalogIndex.Open(Build());
        // Discord: another package shares the name, but only one agrees on the publisher.
        Assert.Equal("Discord.Discord", index.Correlate(new("Discord", "Discord Inc.", "1.0.9271"))!.Id);
        Assert.Equal("1.0.9272", index.Correlate(new("Discord", "Discord Inc.", "1.0.9271"))!.LatestVersion);
        // Architecture tags, a trailing version and company forms do not matter.
        Assert.Equal("Discord.Discord", index.Correlate(new("Discord (64-bit) 1.0.9271", "Discord, Inc."))!.Id);
        Assert.Equal("Git.Git", index.Correlate(new("Git", "The Git Development Community"))!.Id);
    }

    [Fact]
    public void AProgramPublishedOncePerArchitectureIsTheBasePackageAndAUserInstallTagIsIgnored()
    {
        using var index = WingetCatalogIndex.Open(Build());
        // Discord.Discord, Discord.Discord.x86 and Discord.Discord.arm64 all carry the same name and publisher: the plain one is the program, the others are builds of it.
        Assert.Equal("Discord.Discord", index.Correlate(new("Discord", "Discord Inc.", "1.0.9271"))!.Id);
        // Even with PTB in the catalog under a name that normalizes to the same (a channel package), it is not chosen for the stable program.
        Assert.Equal("Roblox.Roblox", index.Correlate(new("Roblox Player for user  ", "Roblox Corporation", "0.745"))!.Id);
        // One call for many programs answers each the same as one call each.
        var many = index.CorrelateMany([new("Discord", "Discord Inc."), new("Nothing Here", "Nobody"), new("Git", ProductCode: "{git-product}"), new("MSYS2", "The MSYS2 Developers")]);
        Assert.Equal("Discord.Discord|-|Git.Git|MSYS2.MSYS2", string.Join('|', many.Select(x => x?.Id ?? "-")));
    }

    [Fact]
    public void ARegistryNameWithoutInstallerFindsTheCatalogNameWithIt()
    {
        using var index = WingetCatalogIndex.Open(Build());
        var found = index.Correlate(new("MSYS2", "The MSYS2 Developers", "20260611"));
        Assert.Equal(("MSYS2.MSYS2", "20260927", "NamePublisher"), (found!.Id, found.LatestVersion, found.Tier));
    }

    [Fact]
    public void ABetaChannelIsNotTheStableProgramUnlessTheNameSaysSo()
    {
        using var index = WingetCatalogIndex.Open(Build());
        // Both Chrome and Chrome Beta are in the catalog under the plain name; the beta is excluded for the stable program.
        Assert.Equal("Google.Chrome", index.Correlate(new("Google Chrome", "Google LLC", "142.0.7444.60"))!.Id);
        // The beta program itself, by its own name, is the beta package.
        Assert.Equal("Google.Chrome.Beta", index.Correlate(new("Google Chrome Beta", "Google LLC"))!.Id);
    }

    [Fact]
    public void NothingIsGuessedWhenTheAnswerIsAmbiguousOrUnproven()
    {
        using var index = WingetCatalogIndex.Open(Build());
        // Two packages with the same name and publisher: no single winner.
        Assert.Null(index.Correlate(new("Shared Name", "Vendor Ltd")));
        // The right name but another publisher.
        Assert.Null(index.Correlate(new("Discord", "Someone Else")));
        // A name alone is not an identity.
        Assert.Null(index.Correlate(new("Discord")));
        Assert.Null(index.Correlate(new("Discord", "  ")));
        // Not in the catalog at all.
        Assert.Null(index.Correlate(new("Unlisted Tool", "Nobody")));
        // A code the catalog has never seen.
        Assert.Null(index.Correlate(new("Unlisted Tool", ProductCode: "{unknown}")));
    }

    [Fact]
    public void AMissingUnreadableOrDifferentIndexMeansNoMatchesAndNeverAnError()
    {
        using var missing = WingetCatalogIndex.Open(Path.Combine(folder, "none.db"));
        Assert.False(missing.IsAvailable);
        Assert.Null(missing.Correlate(new("Discord", "Discord Inc.")));
        Assert.False(WingetCatalogIndex.Open(null).IsAvailable);

        File.WriteAllText(Path.Combine(folder, "garbage.db"), "this is not a database");
        using var garbage = WingetCatalogIndex.Open(Path.Combine(folder, "garbage.db"));
        Assert.False(garbage.IsAvailable);

        using var other = WingetCatalogIndex.Open(Build(major: "3"));
        Assert.False(other.IsAvailable);
        Assert.Null(other.Correlate(new("Git", ProductCode: "{git-product}")));
    }

    [Fact]
    public void TheIndexIsFoundThroughTheWingetSourcePackageOrAFolderScan()
    {
        var package = Path.Combine(folder, "Microsoft.Winget.Source_2026.1.1.0_neutral__8wekyb3d8bbwe");
        Directory.CreateDirectory(Path.Combine(package, "Public"));
        File.WriteAllText(Path.Combine(package, "Public", "index.db"), "x");
        var appx = new FakeAppx([new("Microsoft.Winget.Source", "Winget Source", "Microsoft", "Microsoft.Winget.Source_8wekyb3d8bbwe", "Microsoft.Winget.Source_2026.1.1.0_neutral__8wekyb3d8bbwe", "2026.1.1.0", true, false, package)]);
        Assert.Equal(Path.Combine(package, "Public", "index.db"), WingetCatalogIndex.Locate(appx));
        // The WindowsApps folder cannot be listed without administrator rights, so the folder scan is only the fallback.
        Assert.Equal(Path.Combine(package, "Public", "index.db"), WingetCatalogIndex.Locate(new FakeAppx([]), folder));
        Assert.Null(WingetCatalogIndex.Locate(new FakeAppx([]), Path.Combine(folder, "nowhere")));
        Assert.Null(WingetCatalogIndex.Locate(new ThrowingAppx(), Path.Combine(folder, "nowhere")));
    }

    [Theory]
    [InlineData("Google Chrome", "googlechrome")]
    [InlineData("Google Chrome (64-bit)", "googlechrome")]
    [InlineData("MSYS2 Installer", "msys2")]
    [InlineData("Foo Setup", "foo")]
    [InlineData("Visual Studio Code (User)", "visualstudiocode")]
    [InlineData("Notepad++ (x64)", "notepad++")]
    [InlineData("Some App 2.3.0", "someapp")]
    [InlineData("Git", "git")]
    public void NamesAreNormalizedTheWayTheCatalogDoes(string name, string expected) => Assert.Equal(expected, WingetCatalogIndex.NormalizeName(name));

    [Theory]
    [InlineData("Google LLC", "google")]
    [InlineData("Discord Inc.", "discord")]
    [InlineData("The MSYS2 Developers", "themsys2developers")]
    [InlineData("Contoso GmbH & Co.", "contoso")]
    public void PublishersLoseTheirCompanyForms(string publisher, string expected) => Assert.Equal(expected, WingetCatalogIndex.NormalizePublisher(publisher));

    [Theory]
    [InlineData("Google LLC", "google", true)]
    [InlineData("Microsoft Corporation", "microsoftcorporation", true)]
    [InlineData("The MSYS2 Developers", "msys2", true)]            // a whole word of the installed publisher is in the catalog's
    [InlineData("Vendor", "vendorsoftware", true)]                  // one begins with the other
    [InlineData("Oracle", "orcl", false)]
    [InlineData("Git", "gitcommunity", false)]                      // too short to be a prefix
    public void PublishersAgreeByEqualityPrefixOrAWholeWord(string installed, string catalog, bool expected) =>
        Assert.Equal(expected, WingetCatalogIndex.PublishersAgree(installed, catalog));

    private sealed class FakeAppx(IReadOnlyList<AppxPackageInfo> packages) : IAppxInventory { public IReadOnlyList<AppxPackageInfo> Read() => packages; }
    private sealed class ThrowingAppx : IAppxInventory { public IReadOnlyList<AppxPackageInfo> Read() => throw new InvalidOperationException("no package manager"); }
}
