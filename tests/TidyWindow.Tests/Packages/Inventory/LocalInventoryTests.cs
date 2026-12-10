using System.Runtime.Versioning;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Installed page's first layer: what Windows itself reports, merged with WinGet's list; Scoop and Chocolatey read from disk; portable apps; platform noise.</summary>
public sealed class LocalInventoryTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-local-" + Guid.NewGuid().ToString("N"));

    public LocalInventoryTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private static ManagedPackage Winget(string id, string name, string version, string source = "winget") => new(ManagerKind.Winget, id, name, version, Source: source);

    // ---- merging WinGet's list with Windows' own ----

    [Fact]
    public void AProgramInBothListsIsOneRowThatKeepsWingetsIdentityAndInheritsWhatOnlyWindowsKnows()
    {
        var winget = new[] { Winget("Git.Git", "Git", "2.56.0"), Winget(@"ARP\Machine\X64\{GUID}", "Roblox Player", "Unknown", "") with { VersionUnknown = true } };
        var local = new[]
        {
            Winget(@"ARP\Machine\X64\Git_is1", "Git", "2.56.0", "") with { InstallLocation = @"C:\Program Files\Git", Publisher = "The Git Development Community", UninstallString = "unins000.exe", ProductCode = "{GIT}", UpdateUrl = "https://git-scm.com/" },
            Winget(@"ARP\Machine\X64\{GUID}", "Roblox Player", "0.745", "") with { InstallLocation = @"C:\Roblox", Publisher = "Roblox Corporation" }
        };

        var merged = InstallationOutput.MergeWindowsApps(winget, local);

        Assert.Equal(2, merged.Count);
        var git = merged.Single(x => x.Id == "Git.Git");
        Assert.Equal((@"C:\Program Files\Git", "The Git Development Community", "{GIT}", "https://git-scm.com/"), (git.InstallLocation, git.Publisher, git.ProductCode, git.UpdateUrl));
        // WinGet printed "Unknown"; Windows' own record of the version is better.
        var roblox = merged.Single(x => x.Id == @"ARP\Machine\X64\{GUID}");
        Assert.Equal(("0.745", false), (roblox.Version, roblox.VersionUnknown));
        Assert.Equal(@"C:\Roblox", roblox.InstallLocation);
    }

    [Fact]
    public void AVerifiedCatalogIdFoldsAProgramIntoThePackageWingetListsAndAnythingElseIsItsOwnRow()
    {
        var winget = new[] { Winget("Google.Chrome", "Chrome", "142.0") };
        var local = new[]
        {
            Winget(@"ARP\Machine\X86\Google Chrome", "Google Chrome", "142.0", "") with { CatalogId = "Google.Chrome", InstallLocation = @"C:\Chrome", AvailableVersion = "143.0" },
            Winget(@"ARP\User\X64\Discord", "Discord", "1.0.9271", "") with { CatalogId = "Discord.Discord", AvailableVersion = "1.0.9272" },
            Winget(@"PORTABLE\Tool_1234ABCD", "Tool", "1.0", "")
        };

        var merged = InstallationOutput.MergeWindowsApps(winget, local);

        Assert.Equal(["Google.Chrome", @"ARP\User\X64\Discord", @"PORTABLE\Tool_1234ABCD"], merged.Select(x => x.Id).ToArray());
        // Folded in: WinGet itself decides whether the package has an update, so the local guess is not carried onto a package row.
        Assert.Null(merged[0].AvailableVersion);
        Assert.Equal(@"C:\Chrome", merged[0].InstallLocation);
        // Not listed by WinGet: the row keeps the catalog's verdict, so it can be updated.
        Assert.True(merged[1].Updatable);
        Assert.Equal("1.0.9272", merged[1].AvailableVersion);
        Assert.Equal(AppOrigin.Portable, merged[2].Origin);
        Assert.False(merged[2].Updatable);
    }

    [Fact]
    public void ANameThatTwoPackagesShareIsNotMergedByGuessing()
    {
        var winget = new[] { Winget("A.Tool", "Tool", "1"), Winget("B.Tool", "Tool", "2") };
        var merged = InstallationOutput.MergeWindowsApps(winget, [Winget(@"ARP\Machine\X64\Tool", "Tool", "1", "")]);
        Assert.Equal(3, merged.Count);
    }

    [Fact]
    public void WithoutWingetWindowsOwnListIsTheWholeList()
    {
        var local = new[] { Winget(@"ARP\Machine\X64\A", "A", "1", ""), Winget(@"MSIX\B_1.0.0.0_x64__x", "B", "1.0.0.0", "") };
        Assert.Equal(2, InstallationOutput.MergeWindowsApps([], local).Count);
    }

    [Theory]
    [InlineData(ManagerKind.Winget, "Microsoft.VCLibs.140.00.UWPDesktop", true)]
    [InlineData(ManagerKind.Winget, "Microsoft.UI.Xaml.2.8", true)]
    [InlineData(ManagerKind.Winget, "Microsoft.WindowsAppRuntime.1.8", true)]
    [InlineData(ManagerKind.Winget, "Microsoft.DotNet.Native.Runtime.2.2", true)]
    [InlineData(ManagerKind.Winget, "Microsoft.VCRedist.2015+.x64", false)]       // a program Windows' own list shows
    [InlineData(ManagerKind.Winget, "Microsoft.UIXamlTool", false)]
    [InlineData(ManagerKind.Chocolatey, "chocolatey-core.extension", true)]
    [InlineData(ManagerKind.Chocolatey, "chocolatey-windowsupdate.extension", true)]
    [InlineData(ManagerKind.Chocolatey, "KB2919355", true)]
    [InlineData(ManagerKind.Chocolatey, "chocolateygui", false)]
    [InlineData(ManagerKind.Chocolatey, "git", false)]
    public void RuntimeLibrariesAndChocolateyPlumbingAreNotApps(ManagerKind manager, string id, bool hidden) =>
        Assert.Equal(hidden, InstallationOutput.IsPlatformComponent(new(manager, id, id, "1.0")));

    [Fact]
    public void AChocolateyCompanionIsHiddenOnlyWhileItsParentIsInstalled()
    {
        ManagedPackage Choco(string id) => new(ManagerKind.Chocolatey, id, id, "1.0");
        var both = InstallationOutput.WithoutPlatformComponents([Choco("vscode"), Choco("vscode.install"), Choco("python.portable"), Choco("git.install"), Choco("git")]);
        Assert.Equal(["vscode", "python.portable", "git"], both.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void AChocolateyParentRemembersTheCompanionsItHidesInChocolateysOwnOrder()
    {
        ManagedPackage Choco(string id) => new(ManagerKind.Chocolatey, id, id, "1.0");
        var shown = InstallationOutput.WithoutPlatformComponents([Choco("7zip.commandline"), Choco("7ZIP.Portable"), Choco("7zip"), Choco("7zip.install"), Choco("python.portable"), Choco("tool.install"), Choco("tool"), Choco("solo")]);
        Assert.Equal(["7zip", "python.portable", "tool", "solo"], shown.Select(x => x.Id).ToArray());
        Assert.Equal(["7zip.install", "7ZIP.Portable", "7zip.commandline"], shown[0].Companions);
        Assert.Equal(["tool.install"], shown[2].Companions);
        // Standalone companions and packages without companions have none to uninstall along.
        Assert.Null(shown[1].Companions);
        Assert.Null(shown[3].Companions);
    }

    [Fact]
    public void AChocolateyCompanionOfAnotherManagersPackageIsNotHiddenAndNothingIsAttachedAcrossManagers()
    {
        var shown = InstallationOutput.WithoutPlatformComponents([new(ManagerKind.Winget, "7zip", "7zip", "1.0"), new(ManagerKind.Chocolatey, "7zip.install", "7zip.install", "1.0")]);
        Assert.Equal(["7zip", "7zip.install"], shown.Select(x => x.Id).ToArray());
        Assert.All(shown, x => Assert.Null(x.Companions));
    }

    // ---- Windows' own list ----

    [Fact]
    public void ThePackedGuidsInWindowsInstallerRecordsAreUnscrambled()
    {
        Assert.Equal("{AC76BA86-7AD7-1033-7B44-AC0F074E4100}", WindowsInstalledApps.UnpackGuid("68AB67CA7DA73301B744CAF070E41400"));
        Assert.Null(WindowsInstalledApps.UnpackGuid("not a guid"));
        Assert.Null(WindowsInstalledApps.UnpackGuid("68AB67CA7DA73301B744CAF070E4140Z"));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheRegistryReaderKeepsEveryFieldTheMergeNeedsAndNeverDropsAProgramForHavingNoVersion()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (apps, _) = WindowsInstalledApps.Read(listedByWindows: true);
        Assert.NotEmpty(apps);
        Assert.All(apps, x => Assert.False(string.IsNullOrWhiteSpace(x.Name)));
        // Every program has the identity WinGet would give it: ARP\{Machine|User}\{arch}\{registry key}.
        Assert.All(apps, x => Assert.StartsWith(@"ARP\", x.ArpId));
        Assert.Contains(apps, x => x.Publisher is { Length: > 0 });
    }

    [Fact]
    public void ALocalInventoryBuiltFromTheRegistryAppxAndPortableLayersChecksEachAgainstTheCatalog()
    {
        var chrome = new InstalledApp(null, null, "Google Chrome", "142.0.7444.60", Publisher: "Google LLC", InstallLocation: @"C:\Chrome", ArpId: @"ARP\Machine\X86\Google Chrome");
        var odd = new InstalledApp(null, null, "Unknown Thing", "", Publisher: "Nobody", ArpId: @"ARP\Machine\X64\Thing", DisplayIcon: @"C:\Thing\thing.exe,0");
        var appx = new FakeAppx([new("Microsoft.WindowsNotepad", "Notepad", "Microsoft", "Microsoft.WindowsNotepad_8wekyb3d8bbwe", "Microsoft.WindowsNotepad_11.2607.14.0_x64__8wekyb3d8bbwe", "11.2607.14.0", true, false, @"C:\WindowsApps\notepad"),
            new("Microsoft.Windows.Shell", "Shell", "Microsoft", "x_y", "Microsoft.Windows.Shell_1.0.0.0_x64__y", "1.0.0.0", false, true)]);
        var local = new LocalInventory(appx, () => WingetCatalogIndex.Open(ChromeIndex())) { ReadRegistry = () => ([chrome, odd], []), ScanPortable = false };

        var read = local.Read();

        Assert.Equal(3, read.Apps.Count);   // the system-signed package is left out
        var found = read.Apps.Single(x => x.Name == "Google Chrome");
        Assert.Equal(("Google.Chrome", "143.0.7500.1", @"ARP\Machine\X86\Google Chrome"), (found.CatalogId, found.AvailableVersion, found.Id));
        Assert.True(found.Updatable);
        Assert.True(found.CanQueueUpdate);
        var blank = read.Apps.Single(x => x.Name == "Unknown Thing");
        Assert.True(blank.VersionUnknown);
        Assert.Null(blank.CatalogId);
        Assert.False(blank.CanQueueUpdate);
        Assert.Equal(AppOrigin.StoreApp, read.Apps.Single(x => x.Name == "Notepad").Origin);
    }

    [Fact]
    public void TheIconFactsOfAProgramAndAStoreAppSurviveTheLocalRead()
    {
        var thing = new InstalledApp(null, null, "Unknown Thing", "1.0", Publisher: "Nobody", ArpId: @"ARP\Machine\X64\Thing", DisplayIcon: @"C:\Thing\thing.exe,0");
        var appx = new FakeAppx([new("Microsoft.WindowsNotepad", "Notepad", "Microsoft", "Microsoft.WindowsNotepad_8wekyb3d8bbwe", "Microsoft.WindowsNotepad_11.2607.14.0_x64__8wekyb3d8bbwe", "11.2607.14.0", true, false, @"C:\WindowsApps\notepad")]);
        var read = new LocalInventory(appx, () => WingetCatalogIndex.Open(ChromeIndex())) { ReadRegistry = () => ([thing], []), ScanPortable = false }.Read();

        Assert.Equal(@"C:\Thing\thing.exe,0", read.Apps.Single(x => x.Name == "Unknown Thing").DisplayIcon);
        Assert.Equal("Microsoft.WindowsNotepad_8wekyb3d8bbwe", read.Apps.Single(x => x.Name == "Notepad").PackageFamilyName);
    }

    [Fact]
    public void AMergedRowInheritsTheIconFactsOnlyWindowsKnowsAndKeepsWingetsOwn()
    {
        var winget = new[] { Winget("Git.Git", "Git", "2.56.0"), Winget("Acme.Tool", "Acme Tool", "1.0") with { DisplayIcon = @"C:\own.ico" } };
        var local = new[]
        {
            Winget(@"ARP\Machine\X64\Git_is1", "Git", "2.56.0", "") with { DisplayIcon = @"C:\Program Files\Git\git.exe,0", PackageFamilyName = "Git_fam" },
            Winget(@"ARP\Machine\X64\Acme", "Acme Tool", "1.0", "") with { DisplayIcon = @"C:\other.ico" }
        };
        var merged = InstallationOutput.MergeWindowsApps(winget, local);

        var git = merged.Single(x => x.Id == "Git.Git");
        Assert.Equal((@"C:\Program Files\Git\git.exe,0", "Git_fam"), (git.DisplayIcon, git.PackageFamilyName));
        Assert.Equal(@"C:\own.ico", merged.Single(x => x.Id == "Acme.Tool").DisplayIcon);
    }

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

    // ---- Scoop and Chocolatey from disk ----

    private string ScoopRoot()
    {
        var root = Path.Combine(folder, "scoop");
        void App(string name, string version, string install, string? latest = null, string bucket = "main")
        {
            var current = Path.Combine(root, "apps", name, "current");
            Directory.CreateDirectory(current);
            File.WriteAllText(Path.Combine(current, "manifest.json"), $$"""{"version":"{{version}}"}""");
            File.WriteAllText(Path.Combine(current, "install.json"), install);
            if (latest is null) return;
            Directory.CreateDirectory(Path.Combine(root, "buckets", bucket, "bucket"));
            File.WriteAllText(Path.Combine(root, "buckets", bucket, "bucket", name + ".json"), $$"""{"version":"{{latest}}"}""");
        }
        App("git", "2.45.0", """{"bucket":"main","architecture":"64bit"}""", latest: "2.46.1");
        App("7zip", "24.07", """{"bucket":"main","hold":true}""", latest: "24.08");
        App("bat", "0.24.0", """{"bucket":"main"}""", latest: "0.23.0");                 // the bucket is behind: no update, never a downgrade
        App("nightly-tool", "nightly-20260101", """{"bucket":"main"}""", latest: "nightly");
        App("fromurl", "1.0", """{"url":"https://example.com/fromurl.json"}""");          // no bucket: left alone
        Directory.CreateDirectory(Path.Combine(root, "apps", "scoop", "current"));        // Scoop itself is not an app on the list
        Directory.CreateDirectory(Path.Combine(root, "apps", "empty"));                     // a leftover folder with nothing in it
        return root;
    }

    [Fact]
    public void ScoopsInstalledAppsAreReadFromItsOwnFilesAndUpdatesFromItsBuckets()
    {
        var root = ScoopRoot();
        var installed = ScoopDisk.ReadInstalled(root)!;

        Assert.Equal(["7zip", "bat", "fromurl", "git", "nightly-tool"], installed.Select(x => x.Id).Order().ToArray());
        Assert.True(installed.Single(x => x.Id == "7zip").Held);
        Assert.Equal("2.45.0", installed.Single(x => x.Id == "git").Version);

        var updated = ScoopDisk.WithUpdates(root, null, installed).ToDictionary(x => x.Id);
        Assert.Equal("2.46.1", updated["git"].AvailableVersion);
        Assert.Equal("24.08", updated["7zip"].AvailableVersion);   // held apps are listed with the update, and the page shows them as pinned
        Assert.Null(updated["bat"].AvailableVersion);
        Assert.Null(updated["fromurl"].AvailableVersion);
        Assert.Null(updated["nightly-tool"].AvailableVersion);
    }

    [Fact]
    public void ScoopWithNoAppsFolderIsNotReadFromDisk() => Assert.Null(ScoopDisk.ReadInstalled(Path.Combine(folder, "nowhere")));

    [Fact]
    public async Task ScoopIsListedAndCheckedWithoutStartingPowerShellWhenItsFilesAreThere()
    {
        var root = ScoopRoot();
        var runner = new Scripted(_ => throw new InvalidOperationException("no process may be started"));
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator()) { ScoopGlobal = null };
        var status = new ManagerStatus(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Scoop), ManagerHealth.Ready, "1", Path.Combine(root, "shims", "scoop.ps1"), "Ready");

        var inventory = await service.ReadAsync(status);

        Assert.Null(inventory.Error); Assert.Null(inventory.UpdateError);
        Assert.Equal("2.46.1", inventory.Packages.Single(x => x.Id == "git").AvailableVersion);
        Assert.Equal(5, inventory.Packages.Count);
    }

    private string ChocolateyRoot()
    {
        var root = Path.Combine(folder, "choco");
        void Package(string id, string version, bool compact = false)
        {
            var directory = Path.Combine(root, "lib", id);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, id + ".nuspec"), compact
                ? $"<?xml version=\"1.0\"?><package><metadata><id>{id}</id><version>{version}</version></metadata></package>"
                : $"<?xml version=\"1.0\"?>\n<package xmlns=\"http://schemas.microsoft.com/packaging/2015/06/nuspec.xsd\">\n  <metadata>\n    <id>{id}</id>\n    <version>{version}</version>\n    <dependencies><dependency id=\"other\" version=\"1.0\" /></dependencies>\n  </metadata>\n</package>");
        }
        Package("git", "2.45.1"); Package("git.install", "2.45.1", compact: true); Package("chocolatey", "2.4.0"); Package("chocolatey-core.extension", "1.4.0"); Package("python", "3.13.0");
        Directory.CreateDirectory(Path.Combine(root, "lib", "nonuspec"));
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        return root;
    }

    [Fact]
    public void ChocolateysInstalledPackagesAreReadFromTheirNuspecFiles()
    {
        var installed = ChocolateyDisk.ReadInstalled(ChocolateyRoot())!;
        Assert.Equal(["chocolatey", "chocolatey-core.extension", "git", "git.install", "python"], installed.Select(x => x.Id).Order().ToArray());
        Assert.Equal("2.45.1", installed.Single(x => x.Id == "git.install").Version);
        Assert.All(installed, x => Assert.Equal("chocolatey", x.Source));
        Assert.Null(ChocolateyDisk.ReadInstalled(Path.Combine(folder, "nowhere")));
    }

    [Fact]
    public void ScoopAppsKnowTheirFolderAndTheirHomepageFromTheirManifest()
    {
        var root = Path.Combine(folder, "scoop-details");
        void App(string name, string manifest)
        {
            var current = Path.Combine(root, "apps", name, "current");
            Directory.CreateDirectory(current);
            File.WriteAllText(Path.Combine(current, "manifest.json"), manifest);
        }
        App("ripgrep", """{"version":"14.1.0","homepage":"https://github.com/BurntSushi/ripgrep"}""");
        App("odd", """{"version":"1.0","homepage":"file:///C:/Windows/System32/calc.exe"}""");
        App("bare", """{"version":"2.0"}""");

        var apps = ScoopDisk.ReadInstalled(root)!.ToDictionary(x => x.Id);

        Assert.Equal(Path.Combine(root, "apps", "ripgrep", "current"), apps["ripgrep"].InstallLocation);
        Assert.Equal("https://github.com/BurntSushi/ripgrep", apps["ripgrep"].UpdateUrl);
        // Only a web address is kept; an app with none still has its folder.
        Assert.Null(apps["odd"].UpdateUrl);
        Assert.Null(apps["bare"].UpdateUrl);
        Assert.Equal(Path.Combine(root, "apps", "bare", "current"), apps["bare"].InstallLocation);

        // What `scoop list` printed gets the same two facts from disk.
        var listed = ScoopDisk.WithDetails(root, null, [new(ManagerKind.Scoop, "ripgrep", "ripgrep", "14.1.0"), new(ManagerKind.Scoop, "gone", "gone", "1.0")]);
        Assert.Equal("https://github.com/BurntSushi/ripgrep", listed[0].UpdateUrl);
        Assert.Equal(Path.Combine(root, "apps", "ripgrep", "current"), listed[0].InstallLocation);
        Assert.Null(listed[1].InstallLocation);
    }

    [Fact]
    public void ChocolateyPackagesKnowTheirWebsitePublisherAndProgramFolder()
    {
        var root = Path.Combine(folder, "choco-details");
        void Package(string id, string metadata, params string[] files)
        {
            var directory = Path.Combine(root, "lib", id);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, id + ".nuspec"), $"<?xml version=\"1.0\"?><package xmlns=\"http://schemas.microsoft.com/packaging/2015/06/nuspec.xsd\"><metadata><id>{id}</id><version>1.0</version>{metadata}<dependencies><dependency id=\"other\" version=\"1.0\" /></dependencies></metadata></package>");
            foreach (var file in files) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(directory, file))!); File.WriteAllText(Path.Combine(directory, file), "x"); }
        }
        Package("tool", "<authors>Acme</authors><owners>Owner</owners><projectUrl>https://acme.example/tool</projectUrl><docsUrl>https://acme.example/docs</docsUrl>", @"tools\tool.exe");
        Package("docs", "<owners>Owner</owners><projectUrl>ftp://acme.example</projectUrl><docsUrl>https://acme.example/docs</docsUrl>", @"docs.exe");
        Package("libonly", "<projectUrl>javascript:alert(1)</projectUrl>", "libonly.1.0.nupkg");

        var apps = ChocolateyDisk.ReadInstalled(root)!.ToDictionary(x => x.Id);

        Assert.Equal(("https://acme.example/tool", "Acme", Path.Combine(root, "lib", "tool", "tools")), (apps["tool"].UpdateUrl, apps["tool"].Publisher, apps["tool"].InstallLocation));
        // The docs address stands in for a missing or non-web project address, the owners for missing authors, and the package folder holds a program directly.
        Assert.Equal(("https://acme.example/docs", "Owner", Path.Combine(root, "lib", "docs")), (apps["docs"].UpdateUrl, apps["docs"].Publisher, apps["docs"].InstallLocation));
        // A package that only holds its .nupkg has no folder worth opening, and a web address that is not one is dropped.
        Assert.Null(apps["libonly"].UpdateUrl);
        Assert.Null(apps["libonly"].Publisher);
        Assert.Null(apps["libonly"].InstallLocation);
    }

    [Fact]
    public void APackageInWingetsOwnFolderHasThatFolderWhenNothingElseNamedOne()
    {
        var packages = Path.Combine(folder, "winget-packages");
        Directory.CreateDirectory(Path.Combine(packages, "Starship.Starship_Microsoft.Winget.Source_8wekyb3d8bbwe"));
        Directory.CreateDirectory(Path.Combine(packages, "Other.Tool_Microsoft.Winget.Source_8wekyb3d8bbwe"));
        var apps = new[]
        {
            Winget("Starship.Starship", "Starship", "1.0"),
            Winget("Other.Tool", "Tool", "1.0") with { InstallLocation = @"C:\Tools\Other" },
            Winget("Not.Installed", "Nope", "1.0"),
            Winget(@"ARP\Machine\X64\Starship", "Starship ARP", "1.0"),
            Winget("Starship.*", "Wild", "1.0")
        };

        var result = InstallationOutput.WithWingetPackageFolders(apps, [packages]);

        Assert.Equal(Path.Combine(packages, "Starship.Starship_Microsoft.Winget.Source_8wekyb3d8bbwe"), result[0].InstallLocation);
        Assert.Equal(@"C:\Tools\Other", result[1].InstallLocation);
        Assert.All(result.Skip(2), x => Assert.Null(x.InstallLocation));
        // No Packages folder at all leaves the list as it was.
        Assert.Same(apps, InstallationOutput.WithWingetPackageFolders(apps, [Path.Combine(folder, "nowhere")]));
    }

    [Fact]
    public async Task ChocolateyIsListedFromDiskWhileOutdatedStillAsksChocolatey()
    {
        var root = ChocolateyRoot();
        var asked = new List<string>();
        var runner = new Scripted(command => { asked.Add(string.Join(' ', command.Arguments)); return new(0, "python|3.13.0|3.13.2|false\r\n", ""); });
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator());
        var status = new ManagerStatus(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Chocolatey), ManagerHealth.Ready, "2.4.0", Path.Combine(root, "bin", "choco.exe"), "Ready");
        ManagedInventory? early = null;

        var inventory = await service.ReadAsync(status, installedReady: new Progress(x => early = x));

        // The list came from disk (no `list` command), minus Chocolatey itself, its extension and the .install companion of git.
        Assert.Equal(["git", "python"], inventory.Packages.Select(x => x.Id).Order().ToArray());
        Assert.Equal(["outdated --limit-output --no-progress"], asked);
        Assert.Equal("3.13.2", inventory.Packages.Single(x => x.Id == "python").AvailableVersion);
        Assert.Equal(2, early!.Packages.Count);
    }

    [Fact]
    public async Task ChocolateyIsAskedForItsListWhenItsFolderCannotBeRead()
    {
        var asked = new List<string>();
        var runner = new Scripted(command => { asked.Add(string.Join(' ', command.Arguments)); return new(0, command.Arguments[0] == "list" ? "git|2.45.1\r\n" : "", ""); });
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator());
        var status = new ManagerStatus(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Chocolatey), ManagerHealth.Ready, "2.4.0", Path.Combine(folder, "none", "bin", "choco.exe"), "Ready");
        var inventory = await service.ReadAsync(status);
        Assert.Contains(asked, x => x.StartsWith("list"));
        Assert.Equal("git", Assert.Single(inventory.Packages).Id);
    }

    // ---- portable apps ----

    private static string Notepad => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");

    [Fact]
    public void AProgramInTheUserProgramFolderIsFoundWithItsRealVersionAndEmptyOrHelperOnlyFoldersAreNot()
    {
        if (!File.Exists(Notepad)) return;
        var programs = Path.Combine(folder, "local", "Programs");
        Directory.CreateDirectory(Path.Combine(programs, "Tool"));
        File.Copy(Notepad, Path.Combine(programs, "Tool", "tool.exe"));
        Directory.CreateDirectory(Path.Combine(programs, "Leftover"));                                   // nothing in it
        Directory.CreateDirectory(Path.Combine(programs, "OnlyUninstaller"));
        File.Copy(Notepad, Path.Combine(programs, "OnlyUninstaller", "unins000.exe"));
        Directory.CreateDirectory(Path.Combine(programs, "Vendor", "Inner"));                            // a vendor folder, the program one level down
        File.Copy(Notepad, Path.Combine(programs, "Vendor", "Inner", "inner.exe"));
        Directory.CreateDirectory(Path.Combine(programs, "Two"));                                         // two programs and none named like the folder
        File.Copy(Notepad, Path.Combine(programs, "Two", "a.exe")); File.Copy(Notepad, Path.Combine(programs, "Two", "b.exe"));
        var scanner = new PortableAppScanner { LocalAppData = Path.Combine(folder, "local"), StartMenuFolders = [] };

        var found = scanner.Scan([], _ => false);

        Assert.Equal(["Inner", "Tool"], found.Select(x => x.Name).Order().ToArray());
        var tool = found.Single(x => x.Name == "Tool");
        Assert.NotEmpty(tool.Version);
        Assert.StartsWith(@"PORTABLE\", tool.Id);
        Assert.True(PackageOutputParser.IsWindowsId(tool.Id));
        Assert.Equal(tool.Id, found.Single(x => x.Name == "Tool").Id);   // stable
        Assert.Equal(AppOrigin.Portable, new ManagedPackage(ManagerKind.Winget, tool.Id, tool.Name, tool.Version).Origin);
    }

    [Fact]
    public void AProgramAnotherSourceAlreadyAccountsForIsNotListedAgain()
    {
        if (!File.Exists(Notepad)) return;
        var programs = Path.Combine(folder, "local", "Programs");
        Directory.CreateDirectory(Path.Combine(programs, "Registered")); File.Copy(Notepad, Path.Combine(programs, "Registered", "registered.exe"));
        Directory.CreateDirectory(Path.Combine(programs, "Named")); File.Copy(Notepad, Path.Combine(programs, "Named", "named.exe"));
        Directory.CreateDirectory(Path.Combine(programs, "Fresh")); File.Copy(Notepad, Path.Combine(programs, "Fresh", "fresh.exe"));
        var scanner = new PortableAppScanner { LocalAppData = Path.Combine(folder, "local"), StartMenuFolders = [] };

        var found = scanner.Scan([Path.Combine(programs, "Registered")], name => name == "Named");

        Assert.Equal("Fresh", Assert.Single(found).Name);
    }

    [Fact]
    public void AStartMenuShortcutToAProgramOutsideWindowsIsFoundAndOneToWindowsItselfIsNot()
    {
        if (!File.Exists(Notepad)) return;
        var start = Path.Combine(folder, "start"); Directory.CreateDirectory(start);
        var tools = Path.Combine(folder, "tools"); Directory.CreateDirectory(tools);
        File.Copy(Notepad, Path.Combine(tools, "mytool.exe"));
        File.WriteAllText(Path.Combine(start, "My Tool.lnk"), "x"); File.WriteAllText(Path.Combine(start, "Notepad.lnk"), "x"); File.WriteAllText(Path.Combine(start, "Uninstall.lnk"), "x");
        File.Copy(Notepad, Path.Combine(tools, "unins000.exe"));
        var targets = new Dictionary<string, string> { ["My Tool.lnk"] = Path.Combine(tools, "mytool.exe"), ["Notepad.lnk"] = Notepad, ["Uninstall.lnk"] = Path.Combine(tools, "unins000.exe") };
        var scanner = new PortableAppScanner { LocalAppData = Path.Combine(folder, "none"), StartMenuFolders = [start], UserProfile = folder, ShortcutTarget = path => targets[Path.GetFileName(path)] };

        var found = scanner.Scan([], _ => false);

        Assert.Equal("My Tool", Assert.Single(found).Name);
    }

    [Fact]
    public void AShortcutToAProgramOutsideTheUsersOwnFoldersOrOneOfSeveralInAFolderIsNotAnApp()
    {
        if (!File.Exists(Notepad)) return;
        var start = Path.Combine(folder, "start"); Directory.CreateDirectory(start);
        var profile = Path.Combine(folder, "profile"); var python = Path.Combine(profile, "Python"); var elsewhere = Path.Combine(folder, "programfiles", "Kit");
        Directory.CreateDirectory(python); Directory.CreateDirectory(elsewhere); Directory.CreateDirectory(Path.Combine(profile, "Solo"));
        foreach (var path in new[] { Path.Combine(python, "python.exe"), Path.Combine(python, "pythonw.exe"), Path.Combine(elsewhere, "kit.exe"), Path.Combine(profile, "Solo", "solo.exe") }) File.Copy(Notepad, path);
        foreach (var name in new[] { "Python.lnk", "IDLE.lnk", "Kit.lnk", "Solo.lnk" }) File.WriteAllText(Path.Combine(start, name), "x");
        var targets = new Dictionary<string, string> { ["Python.lnk"] = Path.Combine(python, "python.exe"), ["IDLE.lnk"] = Path.Combine(python, "pythonw.exe"), ["Kit.lnk"] = Path.Combine(elsewhere, "kit.exe"), ["Solo.lnk"] = Path.Combine(profile, "Solo", "solo.exe") };
        var scanner = new PortableAppScanner { LocalAppData = Path.Combine(folder, "none"), StartMenuFolders = [start], UserProfile = profile, ShortcutTarget = path => targets[Path.GetFileName(path)] };

        // Python has two entry points in one folder, and the Kit is outside the profile: only the program that stands alone is an app.
        Assert.Equal("Solo", Assert.Single(scanner.Scan([], _ => false)).Name);
    }

    [Fact]
    public void ARealShortcutFilesLocalPathIsReadWithoutTheShell()
    {
        const string target = @"C:\Tools\mytool.exe";
        var path = Path.Combine(folder, "real.lnk");
        File.WriteAllBytes(path, Shortcut(target));
        Assert.Equal(target, PortableAppScanner.ReadShortcutTarget(path));
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Null(PortableAppScanner.ReadShortcutTarget(path));
    }

    /// <summary>The smallest Shell Link a program can make: header, then a LinkInfo block holding a local path (what Explorer writes for a plain shortcut).</summary>
    private static byte[] Shortcut(string target)
    {
        using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
        writer.Write(0x4C); writer.Write(new byte[16]); writer.Write(0x2u);          // header size, CLSID, flags: HasLinkInfo
        writer.Write(new byte[0x4C - 24]);
        var path = Encoding.Default.GetBytes(target + "\0"); var suffix = new byte[] { 0 };
        const int headerSize = 0x1C; const int volume = 0x10;
        var localOffset = headerSize + volume; var suffixOffset = localOffset + path.Length;
        writer.Write(suffixOffset + suffix.Length);                                   // LinkInfoSize
        writer.Write(headerSize); writer.Write(1u);                                   // header size, flags: VolumeIDAndLocalBasePath
        writer.Write(headerSize); writer.Write(localOffset); writer.Write(0); writer.Write(suffixOffset);
        writer.Write(volume); writer.Write(3u); writer.Write(0u); writer.Write(volume); // VolumeID: size, drive type, serial, label offset
        writer.Write(path); writer.Write(suffix);
        return stream.ToArray();
    }

    // ---- the saved list ----

    [Fact]
    public void WhatWindowsTaughtThePageSurvivesTheSavedList()
    {
        var snapshot = new InstalledSnapshot(Path.Combine(folder, "installed.json"));
        snapshot.Save([Winget(@"ARP\Machine\X86\Google Chrome", "Google Chrome", "142.0", "") with
        {
            CatalogId = "Google.Chrome", Publisher = "Google LLC", InstallLocation = @"C:\Chrome", UpdateUrl = "https://www.google.com/chrome/", VersionUnknown = true, AvailableVersion = "143.0",
            DisplayIcon = @"C:\Chrome\chrome.exe,0", PackageFamilyName = "Google.Chrome_abc"
        }]);

        var loaded = Assert.Single(snapshot.Load());

        Assert.Equal(("Google.Chrome", "Google LLC", @"C:\Chrome", "https://www.google.com/chrome/", true, "143.0"),
            (loaded.CatalogId, loaded.Publisher, loaded.InstallLocation, loaded.UpdateUrl, loaded.VersionUnknown, loaded.AvailableVersion));
        Assert.True(loaded.Updatable);
        // What the icon is found from is kept too, so a row restored from the saved list can already show its picture.
        Assert.Equal((@"C:\Chrome\chrome.exe,0", "Google.Chrome_abc"), (loaded.DisplayIcon, loaded.PackageFamilyName));
        // A list saved before those facts were kept (format 2) is read as no list at all.
        File.WriteAllText(Path.Combine(folder, "two.json"), """{"Format":2,"Apps":[{"Manager":"Winget","Id":"A.B","Name":"A","Version":"1"}]}""");
        Assert.Empty(new InstalledSnapshot(Path.Combine(folder, "two.json")).Load());
        // An older saved list (format 1) is read as no list at all.
        File.WriteAllText(Path.Combine(folder, "old.json"), """{"Format":1,"Apps":[{"Manager":"Winget","Id":"A.B","Name":"A","Version":"1"}]}""");
        Assert.Empty(new InstalledSnapshot(Path.Combine(folder, "old.json")).Load());
    }

    // ---- fakes ----

    private sealed class FakeAppx(IReadOnlyList<AppxPackageInfo> packages) : IAppxInventory { public IReadOnlyList<AppxPackageInfo> Read() => packages; }
    private sealed class Progress(Action<ManagedInventory> report) : IProgress<ManagedInventory> { public void Report(ManagedInventory value) => report(value); }
    private sealed class Scripted(Func<CommandSpec, CommandResult> answer) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => Task.FromResult(answer(command));
    }
    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "manager.exe";
        public string PowerShell => "powershell.exe";
    }
}
