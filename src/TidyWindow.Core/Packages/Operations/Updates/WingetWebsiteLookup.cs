using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// The website of a WinGet package whose Windows entry names none (about half of them): the <c>PackageUrl</c> (else the <c>PublisherUrl</c>) of its manifest in Microsoft's public
/// <c>winget-pkgs</c> repository. The manifest is found without searching: WinGet's own index on disk gives the id's exact spelling and newest version, and the manifest of that version is at
/// <c>manifests/{first letter}/{Publisher}/{Package}/{version}/{id}.locale.en-US.yaml</c> on <c>raw.githubusercontent.com</c>, a static file host with no API rate limit. Like
/// <see cref="VendorUpdateCheck"/> it is bounded and quiet: answers (and "none") are kept for 30 minutes, at most <see cref="Concurrency"/> requests run at once, each has its own timeout, the whole
/// lookup has a <see cref="Budget"/>, and anything that fails says nothing. Only an absolute http or https address is ever returned.
/// </summary>
public sealed partial class WingetWebsiteLookup : IDisposable
{
    private const string Manifests = "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/";
    private const int Concurrency = 8;
    /// <summary>The most packages asked about in one lookup: a PC with hundreds of apps must not make hundreds of requests.</summary>
    private const int MaxPackages = 60;
    private const long MaxManifestBytes = 1_000_000;

