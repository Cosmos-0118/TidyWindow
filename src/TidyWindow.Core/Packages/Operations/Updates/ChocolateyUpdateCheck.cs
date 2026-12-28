using System.Net;
using System.Xml;
using System.Xml.Linq;

namespace TidyWindow.Next.Core;

/// <summary>
/// Chocolatey's list of updates (<c>choco outdated</c>, which starts the .NET Framework command line and takes over a second) asked of the community feed directly: one small request per installed package,
/// all at once over one HTTP/2 connection. It is only used when that is exactly what Chocolatey itself would ask: its configuration parses, the community feed is the only source enabled, no proxy is
/// set, and the list is short. In any other case, and whenever the feed fails or asks for a pause, it answers <c>null</c> and the caller runs <c>choco outdated</c>, which is always right.
/// </summary>
/// <remarks>
/// The feed answers several ids joined by <c>or</c> in one filter with an error (406), so each id is asked on its own. A package pinned with <c>choco pin</c> (a <c>.pin</c> file in
/// <c>.chocolatey\&lt;id&gt;.&lt;version&gt;</c>) is listed as held, as <c>choco outdated</c> lists it.
/// </remarks>
public sealed class ChocolateyUpdateCheck : IDisposable
{
    private const string Endpoint = "https://community.chocolatey.org/api/v2/";
    private const int MaxBodyBytes = 1024 * 1024;
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Data = "http://schemas.microsoft.com/ado/2007/08/dataservices";
    private static readonly XNamespace Meta = "http://schemas.microsoft.com/ado/2007/08/dataservices/metadata";

