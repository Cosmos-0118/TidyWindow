using System.Diagnostics;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The planning and scanning work that keeps a scan fast and gentle: a Chromium search that skips what cannot hold an app, cheap cache lookups, streaming results and a stop that works while planning.</summary>
public sealed class CleanupScanSpeedTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-speed-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Dictionary<string, string> variables;
    private Func<string, string?>? intercept;

    public CleanupScanSpeedTests()
    {
        var profile = Path.Combine(root, "Users", "me");
        variables = new(StringComparer.OrdinalIgnoreCase)
        {
            ["USERPROFILE"] = profile, ["LOCALAPPDATA"] = Path.Combine(profile, "AppData", "Local"), ["APPDATA"] = Path.Combine(profile, "AppData", "Roaming"),
            ["TEMP"] = Path.Combine(profile, "AppData", "Local", "Temp"), ["WINDIR"] = Path.Combine(root, "Windows"), ["PROGRAMDATA"] = Path.Combine(root, "ProgramData"),
            ["SYSTEMDRIVE"] = root
        };
        Directory.CreateDirectory(root);
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private CleanupContext Context(int parallelism = 4) => new()
    {
        Variable = name => intercept is { } hook ? hook(name) : variables.GetValueOrDefault(name),
        IsAdministrator = false, Now = () => Now, RunningProcesses = () => new HashSet<string>(), Parallelism = parallelism
    };

    private string Make(string relative, int bytes = 10)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-1));
        return path;
    }

    private string Local(string relative = "") => Path.Combine(root, "Users", "me", "AppData", "Local", relative);

    private static CleanupRule Discovering() => new() { Id = "chromium-apps", Group = "Browsers", Name = "x", Paths = [], Discover = "chromium" };
    private static CleanupRule Plain(string id, params string[] paths) => new() { Id = id, Group = "Test", Name = id, Paths = paths };

    private IReadOnlyList<string> Discover(CancellationToken token = default, int workers = 3, bool background = false, IReadOnlySet<string>? owned = null) =>
        CleanupPaths.DiscoverChromium(Context(), owned ?? new HashSet<string>(), workers, background, token);

    private static string[] Names(IEnumerable<string> folders, string below) =>
        folders.Select(x => Path.GetRelativePath(below, x).Replace('\\', '/')).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

    // ---- The Chromium search ----

    [Fact]
    public void TheChromiumSearchSkipsTreesThatCannotHoldAnAppButKeepsSteamRobloxAndStoreApps()
    {
        // Trees of other software, even with a Local State inside, are never entered.
        foreach (var skipped in new[] { "Android/sdk/emu", "Programs/App", "Temp/x", "node_modules/pkg", ".minecraft/launcher", "NuGet/v3", "JetBrains/Rider", "Unity/Hub", "NVIDIA/DXCache", "Vendor/Versions/1", "Vendor/AC/x", "Vendor/TempState/x", "Vendor/Extensions/ext" })
        {
            Make($"Users/me/AppData/Local/{skipped}/Local State", 5);
            Make($"Users/me/AppData/Local/{skipped}/Cache/data", 7);
        }
        // Steam's html cache, Roblox's WebView2, and WebView2 inside a Store package (both of its layouts) must still be found.
        Make("Users/me/AppData/Local/Steam/htmlcache/Local State", 5);
        Make("Users/me/AppData/Local/Steam/htmlcache/Cache/a", 1);
        Make("Users/me/AppData/Local/Roblox/UniversalApp/WebView2/EBWebView/Local State", 5);
        Make("Users/me/AppData/Local/Roblox/UniversalApp/WebView2/EBWebView/Default/Cache/b", 1);
        Make("Users/me/AppData/Local/Packages/Vendor.App_abc/LocalState/EBWebView/Local State", 5);
        Make("Users/me/AppData/Local/Packages/Vendor.App_abc/LocalState/EBWebView/Default/Cache/c", 1);
        Make("Users/me/AppData/Local/Packages/Vendor.Edge_abc/LocalCache/Local/Microsoft/Edge/User Data/Local State", 5);
        Make("Users/me/AppData/Local/Packages/Vendor.Edge_abc/LocalCache/Local/Microsoft/Edge/User Data/GPUCache/d", 1);
        Make("Users/me/AppData/Roaming/Chat/Local State", 5);
        Make("Users/me/AppData/Roaming/Chat/Code Cache/e", 1);

        var found = Discover();

        Assert.Equal(
            [
                "Packages/Vendor.App_abc/LocalState/EBWebView/Default/Cache".Replace('/', Path.DirectorySeparatorChar),
                "Packages/Vendor.Edge_abc/LocalCache/Local/Microsoft/Edge/User Data/GPUCache".Replace('/', Path.DirectorySeparatorChar),
                "Roblox/UniversalApp/WebView2/EBWebView/Default/Cache".Replace('/', Path.DirectorySeparatorChar),
                "Steam/htmlcache/Cache".Replace('/', Path.DirectorySeparatorChar)
            ],
            found.Where(x => CleanupPaths.IsInside(x, Local())).Select(x => Path.GetRelativePath(Local(), x)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());
        Assert.Contains(found, x => x.EndsWith(Path.Combine("Chat", "Code Cache"), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(5, found.Count);
    }

    [Fact]
    public void TheSkipListNeverContainsTheFoldersChromiumAppsLiveBelow()
    {
        // Walking from a fixed spot proves nothing about the list itself, so the apps are placed under the names that matter and must all be found.
        foreach (var name in new[] { "Steam", "Roblox", "Packages", "LocalState", "LocalCache" })
        {
            Make($"Users/me/AppData/Local/{name}/EBWebView/Local State", 5);
            Make($"Users/me/AppData/Local/{name}/EBWebView/Cache/x", 1);
        }
        Assert.Equal(5, Discover().Count);
    }

    [Fact]
    public void AnAppDeepInsideAFolderSharedWithOtherThingsIsStillFoundAtTheDepthLimit()
    {
        Make("Users/me/AppData/Local/A/B/C/D/E/F/G/Local State", 5);
        Make("Users/me/AppData/Local/A/B/C/D/E/F/G/Cache/x", 1);
        Assert.Single(Discover());
    }

    [Fact]
    public void AnAppOwnedByARuleIsLeftToThatRuleButAHostNestedInsideItIsFound()
    {
        var data = "Users/me/AppData/Local/Microsoft/Edge/User Data";
        Make($"{data}/Local State", 5);
        Make($"{data}/Default/Cache/own", 10);
        Make($"{data}/OneAuth/WebView2/EBWebView/Local State", 5);
        Make($"{data}/OneAuth/WebView2/EBWebView/GrShaderCache/n", 25);
        var found = Discover(owned: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CleanupPaths.Normalize(Local(@"Microsoft\Edge\User Data")) });
        Assert.Equal([CleanupPaths.Normalize(Local(@"Microsoft\Edge\User Data\OneAuth\WebView2\EBWebView\GrShaderCache"))], found.ToArray());
    }

    [Fact]
    public void AFolderWithoutLocalStateIsNeverTreatedAsAnApp()
    {
        Make("Users/me/AppData/Local/NotChromium/Cache/important.db", 4000);
        Make("Users/me/AppData/Local/Fake/Local Storage/Local State", 5);
        Assert.Empty(Discover());
    }

    [Fact]
    public void TheChromiumSearchStopsWhenAskedAndAPreCancelledSearchDoesNothing()
    {
        for (var i = 0; i < 60; i++) Make($"Users/me/AppData/Roaming/App{i}/Local State", 1);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Discover(cancel.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => CleanupPaths.Plan([Discovering()], Context(), cancel.Token));
    }

    [Fact]
    public void ASearchCancelledWhileItWalksStopsBeforeFinishing()
    {
        for (var i = 0; i < 400; i++) Make($"Users/me/AppData/Roaming/App{i}/Local State", 1);
        using var cancel = new CancellationTokenSource();
        // The search asks for the profile folder (for LocalLow) after it has found AppData and Roaming; a stop requested there lands in the middle of the search.
        intercept = name => { if (name == "USERPROFILE") cancel.Cancel(); return variables.GetValueOrDefault(name); };
        Assert.ThrowsAny<OperationCanceledException>(() => Discover(cancel.Token, workers: 1));
    }

    // ---- Cache lookups ----

    [Fact]
    public void CacheFoldersAreFoundInPartitionsAndWebStorageAndLeafFoldersAreNotTreatedAsProfiles()
    {
        var data = Local("App");
        foreach (var path in new[]
        {
            "Cache/x", "Crashpad/x", "Default/Cache/x", "Default/Service Worker/CacheStorage/x", "Default/Service Worker/ScriptCache/x", "Default/Shared Dictionary/cache/x", "Default/Shared Dictionary/db",
            "Profile 3/Code Cache/x", "Custom Profile/GPUCache/x", "Guest Profile/Cache/x", "System Profile/DawnCache/x",
            "Partitions/a/Cache/x", "Partitions/a/Service Worker/CacheStorage/x", "Partitions/a/Shared Dictionary/cache/x", "Partitions/b/GPUCache/x", "Partitions/b/Cookies",
            "WebStorage/9/CacheStorage/x", "WebStorage/9/IndexedDB/keep",
            // Folders that are not profiles: nothing nested in them counts, however cache-like.
            "Cache/Cache/x", "Extensions/ext/Cache/x", "IndexedDB/o/Cache/x", "Local Storage/leveldb/Cache/x", "Snapshots/1/Cache/x"
        })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(data, path))!);
            File.WriteAllBytes(Path.Combine(data, path), [1]);
        }

        var found = Names(CleanupPaths.ChromiumCacheFolders(data), data);

        Assert.Equal(
            new[]
            {
                "Cache", "Crashpad", "Custom Profile/GPUCache", "Default/Cache", "Default/Service Worker/CacheStorage", "Default/Service Worker/ScriptCache", "Default/Shared Dictionary/cache",
                "Guest Profile/Cache", "Partitions/a/Cache", "Partitions/a/Service Worker/CacheStorage", "Partitions/a/Shared Dictionary/cache", "Partitions/b/GPUCache",
                "Profile 3/Code Cache", "System Profile/DawnCache", "WebStorage/9/CacheStorage"
            }.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            found);
    }

    [Fact]
    public void AFolderThatDoesNotExistHasNoCaches() => Assert.Empty(CleanupPaths.ChromiumCacheFolders(Local("Missing")));

    [Fact]
    public async Task ManyPatternsOverTheSameParentFindTheSameFoldersAsOneEach()
    {
        // The store-app rule has nine patterns that all start from Packages\*; they share one listing and each still gets its own matches.
        Make("Users/me/AppData/Local/Packages/Vendor.One_1/LocalCache/a", 1);
        Make("Users/me/AppData/Local/Packages/Vendor.One_1/TempState/b", 2);
        Make("Users/me/AppData/Local/Packages/Other.Two_2/LocalCache/c", 4);
        Make("Users/me/AppData/Local/Packages/Other.Two_2/TempState/d", 8);
        Make("Users/me/AppData/Local/Packages/Vendor.One_1/Extra/e", 16);
        Make("Users/me/AppData/Local/Packages/Other.Two_2/Extra/f", 32);
        var rules = new[]
        {
            Plain("a", @"%LOCALAPPDATA%\Packages\*\LocalCache"), Plain("b", @"%LOCALAPPDATA%\Packages\*\TempState"),
            Plain("c", @"%LOCALAPPDATA%\Packages\Vendor*\Extra"), Plain("d", @"%LOCALAPPDATA%\Packages\Other.*\Extra")
        };
        var findings = await new CleanupScanner(Context()).ScanAsync(rules);
        Assert.Equal([5, 10, 16, 32], findings.Select(x => (int)x.Bytes).ToArray());
        Assert.Equal([2, 2, 1, 1], findings.Select(x => x.Roots.Length).ToArray());
    }

    // ---- Planning and streaming ----

    [Fact]
    public void ADiscoveredFolderInsideOrEqualToAFolderAnotherRuleCleansWholeIsDroppedSoNothingIsCountedTwice()
    {
        Make("Users/me/AppData/Roaming/SomeChat/Local State", 5);
        Make("Users/me/AppData/Roaming/SomeChat/Cache/a", 100);
        Make("Users/me/AppData/Roaming/SomeChat/Code Cache/b", 50);
        var whole = Plain("whole", @"%APPDATA%\SomeChat\Cache");
        var plan = CleanupPaths.Plan([whole, Discovering()], Context());
        Assert.Equal([CleanupPaths.Normalize(Path.Combine(root, "Users", "me", "AppData", "Roaming", "SomeChat", "Cache"))], plan[0]);
        Assert.Equal([CleanupPaths.Normalize(Path.Combine(root, "Users", "me", "AppData", "Roaming", "SomeChat", "Code Cache"))], plan[1]);

        // A rule that cleans the whole app folder covers everything the search would find in it.
        var everything = Plain("everything", @"%APPDATA%\SomeChat");
        var plan2 = CleanupPaths.Plan([everything, Discovering()], Context());
        Assert.Single(plan2[0]);
        Assert.Empty(plan2[1]);
    }

    [Fact]
    public async Task RulesThatNeedNoSearchReportWhileTheChromiumSearchIsStillRunning()
    {
        Make("Users/me/AppData/Local/Temp/a.tmp", 100);
        Make("Users/me/AppData/Roaming/SomeChat/Local State", 5);
        Make("Users/me/AppData/Roaming/SomeChat/Cache/a", 40);
        using var released = new ManualResetEventSlim();
        using var fastReported = new ManualResetEventSlim();
        // The search is held up where it starts (it is the only caller that asks for the variables from inside DiscoverChromium).
        intercept = name =>
        {
            if (name is "LOCALAPPDATA" or "APPDATA" && Environment.StackTrace.Contains(nameof(CleanupPaths.DiscoverChromium))) released.Wait(TimeSpan.FromSeconds(30));
            return variables.GetValueOrDefault(name);
        };
        var reported = new List<string>();
        var progress = new Collect(finding => { lock (reported) reported.Add(finding.Rule.Id); if (finding.Rule.Id == "temp") fastReported.Set(); });
        var scan = new CleanupScanner(Context()).ScanAsync([Discovering(), Plain("temp", @"%TEMP%")], progress);

        Assert.True(fastReported.Wait(TimeSpan.FromSeconds(20)), "The fast rule was not reported while the search was held up.");
        lock (reported) Assert.Equal(["temp"], reported);
        Assert.False(scan.IsCompleted);

        released.Set();
        var findings = await scan.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(100, findings[1].Bytes);
        Assert.Equal(40, findings[0].Bytes);
        lock (reported) Assert.Equal(["temp", "chromium-apps"], reported);
    }

    [Fact]
    public async Task AStopWhileTheChromiumSearchIsRunningEndsTheScan()
    {
        Make("Users/me/AppData/Local/Temp/a.tmp", 100);
        using var released = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        intercept = name =>
        {
            if (name is "LOCALAPPDATA" or "APPDATA" && Environment.StackTrace.Contains(nameof(CleanupPaths.DiscoverChromium))) released.Wait(TimeSpan.FromSeconds(30));
            return variables.GetValueOrDefault(name);
        };
        var scan = new CleanupScanner(Context()).ScanAsync([Discovering(), Plain("temp", @"%TEMP%")], null, cancel.Token);
        await Task.Delay(300);
        cancel.Cancel();
        released.Set();
        var timer = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AScanOfAWideTreeCountsEveryFileOnceAndReportsEachRuleOnce()
    {
        for (var folder = 0; folder < 40; folder++)
            for (var file = 0; file < 5; file++) Make($"Users/me/AppData/Local/Temp/d{folder}/f{file}", 3);
        Make("Users/me/AppData/Local/Other/x", 7);
        var reported = new List<string>();
        var progress = new Collect(finding => { lock (reported) reported.Add(finding.Rule.Id); });
        var findings = await new CleanupScanner(Context(parallelism: 8)).ScanAsync([Plain("temp", @"%TEMP%"), Plain("other", @"%LOCALAPPDATA%\Other")], progress);
        Assert.Equal(600, findings[0].Bytes);
        Assert.Equal(200, findings[0].Files);
        Assert.Equal(7, findings[1].Bytes);
        Assert.Equal(["other", "temp"], reported.OrderBy(x => x).ToArray());
        Assert.NotNull(findings[0].Locations);
        Assert.Equal(40, findings[0].Locations![0].Children!.Count);
    }

    // ---- How hard a scan pushes the machine ----

    [Fact]
    public void AScanNeverUsesMoreWorkersThanTheCeilingAndGoesGentleOnASlowDisk()
    {
        var wide = CleanupLoad.ForScan(Context(parallelism: 32), [root]);
        Assert.InRange(wide.Workers, 1, 8);
        var kind = CleanupIo.KindOf(root);
        if (kind == StorageKind.Rotational) { Assert.Equal(2, wide.Workers); Assert.True(wide.Background); }
        Assert.Equal(1, CleanupLoad.ForScan(Context(parallelism: 1), [root]).Workers);
        Assert.Equal(CleanupLoad.IsLowEnd(kind), wide.Background);
        var plain = CleanupLoad.ForScan(new CleanupContext { Variable = _ => null, Parallelism = 32, LowImpact = false }, [root]);
        Assert.Equal(new CleanupLoad(32, false), plain);
    }

    [Fact]
    public void TheLoadIsKnownBeforeAnyFolderIsListed()
    {
        var load = CleanupLoad.ForContext(Context(parallelism: 32));
        Assert.InRange(load.Workers, 1, 8);
        Assert.Equal(new CleanupLoad(32, false), CleanupLoad.ForContext(new CleanupContext { Variable = _ => null, Parallelism = 32, LowImpact = false }));
        // Nothing to look at is not an error.
        Assert.InRange(CleanupLoad.ForContext(new CleanupContext { Variable = _ => null, Parallelism = 4 }).Workers, 1, 4);
    }

    // ---- The process list ----

    [Fact]
    public void TheRunningProcessListMatchesProcessNamesAndCostsNoProcessObjects()
    {
        var names = CleanupNative.RunningProcesses();
        using var self = Process.GetCurrentProcess();
        Assert.Contains(self.ProcessName, names);
        Assert.Contains(self.ProcessName.ToUpperInvariant(), names);
        Assert.DoesNotContain(names, name => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("chrome", CleanupNative.ProcessName("chrome.exe"));
        Assert.Equal("Chrome", CleanupNative.ProcessName("Chrome.EXE"));
        Assert.Equal("svchost", CleanupNative.ProcessName("svchost"));
        // Every process the framework can list is in the snapshot too (a process that started a moment ago may not be).
        var framework = Process.GetProcesses();
        try { Assert.True(framework.Count(p => names.Contains(p.ProcessName)) >= framework.Length * 0.9); }
        finally { foreach (var p in framework) p.Dispose(); }
    }

    private sealed class Collect(Action<CleanupFinding> action) : IProgress<CleanupFinding> { public void Report(CleanupFinding value) => action(value); }
}
