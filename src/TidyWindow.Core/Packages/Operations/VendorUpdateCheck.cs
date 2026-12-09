using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// A newer version a vendor itself announces. <paramref name="Direct"/> says TidyWindow can install it (the app has a verified updater of its own, see <see cref="NativeUpdate"/>);
/// otherwise it is only shown, with <paramref name="ReleaseUrl"/> for the person to open.
/// <paramref name="Authoritative"/> marks the vendor's own feed as the final word on the newest client: it replaces whatever a package manager offered (WinGet's Roblox Studio manifest
/// publishes the bootstrapper's number, 1.6.x, which would look newer than any real 0.7xx client), and when the app is current it clears that offer.
/// </summary>
public sealed record VendorUpdateInfo(string Version, string? ReleaseUrl, bool Direct, bool Authoritative = false);

/// <summary>
/// Finds updates the package managers do not know yet: WinGet lags a fast-moving vendor by days (Roblox ships every week), and it has never heard of the many small apps that publish
/// only on GitHub. Three sources, all bounded and quiet:
/// <list type="bullet">
/// <item>The vendor's own version feed, for an app TidyWindow can also update itself (Roblox Player and Studio). A newer version is offered as an ordinary update, ahead of WinGet's.</item>
/// <item>The vendor's public version feed, for a fast-moving app WinGet lags (no sign-in, one cached request per feed): Chrome's version history is a direct update through Chrome's own updater; Firefox's product details and VS Code's release feeds
/// only note the newer version with a link, and only while WinGet offers nothing itself.</item>
/// <item>GitHub's latest release, for an app that is in no package manager and whose registry entry links to its GitHub repository. Only <c>HEAD https://github.com/{owner}/{repo}/releases/latest</c>
/// is asked, and only its redirect read: that is GitHub's web page, not its API, so the 60-requests-an-hour API limit does not apply. The release is shown with a link, never installed.</item>
/// </list>
/// Answers are kept for 30 minutes, at most <see cref="Concurrency"/> requests run at once, the whole check has a <see cref="Budget"/>, and a lookup that fails for any reason says nothing.
/// </summary>
public sealed partial class VendorUpdateCheck : IDisposable
{
    private const string RobloxFeed = "https://clientsettingscdn.roblox.com/v2/client-version/";
    private const string FirefoxFeed = "https://product-details.mozilla.org/1.0/firefox_versions.json";
    private const int Concurrency = 6;
    /// <summary>The most GitHub repositories asked about in one check: a PC with hundreds of unmanaged apps must not make hundreds of requests.</summary>
    private const int MaxRepositories = 60;