    private readonly HttpClient client;
    private readonly Func<WingetCatalogIndex>? catalog;
    private readonly Lock gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, string? Url)> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTimeOffset At, string? Url)> stored = new(StringComparer.OrdinalIgnoreCase);
    private bool loaded, dirty;

    internal sealed record WebsiteEntry(DateTimeOffset At, string? Url);
    internal sealed record WebsiteCacheFile(Dictionary<string, WebsiteEntry>? Entries);

    /// <summary>Where answers are kept between runs. Null keeps nothing on disk, as in tests. A website rarely changes, so a found address is kept for <see cref="FoundFor"/>, "none" for <see cref="NoneFor"/>.</summary>
    public string? CachePath { get; init; }
    public TimeSpan FoundFor { get; init; } = TimeSpan.FromDays(30);
    public TimeSpan NoneFor { get; init; } = TimeSpan.FromHours(24);

    /// <summary>How long an answer (including "no website") is reused.</summary>
    public TimeSpan CacheFor { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>The whole lookup is given this long; a slow network must not hold up the list.</summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>One request is given this long.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <param name="catalog">Opens WinGet's index for one read at a time (<see cref="WingetCatalogIndex.Opener"/>); it is closed again at once. Without it the installed version is used.</param>
    /// <param name="handler">Tests replace the network.</param>
    public WingetWebsiteLookup(Func<WingetCatalogIndex>? catalog = null, HttpMessageHandler? handler = null)
    {
        this.catalog = catalog;
        client = new(handler ?? new SocketsHttpHandler { ConnectCallback = RacingConnect.ConnectAsync, AutomaticDecompression = System.Net.DecompressionMethods.All, EnableMultipleHttp2Connections = true, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TidyWindow");
    }

    [GeneratedRegex(@"^[A-Za-z0-9-]+$")]
    private static partial Regex LocaleTag();

    /// <summary>A real community package id (<c>Publisher.Package</c>): not a Store product, and not one of the ids WinGet makes up for programs it did not install.</summary>
    internal static bool IsCommunityId(string id) =>
        PackageOutputParser.IsSafeId(id) && id.Contains('.') && !ManagedPackage.IsStoreProductId(id)
        && !id.StartsWith(@"ARP\", StringComparison.OrdinalIgnoreCase) && !id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase)
        && !id.StartsWith(@"PORTABLE\", StringComparison.OrdinalIgnoreCase) && !id.StartsWith(@"EPIC\", StringComparison.OrdinalIgnoreCase);

    private static bool Wants(ManagedPackage app) =>
        app.Manager == ManagerKind.Winget && string.IsNullOrEmpty(app.UpdateUrl) && app.Origin != AppOrigin.StoreApp
        && !app.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) && !ManagedPackage.IsStoreProductId(app.Id) && !ManagedPackage.IsStoreProductId(app.StoreProductId)
        && IsCommunityId(app.UpdateId);

    /// <summary>The manifest addresses of a package, newest first: the English locale file, then (for a single-file manifest) the version file.</summary>
    internal static (string Locale, string Version) ManifestUrls(string id, string version, string locale = "en-US")
    {
        var folder = Manifests + char.ToLowerInvariant(id[0]) + "/" + string.Join('/', id.Split('.').Select(Uri.EscapeDataString)) + "/" + Uri.EscapeDataString(version) + "/" + Uri.EscapeDataString(id);
        return (folder + ".locale." + locale + ".yaml", folder + ".yaml");
    }

    /// <summary>Package key → website, for the installed WinGet packages that have none and whose manifest names one.</summary>
    public async Task<IReadOnlyDictionary<string, string>> FindAsync(IReadOnlyList<ManagedPackage> installed, CancellationToken token = default, bool forceNetwork = false)
    {
        var result = new Dictionary<string, string>();
        Load();
        try
        {
            var byId = installed.Where(Wants).GroupBy(x => x.UpdateId, StringComparer.OrdinalIgnoreCase).Take(MaxPackages).ToDictionary(x => x.Key, x => x.ToList(), StringComparer.OrdinalIgnoreCase);
            if (byId.Count == 0) return result;
            var urls = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var uncached = new List<string>();
            lock (gate)
                foreach (var id in byId.Keys)
                    if (!forceNetwork && cache.TryGetValue(id, out var hit) && DateTimeOffset.UtcNow - hit.At < CacheFor) urls[id] = hit.Url;
                    // An answer kept on disk lasts longer than one kept in memory: a manifest's website almost never changes.
                    else if (!forceNetwork && CacheFor > TimeSpan.Zero && stored.TryGetValue(id, out var old) && DateTimeOffset.UtcNow - old.At < (old.Url is null ? NoneFor : FoundFor)) urls[id] = old.Url;
                    else uncached.Add(id);
            if (uncached.Count > 0)
            {
                var versions = CatalogVersions(uncached);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(Budget);
                using var limit = new SemaphoreSlim(Concurrency);
                var work = new List<Task>();
                foreach (var id in uncached)
                {
                    var (canonical, version) = versions.TryGetValue(id, out var known) ? known
                        : (id, byId[id].Select(x => ManagedPackage.UsableVersion(x.AvailableVersion ?? x.Version)).FirstOrDefault(x => x is not null));
                    if (version is null) continue;
                    var asked = id;
                    work.Add(Guarded(limit, async () =>
                    {
                        var (answered, url) = await FetchAsync(canonical, version, budget.Token).ConfigureAwait(false);
                        if (!answered) return;
                        lock (gate) { cache[asked] = stored[asked] = (DateTimeOffset.UtcNow, url); urls[asked] = url; dirty = true; }
                    }));
                }
                try { await Task.WhenAll(work).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException) { /* The budget ran out: what was found is used. */ }
            }
            token.ThrowIfCancellationRequested();
            lock (gate)
                foreach (var (id, apps) in byId)
                    if (urls.TryGetValue(id, out var url) && url is not null)
                        foreach (var app in apps) result[app.Key] = url;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        { /* A lookup that fails says nothing. */ }
        Persist();
        return result;
    }

    private void Load()
    {
        lock (gate)
        {
            if (loaded) return;
            loaded = true;
            if (CachePath is null || DiskCache.Load<WebsiteCacheFile>(CachePath) is not { } file) return;
            foreach (var (id, entry) in file.Entries ?? [])
                // Only an absolute web address is ever kept or returned.
                if (entry.Url is null || WebAddress.Http(entry.Url) is not null) stored.TryAdd(id, (entry.At, entry.Url));
        }
    }

    private void Persist()
    {
        WebsiteCacheFile file;
        lock (gate)
        {
            if (CachePath is null || !dirty) return;
            dirty = false;
            var now = DateTimeOffset.UtcNow;
            file = new(stored.Where(x => now - x.Value.At < (x.Value.Url is null ? NoneFor : FoundFor)).ToDictionary(x => x.Key, x => new WebsiteEntry(x.Value.At, x.Value.Url), StringComparer.OrdinalIgnoreCase));
        }
        DiskCache.Save(CachePath, file);
    }

    /// <summary>The catalog's spelling and newest version of each id. WinGet's index is opened once, read, and closed, so the file is never held.</summary>
    private Dictionary<string, (string Id, string Version)> CatalogVersions(IReadOnlyCollection<string> ids)
    {
        var result = new Dictionary<string, (string Id, string Version)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var index = catalog?.Invoke();
            if (index is null || !index.IsAvailable) return result;
            foreach (var (key, (id, version)) in index.LookupLatestVersions(ids)) result[key] = (id, version);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { /* No catalog: the installed version is used. */ }
        return result;
    }

    /// <summary>
    /// The website in the manifest of <paramref name="version"/>. <c>Answered</c> is false when the answer says nothing (a server error, a timeout), so it is not remembered; a manifest that is missing
    /// or names no website is an answer.
    /// </summary>
    private async Task<(bool Answered, string? Url)> FetchAsync(string id, string version, CancellationToken token)
    {
        var (localeUrl, versionUrl) = ManifestUrls(id, version);
        var locale = await GetAsync(localeUrl, token).ConfigureAwait(false);
        if (locale.Status == Status.Failed) return (false, null);
        if (locale.Status == Status.Found) return (true, WebsiteOf(locale.Text!));
        var single = await GetAsync(versionUrl, token).ConfigureAwait(false);
        if (single.Status == Status.Failed) return (false, null);
        if (single.Status == Status.Missing) return (true, null);
        // A single-file manifest holds the website itself; a multi-file one names the locale file that does.
        if (WebsiteOf(single.Text!) is { } direct) return (true, direct);
        if (ValueOf(single.Text!, "DefaultLocale") is { } defaultLocale && LocaleTag().IsMatch(defaultLocale) && !defaultLocale.Equals("en-US", StringComparison.OrdinalIgnoreCase))
        {
            var other = await GetAsync(ManifestUrls(id, version, defaultLocale).Locale, token).ConfigureAwait(false);
            if (other.Status == Status.Failed) return (false, null);
            if (other.Status == Status.Found) return (true, WebsiteOf(other.Text!));
        }
        return (true, null);
    }

    private enum Status { Found, Missing, Failed }

    private async Task<(Status Status, string? Text)> GetAsync(string url, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        request.CancelAfter(RequestTimeout);
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, request.Token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return (Status.Missing, null);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxManifestBytes) return (Status.Failed, null);
            return (Status.Found, await response.Content.ReadAsStringAsync(request.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException && !token.IsCancellationRequested)
        { return (Status.Failed, null); }
    }

    private static async Task Guarded(SemaphoreSlim limit, Func<Task> run)
    {
        await limit.WaitAsync().ConfigureAwait(false);
        try { await run().ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or FormatException or IOException) { /* One lookup failing says nothing. */ }
        finally { limit.Release(); }
    }

    /// <summary>The website a manifest names: its <c>PackageUrl</c>, else its <c>PublisherUrl</c>, when that is an absolute http or https address.</summary>
    internal static string? WebsiteOf(string yaml) => WebAddress.Http(ValueOf(yaml, "PackageUrl")) ?? WebAddress.Http(ValueOf(yaml, "PublisherUrl"));

    /// <summary>
    /// The value of a top-level <c>Key: value</c> line of a manifest, without its quotes or a trailing comment. A line-by-line read is enough for the few plain scalars asked for here, so no YAML
    /// library is needed. Null when the key is missing or has no value.
    /// </summary>
    internal static string? ValueOf(string yaml, string key)
    {
        foreach (var raw in yaml.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length <= key.Length + 1 || !line.StartsWith(key, StringComparison.Ordinal) || line[key.Length] != ':') continue;
            var value = line[(key.Length + 1)..].Trim();
            if (value.Length == 0 || value[0] == '#') return null;
            if (value[0] is '"' or '\'')
            {
                var end = value.IndexOf(value[0], 1);
                // A doubled single quote is an escaped quote in YAML; the value is cut at the first closing one, which is enough for a web address.
                return end > 1 ? value[1..end] : null;
            }
            var comment = value.IndexOf(" #", StringComparison.Ordinal);
            if (comment >= 0) value = value[..comment].TrimEnd();
            return value.Length > 0 ? value : null;
        }
        return null;
    }

    public void Dispose() => client.Dispose();
}
