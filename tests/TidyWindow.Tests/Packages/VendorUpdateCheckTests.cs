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

    private const string ChromeJson = """{"versions":[{"name":"chrome/platforms/win64/channels/stable/versions/159.0.8154.59","version":"159.0.8154.59"}],"nextPageToken":"2977418057"}""";
    private const string FirefoxJson = """{"FIREFOX_DEVEDITION":"163.0b1","FIREFOX_ESR":"153.9.0esr","LATEST_FIREFOX_RELEASED_DEVEL_VERSION":"163.0b1","LATEST_FIREFOX_VERSION":"162.0","FIREFOX_NIGHTLY":"164.0a1"}""";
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
        Assert.Equal($"https://versionhistory.googleapis.com/v1/chrome/platforms/win64/channels/{channel}/versions?pageSize=1", Assert.Single(handler.Requests).Url);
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
        // Firefox has no updater TidyWindow runs: a link is all there is.
        Assert.All(found.Values, x => Assert.Equal(("https://www.mozilla.org/firefox/new/", false), (x.ReleaseUrl, x.Direct)));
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
    public async Task AFirefoxUpdateIsOnlyNotedWhenWingetOffersNothingItself()
    {
        using var check = new VendorUpdateCheck(new Fake(_ => Json(FirefoxJson)));
        var firefox = Pkg("Mozilla.Firefox", "161.0");
        var info = Assert.Single(await check.NewerAsync([firefox])).Value;

        var noted = InstallationService.WithVendorUpdate(firefox, info);
        Assert.Equal(("162.0", "https://www.mozilla.org/firefox/new/", null), (noted.ExternalVersion, noted.ExternalReleaseUrl, noted.AvailableVersion));
        Assert.False(noted.CanQueueUpdate);
        // Once WinGet has caught up its own offer is the answer, and the vendor's note is not added beside it.
        var offered = firefox with { AvailableVersion = "162.0" };
        Assert.Equal(offered, InstallationService.WithVendorUpdate(offered, info));
    }

    [Fact]
    public async Task VsCodeStableIsReadFromTheFirstEntryOfItsReleaseList()
    {
        var handler = new Fake(_ => Json("""["1.149.1","1.149.0","1.148.0"]"""));
        using var check = new VendorUpdateCheck(handler);
        var code = Pkg("Microsoft.VisualStudioCode", "1.148.0");

        var info = Assert.Single(await check.NewerAsync([code])).Value;

        Assert.Equal(("1.149.1", "https://code.visualstudio.com/updates", false), (info.Version, info.ReleaseUrl, info.Direct));
        Assert.Equal("https://update.code.visualstudio.com/api/releases/stable", Assert.Single(handler.Requests).Url);
        Assert.Equal("1.149.1", InstallationService.WithVendorUpdate(code, info).ExternalVersion);
        Assert.Equal(code with { AvailableVersion = "1.149.1" }, InstallationService.WithVendorUpdate(code with { AvailableVersion = "1.149.1" }, info));
    }

    [Fact]
    public async Task VsCodeInsidersIsReadFromItsLatestBuild()
    {
        var handler = new Fake(_ => Json(InsidersJson));
        using var check = new VendorUpdateCheck(handler);

        var info = Assert.Single(await check.NewerAsync([Pkg("Microsoft.VisualStudioCode.Insiders", "1.149.0-insider")])).Value;

        Assert.Equal(("1.150.0-insider", false), (info.Version, info.Direct));
        Assert.Equal("https://update.code.visualstudio.com/api/update/win32-x64-user/insider/latest", Assert.Single(handler.Requests).Url);
        using var current = new VendorUpdateCheck(new Fake(_ => Json(InsidersJson)));
        Assert.Empty(await current.NewerAsync([Pkg("Microsoft.VisualStudioCode.Insiders", "1.150.0-insider")]));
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
        var handler = new Fake(request => request.RequestUri!.Host == "github.com" ? Redirect("https://github.com/o/r/releases/tag/v9.0.0") : Json("""["1.149.1"]"""));
        using var check = new VendorUpdateCheck(handler);

        var found = await check.NewerAsync([Pkg("Microsoft.VisualStudioCode", "1.148.0") with { UpdateUrl = "https://github.com/microsoft/vscode" }]);

        Assert.Equal("1.149.1", Assert.Single(found).Value.Version);
        Assert.DoesNotContain(handler.Requests, x => x.Url.Contains("github.com"));
    }

    [Theory]
    [InlineData("Google.ChromeRemoteDesktop")]
    [InlineData("Google.Chrome.Nightly")]
    [InlineData("Mozilla.Firefox.Nightly")]
    [InlineData("Mozilla.Thunderbird")]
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
        File.WriteAllText(path, """{"Format":2,"Apps":[{"Manager":"Winget","Id":"X","Name":"X","Version":"1","Available":null,"Global":false,"Held":false,"Note":"","Source":""}]}""");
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
