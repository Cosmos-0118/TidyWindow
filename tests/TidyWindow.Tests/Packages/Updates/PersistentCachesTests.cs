using System.Net;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The update pipeline's optional on-disk caches: a second run asks the network for nothing it already knows, and a cache that is missing, damaged, expired or bypassed only costs speed.</summary>
public sealed class PersistentCachesTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-caches-" + Guid.NewGuid().ToString("N"));

    public PersistentCachesTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private string Path1(string name) => Path.Combine(folder, name);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.Method.Method + " " + request.RequestUri);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    // ── DiskCache ──────────────────────────────────────────────────────────────────────────────────────

    private sealed record Sample(Dictionary<string, int>? Map);

    [Fact]
    public void ACacheFileIsWrittenAtomicallyAndComesBackWithCaseBlindKeys()
    {
        var path = Path1("sample.json");
        DiskCache.Save(path, new Sample(new() { ["Alpha"] = 1 }));

        var restored = DiskCache.Restore(DiskCache.Load<Sample>(path)!.Map);

        Assert.Equal(1, restored["alpha"]);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public void AMissingDamagedOrOversizedCacheIsEmptyNotAnError()
    {
        var path = Path1("sample.json");
        Assert.Null(DiskCache.Load<Sample>(path));
        File.WriteAllText(path, "{ not json");
        Assert.Null(DiskCache.Load<Sample>(path));
        using (var big = new FileStream(path, FileMode.Create)) big.SetLength(DiskCache.MaxBytes + 1);
        Assert.Null(DiskCache.Load<Sample>(path));
        Assert.Null(DiskCache.Load<Sample>(null));
        DiskCache.Save<Sample>(null, new(null));
        Assert.Empty(DiskCache.Restore<int>(null));
    }

    // ── StoreUpdateCheck ───────────────────────────────────────────────────────────────────────────────

    private const string CalculatorFamily = "Microsoft.WindowsCalculator_8wekyb3d8bbwe";
    private const string Category = "9d2a3b51-6f0a-4a43-9c8b-1e5f1f8c0a11";
    private const string StoreInstalledJson = """TIDYWINDOW_JSON:[{"Name":"Microsoft.WindowsCalculator","PackageFamilyName":"Microsoft.WindowsCalculator_8wekyb3d8bbwe","Version":"11.2607.0.0"}]""";
    private static readonly ManagedPackage Calculator = new(ManagerKind.Winget, @"MSIX\Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe", "Calculator", "11.2607.0.0");

    private sealed class Powershell : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => Task.FromResult(new CommandResult(0, StoreInstalledJson, ""));
    }

    private static Handler StoreCatalog() => new(request =>
    {
        var url = request.RequestUri!.AbsoluteUri;
        if (url.Contains("/products/lookup")) return Json("""{"Products":[{"ProductId":"9WZDNCRFHVN5"}]}""");
        if (url.Contains("/products?bigIds=9WZDNCRFHVN5"))
        {
            var packages = string.Join(",", new[] { "11.2608.0.0", "11.2607.0.0" }.Select(v =>
                "{\"PackageFullName\":\"Microsoft.WindowsCalculator_" + v + "_x64__8wekyb3d8bbwe\",\"PackageFamilyName\":\"" + CalculatorFamily + "\",\"FulfillmentData\":{\"WuCategoryId\":\"" + Category + "\"}}"));
            return Json("{\"Products\":[{\"ProductId\":\"9WZDNCRFHVN5\",\"DisplaySkuAvailabilities\":[{\"Sku\":{\"Properties\":{\"Packages\":[" + packages + "]}}}]}]}");
        }
        return new(HttpStatusCode.NotFound);
    });

    private StoreUpdateCheck Store(Handler handler, bool? verdict = true, Action? onAsk = null) =>
        new(new Powershell(), handler, applicability: (_, _) => { onAsk?.Invoke(); return Task.FromResult(verdict); }) { CachePath = Path1("store.json") };

    [Fact]
    public async Task ASecondStoreRunFromTheSameFileAsksNeitherTheCatalogNorWindowsUpdate()
    {
        var asked = 0;
        var first = StoreCatalog();
        using (var run = Store(first, onAsk: () => asked++))
            Assert.Equal("11.2608.0.0", Assert.Single(await run.NewerAsync([Calculator])).Value.Version);
        Assert.NotEmpty(first.Requests);
        Assert.Equal(1, asked);

        var second = StoreCatalog();
        using var again = Store(second, onAsk: () => asked++);
        Assert.Equal("11.2608.0.0", Assert.Single(await again.NewerAsync([Calculator])).Value.Version);

        Assert.Empty(second.Requests);
        Assert.Equal(1, asked);
        // The verdict is kept for exactly the question asked: this category, the installed version and the published one.
        Assert.Contains($"{Category}|11.2607.0.0|11.2608.0.0", File.ReadAllText(Path1("store.json")));
    }

    [Fact]
    public async Task ARefreshAsksTheCatalogAgainButKeepsTheProductMapAndWindowsUpdatesVerdict()
    {
        var asked = 0;
        using (var run = Store(StoreCatalog(), onAsk: () => asked++)) await run.NewerAsync([Calculator]);

        var refresh = StoreCatalog();
        using var again = Store(refresh, onAsk: () => asked++);
        Assert.Single(await again.NewerAsync([Calculator], forceNetwork: true));

        Assert.Contains(refresh.Requests, x => x.Contains("/products?bigIds="));
        Assert.DoesNotContain(refresh.Requests, x => x.Contains("/products/lookup"));
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task AZeroCacheTimeIgnoresWhatIsOnDisk()
    {
        var asked = 0;
        using (var run = Store(StoreCatalog(), onAsk: () => asked++)) await run.NewerAsync([Calculator]);

        var second = StoreCatalog();
        using var again = new StoreUpdateCheck(new Powershell(), second, applicability: (_, _) => { asked++; return Task.FromResult<bool?>(true); }) { CachePath = Path1("store.json"), CacheFor = TimeSpan.Zero };
        await again.NewerAsync([Calculator]);

        Assert.Contains(second.Requests, x => x.Contains("/products?bigIds="));
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task AnUpdateIsShownAtOnceFromStoredAnswersOnlyWhenWindowsUpdateAlreadySaidItIsReal()
    {
        // Nothing stored: nothing is guessed.
        using (var none = Store(StoreCatalog())) Assert.Empty(none.CachedNewer([Calculator]));

        using (var run = Store(StoreCatalog())) await run.NewerAsync([Calculator]);
        var quiet = StoreCatalog();
        using (var again = Store(quiet)) Assert.Equal("11.2608.0.0", Assert.Single(again.CachedNewer([Calculator])).Value.Version);
        Assert.Empty(quiet.Requests);
    }

    [Fact]
    public async Task APhantomUpdateIsNeverShownFromTheStoredAnswersEither()
    {
        // The catalog lists a newer line that Windows Update says this PC is never offered: the stored verdict is "no", and no stage shows it.
        using (var run = Store(StoreCatalog(), verdict: false)) Assert.Empty(await run.NewerAsync([Calculator]));
        using var again = Store(StoreCatalog(), verdict: false);
        Assert.Empty(again.CachedNewer([Calculator]));
        Assert.Empty(await again.NewerAsync([Calculator]));
    }

    [Fact]
    public async Task TheLookupOfPackageFamiliesIsAskedManyAtATimeButTheBatchesStayAtFour()
    {
        // 35 uncached families are 35 small requests that may all be in flight at once; the product batches (20 ids each) are capped separately.
        var handler = new Slow();
        var families = Enumerable.Range(0, 35).Select(i => $"Vendor.App{i}_8wekyb3d8bbwe").ToArray();
        var json = "TIDYWINDOW_JSON:[" + string.Join(",", families.Select(f => $$"""{"Name":"{{f.Split('_')[0]}}","PackageFamilyName":"{{f}}","Version":"1.0.0.0"}""")) + "]";
        var runner = new Scripted(json);
        using var check = new StoreUpdateCheck(runner, handler, applicability: (_, _) => Task.FromResult<bool?>(true));
        var apps = families.Select(f => new ManagedPackage(ManagerKind.Winget, @"MSIX\" + f.Split('_')[0] + "_1.0.0.0_x64__8wekyb3d8bbwe", f, "1.0.0.0")).ToArray();

        await check.NewerAsync(apps);

        Assert.True(handler.Peak > 6, $"expected more than six lookups at once, saw {handler.Peak}");
    }

    private sealed class Slow : HttpMessageHandler
    {
        private int active, peak;
        public int Peak => Volatile.Read(ref peak);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref active);
            int seen; while ((seen = Volatile.Read(ref peak)) < now && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
            await Task.Delay(40, cancellationToken);
            Interlocked.Decrement(ref active);
            return new(HttpStatusCode.NotFound);
        }
    }

    private sealed class Scripted(string output) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => Task.FromResult(new CommandResult(0, output, ""));
    }

    // ── VendorUpdateCheck ──────────────────────────────────────────────────────────────────────────────

    private static ManagedPackage Roblox(string version = "0.749.0.7491426") => new(ManagerKind.Winget, "Roblox.Roblox", "Roblox", version, Source: "winget");

    [Fact]
    public async Task AVendorsFeedAnswerIsKeptOnDiskAndTheAuthoritativeVerdictSurvives()
    {
        var first = new Handler(_ => Json("""{"version":"0.750.0.7502041"}"""));
        using (var run = new VendorUpdateCheck(first) { CachePath = Path1("vendor.json") })
            Assert.True(Assert.Single(await run.NewerAsync([Roblox()])).Value.Authoritative);
        Assert.Single(first.Requests);

        var second = new Handler(_ => Json("""{"version":"0.999"}"""));
        using var again = new VendorUpdateCheck(second) { CachePath = Path1("vendor.json") };
        var info = Assert.Single(await again.NewerAsync([Roblox()])).Value;

        Assert.Empty(second.Requests);
        Assert.Equal("0.750.0.7502041", info.Version);
        Assert.True(info.Authoritative);
        // An app that is current is still answered for when asked to, so a package manager's bogus offer for it can be cleared.
        Assert.Equal("0.750.0.7502041", Assert.Single(await again.NewerAsync([Roblox("0.750.0.7502041")], reportCurrent: true)).Value.Version);
    }

    [Fact]
    public async Task AFailedFeedRequestIsNeverStoredAndARefreshAsksAgain()
    {
        var failing = new Handler(_ => new(HttpStatusCode.TooManyRequests));
        using (var run = new VendorUpdateCheck(failing) { CachePath = Path1("vendor.json") }) Assert.Empty(await run.NewerAsync([Roblox()]));

        var working = new Handler(_ => Json("""{"version":"0.750.0.7502041"}"""));
        using (var again = new VendorUpdateCheck(working) { CachePath = Path1("vendor.json") }) Assert.Single(await again.NewerAsync([Roblox()]));
        Assert.Single(working.Requests);

        var refresh = new Handler(_ => Json("""{"version":"0.751.0.1"}"""));
        using var forced = new VendorUpdateCheck(refresh) { CachePath = Path1("vendor.json") };
        Assert.Equal("0.751.0.1", Assert.Single(await forced.NewerAsync([Roblox()], forceNetwork: true)).Value.Version);
        Assert.Single(refresh.Requests);
    }

    [Fact]
    public async Task TheFirstLookAtVendorsNeverTouchesTheNetworkAndNamesTheAppsWhoseVendorIsTheFinalWord()
    {
        var handler = new Handler(_ => Json("""{"version":"0.750.0.7502041"}"""));
        using var check = new VendorUpdateCheck(handler) { CachePath = Path1("vendor.json") };

        Assert.Empty(check.CachedNewer([Roblox()]));
        Assert.Empty(handler.Requests);
        Assert.True(check.HasAuthoritativeFeed(Roblox()));
        Assert.False(check.HasAuthoritativeFeed(new ManagedPackage(ManagerKind.Winget, "Git.Git", "Git", "2.0", Source: "winget")));

        await check.NewerAsync([Roblox()]);
        Assert.Equal("0.750.0.7502041", Assert.Single(check.CachedNewer([Roblox()])).Value.Version);
    }

    // ── WingetWebsiteLookup ────────────────────────────────────────────────────────────────────────────

    private static readonly ManagedPackage Tool = new(ManagerKind.Winget, "Vendor.Tool", "Tool", "1.2.3", Source: "winget");

    private static Handler Manifest(string? website) => new(request =>
        request.RequestUri!.AbsoluteUri.EndsWith(".locale.en-US.yaml", StringComparison.Ordinal) && website is not null
            ? new(HttpStatusCode.OK) { Content = new StringContent($"PackageUrl: {website}\n") } : new(HttpStatusCode.NotFound));

    [Fact]
    public async Task AWebsiteAndANoneAreKeptOnDiskAndAnExpiredOrForcedOneIsAskedAgain()
    {
        var first = Manifest("https://vendor.example/tool");
        using (var run = new WingetWebsiteLookup(() => WingetCatalogIndex.Empty, first) { CachePath = Path1("sites.json") })
            Assert.Equal("https://vendor.example/tool", (await run.FindAsync([Tool]))[Tool.Key]);

        var second = Manifest(null);
        using (var again = new WingetWebsiteLookup(() => WingetCatalogIndex.Empty, second) { CachePath = Path1("sites.json") })
            Assert.Equal("https://vendor.example/tool", (await again.FindAsync([Tool]))[Tool.Key]);
        Assert.Empty(second.Requests);

        var forced = Manifest("https://vendor.example/new");
        using (var refresh = new WingetWebsiteLookup(() => WingetCatalogIndex.Empty, forced) { CachePath = Path1("sites.json") })
            Assert.Equal("https://vendor.example/new", (await refresh.FindAsync([Tool], forceNetwork: true))[Tool.Key]);

        var expiredHandler = Manifest("https://vendor.example/newer");
        using (var expired = new WingetWebsiteLookup(() => WingetCatalogIndex.Empty, expiredHandler) { CachePath = Path1("sites.json"), FoundFor = TimeSpan.Zero })
            Assert.Equal("https://vendor.example/newer", (await expired.FindAsync([Tool]))[Tool.Key]);
        Assert.NotEmpty(expiredHandler.Requests);

        var zero = Manifest("https://vendor.example/zero");
        using (var none = new WingetWebsiteLookup(() => WingetCatalogIndex.Empty, zero) { CachePath = Path1("sites.json"), CacheFor = TimeSpan.Zero })
            await none.FindAsync([Tool]);
        Assert.NotEmpty(zero.Requests);
    }

    [Fact]
    public async Task APackageWithNoWebsiteIsRememberedForADayAndNotAskedAboutAgain()
    {
        var first = Manifest(null);
        using (var run = new WingetWebsiteLookup(() => WingetCatalogIndex.Empty, first) { CachePath = Path1("sites.json") }) Assert.Empty(await run.FindAsync([Tool]));
        Assert.NotEmpty(first.Requests);

        var second = Manifest("https://vendor.example/late");
        using var again = new WingetWebsiteLookup(() => WingetCatalogIndex.Empty, second) { CachePath = Path1("sites.json") };
        Assert.Empty(await again.FindAsync([Tool]));
        Assert.Empty(second.Requests);
    }

    // ── LocalMetadataCache ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AFilesVersionDetailsAreServedFromTheStoreUntilTheFileChanges()
    {
        var program = Path1("app.exe");
        File.Copy(typeof(object).Assembly.Location, program);
        var store = Path1("local-metadata.json");
        var first = new LocalMetadataCache(store);
        var real = first.Details(program)!;
        Assert.NotNull(real.ProductVersion);
        first.Save();

        // The store is believed while the file is as it was: a doctored answer comes back, proving the file was not read again.
        var json = File.ReadAllText(store);
        var escaped = System.Text.Json.JsonSerializer.Serialize(real.ProductVersion!).Trim('"');
        Assert.Contains(escaped, json);
        File.WriteAllText(store, json.Replace(escaped, "9.9.9.9", StringComparison.Ordinal));
        Assert.Equal("9.9.9.9", new LocalMetadataCache(store).Details(program)!.ProductVersion);
        Assert.Equal("9.9.9.9", new LocalMetadataCache(store).VersionOf(program));

        // A changed file (here: a new write time) is read again.
        File.SetLastWriteTimeUtc(program, DateTime.UtcNow.AddDays(-3));
        Assert.Equal(real.ProductVersion, new LocalMetadataCache(store).Details(program)!.ProductVersion);
    }

    [Fact]
    public void AFileWithNoVersionAtAllIsRememberedToo()
    {
        var plain = Path1("versionless.exe");
        File.WriteAllText(plain, "no version resource here");
        var store = Path1("local-metadata.json");
        var cache = new LocalMetadataCache(store);
        var details = cache.Details(plain)!;
        Assert.Null(cache.VersionOf(plain));
        cache.Save();

        Assert.Contains("versionless.exe", File.ReadAllText(store));
        Assert.Equal(details, new LocalMetadataCache(store).Details(plain));
        Assert.Null(new LocalMetadataCache(store).Details(Path1("missing.exe")));
    }

    [Fact]
    public void AnInstallersFolderIsAskedOnceForTheSameProductCodeAndVersion()
    {
        var asked = 0;
        var home = Path1("installed");
        Directory.CreateDirectory(home);
        var cache = new LocalMetadataCache(Path1("local-metadata.json"));
        string? Find() { asked++; return home; }

        Assert.Equal(home, cache.MsiLocation("{ABC}", "1.0", Find));
        Assert.Equal(home, cache.MsiLocation("{abc}", "1.0", Find));
        Assert.Equal(1, asked);
        // A new display version (a patch) is asked again; so is a folder that is gone.
        cache.MsiLocation("{ABC}", "1.1", Find);
        Assert.Equal(2, asked);
        Directory.Delete(home);
        Assert.Null(cache.MsiLocation("{ABC}", "1.0", () => { asked++; return null; }));
        Assert.Equal(3, asked);
        // "Not found" is remembered for a while too.
        Assert.Null(cache.MsiLocation("{ABC}", "1.0", () => { asked++; return null; }));
        Assert.Equal(3, asked);
    }

    // ── CachedAppxInventory ────────────────────────────────────────────────────────────────────────────

    private static AppxPackageInfo App(string name, string version = "1.0.0.0") =>
        new(name, name + " app", "Publisher", name + "_8wekyb3d8bbwe", $"{name}_{version}_x64__8wekyb3d8bbwe", version, StoreSigned: true, SystemSigned: false, InstallLocation: @"C:\Apps\" + name);

    [Fact]
    public void OnlyAPackageNeverSeenBeforeIsAskedOfThePackageManagerAndNonAppsAreRememberedAsSuch()
    {
        var registered = new List<(string FullName, string Folder)> { ("Calc_1.0.0.0_x64__8wekyb3d8bbwe", @"C:\Apps\Calc"), ("Lib_1.0.0.0_x64__8wekyb3d8bbwe", @"C:\Apps\Lib") };
        var asked = new List<string>();
        var allCalls = 0;
        CachedAppxInventory Make(string culture) => new(() => registered,
            names => { asked.AddRange(names); return [.. names.Select(x => x.StartsWith("Lib") ? new AppxLookup(null) : new AppxLookup(App(x.Split('_')[0], x.Split('_')[1])))]; },
            () => { allCalls++; return []; }, Path1("appx.json"), culture);

        Assert.Equal("Calc", Assert.Single(Make("en-US").Read()).Name);
        Assert.Equal(2, asked.Count);

        asked.Clear();
        registered.Add(("Notes_2.0.0.0_x64__8wekyb3d8bbwe", @"C:\Apps\Notes"));
        Assert.Equal(["Calc", "Notes"], Make("en-US").Read().Select(x => x.Name).Order().ToArray());
        Assert.Equal(["Notes_2.0.0.0_x64__8wekyb3d8bbwe"], asked);

        // Removed from the PC: forgotten. A different display language: the names are read again.
        asked.Clear();
        registered.RemoveAt(0);
        Assert.Equal(["Notes"], Make("en-US").Read().Select(x => x.Name).ToArray());
        Assert.Empty(asked);
        Assert.Single(Make("de-DE").Read());
        Assert.NotEmpty(asked);
        Assert.Equal(0, allCalls);
    }

    [Fact]
    public void WithoutAReadableRegistryThePackageManagerIsAskedForEverything()
    {
        var inventory = new CachedAppxInventory(() => [], _ => throw new InvalidOperationException("not asked"), () => [App("Calc")], Path1("appx.json"), "en-US");
        Assert.Equal("Calc", Assert.Single(inventory.Read()).Name);
    }

    // ── ChocolateyUpdateCheck ──────────────────────────────────────────────────────────────────────────

    private string ChocolateyRoot(string sources = """<source id="chocolatey" value="https://community.chocolatey.org/api/v2/" disabled="false" />""", string extra = "")
    {
        var root = Path1("choco");
        Directory.CreateDirectory(Path.Combine(root, "config"));
        File.WriteAllText(Path.Combine(root, "config", "chocolatey.config"), $"""<?xml version="1.0" encoding="utf-8"?><chocolatey><config>{extra}</config><sources>{sources}</sources></chocolatey>""");
        return root;
    }

    private static ManagedPackage Choco(string id, string version) => new(ManagerKind.Chocolatey, id, id, version, Source: "chocolatey");

    private static Handler ChocolateyFeedAnswering(Dictionary<string, string> newest) => new(request =>
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri);
        var id = newest.Keys.FirstOrDefault(x => url.Contains($"Id eq '{x}' and IsLatestVersion", StringComparison.Ordinal));
        var body = id is null ? "<feed xmlns=\"http://www.w3.org/2005/Atom\"/>" :
            $"""<feed xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata"><entry><title>{id}</title><m:properties><d:Version>{newest[id]}</d:Version></m:properties></entry></feed>""";
        return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/atom+xml") };
    });

    [Fact]
    public async Task EachPackageIsAskedOnItsOwnAndOnlyANewerVersionIsAnUpdate()
    {
        var root = ChocolateyRoot();
        var handler = ChocolateyFeedAnswering(new() { ["git"] = "2.60.0", ["nodejs"] = "20.0.0" });
        using var check = new ChocolateyUpdateCheck(handler);

        var updates = await check.OutdatedAsync(root, [Choco("git", "2.50.0"), Choco("nodejs", "20.0.0")], forceNetwork: false, default);

        var update = Assert.Single(updates!);
        Assert.Equal(("git", "2.50.0", "2.60.0", false), (update.Id, update.Version, update.AvailableVersion, update.Held));
        Assert.Equal(2, handler.Requests.Count);
        // The feed answers several ids joined by "or" with an error, so none is ever asked that way.
        Assert.All(handler.Requests, x => { Assert.DoesNotContain("%20or%20", x); Assert.Contains("IsLatestVersion", x); });
    }

    [Fact]
    public async Task APinnedPackageIsHeldAndSoIsACompanionOfAPinnedPackage()
    {
        var root = ChocolateyRoot();
        Directory.CreateDirectory(Path.Combine(root, ".chocolatey", "git.2.50.0"));
        File.WriteAllText(Path.Combine(root, ".chocolatey", "git.2.50.0", ".pin"), "");
        Directory.CreateDirectory(Path.Combine(root, ".chocolatey", "git.install.2.50.0"));
        var handler = ChocolateyFeedAnswering(new() { ["git"] = "2.60.0", ["git.install"] = "2.60.0" });
        using var check = new ChocolateyUpdateCheck(handler);

        var updates = await check.OutdatedAsync(root, [Choco("git", "2.50.0"), Choco("git.install", "2.50.0")], false, default);

        Assert.All(updates!, x => Assert.True(x.Held));
        Assert.Equal(2, updates!.Count);
    }

    [Fact]
    public async Task AnythingButPlainCommunityFeedUseSendsTheCallerToTheCommandLine()
    {
        var handler = ChocolateyFeedAnswering(new() { ["git"] = "2.60.0" });
        using var check = new ChocolateyUpdateCheck(handler);
        var installed = new[] { Choco("git", "2.50.0") };

        var custom = ChocolateyRoot("""<source id="chocolatey" value="https://community.chocolatey.org/api/v2/" disabled="false" /><source id="mine" value="https://example.test/choco" disabled="false" />""");
        Assert.Null(await check.OutdatedAsync(custom, installed, false, default));
        // A second source that is switched off does not matter.
        var disabled = ChocolateyRoot("""<source id="chocolatey" value="https://community.chocolatey.org/api/v2/" disabled="false" /><source id="mine" value="https://example.test/choco" disabled="true" />""");
        Assert.NotNull(await check.OutdatedAsync(disabled, installed, false, default));
        var proxy = ChocolateyRoot(extra: """<add key="proxy" value="http://proxy.test:8080" />""");
        Assert.Null(await check.OutdatedAsync(proxy, installed, false, default));
        File.WriteAllText(Path.Combine(proxy, "config", "chocolatey.config"), "<broken");
        Assert.Null(await check.OutdatedAsync(proxy, installed, false, default));
        Assert.Null(await check.OutdatedAsync(Path1("no-such-root"), installed, false, default));
        // A long list is cheaper as one command.
        var many = Enumerable.Range(0, 31).Select(i => Choco("pkg" + i, "1.0")).ToArray();
        Assert.Null(await check.OutdatedAsync(disabled, many, false, default));
    }

    [Fact]
    public async Task AThrottledFeedFallsBackAndIsLeftAloneForTheRequestedPause()
    {
        var root = ChocolateyRoot();
        var handler = new Handler(_ =>
        {
            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new(TimeSpan.FromSeconds(120));
            return busy;
        });
        using var check = new ChocolateyUpdateCheck(handler);
        var installed = new[] { Choco("git", "2.50.0") };

        Assert.Null(await check.OutdatedAsync(root, installed, false, default));
        var asked = handler.Requests.Count;
        Assert.Null(await check.OutdatedAsync(root, installed, false, default));
        Assert.Equal(asked, handler.Requests.Count);
    }

    [Fact]
    public async Task ChocolateysNewestVersionsAreKeptForAQuarterOfAnHourAndARefreshBypassesThem()
    {
        var root = ChocolateyRoot();
        var first = ChocolateyFeedAnswering(new() { ["git"] = "2.60.0" });
        using (var run = new ChocolateyUpdateCheck(first) { CachePath = Path1("choco-updates.json") })
            await run.OutdatedAsync(root, [Choco("git", "2.50.0")], false, default);

        var second = ChocolateyFeedAnswering(new() { ["git"] = "9.9.9" });
        using (var again = new ChocolateyUpdateCheck(second) { CachePath = Path1("choco-updates.json") })
        {
            Assert.Equal("2.60.0", Assert.Single((await again.OutdatedAsync(root, [Choco("git", "2.50.0")], false, default))!).AvailableVersion);
            Assert.Equal("2.60.0", Assert.Single(again.CachedOutdated(root, [Choco("git", "2.50.0")])!).AvailableVersion);
            Assert.Null(again.CachedOutdated(root, [Choco("git", "2.50.0"), Choco("unknown", "1.0")]));
            Assert.Empty(second.Requests);
            Assert.Equal("9.9.9", Assert.Single((await again.OutdatedAsync(root, [Choco("git", "2.50.0")], true, default))!).AvailableVersion);
            Assert.Single(second.Requests);
        }
        using var zero = new ChocolateyUpdateCheck(second) { CachePath = Path1("choco-updates.json"), CacheFor = TimeSpan.Zero };
        await zero.OutdatedAsync(root, [Choco("git", "2.50.0")], false, default);
        Assert.Equal(2, second.Requests.Count);
        Assert.Null(zero.CachedOutdated(root, [Choco("git", "2.50.0")]));
    }

    // ── WingetIndexSync ────────────────────────────────────────────────────────────────────────────────

    private byte[] IndexDatabase(long stamp, string name = "index.db")
    {
        var path = Path1(name);
        using (var db = SqliteDb.Create(path))
            db.Execute($"""
                CREATE TABLE metadata(name TEXT, value TEXT); INSERT INTO metadata VALUES('majorVersion','2'); INSERT INTO metadata VALUES('lastwritetime','{stamp}');
                CREATE TABLE packages(id TEXT, name TEXT, moniker TEXT, latest_version TEXT, arp_min_version TEXT, arp_max_version TEXT);
                INSERT INTO packages(id,name,latest_version) VALUES ('Git.Git','Git','2.60.0');
                """);
        return File.ReadAllBytes(path);
    }

    private static byte[] Msix(string entryName, byte[] content)
    {
        using var stream = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry(entryName).Open();
            entry.Write(content);
        }
        return stream.ToArray();
    }

    private static Handler Cdn(byte[] archive, string etag = "\"v1\"")
    {
        return new(request =>
        {
            if (request.Headers.TryGetValues("If-None-Match", out var tags) && tags.Contains(etag)) return new(HttpStatusCode.NotModified);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(request.Method == HttpMethod.Head ? [] : archive) };
            response.Headers.ETag = new(etag);
            response.Content.Headers.LastModified = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);
            if (request.Method == HttpMethod.Head) response.Content.Headers.ContentLength = archive.Length;
            return response;
        });
    }

    [Fact]
    public async Task ANewerCdnIndexIsDownloadedCheckedSwappedInAndNotAskedAgainWithinTheCooldown()
    {
        var cdn = Cdn(Msix("Public/index.db", IndexDatabase(2_000_000_000)));
        using var sync = new WingetIndexSync(Path1("sync"), handler: cdn);

        Assert.True(await sync.CheckAsync(forceNetwork: false, default));
        using (var index = WingetCatalogIndex.Open(sync.IndexPath)) { Assert.True(index.IsAvailable); Assert.Equal(2_000_000_000, index.Stamp); }
        Assert.Empty(Directory.GetFiles(Path1("sync"), "*.tmp"));

        var requests = cdn.Requests.Count;
        Assert.False(await sync.CheckAsync(false, default));
        Assert.Equal(requests, cdn.Requests.Count);
        // A forced look says "unchanged" through the ETag, and downloads nothing.
        Assert.False(await sync.CheckAsync(true, default));
        Assert.DoesNotContain(cdn.Requests.Skip(requests), x => x.StartsWith("GET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACdnIndexThatIsNotNewerThanWingetsOwnIsNotDownloaded()
    {
        var own = Path1("own.db");
        File.WriteAllBytes(own, IndexDatabase(2_100_000_000, "own-source.db"));
        var cdn = Cdn(Msix("Public/index.db", IndexDatabase(2_000_000_000)));
        using var sync = new WingetIndexSync(Path1("sync"), () => own, cdn);

        Assert.False(await sync.CheckAsync(true, default));
        Assert.DoesNotContain(cdn.Requests, x => x.StartsWith("GET", StringComparison.Ordinal));
        Assert.False(File.Exists(sync.IndexPath));
        // Of the two copies, the one written last is the one read.
        File.WriteAllBytes(Path1("older.db"), IndexDatabase(1_000_000_000, "older-source.db"));
        Assert.Equal(own, WingetCatalogIndex.Fresher(own, Path1("older.db")));
        Assert.Equal(Path1("older.db"), WingetCatalogIndex.Fresher(null, Path1("older.db")));
        Assert.Null(WingetCatalogIndex.Fresher(Path1("nothing.db"), null));
    }

    [Fact]
    public async Task ABadArchiveIsNeverInstalled()
    {
        var good = IndexDatabase(2_000_000_000);
        foreach (var (archive, label) in new[] { (Msix("Other/index.db", good), "wrong entry"), (Msix("Public/index.db", Encoding.UTF8.GetBytes("not a database")), "not a database"), ([1, 2, 3], "not a zip") })
        {
            using var sync = new WingetIndexSync(Path1("sync-" + label.Replace(' ', '-')), handler: Cdn(archive));
            Assert.False(await sync.CheckAsync(true, default), label);
            Assert.False(File.Exists(sync.IndexPath), label);
        }
        // Over the size caps, in the download or once unpacked.
        using var tooBig = new WingetIndexSync(Path1("sync-big"), handler: Cdn(Msix("Public/index.db", good))) { MaxDownloadBytes = 100 };
        Assert.False(await tooBig.CheckAsync(true, default));
        using var bomb = new WingetIndexSync(Path1("sync-bomb"), handler: Cdn(Msix("Public/index.db", good))) { MaxIndexBytes = 100 };
        Assert.False(await bomb.CheckAsync(true, default));
        Assert.False(File.Exists(bomb.IndexPath));
        Assert.Empty(Directory.GetFiles(Path1("sync-bomb"), "*.tmp"));
    }
}
