using System.Net;
using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Updates the package managers do not know yet: a vendor's own feed (Roblox) and GitHub's latest release (found from the redirect of /releases/latest, never the API).</summary>
[SupportedOSPlatform("windows")]
public sealed class VendorUpdateCheckTests : IDisposable
{
    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url)> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add((request.Method, request.RequestUri!.ToString()));
            return Task.FromResult(answer(request));
        }
    }

    private sealed class Hang : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) { await Task.Delay(Timeout.Infinite, cancellationToken); return new(HttpStatusCode.OK); }
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new HttpRequestException("No network.");
    }

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-vendor-" + Guid.NewGuid().ToString("N"));
    public VendorUpdateCheckTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    private static HttpResponseMessage Redirect(string location, HttpStatusCode status = HttpStatusCode.Found)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private static ManagedPackage Program(string name, string version, string? url, string key = "App") =>
        new(ManagerKind.Winget, $@"ARP\User\X64\{key}", name, version, UpdateUrl: url);

    private static ManagedPackage Roblox(string version = "0.749.0.7491426", string id = "Roblox.Roblox", string? location = null) =>
        new(ManagerKind.Winget, id, id.EndsWith("Studio") ? "Roblox Studio" : "Roblox Player", version, InstallLocation: location);

    // ---- addresses and tags ----

    [Theory]
    [InlineData("https://github.com/Cosmos-0118/TidyWindow", "Cosmos-0118", "TidyWindow")]
    [InlineData("https://github.com/Cosmos-0118/TidyWindow/", "Cosmos-0118", "TidyWindow")]
    [InlineData("https://github.com/o/r/releases", "o", "r")]
    [InlineData("https://github.com/o/r/releases/tag/v1.2.3", "o", "r")]
    [InlineData("http://www.github.com/o/r.git", "o", "r")]
    [InlineData("https://github.com/o/some.repo-name_1?tab=readme", "o", "some.repo-name_1")]
    public void AGitHubRepositoryIsFoundInAnyOfItsPages(string url, string owner, string repo) => Assert.Equal((owner, repo), VendorUpdateCheck.Repository(url));

    [Theory]
    [InlineData("https://github.com/microsoft")]
    [InlineData("https://github.com/sponsors/someone")]
    [InlineData("https://gist.github.com/o/r")]
    [InlineData("https://example.com/o/r")]
    [InlineData("https://github.com/o/r/some/deep/path")]
    [InlineData("")]
    [InlineData(null)]
    public void AnythingElseIsNotARepository(string? url) => Assert.Null(VendorUpdateCheck.Repository(url));

    [Theory]
    [InlineData("v2.8.0", "2.8.0")]
    [InlineData("V2.8.0", "2.8.0")]
    [InlineData("2.8.0", "2.8.0")]
    [InlineData("app-v1.2.3", "1.2.3")]
    [InlineData("Parley-1.4.0", "1.4.0")]
    [InlineData("v1.2.3-beta.1", "1.2.3-beta.1")]
    [InlineData("nightly", null)]
    [InlineData("latest", null)]
    [InlineData("2024-01-01", null)]
    [InlineData("build-42", null)]
    [InlineData("", null)]
    public void ATagIsAVersionOnlyWhenItNamesADottedNumber(string tag, string? expected) => Assert.Equal(expected, VendorUpdateCheck.VersionOfTag(tag));

    [Theory]
    [InlineData("https://github.com/o/r/releases/tag/v2.8.0", "v2.8.0")]
    [InlineData("/o/r/releases/tag/v2.8.0", "v2.8.0")]
    [InlineData("https://github.com/o/r/releases/tag/app%2Fv1.0.0", "app/v1.0.0")]
    [InlineData("https://github.com/o/r/releases", null)]
    [InlineData("https://github.com/login?return_to=x", null)]
    public void TheTagComesFromTheRedirect(string location, string? tag) => Assert.Equal(tag, VendorUpdateCheck.TagOf(new Uri(location, UriKind.RelativeOrAbsolute)));

    // ---- GitHub releases ----

    [Fact]
    public async Task ANewerGitHubReleaseIsFoundFromTheRedirectWithAHeadRequestAndNoApi()
    {
        var handler = new Fake(_ => Redirect("https://github.com/Cosmos-0118/TidyWindow/releases/tag/v2.8.0"));
        using var check = new VendorUpdateCheck(handler);
        var app = Program("TidyWindow", "2.7.0", "https://github.com/Cosmos-0118/TidyWindow");

        var found = await check.NewerAsync([app]);

        var info = Assert.Single(found).Value;
        Assert.Equal(("2.8.0", "https://github.com/Cosmos-0118/TidyWindow/releases/tag/v2.8.0", false), (info.Version, info.ReleaseUrl, info.Direct));
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Head, request.Method);
        Assert.Equal("https://github.com/Cosmos-0118/TidyWindow/releases/latest", request.Url);
        Assert.DoesNotContain("api.github.com", request.Url);
    }

    [Fact]
    public async Task ARelativeRedirectAndAPrefixedTagWork()
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Redirect("/o/Parley/releases/tag/Parley-v1.4.0", HttpStatusCode.MovedPermanently)));
        var found = await check.NewerAsync([Program("Parley", "1.3.9", "https://github.com/o/Parley/releases")]);
        Assert.Equal("1.4.0", Assert.Single(found).Value.Version);
    }

    [Theory]
    [InlineData("2.8.0")]          // the same release
    [InlineData("2.9.1")]          // newer than the latest release: never a downgrade
    [InlineData("2.8.0-nightly.7")] // a pre-release build of that number or later is not offered the stable release
    public async Task AnAppThatIsCurrentOrAheadIsNotOfferedAnything(string installed)
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Redirect("https://github.com/o/r/releases/tag/v2.8.0")));
        Assert.Empty(await check.NewerAsync([Program("R", installed, "https://github.com/o/r")]));
    }

    [Fact]
    public async Task ARepositoryWithoutReleasesOrThatIsGoneSaysNothing()
    {
        using var none = new VendorUpdateCheck(new Fake(_ => Redirect("https://github.com/o/r/releases")));
        Assert.Empty(await none.NewerAsync([Program("R", "1.0", "https://github.com/o/r")]));
        using var gone = new VendorUpdateCheck(new Fake(_ => new(HttpStatusCode.NotFound)));
        Assert.Empty(await gone.NewerAsync([Program("R", "1.0", "https://github.com/o/r")]));
        using var odd = new VendorUpdateCheck(new Fake(_ => Redirect("https://github.com/o/r/releases/tag/nightly")));
        Assert.Empty(await odd.NewerAsync([Program("R", "1.0", "https://github.com/o/r")]));
    }

    [Fact]
    public async Task OfflineBlockedOrRateLimitedNeverFailsTheCheck()
    {
        using var offline = new VendorUpdateCheck(new Offline());
        Assert.Empty(await offline.NewerAsync([Program("R", "1.0", "https://github.com/o/r"), Roblox()]));
        using var limited = new VendorUpdateCheck(new Fake(_ => new(HttpStatusCode.TooManyRequests)));
        Assert.Empty(await limited.NewerAsync([Program("R", "1.0", "https://github.com/o/r")]));
        using var broken = new VendorUpdateCheck(new Fake(_ => Json("{ not json")));
        Assert.Empty(await broken.NewerAsync([Roblox()]));
    }

    [Fact]
    public async Task ASlowNetworkIsGivenUpOnWithinTheBudget()
    {
        using var check = new VendorUpdateCheck(new Hang()) { Budget = TimeSpan.FromMilliseconds(150) };
        var started = DateTime.UtcNow;
        Assert.Empty(await check.NewerAsync([Program("R", "1.0", "https://github.com/o/r"), Roblox()]));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AnAnswerIsReusedAndASharedRepositoryIsAskedOnce()
    {
        var handler = new Fake(_ => Redirect("https://github.com/o/r/releases/tag/v2.0.0"));
        using var check = new VendorUpdateCheck(handler);
        var a = Program("R", "1.0", "https://github.com/o/r", "a"); var b = Program("R 32-bit", "1.0", "https://github.com/O/R/releases", "b");

        var first = await check.NewerAsync([a, b]);
        var second = await check.NewerAsync([a]);

        Assert.Equal(2, first.Count);
        Assert.Single(second);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ARateLimitIsNotRememberedButAnAnswerIs()
    {
        var calls = 0;
        var handler = new Fake(_ => ++calls == 1 ? new(HttpStatusCode.TooManyRequests) : Redirect("https://github.com/o/r/releases/tag/v2.0.0"));
        using var check = new VendorUpdateCheck(handler);
        var app = Program("R", "1.0", "https://github.com/o/r");

        Assert.Empty(await check.NewerAsync([app]));
        Assert.Single(await check.NewerAsync([app]));
        Assert.Single(await check.NewerAsync([app]));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task OnlyAppsNoPackageManagerCoversAreLookedUpOnGitHub()
    {
        var handler = new Fake(_ => Redirect("https://github.com/o/r/releases/tag/v9.0.0"));
        using var check = new VendorUpdateCheck(handler);
        const string url = "https://github.com/o/r";
        ManagedPackage[] skipped =
        [
            new(ManagerKind.Winget, "Vendor.App", "A", "1.0", UpdateUrl: url),                                            // a WinGet package: WinGet is the answer
            Program("B", "1.0", url, "b") with { CatalogId = "Vendor.B" },                                                // verified in the catalog
            Program("C", "1.0", url, "c") with { AvailableVersion = "1.5" },                                              // already has an update
            Program("D", "1.0", url, "d") with { Held = true },
            Program("E", "Unknown", url, "e"),                                                                            // no usable installed version
            Program("F", "1.0", "https://example.com/o/r", "f"),
            new(ManagerKind.Scoop, "g", "G", "1.0", UpdateUrl: url)
        ];

        Assert.Empty(await check.NewerAsync(skipped));
        Assert.Empty(handler.Requests);
    }

    // ---- Chrome, Firefox and VS Code: the vendors' public version feeds ----

    // Early Stable (160, 0.5% of PCs) is listed first; the build everyone else is on (159) is the one a PC is offered.
    private const string ChromeJson = """{"releases":[{"name":"chrome/platforms/win64/channels/stable/versions/160.0.8195.19/releases/1","version":"160.0.8195.19","fraction":0.005},{"name":"chrome/platforms/win64/channels/stable/versions/159.0.8154.59/releases/2","version":"159.0.8154.59","fraction":1}]}""";
    private const string FirefoxJson = """{"FIREFOX_DEVEDITION":"163.0b1","FIREFOX_ESR":"153.9.0esr","LATEST_FIREFOX_RELEASED_DEVEL_VERSION":"163.0b1","LATEST_FIREFOX_VERSION":"162.0","FIREFOX_NIGHTLY":"164.0a1"}""";
    private const string StableCodeJson = """{"url":"https://example.invalid/VSCodeUserSetup-x64-1.150.0.exe","name":"1.150.0","version":"1c2d3e4f","productVersion":"1.150.0","sha256hash":"0000000000000000000000000000000000000000000000000000000000000000"}""";
    private const string ThunderbirdJson = """{"LATEST_THUNDERBIRD_DEVEL_VERSION":"164.0b3","LATEST_THUNDERBIRD_NIGHTLY_VERSION":"165.0a1","LATEST_THUNDERBIRD_VERSION":"163.0","THUNDERBIRD_ESR":"153.9.0esr","THUNDERBIRD_ESR_NEXT":""}""";
    private const string EdgeJson = """[{"Product":"Stable","Releases":[{"Platform":"Windows","Architecture":"x64","ProductVersion":"157.0.1.1"},{"Platform":"Windows","Architecture":"x64","ProductVersion":"158.0.4370.61"},{"Platform":"Windows","Architecture":"arm64","ProductVersion":"158.0.4370.50"},{"Platform":"MacOS","Architecture":"universal","ProductVersion":"159.0.1.1"}]},{"Product":"Beta","Releases":[{"Platform":"Windows","Architecture":"x64","ProductVersion":"159.0.4400.10"}]},{"Product":"Dev","Releases":[{"Platform":"Windows","Architecture":"x64","ProductVersion":"160.0.4420.1"}]},{"Product":"Canary","Releases":[{"Platform":"Windows","Architecture":"x64","ProductVersion":"161.0.4440.0"}]}]""";
    private const string InsidersJson = """{"url":"https://example.invalid/VSCodeUserSetup-x64-1.150.0-insider.exe","name":"1.150.0-insider","version":"455c7d91","productVersion":"1.150.0-insider"}""";
    private static ManagedPackage Pkg(string id, string version) => new(ManagerKind.Winget, id, id, version);

    [Theory]
    [InlineData("Google.Chrome", "stable")]
    [InlineData("Google.Chrome.EXE", "stable")]
    [InlineData("Google.Chrome.Beta", "beta")]
    [InlineData("Google.Chrome.Beta.EXE", "beta")]
    [InlineData("Google.Chrome.Dev", "dev")]
    [InlineData("Google.Chrome.Dev.EXE", "dev")]
    [InlineData("Google.Chrome.Canary", "canary")]
    public async Task ChromeIsCheckedAgainstItsOwnChannelsVersionHistoryAndOffersADirectUpdate(string id, string channel)
    {
        var handler = new Fake(_ => Json(ChromeJson));
        using var check = new VendorUpdateCheck(handler);

        var info = Assert.Single(await check.NewerAsync([Pkg(id, "158.0.8127.108")])).Value;

        Assert.Equal(("159.0.8154.59", null, true, false), (info.Version, info.ReleaseUrl, info.Direct, info.Authoritative));
        Assert.Equal($"https://versionhistory.googleapis.com/v1/chrome/platforms/win64/channels/{channel}/versions/all/releases?filter=endtime=none&order_by=version desc&pageSize=20", Assert.Single(handler.Requests).Url); // the space is %20 on the wire
    }

    [Theory]
    [InlineData("""{"releases":[{"version":"160.0.8195.19","fraction":0.005},{"version":"159.0.8154.59","fraction":1}]}""", "159.0.8154.59")]      // Early Stable is not offered
    [InlineData("""{"releases":[{"version":"159.0.8154.59","fraction":0.5},{"version":"158.0.8127.108","fraction":0.5}]}""", "159.0.8154.59")]   // two wide releases: the newer
    [InlineData("""{"releases":[{"version":"160.0.8195.19","fraction":0.099},{"version":"159.0.8154.59","fraction":0.495},{"version":"158.0.8127.108","fraction":0.2475},{"version":"157.0.8100.1","fraction":0.2475}]}""", "159.0.8154.59")] // a three-way split: the biggest cohort
    [InlineData("""{"releases":[{"version":"160.0.8195.19","fraction":0.3333},{"version":"159.0.8154.59","fraction":0.3333},{"version":"158.0.8127.108","fraction":0.3333}]}""", "160.0.8195.19")] // equal cohorts: the newest
    [InlineData("""{"releases":[{"version":"160.0.8195.19","fraction":0.01},{"version":"159.0.8154.59","fraction":0.2}]}""", null)]            // nothing is widely rolled out yet
    [InlineData("""{"releases":[{"version":"160.0.8195.19"},{"version":"159.0.8154.59","fraction":1}]}""", "159.0.8154.59")]               // no fraction counts as none
    [InlineData("""{"releases":[{"version":"Unknown","fraction":1},{"fraction":1},{"version":"159.0.8154.59","fraction":"all"}]}""", null)]  // unreadable entries are skipped
    [InlineData("""{"releases":[]}""", null)]
    [InlineData("""{"versions":[{"version":"159.0.8154.59"}]}""", null)]
    [InlineData("[]", null)]
    public void ChromesNewestReleaseIsTheOneThatHasReachedMostPCs(string json, string? expected) => Assert.Equal(expected, VendorUpdateCheck.ChromeVersion(json));

    [Fact]
    public async Task ChromeStillOnlyInEarlyStableIsNotOfferedAnUpdate()
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json("""{"releases":[{"version":"160.0.8195.19","fraction":0.005}]}""")));
        Assert.Empty(await check.NewerAsync([Pkg("Google.Chrome", "158.0.8127.108")]));
    }

    [Fact]
    public async Task AChromeThatWingetLagsBehindGetsTheRealUpdateButWingetsOwnLaterOfferIsKept()
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json(ChromeJson)));
        var chrome = Pkg("Google.Chrome", "158.0.8127.108");
        var info = Assert.Single(await check.NewerAsync([chrome])).Value;

        // Chrome's own updater (Omaha) installs it, so it is queued like any update.
        var updated = InstallationService.WithVendorUpdate(chrome, info);
        Assert.Equal("159.0.8154.59", updated.AvailableVersion);
        Assert.True(updated.HasNativeUpdater);
        // A catalog-correlated registry entry is the same app.
        var arp = Pkg(@"ARP\Machine\X64\Google Chrome", "158.0.8127.108") with { CatalogId = "Google.Chrome" };
        Assert.Equal("159.0.8154.59", Assert.Single(await check.NewerAsync([arp])).Value.Version);
        // WinGet already at or past the vendor's number keeps its own offer.
        Assert.Equal("159.0.8154.59", InstallationService.WithVendorUpdate(chrome with { AvailableVersion = "159.0.8154.59" }, info).AvailableVersion);
        Assert.Equal("160.0.1.1", InstallationService.WithVendorUpdate(chrome with { AvailableVersion = "160.0.1.1" }, info).AvailableVersion);
    }

    [Theory]
    [InlineData("159.0.8154.59")]
    [InlineData("160.0.1.1")]
    public async Task AChromeThatIsCurrentOrAheadOfTheFeedGetsNothing(string installed)
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json(ChromeJson)));
        Assert.Empty(await check.NewerAsync([Pkg("Google.Chrome", installed)]));
    }

    [Fact]
    public async Task OneFirefoxFeedRequestCoversEveryChannelAndEachGetsItsOwnVersion()
    {
        var handler = new Fake(_ => Json(FirefoxJson));
        using var check = new VendorUpdateCheck(handler);
        var stable = Pkg("Mozilla.Firefox", "161.0");
        var german = Pkg("Mozilla.Firefox.de", "161.0");
        var beta = Pkg("Mozilla.Firefox.Beta", "162.0b3");
        var dev = Pkg("Mozilla.Firefox.DeveloperEdition", "162.0b3");
        var esr = Pkg("Mozilla.Firefox.ESR", "153.8.0");
        var esrFrench = Pkg("Mozilla.Firefox.ESR.fr", "153.8.0");

        var found = await check.NewerAsync([stable, german, beta, dev, esr, esrFrench]);

        Assert.Equal("https://product-details.mozilla.org/1.0/firefox_versions.json", Assert.Single(handler.Requests).Url);
        Assert.Equal(["162.0", "162.0", "163.0b1", "163.0b1", "153.9.0", "153.9.0"], new[] { stable, german, beta, dev, esr, esrFrench }.Select(x => found[x.Key].Version));
        // Firefox updates itself in the background (NativeUpdate): the offer is an installable update, not a link.
        Assert.All(found.Values, x => Assert.Equal((null, true), (x.ReleaseUrl, x.Direct)));
    }

    [Theory]
    [InlineData("153.9.0")]
    [InlineData("153.9.0esr")]
    [InlineData("153.10.0")]
    public async Task AFirefoxEsrAtTheFeedsVersionIsCurrentWhateverItSpellsItsVersionAs(string installed)
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json(FirefoxJson)));
        Assert.Empty(await check.NewerAsync([Pkg("Mozilla.Firefox.ESR", installed)]));
    }

    [Fact]
    public async Task AFirefoxUpdateIsQueuedLikeAnyOtherAndWingetsOwnLaterOfferIsKept()
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json(FirefoxJson)));
        var firefox = Pkg("Mozilla.Firefox", "161.0");
        var info = Assert.Single(await check.NewerAsync([firefox])).Value;

        var updated = InstallationService.WithVendorUpdate(firefox, info);
        Assert.Equal(("162.0", null, true), (updated.AvailableVersion, updated.ExternalVersion, updated.HasNativeUpdater));
        // A WinGet that is already at the vendor's number keeps its own offer.
        var offered = firefox with { AvailableVersion = "162.0" };
        Assert.Equal(offered, InstallationService.WithVendorUpdate(offered, info));
    }

    [Fact]
    public async Task VsCodeStableIsReadFromItsUpdateServiceAndIsADirectUpdate()
    {
        var handler = new Fake(_ => Json(StableCodeJson));
        using var check = new VendorUpdateCheck(handler);
        var code = Pkg("Microsoft.VisualStudioCode", "1.148.0");

        var info = Assert.Single(await check.NewerAsync([code])).Value;

        Assert.Equal(("1.150.0", null, true), (info.Version, info.ReleaseUrl, info.Direct));
        Assert.Equal("https://update.code.visualstudio.com/api/update/win32-x64-user/stable/latest", Assert.Single(handler.Requests).Url);
        var updated = InstallationService.WithVendorUpdate(code, info);
        Assert.Equal(("1.150.0", true), (updated.AvailableVersion, updated.HasNativeUpdater));
        Assert.Equal(code with { AvailableVersion = "1.150.0" }, InstallationService.WithVendorUpdate(code with { AvailableVersion = "1.150.0" }, info));
    }

    [Fact]
    public async Task VsCodeInsidersIsReadFromItsLatestBuildAndIsADirectUpdate()
    {
        var handler = new Fake(_ => Json(InsidersJson));
        using var check = new VendorUpdateCheck(handler);
        var insiders = Pkg("Microsoft.VisualStudioCode.Insiders", "1.149.0-insider");

        var info = Assert.Single(await check.NewerAsync([insiders])).Value;

        Assert.Equal(("1.150.0-insider", null, true), (info.Version, info.ReleaseUrl, info.Direct));
        Assert.Equal("https://update.code.visualstudio.com/api/update/win32-x64-user/insider/latest", Assert.Single(handler.Requests).Url);
        var updated = InstallationService.WithVendorUpdate(insiders, info);
        Assert.Equal(("1.150.0-insider", true), (updated.AvailableVersion, updated.HasNativeUpdater));
        using var current = new VendorUpdateCheck(new Fake(_ => Json(InsidersJson)));
        Assert.Empty(await current.NewerAsync([Pkg("Microsoft.VisualStudioCode.Insiders", "1.150.0-insider")]));
    }

    [Fact]
    public async Task VsCodeOnAnArm64PcAsksForTheArm64Build()
    {
        var handler = new Fake(_ => Json(StableCodeJson));
        using var check = new VendorUpdateCheck(handler) { Architecture = "arm64" };
        Assert.Single(await check.NewerAsync([Pkg("Microsoft.VisualStudioCode", "1.148.0")]));
        Assert.Equal("https://update.code.visualstudio.com/api/update/win32-arm64-user/stable/latest", Assert.Single(handler.Requests).Url);
    }

    // ---- Discord's update manifest and Vivaldi's Sparkle appcast ----

    private const string DiscordJson = """{"full":{"host_version":[1,0,9272],"url":"https://example.invalid/discord.nupkg"},"modules":{}}""";

    private const string VivaldiAppcast = """
        <?xml version="1.0" encoding="utf-8"?>
        <rss version="2.0" xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle">
          <channel>
            <title>Vivaldi</title>
            <item>
              <title>Vivaldi 7.5.3735.54</title>
              <enclosure url="https://downloads.vivaldi.com/stable/Vivaldi.7.5.3735.54.x64.exe" sparkle:version="7.5.3735.54" length="123" type="application/octet-stream" />
            </item>
          </channel>
        </rss>
        """;

    // Discord's own updater asks updates.discord.com with the install_id it keeps in <discord folder>\installer.db; the rollout of a release depends on that id. Tests never read this PC's Discord.
    private VendorUpdateCheck DiscordCheck(HttpMessageHandler handler, string architecture = "x64") => new(handler) { LocalAppData = folder, Architecture = architecture };

    private static string DiscordFeed(string channel, string arch, string? installId = null) =>
        $"https://updates.discord.com/distributions/app/manifests/latest?channel={channel}&platform=win&arch={arch}" + (installId is null ? "" : "&install_id=" + installId);

    // A real installer.db: key_values(key, value). installId is stored as is (a JSON string, as Discord writes it), so a test can store a bad one.
    private void DiscordDb(string discordFolder, string? installId, params string[] hostKeys)
    {
        var root = Path.Combine(folder, discordFolder);
        Directory.CreateDirectory(root);
        using var db = SqliteDb.Create(Path.Combine(root, "installer.db"));
        db.Execute("CREATE TABLE key_values(key TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL)");
        if (installId is not null) db.Execute($"INSERT INTO key_values VALUES('install_id', '{installId}')");
        foreach (var key in hostKeys) db.Execute($"INSERT INTO key_values VALUES('{key}', '{{}}')");
    }

    private const string Uuid = "e74b3eb7-45b0-472a-a692-b023b6e48c1c";
    private const string UuidJson = "\"" + Uuid + "\"";

    [Theory]
    [InlineData("Discord.Discord", "stable")]
    [InlineData("Discord.Discord.PTB", "ptb")]
    [InlineData("Discord.Discord.Canary", "canary")]
    public async Task WithoutAnInstallIdDiscordIsReadFromUpdatesDiscordComAndOnlyOffersAnUpdate(string id, string channel)
    {
        var handler = new Fake(_ => Json(DiscordJson));
        using var check = DiscordCheck(handler);
        var discord = Pkg(id, "1.0.9200");

        var info = Assert.Single(await check.NewerAsync([discord])).Value;

        // Not authoritative: the manifest asked without the PC's install_id shows the newest build even to a PC the rollout has not reached.
        Assert.Equal(("1.0.9272", null, true, false), (info.Version, info.ReleaseUrl, info.Direct, info.Authoritative));
        Assert.Equal(DiscordFeed(channel, "x64"), Assert.Single(handler.Requests).Url);
        var updated = InstallationService.WithVendorUpdate(discord, info);
        Assert.Equal(("1.0.9272", true), (updated.AvailableVersion, updated.HasNativeUpdater));
        // WinGet already at the vendor's number keeps its own offer; a current Discord gets nothing (even when asked to report current ones).
        Assert.Equal(discord with { AvailableVersion = "1.0.9272" }, InstallationService.WithVendorUpdate(discord with { AvailableVersion = "1.0.9272" }, info));
        using var current = DiscordCheck(new Fake(_ => Json(DiscordJson)));
        Assert.Empty(await current.NewerAsync([Pkg(id, "1.0.9272")], reportCurrent: true));
        Assert.Empty(await current.NewerAsync([Pkg(id, "1.0.9272") with { AvailableVersion = "1.0.9272" }]));
    }

    [Theory]
    [InlineData("Discord.Discord", "Discord", "stable")]
    [InlineData("Discord.Discord.PTB", "DiscordPTB", "ptb")]
    [InlineData("Discord.Discord.Canary", "DiscordCanary", "canary")]
    public async Task TheInstallIdOfThePcIsSentAndMakesTheAnswerTheFinalWord(string id, string folderName, string channel)
    {
        DiscordDb(folderName, UuidJson, $"host/app/{channel}/win/x64");
        var handler = new Fake(_ => Json(DiscordJson));
        using var check = DiscordCheck(handler);

        var info = Assert.Single(await check.NewerAsync([Pkg(id, "1.0.9200")])).Value;

        Assert.Equal(("1.0.9272", true, true), (info.Version, info.Direct, info.Authoritative));
        Assert.Equal(DiscordFeed(channel, "x64", Uuid), Assert.Single(handler.Requests).Url);
    }

    [Fact]
    public async Task WhenThisPcsRolloutIsStillOnTheInstalledVersionWingetsEarlyOfferIsCleared()
    {
        // The rollout gives this PC 1.0.9271; WinGet (and the website's manifest) already advertise 1.0.9272, which Discord would undo at its next start.
        DiscordDb("Discord", UuidJson, "host/app/stable/win/x64");
        const string Rollout = """{"full":{"host_version":[1,0,9271]}}""";
        using var check = DiscordCheck(new Fake(_ => Json(Rollout)));
        var offered = Pkg("Discord.Discord", "1.0.9271") with { AvailableVersion = "1.0.9272" };

        var info = Assert.Single(await check.NewerAsync([offered])).Value;

        Assert.True(info.Authoritative);
        Assert.Null(InstallationService.WithVendorUpdate(offered, info).AvailableVersion);
        // Asked while WinGet is still working (no offer on the app yet), a current Discord is still answered, so the offer can be cleared once it arrives.
        Assert.Single(await check.NewerAsync([Pkg("Discord.Discord", "1.0.9271")], reportCurrent: true));
        Assert.Empty(await check.NewerAsync([Pkg("Discord.Discord", "1.0.9271")]));
        // A Discord that is ahead of the rollout (a forced install of the newer one) is current too, not an update.
        var ahead = Pkg("Discord.Discord", "1.0.9272") with { AvailableVersion = "1.0.9272" };
        var answer = Assert.Single(await check.NewerAsync([ahead])).Value;
        Assert.Null(InstallationService.WithVendorUpdate(ahead, answer).AvailableVersion);
    }

    [Fact]
    public async Task WhenThisPcsRolloutHasReachedANewerVersionItIsOfferedInPlaceOfWingets()
    {
        DiscordDb("Discord", UuidJson, "host/app/stable/win/x64");
        using var check = DiscordCheck(new Fake(_ => Json(DiscordJson)));
        var discord = Pkg("Discord.Discord", "1.0.9271") with { AvailableVersion = "1.0.9270" };

        var updated = InstallationService.WithVendorUpdate(discord, Assert.Single(await check.NewerAsync([discord])).Value);

        Assert.Equal("1.0.9272", updated.AvailableVersion);
    }

    [Theory]
    [InlineData("\"not-a-guid\"")]
    [InlineData("12345")]
    [InlineData("not json")]
    [InlineData("\"\"")]
    [InlineData("null")]
    public async Task AnInstallIdThatIsNotAGuidIsIgnored(string stored)
    {
        DiscordDb("Discord", stored, "host/app/stable/win/x64");
        var handler = new Fake(_ => Json(DiscordJson));
        using var check = DiscordCheck(handler);

        var info = Assert.Single(await check.NewerAsync([Pkg("Discord.Discord", "1.0.9200")])).Value;

        Assert.False(info.Authoritative);
        Assert.Equal(DiscordFeed("stable", "x64"), Assert.Single(handler.Requests).Url);
    }

    [Fact]
    public async Task ADiscordWithoutAnInstallerDbOrWithoutTheTableOnlyOffersAnUpdate()
    {
        var handler = new Fake(_ => Json(DiscordJson));
        using var check = DiscordCheck(handler);
        Assert.False(Assert.Single(await check.NewerAsync([Pkg("Discord.Discord", "1.0.9200")])).Value.Authoritative);

        // A file that is not Discord's database (another schema) says nothing either.
        Directory.CreateDirectory(Path.Combine(folder, "DiscordPTB"));
        using (var db = SqliteDb.Create(Path.Combine(folder, "DiscordPTB", "installer.db"))) db.Execute("CREATE TABLE other(a TEXT)");
        Assert.False(Assert.Single(await check.NewerAsync([Pkg("Discord.Discord.PTB", "1.0.9200")])).Value.Authoritative);
        Assert.All(handler.Requests, request => Assert.DoesNotContain("install_id", request.Url));
    }

    [Theory]
    [InlineData("Discord.Discord.x86", "x86")]
    [InlineData("Discord.Discord.x64", "x64")]
    [InlineData("Discord.Discord.arm64", "arm64")]
    [InlineData("Discord.Discord.PTB.arm64", "arm64")]
    public async Task AnArchitectureInTheIdIsTheOneAskedAbout(string id, string arch)
    {
        // Even when the PC is another processor and the file names a different one.
        DiscordDb(id.Contains("PTB") ? "DiscordPTB" : "Discord", UuidJson, "host/app/stable/win/x64", "host/app/ptb/win/x64");
        var handler = new Fake(_ => Json(DiscordJson));
        using var check = DiscordCheck(handler, architecture: arch == "arm64" ? "x64" : "arm64");

        await check.NewerAsync([Pkg(id, "1.0.9200")]);

        Assert.Equal(DiscordFeed(id.Contains("PTB") ? "ptb" : "stable", arch, Uuid), Assert.Single(handler.Requests).Url);
    }

    [Theory]
    [InlineData("arm64", new[] { "host/app/stable/win/x64" }, "x64")]
    [InlineData("arm64", new[] { "host/app/stable/win/x64", "host/app/stable/win/arm64" }, "arm64")]
    [InlineData("x64", new[] { "host/app/stable/win/arm64", "host/app/stable/win/x64" }, "x64")]
    [InlineData("arm64", new[] { "host/app/stable/win/x86", "host/app/stable/win/x64" }, "arm64")]
    [InlineData("arm64", new[] { "host/app/ptb/win/x64" }, "arm64")]
    [InlineData("x64", new string[0], "x64")]
    public async Task WithoutAnArchitectureInTheIdTheOneDiscordRecordedIsUsedThenThePcs(string pc, string[] keys, string expected)
    {
        // x64 Discord on an ARM64 PC records x64 alone; with several recorded, the PC's own wins.
        DiscordDb("Discord", UuidJson, keys);
        var handler = new Fake(_ => Json(DiscordJson));
        using var check = DiscordCheck(handler, pc);

        await check.NewerAsync([Pkg("Discord.Discord", "1.0.9200")]);

        Assert.Equal(DiscordFeed("stable", expected, Uuid), Assert.Single(handler.Requests).Url);
    }

    [Theory]
    [InlineData(@"ARP\User\X64\Discord", "Discord", "stable")]
    [InlineData(@"ARP\User\X64\DiscordPTB", "DiscordPTB", "ptb")]
    [InlineData(@"ARP\Machine\X64\DiscordCanary", "DiscordCanary", "canary")]
    public async Task ADiscordFoundOnlyInTheRegistryIsAskedAboutToo(string id, string folderName, string channel)
    {
        DiscordDb(folderName, UuidJson, $"host/app/{channel}/win/x64");
        var handler = new Fake(_ => Json(DiscordJson));
        using var check = DiscordCheck(handler);

        var info = Assert.Single(await check.NewerAsync([new ManagedPackage(ManagerKind.Winget, id, "Discord", "1.0.9200")])).Value;

        Assert.True(info.Authoritative);
        Assert.Equal(DiscordFeed(channel, "x64", Uuid), Assert.Single(handler.Requests).Url);
    }

    [Theory]
    [InlineData("Discord.Discord.Nightly")]
    [InlineData(@"ARP\User\X64\DiscordNightly")]
    [InlineData(@"ARP\User\X64\Discord Helper")]
    [InlineData("Discord.Discord.PTB.Canary")]
    public async Task AnythingElseIsNotAskedToDiscord(string id)
    {
        var handler = new Fake(_ => Json(DiscordJson));
        using var check = DiscordCheck(handler);
        Assert.Empty(await check.NewerAsync([new ManagedPackage(ManagerKind.Winget, id, "Discord", "1.0.9200")]));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TheFolderTheRegistryNamesIsWhereTheInstallIdIsReadFromAndEachChannelAsksWithItsOwn()
    {
        const string Other = "3f2c1b0a-9d8e-4f7a-8b6c-5d4e3f2a1b0c";
        DiscordDb(@"Custom\Discord", UuidJson, "host/app/stable/win/x64");
        DiscordDb("DiscordPTB", "\"" + Other + "\"", "host/app/ptb/win/x64");
        var handler = new Fake(_ => Json(DiscordJson));
        using var check = DiscordCheck(handler);
        var stable = Pkg("Discord.Discord", "1.0.9200") with { InstallLocation = Path.Combine(folder, "Custom", "Discord", "app-1.0.9200") };

        var found = await check.NewerAsync([stable, Pkg("Discord.Discord.PTB", "1.0.9200")]);

        Assert.Equal(2, found.Count);
        Assert.Equal([DiscordFeed("ptb", "x64", Other), DiscordFeed("stable", "x64", Uuid)], handler.Requests.Select(x => x.Url).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task TheInstallStateIsReadThroughTheReplaceableHookSoTestsNeverTouchThePcsDiscord()
    {
        var asked = new List<(string Path, string Channel, string Arch)>();
        var handler = new Fake(_ => Json(DiscordJson));
        Directory.CreateDirectory(Path.Combine(folder, "Discord"));
        File.WriteAllText(Path.Combine(folder, "Discord", "installer.db"), "");
        using var check = new VendorUpdateCheck(handler)
        {
            LocalAppData = folder, Architecture = "arm64",
            ReadDiscordInstallState = (path, channel, arch) => { asked.Add((path, channel, arch)); return (Uuid, "x86"); }
        };

        await check.NewerAsync([Pkg("Discord.Discord", "1.0.9200")]);

        Assert.Equal((Path.Combine(folder, "Discord", "installer.db"), "stable", "arm64"), Assert.Single(asked));
        Assert.Equal(DiscordFeed("stable", "x86", Uuid), Assert.Single(handler.Requests).Url);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"modules":{}}""")]
    [InlineData("""{"full":{}}""")]
    [InlineData("""{"full":[1,0,9272]}""")]
    [InlineData("""{"full":{"host_version":[]}}""")]
    [InlineData("""{"full":{"host_version":"1.0.9272"}}""")]
    [InlineData("""{"full":{"host_version":[1,"0",9272]}}""")]
    [InlineData("""{"full":{"host_version":[1,-2,9272]}}""")]
    [InlineData("""{"full":{"host_version":[1,0.5,9272]}}""")]
    [InlineData("""{"full":{"host_version":[1,null,9272]}}""")]
    public async Task ADiscordManifestThatIsNotAListOfWholeNumbersSaysNothing(string json)
    {
        Assert.Null(VendorUpdateCheck.DiscordVersion(json));
        using var check = DiscordCheck(new Fake(_ => Json(json)));
        Assert.Empty(await check.NewerAsync([Pkg("Discord.Discord", "1.0.9200")]));
    }

    [Fact]
    public async Task VivaldiStableIsReadFromItsSparkleAppcastAndIsADirectUpdate()
    {
        var handler = new Fake(_ => Json(VivaldiAppcast));
        using var check = new VendorUpdateCheck(handler);
        var vivaldi = Pkg("Vivaldi.Vivaldi", "7.4.3684.55");

        var info = Assert.Single(await check.NewerAsync([vivaldi])).Value;

        Assert.Equal(("7.5.3735.54", null, true, false), (info.Version, info.ReleaseUrl, info.Direct, info.Authoritative));
        Assert.Equal("https://update.vivaldi.com/update/1.0/public/appcast.x64.xml", Assert.Single(handler.Requests).Url);
        var updated = InstallationService.WithVendorUpdate(vivaldi, info);
        Assert.Equal(("7.5.3735.54", true), (updated.AvailableVersion, updated.HasNativeUpdater));
        Assert.Equal(vivaldi with { AvailableVersion = "7.5.3735.54" }, InstallationService.WithVendorUpdate(vivaldi with { AvailableVersion = "7.5.3735.54" }, info));
        using var current = new VendorUpdateCheck(new Fake(_ => Json(VivaldiAppcast)));
        Assert.Empty(await current.NewerAsync([Pkg("Vivaldi.Vivaldi", "7.5.3735.54")]));
    }

    [Fact]
    public void TheHighestSparkleVersionOfTheAppcastWinsAndAnEnclosureWithoutOneIsSkipped()
    {
        const string xml = """
            <rss xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle"><channel>
              <item><enclosure url="https://example.invalid/a.exe" sparkle:version="7.4.3684.55" /></item>
              <item><enclosure url="https://example.invalid/b.exe" /></item>
              <item><enclosure url="https://example.invalid/c.exe" sparkle:version="7.5.3735.54" /></item>
              <item><enclosure url="https://example.invalid/d.exe" sparkle:version="latest" /></item>
            </channel></rss>
            """;
        Assert.Equal("7.5.3735.54", VendorUpdateCheck.VivaldiVersion(xml));
    }

    [Fact]
    public async Task ADocumentTypeDefinitionInTheAppcastIsRefusedAndNeverExpanded()
    {
        var secret = Path.Combine(folder, "secret.txt");
        File.WriteAllText(secret, "9.9.9.9");
        var xml = $"""
            <?xml version="1.0"?>
            <!DOCTYPE rss [<!ENTITY version SYSTEM "{new Uri(secret).AbsoluteUri}">]>
            <rss xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle"><channel>
              <item><enclosure url="https://example.invalid/a.exe" sparkle:version="7.5.3735.54" /></item>
            </channel></rss>
            """;

        Assert.Null(VendorUpdateCheck.VivaldiVersion(xml));
        using var check = new VendorUpdateCheck(new Fake(_ => Json(xml)));
        Assert.Empty(await check.NewerAsync([Pkg("Vivaldi.Vivaldi", "7.4.3684.55")]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml")]
    [InlineData("<rss><channel><item><enclosure")]
    [InlineData("""<rss xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle"><channel><item><enclosure sparkle:version="7.5.3735.54"></item></channel></rss>""")]
    [InlineData("""<rss><channel><item><enclosure url="https://example.invalid/a.exe" /></item></channel></rss>""")]
    public async Task AnAppcastThatIsNotWellFormedOrNamesNoVersionSaysNothing(string xml)
    {
        Assert.Null(VendorUpdateCheck.VivaldiVersion(xml));
        using var check = new VendorUpdateCheck(new Fake(_ => Json(xml)));
        Assert.Empty(await check.NewerAsync([Pkg("Vivaldi.Vivaldi", "7.4.3684.55")]));
    }

    [Theory]
    [InlineData("Vivaldi.Vivaldi.Snapshot")]
    [InlineData("Spotify.Spotify")]
    public async Task VivaldiSnapshotAndSpotifyHaveNoPublicFeedSoNothingIsAsked(string id)
    {
        var handler = new Fake(_ => Json(VivaldiAppcast));
        using var check = new VendorUpdateCheck(handler);
        Assert.Empty(await check.NewerAsync([Pkg(id, "1.0")]));
        Assert.Empty(handler.Requests);
    }

    // ---- Cursor and Windsurf (VS Code forks with their own update services) ----

    private const string CursorJson = """{"version":"3.33.38","url":"https://downloads.cursor.com/production/abc/win32/x64/user-setup/CursorUserSetup-x64-3.33.38.exe","productVersion":"3.33.38"}""";
    private const string WindsurfJson = """{"url":"https://windsurf-stable.codeiumdata.com/win32-x64-user/stable/abc/DevinUserSetup-x64-3.16.16.exe","productVersion":"1.141.2","windsurfVersion":"3.16.16","sha256hash":"44dcbc0000000000000000000000000000000000000000000000000000000000"}""";

    [Theory]
    [InlineData("x64")]
    [InlineData("arm64")]
    public async Task CursorIsReadFromItsUpdateServiceAndIsADirectUpdate(string architecture)
    {
        var handler = new Fake(_ => Json(CursorJson));
        using var check = new VendorUpdateCheck(handler) { Architecture = architecture };
        var cursor = Pkg("Anysphere.Cursor", "3.30.0");

        var info = Assert.Single(await check.NewerAsync([cursor])).Value;

        Assert.Equal(("3.33.38", null, true), (info.Version, info.ReleaseUrl, info.Direct));
        Assert.Equal($"https://api2.cursor.sh/updates/api/update/win32-{architecture}-user/cursor/0.0.0/0000000000000000000000000000000000000000/stable", Assert.Single(handler.Requests).Url);
        var updated = InstallationService.WithVendorUpdate(cursor, info);
        Assert.Equal(("3.33.38", true), (updated.AvailableVersion, updated.HasNativeUpdater));
        using var current = new VendorUpdateCheck(new Fake(_ => Json(CursorJson)));
        Assert.Empty(await current.NewerAsync([Pkg("Anysphere.Cursor", "3.33.38")]));
    }

    [Fact]
    public async Task WindsurfsOwnVersionNotTheVsCodeItIsBuiltOnIsWhatIsComparedWithTheInstalledApp()
    {
        var handler = new Fake(_ => Json(WindsurfJson));
        using var check = new VendorUpdateCheck(handler);
        var windsurf = Pkg("Codeium.Windsurf", "3.15.0");

        var info = Assert.Single(await check.NewerAsync([windsurf])).Value;

        // productVersion (1.141.2) is the VS Code base: against the installed 3.15.0 it would look like an older release.
        Assert.Equal(("3.16.16", null, true), (info.Version, info.ReleaseUrl, info.Direct));
        Assert.Equal("https://windsurf-stable.codeium.com/api/update/win32-x64-user/stable/latest", Assert.Single(handler.Requests).Url);
        var updated = InstallationService.WithVendorUpdate(windsurf, info);
        Assert.Equal(("3.16.16", true), (updated.AvailableVersion, updated.HasNativeUpdater));
        using var current = new VendorUpdateCheck(new Fake(_ => Json(WindsurfJson)));
        Assert.Empty(await current.NewerAsync([Pkg("Codeium.Windsurf", "3.16.16")]));
        using var arm = new VendorUpdateCheck(new Fake(_ => Json(WindsurfJson))) { Architecture = "arm64" };
        Assert.Single(await arm.NewerAsync([windsurf]));
    }

    [Theory]
    [InlineData("""{"windsurfVersion":"3.16.16","productVersion":"1.141.2"}""", "3.16.16")]
    [InlineData("""{"productVersion":"1.141.2"}""", "1.141.2")]
    [InlineData("""{"windsurfVersion":"latest","productVersion":"1.141.2"}""", "1.141.2")]
    [InlineData("""{"windsurfVersion":3,"productVersion":"1.141.2"}""", "1.141.2")]
    [InlineData("""{"windsurfVersion":"stable"}""", null)]
    [InlineData("""{"url":"https://example.invalid/a.exe"}""", null)]
    [InlineData("[]", null)]
    public void WindsurfsWindsurfVersionComesFirstThenItsProductVersion(string json, string? expected) => Assert.Equal(expected, VendorUpdateCheck.WindsurfVersion(json));

    [Theory]
    [InlineData("version: 7.50.0\npath: Signal.exe\n", "7.50.0")]
    [InlineData("files:\n  - url: Signal.exe\nversion: 7.50.1\r\nreleaseDate: '2026-12-01T00:00:00.000Z'\n", "7.50.1")]
    [InlineData("\uFEFFversion: \"4.14.0\"\n", "4.14.0")]
    [InlineData("version: '4.14.0' # the release\n", "4.14.0")]
    [InlineData("version: 4.14.0   # note\n", "4.14.0")]
    [InlineData("version:    4.14.0-beta.1  \n", "4.14.0-beta.1")]
    [InlineData("  version: 9.9.9\nversion: 1.2.3\n", "1.2.3")]
    [InlineData("files:\n  - version: 9.9.9\n", null)]
    [InlineData("version: latest\n", null)]
    [InlineData("version: '4.14.0\n", null)]
    [InlineData("path: Signal.exe\n", null)]
    [InlineData("", null)]
    public void ElectronBuildersLatestYmlNamesItsVersionOnATopLevelLine(string yml, string? expected) => Assert.Equal(expected, VendorUpdateCheck.ElectronBuilderVersion(yml));

    [Theory]
    [InlineData("OpenWhisperSystems.Signal", "https://updates.signal.org/desktop/latest.yml")]
    [InlineData("Notion.Notion", "https://desktop-release.notion-static.com/latest.yml")]
    public async Task SignalAndNotionAreReadFromTheirElectronBuilderUpdateFileAndAreDirectUpdates(string id, string url)
    {
        var handler = new Fake(_ => Json("version: 9.1.0\nfiles:\n  - url: Setup.exe\n"));
        using var check = new VendorUpdateCheck(handler);
        var app = Pkg(id, "9.0.0");

        var info = Assert.Single(await check.NewerAsync([app])).Value;

        Assert.Equal(("9.1.0", null, true), (info.Version, info.ReleaseUrl, info.Direct));
        Assert.Equal((HttpMethod.Get, url), Assert.Single(handler.Requests));
        var updated = InstallationService.WithVendorUpdate(app, info);
        Assert.Equal(("9.1.0", true), (updated.AvailableVersion, updated.HasNativeUpdater));
        using var current = new VendorUpdateCheck(new Fake(_ => Json("version: 9.0.0\n")));
        Assert.Empty(await current.NewerAsync([app]));
    }

    [Theory]
    [InlineData("GitHub.GitHubDesktop", "desktop", "desktop", "release-3.4.9", "3.4.9", "3.4.8")]
    [InlineData("Telegram.TelegramDesktop", "telegramdesktop", "tdesktop", "v6.1.2", "6.1.2", "6.0.9")]
    [InlineData("Obsidian.Obsidian", "obsidianmd", "obsidian-releases", "v1.9.14", "1.9.14", "1.9.10")]
    public async Task GitHubDesktopTelegramAndObsidianAreReadFromTheirLatestReleaseRedirectAndAreDirectUpdates(string id, string owner, string repo, string tag, string version, string installed)
    {
        var handler = new Fake(_ => Redirect($"https://github.com/{owner}/{repo}/releases/tag/{tag}"));
        using var check = new VendorUpdateCheck(handler);
        var app = Pkg(id, installed);

        var info = Assert.Single(await check.NewerAsync([app])).Value;

        // Installable (the app updates itself), so there is no release page to open; and still only GitHub's web redirect, never its API.
        Assert.Equal((version, null, true), (info.Version, info.ReleaseUrl, info.Direct));
        var request = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Head, $"https://github.com/{owner}/{repo}/releases/latest"), request);
        var updated = InstallationService.WithVendorUpdate(app, info);
        Assert.Equal((version, null, true), (updated.AvailableVersion, updated.ExternalVersion, updated.HasNativeUpdater));
        using var current = new VendorUpdateCheck(new Fake(_ => Redirect($"https://github.com/{owner}/{repo}/releases/tag/{tag}")));
        Assert.Empty(await current.NewerAsync([Pkg(id, version)]));
    }

    [Fact]
    public async Task AGitHubReleaseFeedAppIsAskedAboutOnceEvenWhenItsEntryLinksToItsRepositoryAndANonVersionTagSaysNothing()
    {
        var handler = new Fake(_ => Redirect("https://github.com/desktop/desktop/releases/tag/release-3.4.9"));
        using var check = new VendorUpdateCheck(handler);
        var linked = Pkg("GitHub.GitHubDesktop", "3.4.8") with { UpdateUrl = "https://github.com/desktop/desktop" };
        var other = Program("Other Tool", "1.0.0", "https://github.com/desktop/desktop", "Other");

        var found = await check.NewerAsync([linked, other]);

        // The same repository is one request for both; the app with its own updater is direct, the unknown one only noted.
        Assert.Single(handler.Requests);
        Assert.Equal((true, null), (found[linked.Key].Direct, found[linked.Key].ReleaseUrl));
        Assert.False(found[other.Key].Direct);
        using var tagless = new VendorUpdateCheck(new Fake(_ => Redirect("https://github.com/desktop/desktop/releases/tag/nightly")));
        Assert.Empty(await tagless.NewerAsync([linked]));
        using var none = new VendorUpdateCheck(new Fake(_ => new(HttpStatusCode.NotFound)));
        Assert.Empty(await none.NewerAsync([linked]));
    }

    [Fact]
    public async Task OneEdgeFeedRequestCoversEveryChannelAndEachGetsItsOwnWindowsVersion()
    {
        var handler = new Fake(_ => Json(EdgeJson));
        using var check = new VendorUpdateCheck(handler);
        var apps = new[] { Pkg("Microsoft.Edge", "157.0.1.1"), Pkg("Microsoft.Edge.Beta", "158.0.1.1"), Pkg("Microsoft.Edge.Dev", "159.0.1.1"), Pkg("Microsoft.Edge.Canary", "160.0.1.1") };

        var found = await check.NewerAsync(apps);

        Assert.Equal("https://edgeupdates.microsoft.com/api/products", Assert.Single(handler.Requests).Url);
        // The macOS entry (159.0.1.1) and the older Windows build never win; each channel's highest x64 Windows build does.
        Assert.Equal(["158.0.4370.61", "159.0.4400.10", "160.0.4420.1", "161.0.4440.0"], apps.Select(x => found[x.Key].Version));
        Assert.All(found.Values, x => Assert.Equal((null, true, false), (x.ReleaseUrl, x.Direct, x.Authoritative)));
    }

    [Fact]
    public async Task EdgeOnAnArm64PcIsCheckedAgainstTheArm64Release()
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json(EdgeJson))) { Architecture = "arm64" };
        var edge = Pkg("Microsoft.Edge", "157.0.1.1");
        Assert.Equal("158.0.4370.50", Assert.Single(await check.NewerAsync([edge])).Value.Version);
    }

    [Fact]
    public async Task AnEdgeUpdateIsQueuedThroughItsOwnUpdaterAndACurrentEdgeGetsNothing()
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json(EdgeJson)));
        var edge = Pkg("Microsoft.Edge", "157.0.1.1");
        var info = Assert.Single(await check.NewerAsync([edge])).Value;

        var updated = InstallationService.WithVendorUpdate(edge, info);
        Assert.Equal(("158.0.4370.61", true), (updated.AvailableVersion, updated.HasNativeUpdater));
        // The catalog-correlated registry entry is the same app.
        var arp = Pkg(@"ARP\Machine\X64\Microsoft Edge", "157.0.1.1") with { CatalogId = "Microsoft.Edge" };
        Assert.Equal("158.0.4370.61", Assert.Single(await check.NewerAsync([arp])).Value.Version);
        Assert.Empty(await check.NewerAsync([Pkg("Microsoft.Edge", "158.0.4370.61"), Pkg("Microsoft.Edge.Beta", "160.0.1.1")]));
    }

    private const string StoreEdge = @"MSIX\Microsoft.MicrosoftEdge.Stable_153.0.4234.48_neutral__8wekyb3d8bbwe";

    [Fact]
    public async Task EdgeListedAsAStorePackageIsOfferedTheVendorVersionBecauseItsOwnUpdaterInstallsIt()
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json(EdgeJson)));
        var edge = Pkg(StoreEdge, "157.0.1.1") with { CatalogId = "Microsoft.Edge" };
        Assert.Equal(AppOrigin.StoreApp, edge.Origin);
        Assert.True(NativeUpdate.IsStoreEdge(edge));
        var info = Assert.Single(await check.NewerAsync([edge])).Value;
        Assert.Equal("158.0.4370.61", info.Version);
        Assert.True(info.Direct);
    }

    [Fact]
    public async Task AStoreAppThatNativeUpdateWillNotUpdateIsNeverOfferedAVendorUpdateNothingCouldInstall()
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json(EdgeJson)));
        // Chrome's Store-style entry carries the same kind of id; NativeUpdate refuses every Store app but Edge, so an offer from Chrome's feed would be unfulfillable.
        var chrome = Pkg(@"MSIX\Google.Chrome_158.0.1.1_neutral__abc", "157.0.1.1") with { CatalogId = "Google.Chrome" };
        Assert.False(NativeUpdate.IsStoreEdge(chrome));
        Assert.Empty(await check.NewerAsync([chrome]));
        var plainEdge = Pkg("Microsoft.Edge", "157.0.1.1");
        Assert.False(NativeUpdate.IsStoreEdge(plainEdge));
        Assert.Single(await check.NewerAsync([plainEdge]));
    }

    [Fact]
    public async Task OneThunderbirdFeedRequestCoversEveryChannelAndEachGetsItsOwnVersion()
    {
        var handler = new Fake(_ => Json(ThunderbirdJson));
        using var check = new VendorUpdateCheck(handler);
        var stable = Pkg("Mozilla.Thunderbird", "162.0");
        var german = Pkg("Mozilla.Thunderbird.de", "162.0");
        var beta = Pkg("Mozilla.Thunderbird.Beta", "164.0b1");
        var esr = Pkg("Mozilla.Thunderbird.ESR", "153.8.0");
        var esrFrench = Pkg("Mozilla.Thunderbird.ESR.fr", "153.8.0");
        var apps = new[] { stable, german, beta, esr, esrFrench };

        var found = await check.NewerAsync(apps);

        Assert.Equal("https://product-details.mozilla.org/1.0/thunderbird_versions.json", Assert.Single(handler.Requests).Url);
        Assert.Equal(["163.0", "163.0", "164.0b3", "153.9.0", "153.9.0"], apps.Select(x => found[x.Key].Version));
        Assert.All(found.Values, x => Assert.Equal((null, true), (x.ReleaseUrl, x.Direct)));
        var updated = InstallationService.WithVendorUpdate(stable, found[stable.Key]);
        Assert.Equal(("163.0", true), (updated.AvailableVersion, updated.HasNativeUpdater));
        using var current = new VendorUpdateCheck(new Fake(_ => Json(ThunderbirdJson)));
        Assert.Empty(await current.NewerAsync([Pkg("Mozilla.Thunderbird.ESR", "153.9.0esr")]));
    }

    [Fact]
    public async Task AnswersAreCachedAndAFailedOneIsNotRemembered()
    {
        var calls = 0;
        var handler = new Fake(_ => ++calls == 1 ? new(HttpStatusCode.ServiceUnavailable) : Json(ChromeJson));
        using var check = new VendorUpdateCheck(handler);
        var chrome = Pkg("Google.Chrome", "158.0.8127.108");

        Assert.Empty(await check.NewerAsync([chrome]));
        Assert.Single(await check.NewerAsync([chrome]));
        Assert.Single(await check.NewerAsync([chrome]));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("""{"versions":[]}""")]
    [InlineData("""{"versions":[{"version":"latest"}]}""")]
    [InlineData("[]")]
    public async Task AnUnreadableFeedSaysNothing(string body)
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json(body)));
        Assert.Empty(await check.NewerAsync([Pkg("Google.Chrome", "158.0.1.1"), Pkg("Mozilla.Firefox", "161.0"), Pkg("Microsoft.VisualStudioCode", "1.0.0")]));
    }

    [Fact]
    public async Task AFeedThatCannotBeReachedOrNeverAnswersSaysNothing()
    {
        ManagedPackage[] apps = [Pkg("Google.Chrome", "158.0.1.1"), Pkg("Mozilla.Firefox", "161.0"), Pkg("Microsoft.VisualStudioCode", "1.0.0")];
        using var offline = new VendorUpdateCheck(new Offline());
        Assert.Empty(await offline.NewerAsync(apps));
        using var hung = new VendorUpdateCheck(new Hang()) { Budget = TimeSpan.FromMilliseconds(150) };
        Assert.Empty(await hung.NewerAsync(apps));
    }

    [Fact]
    public async Task AnAppWithAVendorFeedIsNotAlsoLookedUpOnGitHub()
    {
        var handler = new Fake(request => request.RequestUri!.Host == "github.com" ? Redirect("https://github.com/o/r/releases/tag/v9.0.0") : Json(StableCodeJson));
        using var check = new VendorUpdateCheck(handler);

        var found = await check.NewerAsync([Pkg("Microsoft.VisualStudioCode", "1.148.0") with { UpdateUrl = "https://github.com/microsoft/vscode" }]);

        Assert.Equal("1.150.0", Assert.Single(found).Value.Version);
        Assert.DoesNotContain(handler.Requests, x => x.Url.Contains("github.com"));
    }

    [Theory]
    [InlineData("Google.ChromeRemoteDesktop")]
    [InlineData("Google.Chrome.Nightly")]
    [InlineData("Mozilla.Firefox.Nightly")]
    [InlineData("Mozilla.Thunderbird.Nightly")]
    [InlineData("Microsoft.Edge.WebView2Runtime")]
    [InlineData("Microsoft.VisualStudioCode.CLI")]
    [InlineData("Microsoft.VisualStudio.2022.Community")]
    public async Task OtherPackagesOfTheSameVendorsAreNotAskedAbout(string id)
    {
        var handler = new Fake(_ => Json(ChromeJson));
        using var check = new VendorUpdateCheck(handler);
        Assert.Empty(await check.NewerAsync([Pkg(id, "1.0")]));
        Assert.Empty(handler.Requests);
    }

    // ---- Roblox ----

    private const string Feed = "https://clientsettingscdn.roblox.com/v2/client-version/";

    [Fact]
    public async Task RobloxPlayerIsCheckedAgainstRobloxsOwnFeedAheadOfAStaleWinget()
    {
        var handler = new Fake(_ => Json("""{"version":"0.750.0.7502041","clientVersionUpload":"version-abc","bootstrapperVersion":"1, 6, 0, 7501"}"""));
        using var check = new VendorUpdateCheck(handler);
        var app = Roblox() with { AvailableVersion = "0.747.0.7471111" };

        var found = await check.NewerAsync([app]);

        var info = Assert.Single(found).Value;
        Assert.Equal(("0.750.0.7502041", null, true), (info.Version, info.ReleaseUrl, info.Direct));
        Assert.Equal(Feed + "WindowsPlayer", Assert.Single(handler.Requests).Url);
        // WinGet's older 0.747 is replaced, so Update and Update all use Roblox's own updater for the real latest.
        var updated = InstallationService.WithVendorUpdate(app, info);
        Assert.Equal("0.750.0.7502041", updated.AvailableVersion);
        Assert.True(updated.CanQueueUpdate);
    }

    [Fact]
    public async Task RobloxsCommaSeparatedVersionIsNormalisedAndAnUpToDateAppGetsNothing()
    {
        using var newer = new VendorUpdateCheck(new Fake(_ => Json("""{"version":"0, 750, 0, 7502041"}""")));
        Assert.Equal("0.750.0.7502041", Assert.Single(await newer.NewerAsync([Roblox()])).Value.Version);
        using var current = new VendorUpdateCheck(new Fake(_ => Json("""{"version":"0.749.0.7491426"}""")));
        Assert.Empty(await current.NewerAsync([Roblox()]));
        using var older = new VendorUpdateCheck(new Fake(_ => Json("""{"version":"0.747.0.7471111"}""")));
        Assert.Empty(await older.NewerAsync([Roblox()]));
    }

    [Fact]
    public async Task ARegistryOnlyRobloxEntryIsCheckedToo()
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json("""{"version":"0.750.0.7502041"}""")));
        var app = new ManagedPackage(ManagerKind.Winget, @"ARP\User\X64\roblox-player", "Roblox Player", "0.749.0.7491426");
        var info = Assert.Single(await check.NewerAsync([app])).Value;
        Assert.True(InstallationService.WithVendorUpdate(app, info).CanQueueUpdate);
    }

    [Fact]
    public async Task RobloxStudioIsOnlyCheckedWhenItsClientIsReallyThere()
    {
        var folderOfStudio = Path.Combine(folder, "studio"); Directory.CreateDirectory(folderOfStudio);
        var handler = new Fake(_ => Json("""{"version":"0.750.0.7502041"}"""));
        using var check = new VendorUpdateCheck(handler);
        var studio = Roblox(id: "Roblox.RobloxStudio", location: folderOfStudio);

        Assert.Empty(await check.NewerAsync([studio]));
        Assert.Empty(handler.Requests);

        File.WriteAllText(Path.Combine(folderOfStudio, "RobloxStudioBeta.exe"), "x");
        Assert.Single(await check.NewerAsync([studio]));
        Assert.Equal(Feed + "WindowsStudio64", Assert.Single(handler.Requests).Url);
    }

    [Fact]
    public async Task AFreshAnswerIsKeptForTheCacheTimeThenAskedAgain()
    {
        var handler = new Fake(_ => Json("""{"version":"0.750.0.7502041"}"""));
        using var check = new VendorUpdateCheck(handler) { CacheFor = TimeSpan.FromMilliseconds(400) };
        await check.NewerAsync([Roblox()]); await check.NewerAsync([Roblox()]);
        Assert.Single(handler.Requests);
        await Task.Delay(600);
        await check.NewerAsync([Roblox()]);
        Assert.Equal(2, handler.Requests.Count);
    }

    // ---- what the service does with an answer ----

    [Fact]
    public void AReleasePageIsOnlyNotedAndNeverReplacesAnUpdateAndAVendorFeedNeverDowngrades()
    {
        var tool = Program("Tool", "1.0", "https://github.com/o/r");
        var noted = InstallationService.WithVendorUpdate(tool, new("2.0.0", "https://github.com/o/r/releases/tag/v2.0.0", false));
        Assert.Equal(("2.0.0", "https://github.com/o/r/releases/tag/v2.0.0"), (noted.ExternalVersion, noted.ExternalReleaseUrl));
        Assert.Null(noted.AvailableVersion);

        var withUpdate = tool with { AvailableVersion = "1.5" };
        Assert.Null(InstallationService.WithVendorUpdate(withUpdate, new("2.0.0", "u", false)).ExternalVersion);

        // A vendor feed is only used for an app TidyWindow can update itself, and only when it is ahead of what WinGet offers.
        var plain = new ManagedPackage(ManagerKind.Winget, "Vendor.App", "App", "1.0");
        Assert.Null(InstallationService.WithVendorUpdate(plain, new("2.0.0", null, true)).AvailableVersion);
        var roblox = Roblox() with { AvailableVersion = "0.760.0.1" };
        Assert.Equal("0.760.0.1", InstallationService.WithVendorUpdate(roblox, new("0.750.0.7502041", null, true)).AvailableVersion);
    }

    [Fact]
    public void TheReleaseAndTheIgnoredUpdateSurviveTheSavedList()
    {
        var path = Path.Combine(folder, "installed.json");
        var snapshot = new InstalledSnapshot(path);
        snapshot.Save([Program("Tool", "1.0", "https://github.com/o/r") with { ExternalVersion = "2.0.0", ExternalReleaseUrl = "https://github.com/o/r/releases/tag/v2.0.0" }]);

        var loaded = Assert.Single(snapshot.Load());

        Assert.Equal(("2.0.0", "https://github.com/o/r/releases/tag/v2.0.0"), (loaded.ExternalVersion, loaded.ExternalReleaseUrl));
        // A list saved before these fields existed loads with none.
        File.WriteAllText(path, """{"Format":3,"Apps":[{"Manager":"Winget","Id":"X","Name":"X","Version":"1","Available":null,"Global":false,"Held":false,"Note":"","Source":""}]}""");
        Assert.Null(Assert.Single(snapshot.Load()).ExternalVersion);
    }

    // ---- Roblox's feed is the final word on its client ----

    private const string StudioFeed = """{"version":"0.749.0.7491426","clientVersionUpload":"version-7f4fdf0456f844a4","bootstrapperVersion":"1, 6, 3, 172"}""";

    [Fact]
    public async Task AnAuthoritativeAnswerIsGivenForACurrentAppOnlyWhenAnOfferNeedsClearing()
    {
        var studioFolder = Path.Combine(folder, "studio-auth"); Directory.CreateDirectory(studioFolder);
        File.WriteAllText(Path.Combine(studioFolder, "RobloxStudioBeta.exe"), "x");
        using var check = new VendorUpdateCheck(new Fake(_ => Json(StudioFeed)));
        var studio = Roblox(version: "0.749.0.7491426", id: "Roblox.RobloxStudio", location: studioFolder);

        // Current and nothing offered: nothing to say, as before.
        Assert.Empty(await check.NewerAsync([studio]));
        // WinGet already offers its bootstrapper number: the vendor's answer is returned, flagged authoritative, so it can be cleared.
        var info = Assert.Single(await check.NewerAsync([studio with { AvailableVersion = "1.6.3.172" }])).Value;
        Assert.Equal(("0.749.0.7491426", true, true), (info.Version, info.Direct, info.Authoritative));
        // The service asks before WinGet has answered, so it asks for the current answer too.
        Assert.True(Assert.Single(await check.NewerAsync([studio], reportCurrent: true)).Value.Authoritative);
        // A GitHub release is never authoritative.
        using var github = new VendorUpdateCheck(new Fake(_ => Redirect("https://github.com/o/r/releases/tag/v2.0.0")));
        Assert.False(Assert.Single(await github.NewerAsync([Program("R", "1.0", "https://github.com/o/r")])).Value.Authoritative);
    }

    [Fact]
    public void AnAuthoritativeFeedClearsOrReplacesWingetsOfferAndAPlainOneStillOnlyRaisesIt()
    {
        var studio = Roblox(id: "Roblox.RobloxStudio") with { AvailableVersion = "1.6.3.172" };
        // Current: WinGet's bootstrapper number is not an update.
        Assert.Null(InstallationService.WithVendorUpdate(studio, new("0.749.0.7491426", null, true, Authoritative: true)).AvailableVersion);
        // Behind: the real client version replaces a number that merely looks larger.
        var behind = InstallationService.WithVendorUpdate(studio, new("0.750.0.7502041", null, true, Authoritative: true));
        Assert.Equal("0.750.0.7502041", behind.AvailableVersion);
        Assert.True(behind.CanQueueUpdate);
        // Not authoritative: WinGet's offer is kept, as before.
        Assert.Equal("1.6.3.172", InstallationService.WithVendorUpdate(studio, new("0.749.0.7491426", null, true)).AvailableVersion);
        Assert.Equal("1.6.3.172", InstallationService.WithVendorUpdate(studio, new("0.750.0.7502041", null, true)).AvailableVersion);
        // An app with no updater of its own is never touched.
        var plain = new ManagedPackage(ManagerKind.Winget, "Vendor.App", "App", "1.0") { AvailableVersion = "9.0" };
        Assert.Equal("9.0", InstallationService.WithVendorUpdate(plain, new("1.0", null, true, Authoritative: true)).AvailableVersion);
    }

    private sealed class Locator : IExecutableLocator
    {
        public string? Find(ManagerKind manager) => "winget.exe";
        public string PowerShell => "powershell.exe";
        public (string FileName, string? Problem) Elevated(string fileName) => (fileName, null);
    }

    private sealed class Winget(string list, string upgrade) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) =>
            Task.FromResult(command.Arguments.Count > 0 ? command.Arguments[0] switch
            {
                "list" => new CommandResult(0, list, ""),
                "upgrade" => new CommandResult(0, upgrade, ""),
                "source" => new CommandResult(0, "Done", ""),
                _ => new CommandResult(1, "unexpected command", "")
            } : new CommandResult(1, "unexpected command", ""));
    }

    private async Task<ManagedPackage> ReadStudioAsync(string feed)
    {
        var studioFolder = Path.Combine(folder, "studio-e2e"); Directory.CreateDirectory(studioFolder);
        File.WriteAllText(Path.Combine(studioFolder, "RobloxStudioBeta.exe"), "x");
        var runner = new Winget(
            "Name           Id                   Version           Source\r\n------------------------------------------------------\r\nRoblox Studio  Roblox.RobloxStudio  0.749.0.7491426  winget\r\n",
            "Name           Id                   Version          Available  Source\r\n-----------------------------------------------------------------------\r\nRoblox Studio  Roblox.RobloxStudio  0.749.0.7491426  1.6.3.172  winget\r\n");
        var local = new LocalInventory(null, () => WingetCatalogIndex.Empty) { ScanPortable = false,
            ReadRegistry = () => ([new InstalledApp(null, null, "Roblox Studio", "0.749.0.7491426", Publisher: "Roblox Corporation", InstallLocation: studioFolder, ArpId: @"ARP\User\X64\roblox-studio")], []) };
        using var vendor = new VendorUpdateCheck(new Fake(_ => Json(feed)));
        var service = new InstallationService(new PackageService(runner, new Locator()), runner, new Locator(), new SkippedUpdates(Path.Combine(folder, "skipped.json")), local: local, vendor: vendor);
        var status = new ManagerStatus(ManagerDefinition.All.Single(x => x.Kind == ManagerKind.Winget), ManagerHealth.Ready, "1", "winget.exe", "Ready");
        var inventory = await service.ReadAsync(status);
        Assert.Null(inventory.Error); Assert.Null(inventory.UpdateError);
        return inventory.Packages.Single(x => x.Name == "Roblox Studio");
    }

    [Fact]
    public async Task WingetsBootstrapperVersionIsNotAStudioUpdateWhenRobloxsFeedSaysTheClientIsCurrent()
    {
        var studio = await ReadStudioAsync(StudioFeed);
        Assert.Equal("0.749.0.7491426", studio.Version);
        Assert.Null(studio.AvailableVersion);
        Assert.False(studio.CanQueueUpdate);
    }

    [Fact]
    public async Task WingetsBootstrapperVersionIsReplacedByTheRealStudioVersionWhenTheClientIsBehind()
    {
        var studio = await ReadStudioAsync("""{"version":"0.750.0.7502041"}""");
        Assert.Equal("0.750.0.7502041", studio.AvailableVersion);
        Assert.True(studio.CanQueueUpdate);
    }

    [Fact]
    public async Task WingetsOfferStandsWhenRobloxsFeedCannotBeReached()
    {
        // A feed that fails says nothing: WinGet's own answer is left alone.
        Assert.Equal("1.6.3.172", (await ReadStudioAsync("{ not json")).AvailableVersion);
    }
}
