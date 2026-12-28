using System.Net;
using System.Net.Sockets;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Finding an app's own newest release and the one file of it that fits the installed copy: GitHub's pages, the update file of Electron apps, which file is chosen, and what the person decided about updates.</summary>
public sealed class ReleaseFinderTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-releases-" + Guid.NewGuid().ToString("N"));
    public ReleaseFinderTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    private const string HashA = "3f90ab72df67bd81e21cc4dd598eabac395a8ce74883f9b19121e5e1de9e1137";
    private const string HashB = "ce0bcf3f62633c33184a85a2a90f2fe3a77ccdc56d177ea06822db175d5d4da0";

    private static string Item(string path, string? hash) =>
        $"<li class=\"Box-row\"><a href=\"{path}\" rel=\"nofollow\"><span>x</span></a>{(hash is null ? "" : $"<span>sha256:{hash}</span><clipboard-copy value=\"sha256:{hash}\"></clipboard-copy>")}</li>";

    private static ReleaseAsset[] Files(params string[] names) => [.. names.Select(x => new ReleaseAsset(x, new Uri("https://github.com/o/r/releases/download/v1/" + x)))];

    // ---- GitHub's pages ----

    [Fact]
    public void EachFileOfAReleaseKeepsItsOwnChecksum()
    {
        var html = "<ul>" + Item("/o/r/releases/download/v2/App%20Setup.exe", HashA) + Item("/o/r/releases/download/v2/old.zip", null) + Item("/o/r/releases/download/v2/App.msi", HashB) + Item("/o/r/archive/refs/tags/v2.zip", null) + "</ul>";
        var assets = GitHubReleasePages.ParseAssets(html);
        Assert.Equal([("App Setup.exe", HashA), ("old.zip", null), ("App.msi", HashB)], assets.Select(x => (x.Name, x.Sha256)));
        Assert.All(assets, x => Assert.StartsWith("https://github.com/o/r/releases/download/v2/", x.Url.AbsoluteUri));
    }

    [Fact]
    public void APageThatChangedShapeGivesNoChecksumInsteadOfAWrongOne()
    {
        var both = $"<li><a href=\"/o/r/releases/download/v2/App.exe\">x</a> sha256:{HashA} sha256:{HashB}</li>";
        Assert.Null(Assert.Single(GitHubReleasePages.ParseAssets(both)).Sha256);
        Assert.Empty(GitHubReleasePages.ParseAssets("<li><a href=\"https://evil.example/o/r/releases/download/v2/App.exe\">x</a></li>"));
    }

    [Fact]
    public void TheApiGivesTheSameAndOnlyDownloadsOnGitHub()
    {
        var json = $$"""{"body":"## Changes\n- one","assets":[{"name":"App.exe","browser_download_url":"https://github.com/o/r/releases/download/v2/App.exe","digest":"sha256:{{HashA}}"},{"name":"B.exe","browser_download_url":"http://github.com/o/r/releases/download/v2/B.exe"},{"name":"C.exe","browser_download_url":"https://evil.example/releases/download/C.exe"}]}""";
        Assert.Equal(("App.exe", HashA), (GitHubReleasePages.ParseApiAssets(json).Single().Name, GitHubReleasePages.ParseApiAssets(json).Single().Sha256));
        Assert.StartsWith("## Changes", GitHubReleasePages.ParseApiNotes(json));
        Assert.Empty(GitHubReleasePages.ParseApiAssets("{ not json"));
    }

    [Fact]
    public void TheNewestReleaseOfAChannelSkipsOtherChannelsAndTagsThatAreNotVersions()
    {
        const string atom = "<link href=\"https://github.com/o/r/releases/tag/mobile%2F2.6.3\"/><link href=\"https://github.com/o/r/releases/tag/v1.0.0-beta.2\"/><link href=\"https://github.com/o/r/releases/tag/v0.9.1-nightly.20261228.1\"/><link href=\"https://github.com/o/r/releases/tag/v0.9.1-nightly.20261227.9\"/>";
        Assert.Equal("v0.9.1-nightly.20261228.1", GitHubReleasePages.NewestTag(atom, "nightly"));
        Assert.Equal("v1.0.0-beta.2", GitHubReleasePages.NewestTag(atom, "beta"));
        Assert.Null(GitHubReleasePages.NewestTag(atom, "alpha"));
    }

    // ---- Which file fits ----

    private static readonly ReleaseAsset[] WinMerge = Files("WinMerge-2.16.60.2-ARM64-Setup.exe", "WinMerge-2.16.60.2-Setup.exe", "WinMerge-2.16.60.2-x64-PerUser-Setup.exe", "WinMerge-2.16.60.2-x64-Setup.exe", "winmerge-2.16.60.2-x64-exe.zip", "winmerge-2.16.60.2-exe.zip");

    [Theory]
    [InlineData("x64", true, "WinMerge-2.16.60.2-x64-PerUser-Setup.exe")]
    [InlineData("x64", false, "WinMerge-2.16.60.2-x64-Setup.exe")]
    [InlineData("x86", false, "WinMerge-2.16.60.2-Setup.exe")]
    [InlineData("arm64", false, "WinMerge-2.16.60.2-ARM64-Setup.exe")]
    public void TheSetupForTheSameProcessorAndScopeIsChosen(string architecture, bool perUser, string expected) =>
        Assert.Equal(expected, ReleaseAssetPicker.Pick(WinMerge, InstalledForm.Inno, architecture, ["WinMerge x64 (Current user, 64-bit)", "WinMergeU"], perUser)?.Name);

    [Fact]
    public void EachKindOfInstallationGetsItsOwnKindOfFile()
    {
        var npp = Files("npp.8.9.9.1.Installer.arm64.exe", "npp.8.9.9.1.Installer.exe", "npp.8.9.9.1.Installer.x64.exe", "npp.8.9.9.1.Installer.x64.exe.sig", "npp.8.9.9.1.Installer.x64.msi", "npp.8.9.9.1.portable.arm64.zip", "npp.8.9.9.1.portable.x64.zip", "npp.8.9.9.1.portable.zip");
        string? Name(InstalledForm form) => ReleaseAssetPicker.Pick(npp, form, "x64", ["Notepad++ (64-bit x64)", "notepad++"], null)?.Name;
        Assert.Equal("npp.8.9.9.1.Installer.x64.exe", Name(InstalledForm.Nsis));
        Assert.Equal("npp.8.9.9.1.Installer.x64.msi", Name(InstalledForm.Msi));
        Assert.Equal("npp.8.9.9.1.portable.x64.zip", Name(InstalledForm.Portable));
        Assert.Null(Name(InstalledForm.Unknown));
    }

    [Fact]
    public void ThePlainEditionIsPreferredAndTwoEqualOnesAreNotGuessedBetween()
    {
        var gif = Files("ScreenToGif.2.43.2.Light.Portable.x64.zip", "ScreenToGif.2.43.2.Portable.x64.zip", "ScreenToGif.2.43.2.Portable.Arm64.zip", "ScreenToGif.2.43.2.Setup.x64.msi");
        Assert.Equal("ScreenToGif.2.43.2.Portable.x64.zip", ReleaseAssetPicker.Pick(gif, InstalledForm.Portable, "x64", ["ScreenToGif"], true)?.Name);
        Assert.Null(ReleaseAssetPicker.Pick(Files("App-red-x64.exe", "App-blue-x64.exe"), InstalledForm.Inno, "x64", ["App"], null));
    }

    [Theory]
    [InlineData("App-setup-linux-x64.exe")]
    [InlineData("App-1.2-debug-x64.exe")]
    [InlineData("App-1.2-portable.exe")]
    [InlineData("App-1.2-arm64-setup.exe")]
    [InlineData("App-1.2-win32.exe")]
    [InlineData("App-1.2.zip")]
    [InlineData("SHA256SUMS.txt")]
    public void AFileThatContradictsTheInstalledCopyIsNeverChosen(string name) => Assert.Null(ReleaseAssetPicker.Pick(Files(name), InstalledForm.Nsis, "x64", ["App"], null));

    [Fact]
    public void AWordOfTheAppsOwnNameIsNotHeldAgainstIt() =>
        Assert.Equal("Linux-Reader-Setup.exe", ReleaseAssetPicker.Pick(Files("Linux-Reader-Setup.exe"), InstalledForm.Inno, "x64", ["Linux Reader"], null)?.Name);

    [Theory]
    [InlineData("app-win32-x64.zip", "x64")]
    [InlineData("app-x86_64-pc-windows-msvc.msi", "x64")]
    [InlineData("app-i686.exe", "x86")]
    [InlineData("app-aarch64.msi", "arm64")]
    [InlineData("app-armv7.exe", "other")]
    [InlineData("app-setup.exe", null)]
    [InlineData("alarm-setup.exe", null)]
    public void TheProcessorIsReadFromWholeWords(string name, string? expected) => Assert.Equal(expected, ReleaseAssetPicker.ArchitectureOf(name));

    // ---- The feed inside an Electron app ----

    [Theory]
    [InlineData("provider: github\nowner: marktext\nrepo: marktext\n", "0.22.0", "github:marktext/marktext", "latest")]
    [InlineData("owner: pingdotgg\nrepo: t3code\nprovider: github\nreleaseType: prerelease\nchannel: nightly\n", "0.1.19-nightly.1", "github:pingdotgg/t3code", "nightly")]
    [InlineData("provider: github\nowner: o\nrepo: r\n", "2.0.0-beta.3", "github:o/r", "beta")]
    [InlineData("provider: generic\nurl: https://updates.example.com/app\n", "1.0", "feed:https://updates.example.com/app/", "latest")]
    [InlineData("provider: s3\nbucket: my-app\nregion: eu-west-1\npath: /win\n", "1.0", "feed:https://my-app.s3.eu-west-1.amazonaws.com/win/", "latest")]
    [InlineData("provider: spaces\nname: my-app\nregion: nyc3\n", "1.0", "feed:https://my-app.nyc3.digitaloceanspaces.com/", "latest")]
    public void TheAppsOwnUpdateAddressIsRead(string yml, string version, string key, string channel)
    {
        var source = ElectronUpdateFeed.ParseConfig(yml, version);
        Assert.Equal((key, channel), (source?.Key, source?.Channel));
    }

    [Theory]
    [InlineData("provider: generic\nurl: http://updates.example.com/app\n")]
    [InlineData("provider: generic\nurl: https://user:pass@updates.example.com/app\n")]
    [InlineData("provider: generic\nurl: https://updates.example.com/${arch}\n")]
    [InlineData("provider: github\nowner: o\nrepo: r\nprivate: true\n")]
    [InlineData("provider: github\nowner: o\nrepo: r\nhost: git.example.com\n")]
    [InlineData("provider: github\nowner: o/../x\nrepo: r\n")]
    [InlineData("provider: generic\nurl: https://updates.example.com\nchannel: ../../x\n")]
    [InlineData("provider: keygen\n")]
    [InlineData("")]
    public void AnAddressThatCannotBeTrustedOrReadIsNone(string yml) => Assert.Null(ElectronUpdateFeed.ParseConfig(yml, "1.0"));

    private static readonly string Sha = Convert.ToBase64String(new byte[64]);
    private static readonly string TwoSetups = $"version: 0.24.0\nfiles:\n- url: marktext-win-arm64-0.24.0-setup.exe\n  sha512: {Convert.ToBase64String([.. Enumerable.Repeat((byte)7, 64)])}\n  size: 1\n- url: marktext-win-x64-0.24.0-setup.exe\n  sha512: {Sha}\n  size: 2\npath: marktext-win-x64-0.24.0-setup.exe\nsha512: {Sha}\n";

    [Fact]
    public void TheSetupForThisProcessorIsTakenWithItsOwnChecksum()
    {
        var feed = new Uri("https://github.com/marktext/marktext/releases/download/v0.24.0/latest.yml");
        var x64 = ElectronUpdateFeed.ParseUpdate(TwoSetups, feed, "x64", gitHub: true)!;
        Assert.Equal(("0.24.0", "https://github.com/marktext/marktext/releases/download/v0.24.0/marktext-win-x64-0.24.0-setup.exe", true), (x64.Version, x64.Url.AbsoluteUri, x64.RolledOut));
        Assert.All(x64.Sha512, x => Assert.Equal(0, x));
        Assert.All(ElectronUpdateFeed.ParseUpdate(TwoSetups, feed, "arm64", gitHub: true)!.Sha512, x => Assert.Equal(7, x));
        Assert.Null(ElectronUpdateFeed.ParseUpdate(TwoSetups, feed, "x86", gitHub: true));
    }

    [Theory]
    [InlineData("version: 1.0\nfiles:\n  - url: A.exe\n    sha512: c2hvcnQ=\n")]
    [InlineData("version: 1.0\nfiles:\n  - url: A.zip\n    sha512: SHA\n")]
    [InlineData("version: 1.0\nfiles:\n  - url: http://evil.example/A.exe\n    sha512: SHA\n")]
    [InlineData("version: 1.0\nfiles:\n  - url: ../../A.exe\n    sha512: SHA\n")]
    [InlineData("files:\n  - url: A.exe\n    sha512: SHA\n")]
    public void AnUpdateFileWithoutAUsableSetupAndChecksumSaysNothing(string yml) => Assert.Null(ElectronUpdateFeed.ParseUpdate(yml.Replace("SHA", Sha), new Uri("https://x.example/latest.yml"), "x64", gitHub: false));

    [Fact]
    public void AStagedReleaseIsNotOfferedAndSpacesBecomeHyphensOnGitHub()
    {
        var yml = $"version: 1.0\npath: My App Setup 1.0.exe\nsha512: {Sha}\nstagingPercentage: 10\n";
        var update = ElectronUpdateFeed.ParseUpdate(yml, new Uri("https://github.com/o/r/releases/download/v1.0/latest.yml"), "x64", gitHub: true)!;
        Assert.EndsWith("/My-App-Setup-1.0.exe", update.Url.AbsoluteUri);
        Assert.False(update.RolledOut);
    }

    // ---- Where an app comes from ----

    private static ManagedPackage Program(string name = "Tool", string version = "1.0.0", string? url = "https://github.com/o/Tool", string key = "Tool_is1", string? where = null) =>
        new(ManagerKind.Winget, @"ARP\User\X64\" + key, name, version, UpdateUrl: url, InstallLocation: where);

    [Fact]
    public void WhatThePersonSaidWinsOverTheFeedAndTheFeedOverTheRegistry()
    {
        var where = Path.Combine(folder, "app"); Directory.CreateDirectory(Path.Combine(where, "resources"));
        var choices = new UpdateChoices(); var finder = new ReleaseFinder(choices);
        var app = Program(where: where);
        Assert.Equal("github:o/tool", finder.SourceOf(app)?.Key);
        File.WriteAllText(Path.Combine(where, "resources", "app-update.yml"), "provider: github\nowner: feed\nrepo: app\n");
        Assert.Equal((ReleaseSourceKind.ElectronGitHub, "github:feed/app"), (finder.SourceOf(app)!.Kind, finder.SourceOf(app)!.Key));
        choices.Change(app, x => x with { Repository = "me/mine" });
        Assert.Equal((ReleaseSourceKind.GitHub, "github:me/mine"), (finder.SourceOf(app)!.Kind, finder.SourceOf(app)!.Key));
    }

    [Fact]
    public void AnAppSomethingElseKeepsCurrentHasNoSource()
    {
        var finder = new ReleaseFinder(new UpdateChoices());
        Assert.Null(finder.SourceOf(Program() with { Held = true }));
        Assert.Null(finder.SourceOf(Program() with { CatalogId = "Google.Chrome" }));
        Assert.Null(finder.SourceOf(Program(key: "Steam App 730")));
        Assert.Null(finder.SourceOf(new(ManagerKind.Winget, @"MSIX\A_1.0.0.0_x64__abc123", "A", "1.0.0.0", UpdateUrl: "https://github.com/o/a")));
        Assert.Null(finder.SourceOf(new(ManagerKind.Scoop, "a", "A", "1.0", UpdateUrl: "https://github.com/o/a")));
        // A portable package WinGet unpacked: replacing its files behind WinGet's back would make WinGet lose track of it.
        Assert.Null(finder.SourceOf(new(ManagerKind.Winget, "sharkdp.fd", "fd", "10.0", UpdateUrl: "https://github.com/sharkdp/fd", UninstallString: "winget uninstall --product-code sharkdp.fd_x")));
    }

    private static byte[] Exe(string mark) => [.. "MZ"u8, .. new byte[5000], .. Encoding.Latin1.GetBytes(mark), .. new byte[64]];
    private const string Nsis = "\u00EF\u00BE\u00AD\u00DENullsoftInst";

    [Fact]
    public void AnInstallersOwnBytesSayWhatItIs()
    {
        InstallerEngine Read(byte[] bytes) => InstallerSniffer.Read(bytes);
        Assert.Equal(InstallerEngine.Nsis, Read(Exe(Nsis)));
        Assert.Equal(InstallerEngine.Inno, Read(Exe("Inno Setup Setup Data (6.4.0)")));
        Assert.Equal(InstallerEngine.Inno, Read([.. "MZ"u8, .. new byte[5000], .. Encoding.Unicode.GetBytes("This installation was built with Inno Setup.")]));
        Assert.Equal(InstallerEngine.Burn, Read([.. "MZ"u8, .. new byte[600], .. ".wixburn"u8, .. new byte[5000]]));
        Assert.Equal(InstallerEngine.Unknown, Read(Exe("the word .wixburn far into the file")));
        Assert.Equal(InstallerEngine.Msi, Read([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0]));
        Assert.Equal(InstallerEngine.Zip, Read([.. "PK\u0003\u0004"u8, 0]));
        Assert.Equal(InstallerEngine.Unknown, Read(Encoding.Latin1.GetBytes("<html>" + Nsis)));
        Assert.Equal(InstallerEngine.Unknown, Read([]));
    }

    [Fact]
    public void TheInstalledCopyIsDescribedFromItsUninstallerAndWindowsInstallersOwnRecord()
    {
        var where = Path.Combine(folder, "tool"); Directory.CreateDirectory(where);
        var main = Path.Combine(where, "Tool.exe"); var uninstaller = Path.Combine(where, "uninstall.exe");
        File.WriteAllBytes(main, Exe("")); File.WriteAllBytes(uninstaller, Exe(Nsis));
        ReleaseFinder Finder(bool? machine = null) => new(new UpdateChoices()) { ReadMachine = _ => 0x8664, MsiPerMachine = _ => machine };
        var app = Program(key: "Tool", where: where) with { UninstallString = $"\"{uninstaller}\" /S" };
        Assert.Equal(new InstalledCopyDetails(where, main, InstalledForm.Nsis, "x64", true), Finder().Describe(app));

        // The Windows entry of a package that supports both scopes does not say which one it is (Nushell's per-user copy is listed under the PC-wide key).
        var msi = app with { Id = @"ARP\Machine\X64\{A}", ProductCode = "{A}", UninstallString = "MsiExec.exe /X{A}" };
        Assert.Equal((InstalledForm.Msi, true), (Finder(machine: false).Describe(msi)!.Form, Finder(machine: false).Describe(msi)!.PerUser));
        Assert.False(Finder(machine: true).Describe(msi)!.PerUser);
        Assert.Null(Finder(machine: null).Describe(msi)!.PerUser);

        // TidyWindow has an updater of its own and never replaces itself from here.
        Assert.Null(new ReleaseFinder(new UpdateChoices()) { ReadMachine = _ => 0x8664, OwnFolder = where }.Describe(app));
    }

    // ---- What the check offers ----

    private sealed class Web(Func<Uri, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(answer(request.RequestUri!));
        }
    }

    private static HttpResponseMessage Redirect(string to) { var r = new HttpResponseMessage(HttpStatusCode.Found); r.Headers.Location = new Uri(to); return r; }
    private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private (ReleaseFinder Finder, ManagedPackage App) InnoApp(UpdateChoices choices, (InstallerSignature, string) signature)
    {
        var where = Path.Combine(folder, "inno"); Directory.CreateDirectory(where);
        File.WriteAllBytes(Path.Combine(where, "Tool.exe"), Exe("")); File.WriteAllBytes(Path.Combine(where, "unins000.exe"), Exe("Inno Setup Setup Data ("));
        return (new(choices) { ReadMachine = _ => 0x8664, Verify = _ => signature }, Program(where: where) with { UninstallString = $"\"{Path.Combine(where, "unins000.exe")}\"" });
    }

    private static Web GitHub(string file = "Tool-Setup-2.0.0.exe") => new(uri => uri.AbsolutePath.EndsWith("/releases/latest") ? Redirect("https://github.com/o/Tool/releases/tag/v2.0.0")
        : uri.AbsolutePath.Contains("/expanded_assets/") ? Ok(Item("/o/Tool/releases/download/v2.0.0/" + file, HashA)) : new(HttpStatusCode.NotFound));

    [Fact]
    public async Task ANewerReleaseWithAFittingFileIsAnUpdateAndTheApiIsNotAsked()
    {
        var choices = new UpdateChoices(); var web = GitHub();
        var (finder, app) = InnoApp(choices, (InstallerSignature.Unsigned, ""));
        using var check = new VendorUpdateCheck(web) { Releases = finder };
        var info = Assert.Single(await check.NewerAsync([app])).Value;
        Assert.Equal(new ReleaseOffer("github:o/tool", "github.com/o/Tool", "Tool-Setup-2.0.0.exe", NeedsApproval: true), info.Offer);
        Assert.DoesNotContain(web.Requests, x => x.Contains("api.github.com"));

        var row = InstallationService.WithVendorUpdate(app, info);
        Assert.True(row.CanQueueUpdate && row.CanUpdateFromRelease && row.NeedsReleaseApproval);
        // Asked once per source; another repository is another decision.
        choices.Change(app, x => x with { Approved = "github:o/tool" });
        Assert.False(Assert.Single(await check.NewerAsync([app])).Value.Offer!.NeedsApproval);
        Assert.False(choices.IsApproved(app, "github:someone/else"));
    }

    [Fact]
    public async Task ASignedAppNeedsNoApprovalAndABrokenSignatureIsOnlyLinkedTo()
    {
        var (signed, app) = InnoApp(new UpdateChoices(), (InstallerSignature.Valid, "Vendor"));
        using (var check = new VendorUpdateCheck(GitHub()) { Releases = signed }) Assert.False(Assert.Single(await check.NewerAsync([app])).Value.Offer!.NeedsApproval);
        var (broken, _) = InnoApp(new UpdateChoices(), (InstallerSignature.Invalid, ""));
        using (var check = new VendorUpdateCheck(GitHub()) { Releases = broken })
        {
            var info = Assert.Single(await check.NewerAsync([app])).Value;
            Assert.Null(info.Offer);
            Assert.Equal("https://github.com/o/Tool/releases/tag/v2.0.0", info.ReleaseUrl);
        }
    }

    [Fact]
    public async Task AnAppWinGetCoversIsOnlyToldAboutAReleaseThatCanBeInstalled()
    {
        var (finder, app) = InnoApp(new UpdateChoices(), (InstallerSignature.Valid, "Vendor"));
        var managed = app with { CatalogId = "Vendor.Tool" };
        using (var check = new VendorUpdateCheck(GitHub()) { Releases = finder }) Assert.NotNull(Assert.Single(await check.NewerAsync([managed])).Value.Offer);
        using (var check = new VendorUpdateCheck(GitHub("Tool-2.0.0.tar.gz")) { Releases = finder })
        {
            Assert.Empty(await check.NewerAsync([managed]));
            Assert.Null(Assert.Single(await check.NewerAsync([app])).Value.Offer);
        }
        // WinGet's own update is the better answer, and nothing else is asked.
        var web = GitHub();
        using (var check = new VendorUpdateCheck(web) { Releases = finder }) Assert.Empty(await check.NewerAsync([managed with { AvailableVersion = "1.5" }]));
        Assert.Empty(web.Requests);
    }

    [Fact]
    public async Task TheSourceThePersonNamedGoesBeforeAPackageManagersOffer()
    {
        var choices = new UpdateChoices();
        var (finder, app) = InnoApp(choices, (InstallerSignature.Valid, "Vendor"));
        var offered = app with { CatalogId = "Vendor.Tool", AvailableVersion = "1.5" };
        choices.Change(offered, x => x with { Repository = "o/Tool" });
        using var check = new VendorUpdateCheck(GitHub()) { Releases = finder };
        var row = InstallationService.WithVendorUpdate(offered, Assert.Single(await check.NewerAsync([offered])).Value);
        Assert.Equal((null, "2.0.0", true), (row.AvailableVersion, row.ExternalVersion, row.CanUpdateFromRelease));
        // With nothing it can install there, what the package manager offers stays.
        using var none = new VendorUpdateCheck(GitHub("Tool-2.0.0.tar.gz")) { Releases = finder };
        Assert.Empty(await none.NewerAsync([offered]));
    }

    [Fact]
    public async Task AReleaseWithoutAnUpdateFileIsStillFoundByItsFiles()
    {
        var where = Path.Combine(folder, "lucid"); Directory.CreateDirectory(Path.Combine(where, "resources"));
        File.WriteAllText(Path.Combine(where, "resources", "app-update.yml"), "owner: o\nrepo: Tool\nprovider: github\n");
        File.WriteAllBytes(Path.Combine(where, "Tool.exe"), Exe("")); File.WriteAllBytes(Path.Combine(where, "Uninstall Tool.exe"), Exe(Nsis));
        var finder = new ReleaseFinder(new UpdateChoices()) { ReadMachine = _ => 0x8664, Verify = _ => (InstallerSignature.Unsigned, "") };
        var app = Program("Tool 1.0.0", key: "guid", url: null, where: where) with { UninstallString = $"\"{Path.Combine(where, "Uninstall Tool.exe")}\" /currentuser" };
        using var check = new VendorUpdateCheck(GitHub("Tool-2.0.0-win-x64.exe")) { Releases = finder };
        Assert.Equal("Tool-2.0.0-win-x64.exe", Assert.Single(await check.NewerAsync([app])).Value.Offer?.AssetName);
        Assert.Equal(InstalledForm.Electron, finder.Describe(app)!.Form);
    }

    [Fact]
    public async Task ARenamedRepositoryIsFollowedOnGitHubOnly()
    {
        using var moved = new LiveReleaseReader(new Web(uri => uri.AbsolutePath.StartsWith("/old/") ? Redirect("https://github.com/new/name/releases/latest") : Redirect("https://github.com/new/name/releases/tag/v3.0")));
        Assert.Equal("v3.0", await moved.LatestTagAsync("old", "name", default));
        using var elsewhere = new LiveReleaseReader(new Web(_ => Redirect("https://evil.example/new/name/releases/latest")));
        Assert.Null(await elsewhere.LatestTagAsync("old", "name", default));
    }

    // ---- What the person decided ----

    [Fact]
    public void ASkippedVersionIsHiddenUntilANewerOneAndAnAppCanBeLeftAloneAltogether()
    {
        var path = Path.Combine(folder, "choices.json");
        var app = Program() with { AvailableVersion = "2.0.0", CatalogId = "V.T" };
        new UpdateChoices(path).Change(app, x => x with { Skipped = "2.0.0" });
        var choices = new UpdateChoices(path);
        var hidden = choices.Apply(app);
        Assert.Equal((null, PackageNoteKind.Skipped, false), (hidden.AvailableVersion, hidden.NoteKind, hidden.HasUpdateInfo));
        Assert.Equal("2.1.0", choices.Apply(app with { AvailableVersion = "2.1.0" }).AvailableVersion);
        choices.Change(app, x => x with { Skipped = null, Ignored = true });
        var off = choices.Apply(app with { AvailableVersion = null, ExternalVersion = "9.0", Release = new("k", "n", "a", false) });
        Assert.Equal((null, null, PackageNoteKind.UpdatesOff, false), (off.ExternalVersion, off.Release, off.NoteKind, off.CanQueueUpdate));
        choices.Change(app, x => x with { Ignored = false });
        Assert.Same(app, choices.Apply(app));
        Assert.Null(new UpdateChoices(path).Find(app));
    }

    [Fact]
    public void AChoiceFollowsTheAppToItsNewIdButNeverToAnAmbiguousName()
    {
        var choices = new UpdateChoices();
        choices.Change(Program("Nushell", key: "{OLD}"), x => x with { Repository = "nushell/nushell" });
        Assert.Equal("nushell/nushell", choices.Find(Program("Nushell", key: "{NEW}"))?.Repository);
        choices.Change(Program("LucidFrame 2.3.0", key: "a"), x => x with { Ignored = true });
        Assert.True(choices.Find(Program("LucidFrame 2.4.0", key: "b"))!.Ignored);
        Assert.Null(choices.Find(Program("Nu", key: "{NEW}")));
        Assert.Null(choices.Find(new(ManagerKind.Scoop, "Nushell", "Nushell", "1.0")));
    }

    [Theory]
    [InlineData("LucidFrame 2.3.0", "LucidFrame")]
    [InlineData("Vireo version 0.24.0", "Vireo")]
    [InlineData("T3 Code (Nightly) 0.1.19-nightly.20261228.6924", "T3 Code (Nightly)")]
    [InlineData("7-Zip 24.08 (x64)", "7-Zip")]
    [InlineData("Notepad++ (64-bit x64)", "Notepad++ (64-bit x64)")]
    [InlineData("Office 365", "Office 365")]
    public void AVersionInANameIsNotPartOfIt(string name, string expected) => Assert.Equal(expected, UpdateChoices.PlainName(name));

    [Fact]
    public void ADamagedFileIsNoDecisions()
    {
        var path = Path.Combine(folder, "bad.json");
        File.WriteAllText(path, "{ not json");
        Assert.Null(new UpdateChoices(path).Find(Program()));
        File.WriteAllText(path, """{"Apps":{"Winget:x:False":null}}""");
        Assert.Null(new UpdateChoices(path).Find(Program()));
    }

    // ---- What's new ----

    [Fact]
    public async Task ReleaseNotesComeFromTheReleaseOrFromWinGetsManifestOfTheOfferedVersion()
    {
        var api = """{"body":"## 2.0\n- better"}""";
        using var github = new LiveReleaseReader(new Web(uri => uri.Host == "api.github.com" ? Ok(api) : new(HttpStatusCode.NotFound)));
        var release = Program() with { ExternalVersion = "2.0.0", ExternalReleaseUrl = "https://github.com/o/Tool/releases/tag/v2.0.0" };
        Assert.Equal(new ReleaseNotes("## 2.0\n- better", release.ExternalReleaseUrl), await new ReleaseNotesLookup(github).FindAsync(release, default));

        const string yaml = "PackageIdentifier: V.T\nReleaseNotes: |-\n  - first\n    - nested\n\n  - second\nReleaseNotesUrl: https://example.com/notes\nManifestType: defaultLocale\n";
        using var winget = new LiveReleaseReader(new Web(uri => uri.AbsolutePath.EndsWith("/v/V/T/2.0.0/V.T.locale.en-US.yaml") ? Ok(yaml) : new(HttpStatusCode.NotFound)));
        var managed = new ManagedPackage(ManagerKind.Winget, "V.T", "T", "1.0", "2.0.0");
        Assert.Equal(new ReleaseNotes("- first\n  - nested\n\n- second", "https://example.com/notes"), await new ReleaseNotesLookup(winget).FindAsync(managed, default));
        Assert.False(ReleaseNotesLookup.Has(managed with { AvailableVersion = null }));
        Assert.False(ReleaseNotesLookup.Has(new(ManagerKind.Scoop, "a", "A", "1.0", "2.0")));
    }

    // ---- A dead address of a download server ----

    [Fact]
    public async Task ASilentAddressDoesNotHoldUpTheOthers()
    {
        IPAddress dead = IPAddress.Parse("192.0.2.1"), alive = IPAddress.Parse("192.0.2.2");
        var started = DateTime.UtcNow;
        using var winner = await RacingConnect.RaceAsync([dead, alive], async (address, token) =>
        {
            if (address.Equals(dead)) await Task.Delay(Timeout.Infinite, token);
            return new Opened(address);
        }, TimeSpan.FromMilliseconds(50), default);
        Assert.Equal(alive, winner.Address);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ARefusedAddressIsPassedOverAtOnceAndTheLastFailureIsTold()
    {
        IPAddress[] addresses = [IPAddress.Parse("192.0.2.1"), IPAddress.Parse("192.0.2.2")];
        using var winner = await RacingConnect.RaceAsync(addresses, (address, _) => address.Equals(addresses[0]) ? Task.FromException<Opened>(new SocketException((int)SocketError.ConnectionRefused)) : Task.FromResult(new Opened(address)), TimeSpan.FromHours(1), default);
        Assert.Equal(addresses[1], winner.Address);
        await Assert.ThrowsAsync<SocketException>(() => RacingConnect.RaceAsync(addresses, (_, _) => Task.FromException<Opened>(new SocketException((int)SocketError.HostUnreachable)), TimeSpan.FromHours(1), default));
        using var stop = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RacingConnect.RaceAsync(addresses, async (address, token) => { await Task.Delay(Timeout.Infinite, token); return new Opened(address); }, TimeSpan.FromMilliseconds(5), stop.Token));
    }

    private sealed class Opened(IPAddress address) : IDisposable { public IPAddress Address => address; public void Dispose() { } }
}
