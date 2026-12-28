using System.Text;
using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>A newer version of an installed app that the Store lists, and the Store's product id for it (for example <c>9PLM9XGG6VKS</c>), which WinGet's <c>msstore</c> source installs it by. The id is null when the catalog gave none.</summary>
public sealed record StoreUpdateInfo(string Version, string? ProductId);

/// <summary>A Microsoft Store app as Windows reports it installed: Store-signed, so a sideloaded or developer package is never in this list.</summary>
public sealed record StoreInstalled(string Name, string FamilyName, string Version);

/// <summary>
/// Finds the Microsoft Store updates WinGet cannot see. WinGet's own catalog lags a vendor's release by hours or days, and for a Store app it reports <c>Version: Unknown</c>,
/// so it never lists an update. A Store app that keeps itself current (ChatGPT, Windows Terminal, Photos) shows its own "Update available" while WinGet shows none.
/// This asks Microsoft's public Store catalog what the newest published version is, and which Store product it is. Nothing here queues a command; the product id lets the caller
/// have WinGet apply the update from its <c>msstore</c> source, or open the app's Store page.
/// A lookup that fails for any reason says nothing, and never makes the update check fail.
/// </summary>
public sealed class StoreUpdateCheck : IDisposable
{
    private const string Catalog = "https://displaycatalog.mp.microsoft.com/v7.0/";
    private const string Query = "market=US&languages=en-US";
    private const int BatchSize = 20;