    private readonly HttpClient http;
    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, string? Latest)> cache = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset pausedUntil = DateTimeOffset.MinValue;
    private bool loaded, dirty;

    internal sealed record ChocolateyEntry(DateTimeOffset At, string? Latest);
    internal sealed record ChocolateyCacheFile(Dictionary<string, ChocolateyEntry>? Entries);

    /// <summary>Where the newest versions are kept between runs. Null keeps nothing on disk, as in tests.</summary>
    public string? CachePath { get; init; }
    /// <summary>How long a newest version is reused. The community feed's newest version changes a few times a day.</summary>
    public TimeSpan CacheFor { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>More packages than this are left to <c>choco outdated</c>: hundreds of requests are not cheaper than one command.</summary>
    public int MaxPackages { get; init; } = 30;
    /// <summary>The whole check is given this long.</summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(12);

    /// <param name="handler">Tests replace the network.</param>
    public ChocolateyUpdateCheck(HttpMessageHandler? handler = null, TimeProvider? clock = null)
    {
        time = clock ?? TimeProvider.System;
        http = new(handler ?? new SocketsHttpHandler { ConnectCallback = RacingConnect.ConnectAsync, AutomaticDecompression = DecompressionMethods.All, EnableMultipleHttp2Connections = true, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TidyWindow/" + (typeof(ChocolateyUpdateCheck).Assembly.GetName().Version?.ToString(3) ?? "0"));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/atom+xml");
    }

    /// <summary>
    /// True when Chocolatey's configuration says exactly one source is enabled and it is the community feed, with no proxy: then the feed asked here is the one <c>choco outdated</c> asks.
    /// </summary>
    internal static bool OnlyCommunityFeed(string chocolateyRoot)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(chocolateyRoot, "config", "chocolatey.config"));
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 1024 });
            var document = XDocument.Load(reader);
            var enabled = document.Descendants("source").Where(x => !string.Equals((string?)x.Attribute("disabled"), "true", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (enabled.Length != 1 || !string.Equals(((string?)enabled[0].Attribute("value"))?.TrimEnd('/'), Endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return false;
            // A proxy Chocolatey is told to use is not one this request would use.
            return !document.Descendants("add").Any(x => string.Equals((string?)x.Attribute("key"), "proxy", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace((string?)x.Attribute("value")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) { return false; }
    }

    /// <summary>Whether a package is held with <c>choco pin</c>: its installed version has a <c>.pin</c> file, as does the package a companion (<c>7zip.install</c>) belongs to.</summary>
    internal static bool IsPinned(string chocolateyRoot, string id, string version) =>
        HasPin(chocolateyRoot, id, version) || InstallationOutput.ChocolateyCompanionParent(id) is { } parent && HasPin(chocolateyRoot, parent, null);

    private static bool HasPin(string chocolateyRoot, string id, string? version)
    {
        try
        {
            var folder = Path.Combine(chocolateyRoot, ".chocolatey");
            if (version is not null) return File.Exists(Path.Combine(folder, id + "." + version, ".pin"));
            if (!Directory.Exists(folder)) return false;
            // Only this package's own folders (7zip.26.6.0), not a companion's (7zip.install.26.6.0).
            foreach (var candidate in Directory.EnumerateDirectories(folder, id + ".*"))
                if (Path.GetFileName(candidate)[(id.Length + 1)..] is { Length: > 0 } rest && char.IsDigit(rest[0]) && File.Exists(Path.Combine(candidate, ".pin"))) return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The updates of the installed packages as <c>choco outdated</c> would list them, or null when the command itself has to be asked (see the type's remarks).</summary>
    /// <param name="forceNetwork">Asks the feed again even when a stored answer is still fresh (the page's Refresh button).</param>
    public async Task<IReadOnlyList<ManagedPackage>?> OutdatedAsync(string chocolateyRoot, IReadOnlyList<ManagedPackage> installed, bool forceNetwork, CancellationToken token)
    {
        var wanted = installed.Where(x => x.Manager == ManagerKind.Chocolatey).ToArray();
        if (wanted.Length == 0) return [];
        if (wanted.Length > MaxPackages || time.GetUtcNow() < pausedUntil || !OnlyCommunityFeed(chocolateyRoot)) return null;
        Load();
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(Budget);
            using var limit = new SemaphoreSlim(6);
            var newest = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var asked = new List<Task>();
            foreach (var id in wanted.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                lock (gate)
                    if (!forceNetwork && CacheFor > TimeSpan.Zero && cache.TryGetValue(id, out var hit) && time.GetUtcNow() - hit.At < CacheFor) { newest[id] = hit.Latest; continue; }
                var current = id;
                asked.Add(Task.Run(async () =>
                {
                    await limit.WaitAsync(budget.Token).ConfigureAwait(false);
                    try
                    {
                        var latest = await LatestAsync(current, budget.Token).ConfigureAwait(false);
                        lock (gate) { newest[current] = latest; cache[current] = (time.GetUtcNow(), latest); dirty = true; }
                    }
                    finally { limit.Release(); }
                }, budget.Token));
            }
            await Task.WhenAll(asked).ConfigureAwait(false);
            Persist();
            return Updates(chocolateyRoot, wanted, newest);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        // The feed failed, was slow, answered something else, or asked for a pause: `choco outdated` answers instead.
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or XmlException or InvalidOperationException or IOException) { return null; }
    }

    private static List<ManagedPackage> Updates(string chocolateyRoot, IEnumerable<ManagedPackage> wanted, IReadOnlyDictionary<string, string?> newest)
    {
        var updates = new List<ManagedPackage>();
        foreach (var app in wanted)
            if (newest.TryGetValue(app.Id, out var latest) && latest is { Length: > 0 } && PackageVersionComparer.IsNewer(app.Version, latest))
                updates.Add(new(ManagerKind.Chocolatey, app.Id, app.Id, app.Version, latest, Held: IsPinned(chocolateyRoot, app.Id, app.Version)));
        return updates;
    }

    /// <summary>
    /// The updates from answers already stored and still fresh, with no request: null unless every installed package has one (a partial list would show some updates and hide others), or when the feed could not be used at all.
    /// For an instant first look; <see cref="OutdatedAsync"/> is the answer.
    /// </summary>
    public IReadOnlyList<ManagedPackage>? CachedOutdated(string chocolateyRoot, IReadOnlyList<ManagedPackage> installed)
    {
        var wanted = installed.Where(x => x.Manager == ManagerKind.Chocolatey).ToArray();
        if (wanted.Length == 0 || wanted.Length > MaxPackages || CacheFor <= TimeSpan.Zero || time.GetUtcNow() < pausedUntil || !OnlyCommunityFeed(chocolateyRoot)) return null;
        Load();
        var newest = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        lock (gate)
            foreach (var id in wanted.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!cache.TryGetValue(id, out var hit) || time.GetUtcNow() - hit.At >= CacheFor) return null;
                newest[id] = hit.Latest;
            }
        return Updates(chocolateyRoot, wanted, newest);
    }

    /// <summary>The newest non-prerelease version of one package, or null when the feed has none.</summary>
    private async Task<string?> LatestAsync(string id, CancellationToken token)
    {
        var address = $"{Endpoint}Packages()?$filter=Id%20eq%20'{Uri.EscapeDataString(id.Replace("'", "''"))}'%20and%20IsLatestVersion";
        using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(60);
            pausedUntil = time.GetUtcNow() + (wait > TimeSpan.FromMinutes(10) ? TimeSpan.FromMinutes(10) : wait);
        }
        response.EnsureSuccessStatusCode();
        var type = response.Content.Headers.ContentType?.MediaType;
        if (type is not null && !type.Contains("xml", StringComparison.OrdinalIgnoreCase)) throw new HttpRequestException($"The feed answered with {type} instead of a package list.");
        if (response.Content.Headers.ContentLength > MaxBodyBytes) throw new HttpRequestException("The feed's answer is larger than a package list can be.");
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await body.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes) throw new HttpRequestException("The feed's answer is larger than a package list can be.");
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4_000_000 });
        return Parse(XDocument.Load(reader), id);
    }

    /// <summary>The version of the entry whose id is <paramref name="id"/> (the feed's own spelling of it compares without regard to case), or null.</summary>
    internal static string? Parse(XDocument document, string id)
    {
        foreach (var entry in document.Descendants(Atom + "entry"))
        {
            var title = entry.Element(Atom + "title")?.Value.Trim() ?? "";
            var version = entry.Element(Meta + "properties")?.Element(Data + "Version")?.Value.Trim() ?? "";
            if (title.Equals(id, StringComparison.OrdinalIgnoreCase) && version.Length > 0 && PackageOutputParser.IsSafeId(title)) return version;
        }
        return null;
    }

    private void Load()
    {
        lock (gate)
        {
            if (loaded) return;
            loaded = true;
            if (CachePath is null || DiskCache.Load<ChocolateyCacheFile>(CachePath) is not { } file) return;
            foreach (var (id, entry) in file.Entries ?? [])
                cache.TryAdd(id, (entry.At, entry.Latest));
        }
    }

    private void Persist()
    {
        ChocolateyCacheFile file;
        lock (gate)
        {
            if (CachePath is null || !dirty) return;
            dirty = false;
            var now = time.GetUtcNow();
            file = new(cache.Where(x => now - x.Value.At < CacheFor).ToDictionary(x => x.Key, x => new ChocolateyEntry(x.Value.At, x.Value.Latest), StringComparer.OrdinalIgnoreCase));
        }
        DiskCache.Save(CachePath, file);
    }

    public void Dispose() => http.Dispose();
}
