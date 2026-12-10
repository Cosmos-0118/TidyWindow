using System.Net;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>A WinGet package with no website in Windows' list gets the one in its manifest on microsoft/winget-pkgs: found from WinGet's own index, asked of a static file host, bounded and quiet.</summary>
public sealed class WingetWebsiteLookupTests : IDisposable
{
    private const string Raw = "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/";

    private sealed class Fake(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.OriginalString;
            lock (Requests) Requests.Add(url);
            return Task.FromResult(answer(url));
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

    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-websites-" + Guid.NewGuid().ToString("N"));
    public WingetWebsiteLookupTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } }

    private static HttpResponseMessage Yaml(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);
    private static ManagedPackage App(string id, string version = "1.2.3", string? url = null) => new(ManagerKind.Winget, id, id, version, Source: "winget", UpdateUrl: url);
    private static Func<WingetCatalogIndex> NoCatalog => () => WingetCatalogIndex.Empty;

    [Fact]
    public async Task TheEnglishLocaleManifestGivesThePackagePageBeforeThePublisherPage()
    {
        var handler = new Fake(url => url == Raw + "v/Vendor/Tool/1.2.3/Vendor.Tool.locale.en-US.yaml"
            ? Yaml("# comment\nPackageIdentifier: Vendor.Tool\nPublisherUrl: \"https://vendor.example\"\nPackageUrl: https://vendor.example/tool # the page\nShortDescription: x\n") : Missing());
        using var lookup = new WingetWebsiteLookup(NoCatalog, handler);
        var app = App("Vendor.Tool");

        var found = await lookup.FindAsync([app]);

        Assert.Equal("https://vendor.example/tool", found[app.Key]);
        Assert.Equal([Raw + "v/Vendor/Tool/1.2.3/Vendor.Tool.locale.en-US.yaml"], handler.Requests);
    }

    [Fact]
    public async Task ThePublisherPageIsUsedWhenThereIsNoPackagePage()
    {
        using var lookup = new WingetWebsiteLookup(NoCatalog, new Fake(_ => Yaml("PackageIdentifier: Vendor.Tool\nPublisherUrl: 'https://vendor.example'\n")));
        Assert.Equal("https://vendor.example", (await lookup.FindAsync([App("Vendor.Tool")])).Values.Single());
    }

    [Fact]
    public async Task ASingleFileManifestHoldsTheWebsiteItself()
    {
        var handler = new Fake(url => url.EndsWith("/Vendor.Tool.yaml", StringComparison.Ordinal) ? Yaml("PackageIdentifier: Vendor.Tool\r\nPackageUrl: https://vendor.example/single\r\nManifestType: singleton\r\n") : Missing());
        using var lookup = new WingetWebsiteLookup(NoCatalog, handler);
        Assert.Equal("https://vendor.example/single", (await lookup.FindAsync([App("Vendor.Tool")])).Values.Single());
        Assert.Equal([Raw + "v/Vendor/Tool/1.2.3/Vendor.Tool.locale.en-US.yaml", Raw + "v/Vendor/Tool/1.2.3/Vendor.Tool.yaml"], handler.Requests);
    }

    [Fact]
    public async Task AnotherDefaultLocaleIsReadWhenThereIsNoEnglishFile()
    {
        var handler = new Fake(url => url switch
        {
            _ when url.EndsWith("/Vendor.Tool.yaml", StringComparison.Ordinal) => Yaml("PackageIdentifier: Vendor.Tool\nDefaultLocale: de-DE\nManifestType: version\n"),
            _ when url.EndsWith("/Vendor.Tool.locale.de-DE.yaml", StringComparison.Ordinal) => Yaml("PackageUrl: https://vendor.example/de\n"),
            _ => Missing()
        });
        using var lookup = new WingetWebsiteLookup(NoCatalog, handler);
        Assert.Equal("https://vendor.example/de", (await lookup.FindAsync([App("Vendor.Tool")])).Values.Single());
    }

    [Fact]
    public async Task ALocaleThatIsNotATagIsNeverBuiltIntoAnAddress()
    {
        var handler = new Fake(url => url.EndsWith("/Vendor.Tool.yaml", StringComparison.Ordinal) ? Yaml("DefaultLocale: ../../evil\n") : Missing());
        using var lookup = new WingetWebsiteLookup(NoCatalog, handler);
        Assert.Empty(await lookup.FindAsync([App("Vendor.Tool")]));
        Assert.DoesNotContain(handler.Requests, x => x.Contains("evil"));
    }

    [Fact]
    public async Task APlusInAnIdIsEscapedAndTheIdsOwnCaseIsKept()
    {
        var handler = new Fake(url => url == Raw + "m/Microsoft/VCRedist/2015%2B/x64/14.40/Microsoft.VCRedist.2015%2B.x64.locale.en-US.yaml" ? Yaml("PackageUrl: https://visualstudio.microsoft.com\n") : Missing());
        using var lookup = new WingetWebsiteLookup(NoCatalog, handler);
        var app = App("Microsoft.VCRedist.2015+.x64", "14.40");

        Assert.Equal("https://visualstudio.microsoft.com", (await lookup.FindAsync([app]))[app.Key]);
        Assert.Equal(Raw + "m/Microsoft/VCRedist/2015%2B/x64/14.40/Microsoft.VCRedist.2015%2B.x64.locale.en-US.yaml", handler.Requests[0]);
    }

    [Fact]
    public async Task TheIndexGivesTheExactIdAndNewestVersionAndIsClosedAgainAtOnce()
    {
        var path = Path.Combine(folder, "index.db");
        using (var db = SqliteDb.Create(path))
            db.Execute("""
                CREATE TABLE metadata(name TEXT, value TEXT); INSERT INTO metadata VALUES('majorVersion','2');
                CREATE TABLE packages(id TEXT, name TEXT, moniker TEXT, latest_version TEXT, arp_min_version TEXT, arp_max_version TEXT);
                INSERT INTO packages(id,name,latest_version) VALUES ('Google.Chrome','Google Chrome','143.0.7500.1');
                """);
        var opened = 0;
        var handler = new Fake(url => url == Raw + "g/Google/Chrome/143.0.7500.1/Google.Chrome.locale.en-US.yaml" ? Yaml("PackageUrl: https://www.google.com/chrome/\n") : Missing());
        using var lookup = new WingetWebsiteLookup(() => { opened++; return WingetCatalogIndex.Open(path); }, handler);
        var app = App("google.chrome", "142.0");

        Assert.Equal("https://www.google.com/chrome/", (await lookup.FindAsync([app]))[app.Key]);
        Assert.Equal(1, opened);
        // Nothing holds the file: it can be replaced (WinGet does that when it updates its source).
        File.Delete(path);
    }

    [Fact]
    public async Task OnlyAWebAddressIsEverReturned()
    {
        using var lookup = new WingetWebsiteLookup(NoCatalog, new Fake(_ => Yaml("PackageUrl: javascript:alert(1)\nPublisherUrl: file:///C:/Windows/System32/calc.exe\n")));
        Assert.Empty(await lookup.FindAsync([App("Vendor.Tool")]));
        // A bad package address does not hide a good publisher address.
        using var second = new WingetWebsiteLookup(NoCatalog, new Fake(_ => Yaml("PackageUrl: ftp://vendor.example\nPublisherUrl: https://vendor.example\n")));
        Assert.Equal("https://vendor.example", (await second.FindAsync([App("Vendor.Tool")])).Values.Single());
    }

    [Fact]
    public async Task AnswersAndMissesAreKeptButFailuresAreNotRemembered()
    {
        var calls = 0;
        var handler = new Fake(url => { Interlocked.Increment(ref calls); return url.Contains("/Vendor/Tool/") ? Yaml("PackageUrl: https://vendor.example\n") : Missing(); });
        using var lookup = new WingetWebsiteLookup(NoCatalog, handler);
        ManagedPackage[] apps = [App("Vendor.Tool"), App("Other.Thing")];

        await lookup.FindAsync(apps);
        var first = calls;
        Assert.Equal(3, first);                            // Vendor.Tool: one; Other.Thing: its locale file and its version file are both missing
        await lookup.FindAsync(apps);
        Assert.Equal(first, calls);                        // both the website and the "none" are reused

        var failing = 0;
        using var broken = new WingetWebsiteLookup(NoCatalog, new Fake(_ => { failing++; return new(HttpStatusCode.InternalServerError); }));
        await broken.FindAsync([App("Vendor.Tool")]);
        await broken.FindAsync([App("Vendor.Tool")]);
        Assert.Equal(2, failing);
    }

    [Fact]
    public async Task ANetworkThatIsDownOrSlowSaysNothing()
    {
        using var offline = new WingetWebsiteLookup(NoCatalog, new Offline());
        Assert.Empty(await offline.FindAsync([App("Vendor.Tool")]));

        using var slow = new WingetWebsiteLookup(NoCatalog, new Hang()) { RequestTimeout = TimeSpan.FromMilliseconds(100), Budget = TimeSpan.FromSeconds(5) };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(await slow.FindAsync([App("Vendor.Tool")]));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4));

        using var cancelled = new WingetWebsiteLookup(NoCatalog, new Hang());
        using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.FindAsync([App("Vendor.Tool")], source.Token));
    }

    [Fact]
    public async Task OnlyPackagesWithNoWebsiteAndARealCommunityIdAreAsked()
    {
        var handler = new Fake(_ => Yaml("PackageUrl: https://vendor.example\n"));
        using var lookup = new WingetWebsiteLookup(NoCatalog, handler);
        ManagedPackage[] skipped =
        [
            App("Vendor.Tool", url: "https://already.example"), App("9P1J8S7CCWWT"), App("9WZDNCRFJBMP", "1.0") with { Source = "msstore" }, App("Vendor.Store") with { Source = "msstore" },
            App(@"ARP\Machine\X64\Tool"), App(@"MSIX\Clip_1.0.0.0_x64__abc123"), App(@"PORTABLE\Tool_1234ABCD"), App(@"EPIC\Game"), App("NoDotsHere"),
            new(ManagerKind.Scoop, "git", "git", "1.0")
        ];

        Assert.Empty(await lookup.FindAsync(skipped));
        Assert.Empty(handler.Requests);
        // A verified catalog id stands in for an id Windows made up.
        var correlated = App(@"ARP\Machine\X64\Chrome", "142.0") with { CatalogId = "Google.Chrome" };
        Assert.Single(await lookup.FindAsync([correlated]));
        Assert.StartsWith(Raw + "g/Google/Chrome/", handler.Requests.Single());
    }

    [Fact]
    public async Task NoMoreThanSixtyPackagesAreAskedAndTwoCopiesShareOneRequest()
    {
        var handler = new Fake(_ => Yaml("PackageUrl: https://vendor.example\n"));
        using var lookup = new WingetWebsiteLookup(NoCatalog, handler);
        var many = Enumerable.Range(0, 70).Select(i => App($"Vendor.Tool{i}")).ToArray();

        var found = await lookup.FindAsync(many);

        Assert.Equal(60, handler.Requests.Count);
        Assert.Equal(60, found.Count);

        var copies = new Fake(_ => Yaml("PackageUrl: https://vendor.example\n"));
        using var other = new WingetWebsiteLookup(NoCatalog, copies);
        Assert.Equal(2, (await other.FindAsync([App("Vendor.Tool"), App("Vendor.Tool") with { Version = "1.0", Global = true }])).Count);
        Assert.Single(copies.Requests);
    }

    [Fact]
    public async Task AWebsiteIsOnlyFoundForAPackageThatHasNone()
    {
        var app = App("Vendor.Tool");
        var has = App("Vendor.Has", url: "https://own.example");
        using var lookup = new WingetWebsiteLookup(NoCatalog, new Fake(_ => Yaml("PackageUrl: https://manifest.example\n")));
        var found = await lookup.FindAsync([app, has]);
        Assert.Equal("https://manifest.example", found[app.Key]);
        Assert.DoesNotContain(has.Key, found.Keys);
    }

    [Theory]
    [InlineData("PackageUrl: https://a.example", "https://a.example")]
    [InlineData("PackageUrl:   \"https://a.example/x?y=1#z\"   # why", "https://a.example/x?y=1#z")]
    [InlineData("PackageUrl: 'https://a.example'", "https://a.example")]
    [InlineData("PackageUrl: https://a.example#frag", "https://a.example#frag")]
    [InlineData("  PackageUrl: https://nested.example", null)]
    [InlineData("OtherPackageUrl: https://a.example", null)]
    [InlineData("PackageUrl:", null)]
    [InlineData("PackageUrl: # nothing", null)]
    public void AManifestLineIsReadWithoutYamlLibrary(string line, string? expected) => Assert.Equal(expected, WingetWebsiteLookup.ValueOf("PackageIdentifier: A.B\r\n" + line + "\r\nShortDescription: x", "PackageUrl"));
}