    private readonly ICommandRunner runner;
    private readonly IAppxInventory? appx;
    private readonly HttpClient client;
    private readonly Lock gate = new();
    private readonly Dictionary<string, string?> products = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTimeOffset At, Dictionary<string, IReadOnlyList<Version>> All, Dictionary<string, IReadOnlyList<string>> Categories)> versions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, CancellationToken, Task<bool?>>? applicability;
    private readonly Dictionary<string, (DateTimeOffset At, bool? Applicable)> applicable = new(StringComparer.OrdinalIgnoreCase);
    private bool loaded, dirty;

    /// <summary>Where the answers worth keeping between runs are stored: which Store product a package family is (forever), the catalog's published versions (for <see cref="CacheFor"/>) and Windows Update's answers (for <see cref="ApplicabilityFor"/>). Null keeps nothing on disk, as in tests.</summary>
    public string? CachePath { get; init; }
    /// <summary>How long Windows Update's "nothing to install here" is trusted for the same installed and published versions. One question costs seconds, and the answer only changes with a version.</summary>
    public TimeSpan ApplicabilityFor { get; init; } = TimeSpan.FromHours(24);

    internal sealed record VersionsEntry(DateTimeOffset At, Dictionary<string, List<string>>? All, Dictionary<string, List<string>>? Categories);
    internal sealed record ApplicableEntry(DateTimeOffset At, bool? Applicable);
    internal sealed record StoreCacheFile(Dictionary<string, string>? Products, Dictionary<string, VersionsEntry>? Versions, Dictionary<string, ApplicableEntry>? Applicable);

    /// <summary>How long a published version is reused. Overview-style re-reads happen after every finished job; a release does not change that often.</summary>
    public TimeSpan CacheFor { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>The whole check is given this long; a slow network must not hold up the list of updates.</summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(25);

    /// <param name="handler">Tests replace the network. With a handler, Windows Update is not asked unless <paramref name="applicability"/> says how.</param>
    /// <param name="appx">Reads the installed Store apps in process. Without it (or when it fails) PowerShell is asked, which takes a second or two to start.</param>
    /// <param name="applicability">Whether Windows Update has anything to install for a Store product's Windows Update category id: true, false when it is sure there is none, null when it cannot say. Windows Update's Store service by default.</param>
    public StoreUpdateCheck(ICommandRunner runner, HttpMessageHandler? handler = null, IAppxInventory? appx = null, Func<string, CancellationToken, Task<bool?>>? applicability = null)
    {
        this.runner = runner;
        this.appx = appx;
        this.applicability = applicability ?? (handler is null && OperatingSystem.IsWindows() ? WuaStoreApplicability.CheckAsync : null);
        // Many small requests to one host: compression, several HTTP/2 connections and a refreshed pool make them cheaper. Tests replace the handler.
        client = new(handler ?? new SocketsHttpHandler { ConnectCallback = RacingConnect.ConnectAsync, AutomaticDecompression = System.Net.DecompressionMethods.All, EnableMultipleHttp2Connections = true, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TidyWindow");
    }

    /// <param name="forceNetwork">Asks the Store and Windows Update again even when an answer is still fresh (the page's Refresh button).</param>
    public async Task<IReadOnlyDictionary<string, StoreUpdateInfo>> NewerAsync(IReadOnlyList<ManagedPackage> installed, CancellationToken token = default, bool forceNetwork = false)
    {
        var result = new Dictionary<string, StoreUpdateInfo>();
        try
        {
            Load();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(Budget);
            var apps = await ReadInstalledAsync(budget.Token).ConfigureAwait(false);
            // A package WinGet lists from msstore carries the Store's product id as its id; the catalog says which package families that product ships.
            var productIds = installed.Where(IsStoreSourced).Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var productFamilies = productIds.Length == 0 ? new Dictionary<string, IReadOnlyCollection<string>>() : await FamiliesOfAsync(productIds, forceNetwork, budget.Token).ConfigureAwait(false);
            var matches = Match(installed, apps, productFamilies);
            if (matches.Count == 0) return result;
            var latest = await LatestAsync(matches.Select(x => x.Store.FamilyName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), forceNetwork, budget.Token).ConfigureAwait(false);
            var categories = new Dictionary<string, (IReadOnlyList<string> Ids, string Installed, string Latest)>();
            foreach (var (app, store) in matches)
                if (latest.TryGetValue(store.FamilyName, out var newest) && IsNewer(store.Version, newest.Version, newest.All))
                {
                    result[app.Key] = new(newest.Version.ToString(), IsStoreSourced(app) ? app.Id : newest.Product);
                    categories[app.Key] = (newest.Categories, store.Version, newest.Version.ToString());
                }
            await DropInapplicableAsync(result, categories, forceNetwork, budget.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        // Offline, behind a firewall, too slow or an unreadable answer: no answer, not a problem.
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException or IOException) { }
        finally { Persist(); }
        return result;
    }

    /// <summary>
    /// What the Store was last told, for an instant first look: updates found from answers that are still fresh and already stored (the package family's product, the catalog's versions, Windows Update's verdict),
    /// with no request of any kind. An update whose Windows Update verdict is not stored is left out, so a phantom one (a hardware companion app the Store never offers this PC) is never shown even for a moment.
    /// </summary>
    public IReadOnlyDictionary<string, StoreUpdateInfo> CachedNewer(IReadOnlyList<ManagedPackage> installed)
    {
        var result = new Dictionary<string, StoreUpdateInfo>();
        if (CacheFor <= TimeSpan.Zero) return result;
        try
        {
            Load();
            var stores = installed.Where(x => x.Origin == AppOrigin.StoreApp && x.StoreFamily is { Length: > 0 }).Select(x => new StoreInstalled(x.Name, x.StoreFamily!, x.Version)).ToArray();
            // A product WinGet lists from msstore needs a catalog answer to be paired with its package; the cached ones are used as they are.
            var productFamilies = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase);
            lock (gate)
                foreach (var id in installed.Where(IsStoreSourced).Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase))
                    if (versions.TryGetValue(id, out var hit) && DateTimeOffset.UtcNow - hit.At < CacheFor) productFamilies[id] = hit.All.Keys.ToArray();
            foreach (var (app, store) in Match(installed, stores, productFamilies))
            {
                (Version Version, string Product, IReadOnlyList<Version> All, IReadOnlyList<string> Categories)? newest = null;
                lock (gate)
                    if (products.TryGetValue(store.FamilyName, out var product) && product is not null && versions.TryGetValue(product, out var hit) && DateTimeOffset.UtcNow - hit.At < CacheFor
                        && hit.All.TryGetValue(store.FamilyName, out var all) && all.Count > 0)
                        newest = (all.Max()!, product, all, hit.Categories.TryGetValue(store.FamilyName, out var wanted) ? wanted : []);
                if (newest is not { } found || !IsNewer(store.Version, found.Version, found.All)) continue;
                if (!ApplicableFromCache(found.Categories, store.Version, found.Version.ToString())) continue;
                result[app.Key] = new(found.Version.ToString(), IsStoreSourced(app) ? app.Id : found.Product);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException) { }
        return result;
    }

    /// <summary>True when the stored verdicts leave the update standing: it has no Windows Update category, or every category has a fresh verdict and at least one says there is something to install.</summary>
    private bool ApplicableFromCache(IReadOnlyList<string> categories, string installedVersion, string latestVersion)
    {
        var ids = categories.Where(x => Guid.TryParse(x, out _)).ToArray();
        if (applicability is null || ids.Length == 0) return true;
        lock (gate)
        {
            var answers = ids.Select(id => applicable.TryGetValue(ApplicabilityKey(id, installedVersion, latestVersion), out var hit) && Fresh(hit) ? hit.Applicable : null).ToArray();
            // Every verdict must be known; an unknown one is left to the live check.
            if (answers.Any(x => x is null)) return false;
            return answers.Any(x => x == true);
        }
    }

    private static string ApplicabilityKey(string category, string installedVersion, string latestVersion) => $"{category}|{installedVersion}|{latestVersion}";

    private bool Fresh((DateTimeOffset At, bool? Applicable) hit) =>
        CacheFor > TimeSpan.Zero && DateTimeOffset.UtcNow - hit.At < (hit.Applicable is null ? CacheFor : TimeSpan.FromTicks(Math.Max(CacheFor.Ticks, ApplicabilityFor.Ticks)));

    // What is kept on disk between runs.

    private void Load()
    {
        lock (gate)
        {
            if (loaded) return;
            loaded = true;
            if (CachePath is null || DiskCache.Load<StoreCacheFile>(CachePath) is not { } file) return;
            foreach (var (family, product) in file.Products ?? [])
                if (product.Length > 0) products.TryAdd(family, product);
            foreach (var (product, entry) in file.Versions ?? [])
            {
                var all = new Dictionary<string, IReadOnlyList<Version>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (family, texts) in entry.All ?? [])
                {
                    var parsed = texts.Select(x => Version.TryParse(x, out var v) ? v : null).Where(x => x is not null).Select(x => x!).ToArray();
                    if (parsed.Length > 0) all[family] = parsed;
                }
                var categories = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (family, ids) in entry.Categories ?? []) categories[family] = ids;
                if (all.Count > 0) versions.TryAdd(product, (entry.At, all, categories));
            }
            foreach (var (key, entry) in file.Applicable ?? [])
                if (entry.Applicable is not null) applicable.TryAdd(key, (entry.At, entry.Applicable));
        }
    }

    private void Persist()
    {
        StoreCacheFile file;
        lock (gate)
        {
            if (CachePath is null || !dirty) return;
            dirty = false;
            var now = DateTimeOffset.UtcNow;
            file = new(
                products.Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!, StringComparer.OrdinalIgnoreCase),
                versions.Where(x => now - x.Value.At < TimeSpan.FromDays(7)).ToDictionary(x => x.Key, x => new VersionsEntry(x.Value.At,
                    x.Value.All.ToDictionary(f => f.Key, f => f.Value.Select(v => v.ToString()).ToList(), StringComparer.OrdinalIgnoreCase),
                    x.Value.Categories.ToDictionary(f => f.Key, f => f.Value.ToList(), StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase),
                // Only a real verdict is kept: "could not say" is asked again next time.
                applicable.Where(x => x.Value.Applicable is not null && now - x.Value.At < ApplicabilityFor).ToDictionary(x => x.Key, x => new ApplicableEntry(x.Value.At, x.Value.Applicable), StringComparer.OrdinalIgnoreCase));
        }
        DiskCache.Save(CachePath, file);
    }

    /// <summary>
    /// The catalog lists every package a product ever shipped, for every device, so a hardware companion app (Realtek Audio Control) shows a newer line that the Store never offers this PC and a
    /// "successful" install changes nothing. Windows Update knows what the Store would deliver here: an update it is sure has nothing to install is dropped. An answer it cannot give (offline,
    /// Windows Update disabled, out of time) keeps the catalog's, and a product without a category id keeps it too.
    /// </summary>
    private async Task DropInapplicableAsync(Dictionary<string, StoreUpdateInfo> result, Dictionary<string, (IReadOnlyList<string> Ids, string Installed, string Latest)> categories, bool force, CancellationToken budget)
    {
        if (applicability is null || result.Count == 0) return;
        var wanted = categories.Values.SelectMany(x => x.Ids.Where(id => Guid.TryParse(id, out _)).Select(id => (Id: id, Key: ApplicabilityKey(id, x.Installed, x.Latest)))).DistinctBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        if (wanted.Length == 0) return;
        using var limit = new SemaphoreSlim(3);
        var answers = (await Task.WhenAll(wanted.Select(async x => (x.Key, Applicable: await ApplicableAsync(x.Id, x.Key, force, limit, budget).ConfigureAwait(false)))).ConfigureAwait(false)).ToDictionary(x => x.Key, x => x.Applicable, StringComparer.OrdinalIgnoreCase);
        foreach (var key in result.Keys.ToArray())
        {
            var (ids, installedVersion, latestVersion) = categories[key];
            var mine = ids.Select(id => ApplicabilityKey(id, installedVersion, latestVersion)).Where(answers.ContainsKey).ToArray();
            // Every category the product has says there is nothing for this PC.
            if (mine.Length > 0 && mine.All(x => answers[x] == false)) result.Remove(key);
        }
    }

    private async Task<bool?> ApplicableAsync(string category, string key, bool force, SemaphoreSlim limit, CancellationToken budget)
    {
        // Windows Update's verdict is kept even when the page is refreshed: the key holds the installed and the published version, so it is only ever reused for exactly the same question, and asking costs seconds.
        lock (gate) if (applicable.TryGetValue(key, out var hit) && Fresh(hit)) return hit.Applicable;
        bool? answer;
        try
        {
            await limit.WaitAsync(budget).ConfigureAwait(false);
            try { answer = await applicability!(category, budget).ObserveFaults().WaitAsync(budget).ConfigureAwait(false); }
            finally { limit.Release(); }
        }
        // Out of time: no answer, and not remembered, so the next look may do better.
        catch (OperationCanceledException) { return null; }
        catch (Exception) { answer = null; }
        lock (gate) { applicable[key] = (DateTimeOffset.UtcNow, answer); dirty = true; }
        return answer;
    }

    /// <summary>
    /// True when the Store's version is a later release of the same line. Only the first three numbers count: the Store reserves the last one for itself, so a
    /// catalog entry that differs only there (1.2.20.0 and 1.2.20.70) is not an update. A different major or minor number is a different line, usually a second
    /// numbering scheme the Store lists for the same app (11.2607.0.0 and 2021.2607.0.0), and is never offered.
    /// </summary>
    public static bool IsNewer(string installed, Version latest, IReadOnlyCollection<Version>? allCatalogVersions = null)
    {
        if (!Version.TryParse(installed, out var current)) return false;
        // The fourth number is reserved by the Store and never decides anything; a two-part version has no third number, which counts as zero.
        var (cMinor, cBuild) = (current.Minor, Math.Max(current.Build, 0));
        var (lMinor, lBuild) = (latest.Minor, Math.Max(latest.Build, 0));
        bool Ahead() => lMinor > cMinor || lMinor == cMinor && lBuild > cBuild;
        if (latest.Major == current.Major) return Ahead();
        if (latest.Major < current.Major) return false;
        // An ordinary major release of one numbering scheme (4.7 -> 5.0). A jump to a year-like number is another scheme, not a step forward.
        if (current.Major < 2000 && latest.Major < 2000) return latest.Major - current.Major <= 5;
        // The Store lists some apps twice: 11.2607.0.0 and 2021.2607.0.0 are one release line in two numbering schemes. The two-scheme line is only trusted
        // when the catalog itself has a build in the later scheme that matches the installed one exactly; then a newer build in that scheme is a real update.
        if (latest.Major >= 2000 && current.Major < 2000 && allCatalogVersions is not null)
            return allCatalogVersions.Any(v => v.Major == latest.Major && v.Minor == cMinor && Math.Max(v.Build, 0) == cBuild) && Ahead();
        return false;
    }

    private static bool IsStoreSourced(ManagedPackage app) =>
        app.Manager == ManagerKind.Winget && app.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) && ManagedPackage.IsStoreProductId(app.Id);

    /// <summary>Pairs each listed app with the Store app it is. A Store app WinGet lists by its package name carries it in its id; one WinGet knows by a catalog id (OpenAI.ChatGPT for the package OpenAI.Codex) is paired only when exactly one Store app has the same version and the id's publisher starts its name.</summary>
    public static IReadOnlyList<(ManagedPackage App, StoreInstalled Store)> Match(IReadOnlyList<ManagedPackage> installed, IReadOnlyList<StoreInstalled> stores) =>
        Match(installed, stores, new Dictionary<string, IReadOnlyCollection<string>>());

    /// <param name="productFamilies">Store product id → the package family names that product ships, for matching an app WinGet lists from <c>msstore</c> by its product id.</param>
    public static IReadOnlyList<(ManagedPackage App, StoreInstalled Store)> Match(IReadOnlyList<ManagedPackage> installed, IReadOnlyList<StoreInstalled> stores, IReadOnlyDictionary<string, IReadOnlyCollection<string>> productFamilies)
    {
        var matches = new List<(ManagedPackage, StoreInstalled)>();
        foreach (var app in installed)
        {
            if (app.Manager != ManagerKind.Winget || app.Held || app.AvailableVersion is not null) continue;
            StoreInstalled? found = null;
            if (IsStoreSourced(app))
            {
                // Exactly one installed Store app must belong to the product: a product that ships several packages is not guessed at.
                if (productFamilies.TryGetValue(app.Id, out var families))
                {
                    var owned = stores.Where(x => families.Contains(x.FamilyName, StringComparer.OrdinalIgnoreCase)).ToArray();
                    if (owned.Length == 1) found = owned[0];
                }
            }
            else if (app.Origin == AppOrigin.StoreApp)
            {
                var parts = app.Id[5..].Split('_');
                if (parts.Length >= 5) found = stores.FirstOrDefault(x => x.FamilyName.Equals(parts[0] + "_" + parts[4], StringComparison.OrdinalIgnoreCase));
            }
            else if (app.Origin == AppOrigin.Package && app.Source.Equals("winget", StringComparison.OrdinalIgnoreCase) && app.Id.Contains('.') && app.Version.Length > 0)
            {
                var publisher = app.Id[..app.Id.IndexOf('.')] + ".";
                var candidates = stores.Where(x => x.Version == app.Version && x.Name.StartsWith(publisher, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (candidates.Length == 1) found = candidates[0];
            }
            if (found is not null) matches.Add((app, found));
        }
        return matches;
    }

    private async Task<IReadOnlyList<StoreInstalled>> ReadInstalledAsync(CancellationToken token)
    {
        if (appx is not null)
        {
            try
            {
                var local = await Task.Run(appx.Read, token).ConfigureAwait(false);
                return local.Where(x => x.StoreSigned && !x.SystemSigned).Select(x => new StoreInstalled(x.Name, x.FamilyName, x.Version)).ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* The in-process read failed: PowerShell below is the slower way to the same list. */ }
        }
        var script = "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); $ErrorActionPreference='Stop'; try { $items = @(Get-AppxPackage | Where-Object { $_.SignatureKind -eq 'Store' -and -not $_.IsFramework -and -not $_.IsResourcePackage -and -not $_.IsBundle } | " +
            "Select-Object Name,PackageFamilyName,@{n='Version';e={$_.Version.ToString()}}); Write-Output ('TIDYWINDOW_JSON:' + (ConvertTo-Json -InputObject $items -Compress -Depth 3)) } catch { [Console]::Error.WriteLine($_); exit 1 }";
        var command = new CommandSpec(ElevatedProgram.WindowsPowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], TimeSpan.FromSeconds(30)) { OutputLimit = PackageService.ListOutputLimit };
        var run = await runner.RunAsync(command, token).ConfigureAwait(false);
        return run.ExitCode == 0 ? ParseInstalled(run.Output) : [];
    }

    public static IReadOnlyList<StoreInstalled> ParseInstalled(string output)
    {
        var line = output.Split('\n').Select(x => x.Trim()).LastOrDefault(x => x.StartsWith("TIDYWINDOW_JSON:", StringComparison.Ordinal));
        if (line is null) return [];
        using var document = JsonDocument.Parse(line["TIDYWINDOW_JSON:".Length..]);
        // PowerShell writes a single object, not a one-item array, when only one package matched.
        var rows = document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.EnumerateArray().ToArray() : [document.RootElement];
        var result = new List<StoreInstalled>();
        foreach (var row in rows)
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            string Field(string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            if (Field("Name") is { Length: > 0 } name && Field("PackageFamilyName") is { Length: > 0 } family && Field("Version") is { Length: > 0 } version) result.Add(new(name, family, version));
        }
        return result;
    }

    /// <summary>Fetches (or reuses) the catalog entries of these products, so <see cref="versions"/> holds each one.</summary>
    private async Task FetchProductsAsync(IEnumerable<string> productIds, bool force, CancellationToken token)
    {
        var wanted = productIds.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(x => { lock (gate) return force || !versions.TryGetValue(x, out var hit) || DateTimeOffset.UtcNow - hit.At >= CacheFor; }).ToArray();
        if (wanted.Length == 0) return;
        // The catalog answers each batch on its own, so the batches are asked together instead of one after another.
        using var limit = new SemaphoreSlim(4);
        async Task FetchAsync(string[] chunk)
        {
            await limit.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var response = await client.GetAsync($"{Catalog}products?bigIds={string.Join(',', chunk)}&{Query}&catalogIds=1", token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return;
                using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
                foreach (var (product, all, categories) in ParseCatalogDetails(document.RootElement))
                    lock (gate) { versions[product] = (DateTimeOffset.UtcNow, all, categories); dirty = true; }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException && !token.IsCancellationRequested) { }
            finally { limit.Release(); }
        }
        await Task.WhenAll(wanted.Chunk(BatchSize).Select(FetchAsync)).ConfigureAwait(false);
    }

    /// <summary>Product id → the package families the Store lists for it, for the Store product ids WinGet's <c>msstore</c> source gave.</summary>
    private async Task<Dictionary<string, IReadOnlyCollection<string>>> FamiliesOfAsync(IReadOnlyList<string> productIds, bool force, CancellationToken token)
    {
        await FetchProductsAsync(productIds, force, token).ConfigureAwait(false);
        var result = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase);
        lock (gate)
            foreach (var id in productIds)
                if (versions.TryGetValue(id, out var hit)) result[id] = hit.All.Keys.ToArray();
        return result;
    }

    private async Task<Dictionary<string, (Version Version, string Product, IReadOnlyList<Version> All, IReadOnlyList<string> Categories)>> LatestAsync(IReadOnlyList<string> families, bool force, CancellationToken token)
    {
        // Each lookup is a tiny request to one host over HTTP/2, so many may be in flight; the larger batch requests below stay at four.
        using var limit = new SemaphoreSlim(20);
        async Task<(string Family, string? Product)> Lookup(string family)
        {
            lock (gate) if (products.TryGetValue(family, out var known)) return (family, known);
            await limit.WaitAsync(token).ConfigureAwait(false);
            try
            {
                using var response = await client.GetAsync($"{Catalog}products/lookup?alternateId=PackageFamilyName&value={Uri.EscapeDataString(family)}&{Query}", token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return (family, null);
                using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
                var product = document.RootElement.TryGetProperty("Products", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0
                    && list[0].TryGetProperty("ProductId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
                // Remembered even when empty (a Store app that has since left the Store), so it is not asked about again and again.
                lock (gate) { products[family] = product; if (product is not null) dirty = true; }
                return (family, product);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException && !token.IsCancellationRequested) { return (family, null); }
            finally { limit.Release(); }
        }

        var found = (await Task.WhenAll(families.Select(Lookup)).ConfigureAwait(false)).Where(x => x.Product is not null).ToArray();
        await FetchProductsAsync(found.Select(x => x.Product!), force, token).ConfigureAwait(false);

        var result = new Dictionary<string, (Version, string, IReadOnlyList<Version>, IReadOnlyList<string>)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (family, product) in found)
        {
            IReadOnlyList<Version>? all = null; IReadOnlyList<string>? categories = null;
            lock (gate) if (versions.TryGetValue(product!, out var hit)) { hit.All.TryGetValue(family, out all); hit.Categories.TryGetValue(family, out categories); }
            if (all is { Count: > 0 }) result[family] = (all.Max()!, product!, all, categories ?? []);
        }
        return result;
    }

    /// <summary>Product id → newest published version of each package family the product ships. The Store lists a package once per architecture, and old ones too, so the highest wins.</summary>
    public static IEnumerable<(string Product, Dictionary<string, Version> Latest)> ParseCatalog(JsonElement root) =>
        ParseCatalogVersions(root).Select(x => (x.Product, x.All.ToDictionary(f => f.Key, f => f.Value.Max()!, StringComparer.OrdinalIgnoreCase)));

    /// <summary>Product id → every published version of each package family. The two-numbering-scheme check in <see cref="IsNewer"/> needs the whole list, not only the newest.</summary>
    public static IEnumerable<(string Product, Dictionary<string, IReadOnlyList<Version>> All)> ParseCatalogVersions(JsonElement root) =>
        ParseCatalogDetails(root).Select(x => (x.Product, x.All));

    /// <summary>
    /// <see cref="ParseCatalogVersions"/> and, for each package family, the Windows Update category ids (<c>WuCategoryId</c>, a GUID) the catalog gives its packages: the Store's update service is searched by them.
    /// A package's <c>FulfillmentData</c> carries it, as an object or as a JSON string; the SKU's own <c>FulfillmentData</c> stands in for a package that has none.
    /// </summary>
    public static IEnumerable<(string Product, Dictionary<string, IReadOnlyList<Version>> All, Dictionary<string, IReadOnlyList<string>> WuCategories)> ParseCatalogDetails(JsonElement root)
    {
        if (!root.TryGetProperty("Products", out var list) || list.ValueKind != JsonValueKind.Array) yield break;
        foreach (var product in list.EnumerateArray())
        {
            if (!product.TryGetProperty("ProductId", out var id) || id.ValueKind != JsonValueKind.String || !product.TryGetProperty("DisplaySkuAvailabilities", out var skus) || skus.ValueKind != JsonValueKind.Array) continue;
            var all = new Dictionary<string, List<Version>>(StringComparer.OrdinalIgnoreCase);
            var wanted = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var sku in skus.EnumerateArray())
            {
                if (!sku.TryGetProperty("Sku", out var s) || !s.TryGetProperty("Properties", out var properties) || !properties.TryGetProperty("Packages", out var packages) || packages.ValueKind != JsonValueKind.Array) continue;
                var skuCategory = WuCategoryOf(properties);
                foreach (var package in packages.EnumerateArray())
                {
                    if (!package.TryGetProperty("PackageFamilyName", out var family) || family.ValueKind != JsonValueKind.String
                        || !package.TryGetProperty("PackageFullName", out var full) || full.ValueKind != JsonValueKind.String) continue;
                    var parts = full.GetString()!.Split('_');
                    if (parts.Length < 2 || !Version.TryParse(parts[1], out var version)) continue;
                    var key = family.GetString()!;
                    if (!all.TryGetValue(key, out var seen)) all[key] = seen = [];
                    if (!seen.Contains(version)) seen.Add(version);
                    if ((WuCategoryOf(package) ?? skuCategory) is { } category)
                    {
                        if (!wanted.TryGetValue(key, out var categories)) wanted[key] = categories = [];
                        if (!categories.Contains(category)) categories.Add(category);
                    }
                }
            }
            yield return (id.GetString()!, all.ToDictionary(x => x.Key, x => (IReadOnlyList<Version>)x.Value, StringComparer.OrdinalIgnoreCase),
                wanted.ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Value, StringComparer.OrdinalIgnoreCase));
        }
    }

    // FulfillmentData is an object in some catalog answers and a string holding that object in others.
    private static string? WuCategoryOf(JsonElement owner)
    {
        if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty("FulfillmentData", out var data)) return null;
        if (data.ValueKind == JsonValueKind.String)
        {
            try { using var parsed = JsonDocument.Parse(data.GetString()!); return CategoryIn(parsed.RootElement); }
            catch (JsonException) { return null; }
        }
        return CategoryIn(data);
    }

    private static string? CategoryIn(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("WuCategoryId", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var guid) ? guid.ToString("D") : null;

    public void Dispose() => client.Dispose();
}