    private readonly HttpClient client;
    private readonly Lock gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, string? Value)> cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long an answer (including "no release") is reused.</summary>
    public TimeSpan CacheFor { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>The whole check is given this long; a slow network must not hold up the list of updates.</summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Whether a file exists. Replaceable in tests.</summary>
    public Func<string, bool> FileExists { get; init; } = File.Exists;

    /// <param name="handler">Tests replace the network. Redirects are never followed by the default handler: the redirect itself is the answer.</param>
    public VendorUpdateCheck(HttpMessageHandler? handler = null)
    {
        client = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TidyWindow");
    }

    [GeneratedRegex(@"^https?://(?:www\.)?github\.com/(?<owner>[A-Za-z0-9_.\-]+)/(?<repo>[A-Za-z0-9_.\-]+?)(?:\.git)?(?:/(?:releases|tags?|issues|wiki|pulls?|blob|tree)(?:/.*)?)?/?(?:[?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubRepository();

    // GitHub's own pages that look like owner/repo.
    private static readonly HashSet<string> NotOwners = new(StringComparer.OrdinalIgnoreCase) { "sponsors", "orgs", "settings", "topics", "marketplace", "features", "apps", "login", "about", "pricing", "collections", "enterprise", "search" };

    /// <summary>The <c>owner/repo</c> a registry web address names, or null when it is not a repository's page on github.com.</summary>
    public static (string Owner, string Repo)? Repository(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || GitHubRepository().Match(url.Trim()) is not { Success: true } match) return null;
        var owner = match.Groups["owner"].Value; var repo = match.Groups["repo"].Value;
        return NotOwners.Contains(owner) || repo.Length == 0 || repo is "." or ".." ? null : (owner, repo);
    }

    // The tag's own version: "v2.8.0", "2.8.0", "app-v1.2.3", "Parley-1.4.0", "release_3.1". Anything without a dotted number ("nightly", "latest", "2024-01-01") is not one.
    [GeneratedRegex(@"^(?:[A-Za-z][A-Za-z0-9_.\-]*?[-_ /])?[vV]?(?<version>\d+(?:\.\d+)+(?:[-+~][0-9A-Za-z.\-+]*)?)$")]
    private static partial Regex TagVersion();

    /// <summary>The version a release tag names, or null when the tag is not a version.</summary>
    public static string? VersionOfTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag) || TagVersion().Match(tag.Trim()) is not { Success: true } match) return null;
        var version = match.Groups["version"].Value;
        return PackageVersionComparer.IsComparable(version) ? version : null;
    }

    /// <summary>A public version feed: where it is, how its answer is read, and what a newer version means for the app.</summary>
    private sealed record Feed(string Url, Func<string, string?> Version, string? ReleaseUrl, bool Direct, Func<string, string>? Installed = null);

    [GeneratedRegex(@"^Google\.Chrome(?:\.(?<channel>Beta|Dev|Canary))?(?:\.EXE)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChromeId();

    // Firefox's ids carry a locale after the edition (Mozilla.Firefox.de, Mozilla.Firefox.ESR.en-GB); the edition alone is what the feed splits by.
    [GeneratedRegex(@"^Mozilla\.Firefox(?:\.(?<edition>Beta|DeveloperEdition|ESR))?(?:\.[A-Za-z]{2,3}(?:-[A-Za-z0-9]+)*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex FirefoxId();

    [GeneratedRegex(@"^Microsoft\.VisualStudioCode(?<insiders>\.Insiders)?$", RegexOptions.IgnoreCase)]
    private static partial Regex VsCodeId();

    // Firefox ESR numbers its builds "153.9.0esr"; the installed program says "153.9.0", and "esr" would read as a pre-release tail.
    [GeneratedRegex(@"(?<=\d)\s*esr$", RegexOptions.IgnoreCase)]
    private static partial Regex EsrTail();

    private static string WithoutEsr(string version) => EsrTail().Replace(version.Trim(), "");

    /// <summary>The public feed for a Chrome, Firefox or VS Code package (by its WinGet id or verified catalog id), or null for any other app.</summary>
    private static Feed? FeedFor(ManagedPackage app)
    {
        var id = app.UpdateId;
        if (ChromeId().Match(id) is { Success: true } chrome)
        {
            var channel = chrome.Groups["channel"].Success ? chrome.Groups["channel"].Value.ToLowerInvariant() : "stable";
            // Chrome has its own updater (NativeUpdate), so a version newer than WinGet's MSI is a real, installable update.
            return new($"https://versionhistory.googleapis.com/v1/chrome/platforms/win64/channels/{channel}/versions?pageSize=1", ChromeVersion, null, Direct: true);
        }
        if (FirefoxId().Match(id) is { Success: true } firefox)
        {
            var key = firefox.Groups["edition"].Value.ToLowerInvariant() switch
            {
                "beta" => "LATEST_FIREFOX_RELEASED_DEVEL_VERSION", "developeredition" => "FIREFOX_DEVEDITION", "esr" => "FIREFOX_ESR", _ => "LATEST_FIREFOX_VERSION"
            };
            return new(FirefoxFeed, json => FirefoxVersion(json, key), "https://www.mozilla.org/firefox/new/", Direct: false, WithoutEsr);
        }
        if (VsCodeId().Match(id) is { Success: true } code)
            return code.Groups["insiders"].Success
                // There is no release list for Insiders; its update service names the latest build of the 64-bit user setup.
                ? new("https://update.code.visualstudio.com/api/update/win32-x64-user/insider/latest", VsCodeInsidersVersion, "https://code.visualstudio.com/insiders", Direct: false)
                : new("https://update.code.visualstudio.com/api/releases/stable", VsCodeStableVersion, "https://code.visualstudio.com/updates", Direct: false);
        return null;
    }

    private static string? Comparable(string? version) => PackageVersionComparer.IsComparable(version) ? version!.Trim() : null;

    /// <summary>Chrome's version history: <c>{"versions":[{"version":"159.0.8154.59"}]}</c>, newest first.</summary>
    internal static string? ChromeVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array || versions.GetArrayLength() == 0) return null;
        var first = versions[0];
        return first.ValueKind == JsonValueKind.Object && first.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String ? Comparable(version.GetString()) : null;
    }

    /// <summary>One entry of Mozilla's <c>firefox_versions.json</c> (<c>LATEST_FIREFOX_VERSION</c>, <c>FIREFOX_ESR</c>…), without the ESR tail. A channel that has no build right now has an empty value.</summary>
    internal static string? FirefoxVersion(string json, string key)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? Comparable(WithoutEsr(value.GetString() ?? "")) : null;
    }

    /// <summary>VS Code's release list: a JSON array of version strings, newest first.</summary>
    internal static string? VsCodeStableVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0 && document.RootElement[0].ValueKind == JsonValueKind.String
            ? Comparable(document.RootElement[0].GetString()) : null;
    }

    /// <summary>The <c>productVersion</c> (<c>1.150.0-insider</c>) of VS Code Insiders' latest build.</summary>
    internal static string? VsCodeInsidersVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("productVersion", out var value) && value.ValueKind == JsonValueKind.String
            ? Comparable(value.GetString()) : null;
    }

    // Roblox: the id WinGet knows it by, or the key its own installer registers.
    [GeneratedRegex(@"^(?:Roblox\.(?<winget>Roblox|RobloxStudio)|ARP\\[^\\]+\\[^\\]+\\roblox-(?<arp>player|studio))$", RegexOptions.IgnoreCase)]
    private static partial Regex RobloxId();

    /// <summary>Package key → what the vendor says is newest, for the installed apps whose vendor knows of a version ahead of what is installed.</summary>
    /// <param name="reportCurrent">Also answer for an app whose own feed says it is current, so a package manager's bogus offer can be cleared. The service asks while WinGet is still working, when
    /// <see cref="ManagedPackage.AvailableVersion"/> is not on the apps yet, so it cannot be left to that check here. Without it only a newer version, or an app that already has an offer, is answered.</param>
    public async Task<IReadOnlyDictionary<string, VendorUpdateInfo>> NewerAsync(IReadOnlyList<ManagedPackage> installed, CancellationToken token = default, bool reportCurrent = false)
    {
        var result = new Dictionary<string, VendorUpdateInfo>();
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(Budget);
            using var limit = new SemaphoreSlim(Concurrency);
            var work = new List<Task>();
            var found = new List<(ManagedPackage App, VendorUpdateInfo Info)>();
            var fed = new HashSet<string>();

            foreach (var app in installed.Where(x => x.Manager == ManagerKind.Winget && !x.Held && ManagedPackage.UsableVersion(x.Version) is not null))
            {
                if (RobloxFeedFor(app) is { } feed)
                {
                    var current = app;
                    work.Add(Guarded(limit, async () =>
                    {
                        var text = await CachedAsync("roblox:" + feed, () => FetchRobloxAsync(feed, budget.Token), budget.Token).ConfigureAwait(false);
                        // Roblox's feed is authoritative for its client: newer than installed is an update, and an offer WinGet already made is replaced or, when current, cleared.
                        if (text is not null && (reportCurrent || current.AvailableVersion is { Length: > 0 } || PackageVersionComparer.IsNewer(current.Version, text)))
                            lock (found) found.Add((current, new(text, null, Direct: true, Authoritative: true)));
                    }));
                }
                else if (FeedFor(app) is { } publicFeed)
                {
                    // Not authoritative: WinGet's own answer wins unless the vendor is ahead of it (see InstallationService.WithVendorUpdate). One request serves every app on the same feed.
                    var current = app;
                    fed.Add(app.Key);
                    work.Add(Guarded(limit, async () =>
                    {
                        var body = await CachedAsync("feed:" + publicFeed.Url, () => FetchTextAsync(publicFeed.Url, budget.Token), budget.Token).ConfigureAwait(false);
                        if (body is not null && publicFeed.Version(body) is { } version && PackageVersionComparer.IsNewer((publicFeed.Installed ?? (v => v))(current.Version), version))
                            lock (found) found.Add((current, new(version, publicFeed.ReleaseUrl, publicFeed.Direct)));
                    }));
                }
            }

            // Only an app no package manager covers is looked up on GitHub: WinGet is the better answer for the rest.
            var repositories = installed.Where(x => x.Manager == ManagerKind.Winget && !x.Held && !x.Updatable && x.AvailableVersion is null && x.StoreVersion is null && x.Origin != AppOrigin.StoreApp
                    && !fed.Contains(x.Key) && ManagedPackage.UsableVersion(x.Version) is not null && Repository(x.UpdateUrl) is not null)
                .GroupBy(x => Repository(x.UpdateUrl)!.Value.Owner.ToLowerInvariant() + "/" + Repository(x.UpdateUrl)!.Value.Repo.ToLowerInvariant()).Take(MaxRepositories).ToArray();
            foreach (var group in repositories)
            {
                var (owner, repo) = Repository(group.First().UpdateUrl)!.Value;
                var apps = group.ToArray();
                work.Add(Guarded(limit, async () =>
                {
                    var tag = await CachedAsync("github:" + group.Key, () => FetchLatestTagAsync(owner, repo, budget.Token), budget.Token).ConfigureAwait(false);
                    if (tag is null || VersionOfTag(tag) is not { } version) return;
                    var url = $"https://github.com/{owner}/{repo}/releases/tag/{Uri.EscapeDataString(tag)}";
                    foreach (var app in apps)
                        if (PackageVersionComparer.IsPlausibleUpdate(app.Version, version)) lock (found) found.Add((app, new(version, url, Direct: false)));
                }));
            }
            await Task.WhenAll(work).ConfigureAwait(false);
            foreach (var (app, info) in found) result[app.Key] = info;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        // Offline, behind a firewall, too slow or an unreadable answer: no answer, not a problem.
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException or IOException) { }
        return result;
    }

    /// <summary>The Roblox feed for an installed Roblox app, or null. Studio is only asked about when its client is really there: its Start menu shortcut alone is not Studio.</summary>
    private string? RobloxFeedFor(ManagedPackage app)
    {
        var m = RobloxId().Match(app.UpdateId);
        if (!m.Success) m = RobloxId().Match(app.Id);
        if (!m.Success) return null;
        var studio = (m.Groups["winget"].Success ? m.Groups["winget"].Value : m.Groups["arp"].Value).EndsWith("studio", StringComparison.OrdinalIgnoreCase);
        if (!studio) return "WindowsPlayer";
        return app.InstallLocation is { Length: > 0 } where && Path.IsPathFullyQualified(where) && FileExists(Path.Combine(where, "RobloxStudioBeta.exe")) ? "WindowsStudio64" : null;
    }

    private async Task Guarded(SemaphoreSlim limit, Func<Task> run)
    {
        await limit.WaitAsync().ConfigureAwait(false);
        try { await run().ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException or IOException) { /* One lookup failing says nothing. */ }
        finally { limit.Release(); }
    }

    /// <summary>A fresh answer, or the last one within <see cref="CacheFor"/>. A failed request (exception) is not remembered, so the next check tries again; "no release" is.</summary>
    private async Task<string?> CachedAsync(string key, Func<Task<string?>> fetch, CancellationToken token)
    {
        lock (gate) if (cache.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.At < CacheFor) return hit.Value;
        token.ThrowIfCancellationRequested();
        var value = await fetch().ConfigureAwait(false);
        lock (gate) cache[key] = (DateTimeOffset.UtcNow, value);
        return value;
    }

    /// <summary>The body of a public feed. Throws when the answer says nothing (server error, rate limit), which is not remembered.</summary>
    private async Task<string?> FetchTextAsync(string url, CancellationToken token)
    {
        using var response = await client.GetAsync(url, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"{new Uri(url).Host} answered {(int)response.StatusCode}");
        return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
    }

    private async Task<string?> FetchRobloxAsync(string feed, CancellationToken token)
    {
        using var response = await client.GetAsync(RobloxFeed + feed, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Roblox's version feed answered " + (int)response.StatusCode);
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String
            ? AppBinaryClassifier.CleanVersion(version.GetString()) : null;
    }

    /// <summary>
    /// The tag of a repository's latest release, read from the redirect of <c>/releases/latest</c> (GitHub sends it to <c>/releases/tag/&lt;tag&gt;</c>; a repository without releases gets no such redirect).
    /// Null for no release. Throws when the answer says nothing (rate limit, server error), which is not remembered.
    /// </summary>
    private async Task<string?> FetchLatestTagAsync(string owner, string repo, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/latest");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (status == 404) return null;
        if (status is not (301 or 302 or 303 or 307 or 308)) throw new HttpRequestException($"GitHub answered {status}");
        return TagOf(response.Headers.Location);
    }

    /// <summary>The release tag in a <c>/releases/tag/&lt;tag&gt;</c> address (absolute or relative), or null.</summary>
    public static string? TagOf(Uri? location)
    {
        if (location is null) return null;
        var path = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?', '#')[0];
        var marker = path.IndexOf("/releases/tag/", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return null;
        var tag = Uri.UnescapeDataString(path[(marker + "/releases/tag/".Length)..]).Trim('/');
        return tag.Length is > 0 and <= 100 ? tag : null;
    }

    public void Dispose() => client.Dispose();
}
