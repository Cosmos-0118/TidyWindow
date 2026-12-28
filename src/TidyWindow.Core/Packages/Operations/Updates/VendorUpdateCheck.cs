using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// A newer version a vendor itself announces. <paramref name="Direct"/> says TidyWindow can install it (the app has a verified updater of its own, see <see cref="NativeUpdate"/>);
/// otherwise it is only shown, with <paramref name="ReleaseUrl"/> for the person to open.
/// <paramref name="Authoritative"/> marks the vendor's own feed as the final word on the newest client: it replaces whatever a package manager offered (WinGet's Roblox Studio manifest
/// publishes the bootstrapper's number, 1.6.x, which would look newer than any real 0.7xx client), and when the app is current it clears that offer.
/// </summary>
/// <param name="Offer">Set when TidyWindow can install that release itself (<see cref="ReleaseUpdater"/>), though no package manager and no updater of the app's own would.</param>
public sealed record VendorUpdateInfo(string Version, string? ReleaseUrl, bool Direct, bool Authoritative = false, ReleaseOffer? Offer = null);

/// <summary>
/// Finds updates the package managers do not know yet: WinGet lags a fast-moving vendor by days (Roblox ships every week), and it has never heard of the many small apps that publish
/// only on GitHub. Three sources, all bounded and quiet:
/// <list type="bullet">
/// <item>The vendor's own version feed, for an app TidyWindow can also update itself (Roblox Player and Studio). A newer version is offered as an ordinary update, ahead of WinGet's.</item>
/// <item>The vendor's public version feed, for a fast-moving app WinGet lags (no sign-in, one cached request per feed). Each is a direct update, because the app is also one TidyWindow updates itself (see <see cref="NativeUpdate"/>):
/// Chrome's version history, Edge's update feed, Mozilla's product details (Firefox and Thunderbird), the update services of VS Code, Cursor and Windsurf, Discord's update manifest, Vivaldi's Sparkle appcast,
/// the electron-builder <c>latest.yml</c> of Signal and Notion, and the latest GitHub release (read from the redirect of <c>/releases/latest</c>, as below) of GitHub Desktop, Telegram Desktop and Obsidian.
/// The version is offered as an ordinary update, ahead of WinGet's. (Spotify publishes no such feed and has no updater that can be run quietly, so WinGet updates it.) Signal, Notion, Obsidian and Telegram Desktop are installed by <see cref="VendorFeedUpdater"/>, from these same feeds.</item>
/// <item>The app's own releases (<see cref="ReleaseFinder"/>): the GitHub repository its registry entry links to or the person named, or the update feed inside an Electron app. For GitHub only <c>HEAD https://github.com/{owner}/{repo}/releases/latest</c>
/// is asked, and only its redirect read: that is GitHub's web page, not its API, so the 60-requests-an-hour API limit does not apply. When the release is newer, its list of files is read too, and one that clearly fits the installed copy makes it
/// an update <see cref="ReleaseUpdater"/> can install; otherwise the release is shown with a link. An app WinGet covers is only told about a release that is ahead of WinGet and that can be installed.</item>
/// </list>
/// Answers are kept for 30 minutes, at most <see cref="Concurrency"/> requests run at once, the whole check has a <see cref="Budget"/>, and a lookup that fails for any reason says nothing.
/// </summary>
public sealed partial class VendorUpdateCheck : IDisposable
{
    private const string RobloxFeed = "https://clientsettingscdn.roblox.com/v2/client-version/";
    private const string FirefoxFeed = "https://product-details.mozilla.org/1.0/firefox_versions.json";
    private const string ThunderbirdFeed = "https://product-details.mozilla.org/1.0/thunderbird_versions.json";
    private const string EdgeFeed = "https://edgeupdates.microsoft.com/api/products";
    private const int Concurrency = 16;
    /// <summary>A feed's body larger than this is not kept on disk (it is asked again next time).</summary>
    private const int MaxStoredBody = 256 * 1024;
    /// <summary>The most GitHub repositories asked about in one check: a PC with hundreds of unmanaged apps must not make hundreds of requests.</summary>
    private const int MaxRepositories = 60;

    private readonly HttpClient client;
    private readonly Lock gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, string? Value)> cache = new(StringComparer.OrdinalIgnoreCase);
    private bool loaded, dirty;

    internal sealed record VendorCacheEntry(DateTimeOffset At, string? Value);
    internal sealed record VendorCacheFile(Dictionary<string, VendorCacheEntry>? Entries);

    /// <summary>Where answers are kept between runs (each for <see cref="CacheFor"/>). Null keeps nothing on disk, as in tests. A failed request, a rate limit or an unreadable answer is never stored.</summary>
    public string? CachePath { get; init; }

    /// <summary>How long an answer (including "no release") is reused.</summary>
    public TimeSpan CacheFor { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>The whole check is given this long; a slow network must not hold up the list of updates.</summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Whether a file exists. Replaceable in tests.</summary>
    public Func<string, bool> FileExists { get; init; } = File.Exists;
    /// <summary>The processor the PC's builds are for, <c>x64</c> or <c>arm64</c>: which Edge release and which VS Code build the feeds are asked about. Replaceable in tests.</summary>
    public string Architecture { get; init; } = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";
    /// <summary>The current user's local application data folder, where Discord keeps its files. Replaceable in tests.</summary>
    public string LocalAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    /// <summary>What Discord's own updater stored in its <c>installer.db</c> (path, channel, the processor to prefer): the per-PC <c>install_id</c> and the processor the channel is installed for. Replaceable in tests, so they never read this PC's Discord.</summary>
    internal Func<string, string, string, (string? InstallId, string? Arch)> ReadDiscordInstallState { get; init; } = DiscordApp.ReadInstallState;

    /// <summary>Finds apps' own releases and the file of each that fits. Without it (tests, a PC where nothing is installed from releases) a GitHub release is only shown with a link.</summary>
    public ReleaseFinder? Releases { get; init; }

    /// <param name="handler">Tests replace the network. Redirects are never followed by the default handler: the redirect itself is the answer.</param>
    public VendorUpdateCheck(HttpMessageHandler? handler = null)
    {
        // The redirect itself is the answer for GitHub's latest release, so it is never followed. Many small requests go to a few hosts: compression and several HTTP/2 connections make them cheaper.
        client = new(handler ?? new SocketsHttpHandler { ConnectCallback = RacingConnect.ConnectAsync, AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All, EnableMultipleHttp2Connections = true, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(8) };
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

    /// <summary>A public version feed: where it is, how its answer is read, and what a newer version means for the app. A feed with a <paramref name="Repository"/> is GitHub's latest release of it (the redirect of <c>/releases/latest</c>, read by <see cref="VersionOfTag"/>) and has no text to parse.</summary>
    private sealed record Feed(string Url, Func<string, string?> Version, string? ReleaseUrl, bool Direct, Func<string, string>? Installed = null, (string Owner, string Repo)? Repository = null);

    [GeneratedRegex(@"^Google\.Chrome(?:\.(?<channel>Beta|Dev|Canary))?(?:\.EXE)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChromeId();

    // Firefox's ids carry a locale after the edition (Mozilla.Firefox.de, Mozilla.Firefox.ESR.en-GB); the edition alone is what the feed splits by.
    [GeneratedRegex(@"^Mozilla\.Firefox(?:\.(?<edition>Beta|DeveloperEdition|ESR))?(?:\.[A-Za-z]{2,3}(?:-[A-Za-z0-9]+)*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex FirefoxId();

    [GeneratedRegex(@"^Mozilla\.Thunderbird(?:\.(?<edition>Beta|ESR))?(?:\.[A-Za-z]{2,3}(?:-[A-Za-z0-9]+)*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ThunderbirdId();

    [GeneratedRegex(@"^Microsoft\.Edge(?:\.(?<channel>Beta|Dev|Canary))?$", RegexOptions.IgnoreCase)]
    private static partial Regex EdgeId();

    [GeneratedRegex(@"^Microsoft\.VisualStudioCode(?<insiders>\.Insiders)?$", RegexOptions.IgnoreCase)]
    private static partial Regex VsCodeId();

    // Only Stable has an appcast: Snapshot has none to ask.
    [GeneratedRegex(@"^Vivaldi\.Vivaldi$", RegexOptions.IgnoreCase)]
    private static partial Regex VivaldiId();

    [GeneratedRegex(@"^Anysphere\.Cursor$", RegexOptions.IgnoreCase)]
    private static partial Regex CursorId();

    [GeneratedRegex(@"^Codeium\.Windsurf$", RegexOptions.IgnoreCase)]
    private static partial Regex WindsurfId();

    // Signal and Notion publish their newest build in the electron-builder update file the app itself reads.
    private const string SignalFeed = "https://updates.signal.org/desktop/latest.yml";
    private const string NotionFeed = "https://desktop-release.notion-static.com/latest.yml";

    // Apps whose newest release is the latest GitHub release of a repository: its redirect names the tag, and no API (so no rate limit) is asked.
    private static readonly Dictionary<string, (string Owner, string Repo)> GitHubReleases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GitHub.GitHubDesktop"] = ("desktop", "desktop"),
        ["Telegram.TelegramDesktop"] = ("telegramdesktop", "tdesktop"),
        ["Obsidian.Obsidian"] = ("obsidianmd", "obsidian-releases")
    };

    private const string SparkleNamespace = "http://www.andymatuschak.org/xml-namespaces/sparkle";
    private const string VivaldiFeed = "https://update.vivaldi.com/update/1.0/public/appcast.x64.xml";

    // Firefox ESR numbers its builds "153.9.0esr"; the installed program says "153.9.0", and "esr" would read as a pre-release tail.
    [GeneratedRegex(@"(?<=\d)\s*esr$", RegexOptions.IgnoreCase)]
    private static partial Regex EsrTail();

    private static string WithoutEsr(string version) => EsrTail().Replace(version.Trim(), "");

    /// <summary>The public feed for a Chrome, Edge, Firefox, Thunderbird, VS Code, Cursor, Windsurf, Vivaldi, Signal, Notion, GitHub Desktop, Telegram Desktop or Obsidian package (by its WinGet id or verified catalog id), or null for any other app.</summary>
    private Feed? FeedFor(ManagedPackage app)
    {
        var id = app.UpdateId;
        if (ChromeId().Match(id) is { Success: true } chrome)
        {
            var channel = chrome.Groups["channel"].Success ? chrome.Groups["channel"].Value.ToLowerInvariant() : "stable";
            // Chrome has its own updater (NativeUpdate), so a version newer than WinGet's MSI is a real, installable update.
            return new($"https://versionhistory.googleapis.com/v1/chrome/platforms/win64/channels/{channel}/versions/all/releases?filter=endtime=none&order_by=version%20desc&pageSize=20", ChromeVersion, null, Direct: true);
        }
        if (FirefoxId().Match(id) is { Success: true } firefox)
        {
            var key = firefox.Groups["edition"].Value.ToLowerInvariant() switch
            {
                "beta" => "LATEST_FIREFOX_RELEASED_DEVEL_VERSION", "developeredition" => "FIREFOX_DEVEDITION", "esr" => "FIREFOX_ESR", _ => "LATEST_FIREFOX_VERSION"
            };
            // Firefox updates itself in the background (NativeUpdate), so a version newer than WinGet's is a real, installable update.
            return new(FirefoxFeed, json => MozillaVersion(json, key), null, Direct: true, WithoutEsr);
        }
        if (ThunderbirdId().Match(id) is { Success: true } thunderbird)
        {
            var key = thunderbird.Groups["edition"].Value.ToLowerInvariant() switch { "beta" => "LATEST_THUNDERBIRD_DEVEL_VERSION", "esr" => "THUNDERBIRD_ESR", _ => "LATEST_THUNDERBIRD_VERSION" };
            return new(ThunderbirdFeed, json => MozillaVersion(json, key), null, Direct: true, WithoutEsr);
        }
        if (EdgeId().Match(id) is { Success: true } edge)
        {
            var channel = edge.Groups["channel"].Success ? edge.Groups["channel"].Value : "Stable";
            // One request serves every channel; Edge has its own updater (NativeUpdate).
            return new(EdgeFeed, json => EdgeVersion(json, channel, Architecture), null, Direct: true);
        }
        if (VsCodeId().Match(id) is { Success: true } code)
        {
            // VS Code's update service names the latest build of the setup program for this processor, which is also what TidyWindow installs: a version it lists is one that can be installed.
            var quality = code.Groups["insiders"].Success ? "insider" : "stable";
            return new($"https://update.code.visualstudio.com/api/update/win32-{Architecture}-user/{quality}/latest", VsCodeUpdateVersion, null, Direct: true);
        }
        if (VivaldiId().IsMatch(id)) return new(VivaldiFeed, VivaldiVersion, null, Direct: true);
        // Cursor's and Windsurf's own update services; both are updated by TidyWindow itself (VsCodeUpdater), which installs only what these services list.
        if (CursorId().IsMatch(id)) return new($"https://api2.cursor.sh/updates/api/update/win32-{Architecture}-user/cursor/0.0.0/0000000000000000000000000000000000000000/stable", VsCodeUpdateVersion, null, Direct: true);
        if (WindsurfId().IsMatch(id)) return new($"https://windsurf-stable.codeium.com/api/update/win32-{Architecture}-user/stable/latest", WindsurfVersion, null, Direct: true);
        if (id.Equals("OpenWhisperSystems.Signal", StringComparison.OrdinalIgnoreCase)) return new(SignalFeed, ElectronBuilderVersion, null, Direct: true);
        if (id.Equals("Notion.Notion", StringComparison.OrdinalIgnoreCase)) return new(NotionFeed, ElectronBuilderVersion, null, Direct: true);
        // The app has an updater of its own (NativeUpdate), so the release is a real, installable update, not a page to open (ReleaseUrl stays null).
        if (GitHubReleases.TryGetValue(id, out var repository)) return new($"https://github.com/{repository.Owner}/{repository.Repo}/releases/latest", _ => null, null, Direct: true, Repository: repository);
        return null;
    }

    private static string? Comparable(string? version) => PackageVersionComparer.IsComparable(version) ? version!.Trim() : null;

    /// <summary>
    /// Chrome's live releases: <c>{"releases":[{"version":"159.0.8154.59","fraction":1}]}</c>. An Early Stable build is served to well under 1% of PCs while the updater answers "no update" to the rest,
    /// so the newest build counts only once it is widely rolled out (half or more). Without one (a brief three-way split), the biggest cohort counts when it is at least a quarter.
    /// </summary>
    internal static string? ChromeVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Array) return null;
        string? wide = null, biggest = null; var biggestFraction = 0.0;
        foreach (var release in releases.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object || !release.TryGetProperty("version", out var text) || text.ValueKind != JsonValueKind.String || Comparable(text.GetString()) is not { } version) continue;
            var fraction = release.TryGetProperty("fraction", out var share) && share.ValueKind == JsonValueKind.Number && share.TryGetDouble(out var number) ? number : 0;
            if (fraction >= 0.5 && (wide is null || PackageVersionComparer.Compare(version, wide) > 0)) wide = version;
            if (fraction > biggestFraction || fraction == biggestFraction && biggest is not null && PackageVersionComparer.Compare(version, biggest) > 0) { biggest = version; biggestFraction = fraction; }
        }
        return wide ?? (biggestFraction >= 0.25 ? biggest : null);
    }

    /// <summary>One entry of Mozilla's <c>firefox_versions.json</c> or <c>thunderbird_versions.json</c> (<c>LATEST_FIREFOX_VERSION</c>, <c>THUNDERBIRD_ESR</c>…), without the ESR tail. A channel that has no build right now has an empty value.</summary>
    internal static string? MozillaVersion(string json, string key)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? Comparable(WithoutEsr(value.GetString() ?? "")) : null;
    }

    /// <summary>
    /// Edge's update feed: <c>[{"Product":"Stable","Releases":[{"Platform":"Windows","Architecture":"x64","ProductVersion":"158.0.4370.61"}]}]</c>. The highest Windows version of the channel for the processor.
    /// </summary>
    internal static string? EdgeVersion(string json, string channel, string architecture)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
        static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string? best = null;
        foreach (var product in document.RootElement.EnumerateArray())
        {
            if (!channel.Equals(Text(product, "Product"), StringComparison.OrdinalIgnoreCase) || product.ValueKind != JsonValueKind.Object || !product.TryGetProperty("Releases", out var releases) || releases.ValueKind != JsonValueKind.Array) continue;
            foreach (var release in releases.EnumerateArray())
                if ("Windows".Equals(Text(release, "Platform"), StringComparison.OrdinalIgnoreCase) && architecture.Equals(Text(release, "Architecture"), StringComparison.OrdinalIgnoreCase)
                    && Comparable(Text(release, "ProductVersion")) is { } version && (best is null || PackageVersionComparer.IsNewer(best, version))) best = version;
        }
        return best;
    }

    /// <summary>The <c>productVersion</c> (<c>1.150.0</c>, <c>1.150.0-insider</c>) of VS Code's latest build from its update service.</summary>
    internal static string? VsCodeUpdateVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("productVersion", out var value) && value.ValueKind == JsonValueKind.String
            ? Comparable(value.GetString()) : null;
    }

    /// <summary>Discord's update manifest: <c>{"full":{"host_version":[1,0,9272],...},...}</c>. The integer parts joined by dots; null when they are not a list of non-negative integers.</summary>
    internal static string? DiscordVersion(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("full", out var full) || full.ValueKind != JsonValueKind.Object
                || !full.TryGetProperty("host_version", out var parts) || parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() == 0) return null;
            var numbers = new List<string>();
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Number || !part.TryGetInt32(out var number) || number < 0) return null;
                numbers.Add(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            return Comparable(string.Join('.', numbers));
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Vivaldi's Sparkle appcast (<c>appcast.x64.xml</c>): the highest <c>sparkle:version</c> of an <c>&lt;enclosure&gt;</c>. A document type definition is refused outright (no entity is ever expanded or fetched),
    /// and a document that is not well-formed says nothing.
    /// </summary>
    internal static string? VivaldiVersion(string xml)
    {
        var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4_000_000, IgnoreComments = true };
        string? best = null;
        try
        {
            using var reader = System.Xml.XmlReader.Create(new StringReader(xml), settings);
            while (reader.Read())
            {
                if (reader.NodeType != System.Xml.XmlNodeType.Element || reader.LocalName != "enclosure") continue;
                if (Comparable(reader.GetAttribute("version", SparkleNamespace)) is { } version && (best is null || PackageVersionComparer.IsNewer(best, version))) best = version;
            }
        }
        catch (System.Xml.XmlException) { return null; }
        return best;
    }

    /// <summary>
    /// Windsurf's update service: <c>{"url":"…","productVersion":"1.141.2","windsurfVersion":"3.16.16","sha256hash":"…"}</c>. <c>windsurfVersion</c> is the number WinGet and the registry know Windsurf by; <c>productVersion</c> is the
    /// VS Code it is built on, which is used only when there is no <c>windsurfVersion</c>.
    /// </summary>
    internal static string? WindsurfVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
        foreach (var key in new[] { "windsurfVersion", "productVersion" })
            if (document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && Comparable(value.GetString()) is { } version) return version;
        return null;
    }

    /// <summary>
    /// An electron-builder update file (<c>latest.yml</c>): the top-level <c>version:</c> line, without its quotes or a trailing comment. Nothing else of the file is read, and it is not parsed as YAML.
    /// </summary>
    internal static string? ElectronBuilderVersion(string yml)
    {
        foreach (var line in yml.TrimStart('\uFEFF').Split('\n'))
        {
            if (!line.StartsWith("version:", StringComparison.Ordinal)) continue;
            var value = line["version:".Length..].Trim();
            if (value.Length > 0 && value[0] is '"' or '\'')
            {
                var end = value.IndexOf(value[0], 1);
                if (end < 0) return null;
                value = value[1..end];
            }
            else if (value.IndexOf('#') is var hash and >= 0 && (hash == 0 || char.IsWhiteSpace(value[hash - 1]))) value = value[..hash];
            return Comparable(value.Trim());
        }
        return null;
    }

    // Roblox: the id WinGet knows it by, or the key its own installer registers.
    [GeneratedRegex(@"^(?:Roblox\.(?<winget>Roblox|RobloxStudio)|ARP\\[^\\]+\\[^\\]+\\roblox-(?<arp>player|studio))$", RegexOptions.IgnoreCase)]
    private static partial Regex RobloxId();

    /// <summary>Package key → what the vendor says is newest, for the installed apps whose vendor knows of a version ahead of what is installed.</summary>
    /// <param name="reportCurrent">Also answer for an app whose own feed says it is current, so a package manager's bogus offer can be cleared. The service asks while WinGet is still working, when
    /// <see cref="ManagedPackage.AvailableVersion"/> is not on the apps yet, so it cannot be left to that check here. Without it only a newer version, or an app that already has an offer, is answered.</param>
    /// <param name="forceNetwork">Asks every feed again even when a stored answer is still fresh (the page's Refresh button).</param>
    public Task<IReadOnlyDictionary<string, VendorUpdateInfo>> NewerAsync(IReadOnlyList<ManagedPackage> installed, CancellationToken token = default, bool reportCurrent = false, bool forceNetwork = false) =>
        RunAsync(installed, token, reportCurrent, forceNetwork, cacheOnly: false);

    /// <summary>The same answer from what is already stored and fresh, with no request at all: a feed that is not stored says nothing. For a first look that must not wait for the network.</summary>
    public IReadOnlyDictionary<string, VendorUpdateInfo> CachedNewer(IReadOnlyList<ManagedPackage> installed, bool reportCurrent = false)
    {
        var task = RunAsync(installed, CancellationToken.None, reportCurrent, forceNetwork: false, cacheOnly: true);
        // Nothing awaits the network in cache-only mode, so this has already finished.
        return task.IsCompletedSuccessfully ? task.Result : new Dictionary<string, VendorUpdateInfo>();
    }

    /// <summary>True when the vendor's own feed is the final word on this app's newest client (Roblox, and Discord when its install id is known): a package manager's offer for it is never shown on its own.</summary>
    public bool HasAuthoritativeFeed(ManagedPackage app)
    {
        if (app.Manager != ManagerKind.Winget || ManagedPackage.UsableVersion(app.Version) is null) return false;
        if (RobloxFeedFor(app) is not null) return true;
        return DiscordApp.Match(app) is { } discord && DiscordFeedFor(app, discord).Authoritative;
    }

    private async Task<IReadOnlyDictionary<string, VendorUpdateInfo>> RunAsync(IReadOnlyList<ManagedPackage> installed, CancellationToken token, bool reportCurrent, bool forceNetwork, bool cacheOnly)
    {
        var result = new Dictionary<string, VendorUpdateInfo>();
        var mode = new Mode(forceNetwork, cacheOnly);
        Load();
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(Budget);
            using var limit = new SemaphoreSlim(Concurrency);
            var work = new List<Task>();
            var found = new List<(ManagedPackage App, VendorUpdateInfo Info)>();
            var fed = new HashSet<string>();

            // A Store app is updated by the Store unless it is one NativeUpdate updates itself (Edge): a vendor-feed offer for any other would be marked as installable directly, and nothing would install it.
            foreach (var app in installed.Where(x => x.Manager == ManagerKind.Winget && !x.Held && ManagedPackage.UsableVersion(x.Version) is not null && (x.Origin != AppOrigin.StoreApp || NativeUpdate.IsStoreEdge(x))))
            {
                if (RobloxFeedFor(app) is { } feed)
                {
                    var current = app;
                    work.Add(Guarded(limit, async () =>
                    {
                        var text = await CachedAsync("roblox:" + feed, () => FetchRobloxAsync(feed, budget.Token), budget.Token, mode).ConfigureAwait(false);
                        // Roblox's feed is authoritative for its client: newer than installed is an update, and an offer WinGet already made is replaced or, when current, cleared.
                        if (text is not null && (reportCurrent || current.AvailableVersion is { Length: > 0 } || PackageVersionComparer.IsNewer(current.Version, text)))
                            lock (found) found.Add((current, new(text, null, Direct: true, Authoritative: true)));
                    }));
                }
                else if (DiscordApp.Match(app) is { } discord)
                {
                    // Discord rolls a release out to a share of the PCs, by the install_id its updater sends: only that answer says which version this PC will keep, so it is the final word.
                    var current = app;
                    fed.Add(app.Key);
                    work.Add(Guarded(limit, async () =>
                    {
                        var (url, authoritative) = DiscordFeedFor(current, discord);
                        var body = await CachedAsync("feed:" + url, () => FetchTextAsync(url, budget.Token), budget.Token, mode).ConfigureAwait(false);
                        if (body is null || DiscordVersion(body) is not { } version) return;
                        // Without the install_id the manifest shows the newest build, even to a PC the rollout has not reached, so it can only offer; with it, a current answer also clears WinGet's early offer.
                        if (authoritative ? reportCurrent || current.AvailableVersion is { Length: > 0 } || PackageVersionComparer.IsNewer(current.Version, version) : PackageVersionComparer.IsNewer(current.Version, version))
                            lock (found) found.Add((current, new(version, null, Direct: true, Authoritative: authoritative)));
                    }));
                }
                else if (FeedFor(app) is { } publicFeed)
                {
                    // Not authoritative: WinGet's own answer wins unless the vendor is ahead of it (see InstallationService.WithVendorUpdate). One request serves every app on the same feed.
                    var current = app;
                    fed.Add(app.Key);
                    work.Add(Guarded(limit, async () =>
                    {
                        if (await LatestVersionAsync(publicFeed, budget.Token, mode).ConfigureAwait(false) is { } version && PackageVersionComparer.IsNewer((publicFeed.Installed ?? (v => v))(current.Version), version))
                            lock (found) found.Add((current, new(version, publicFeed.ReleaseUrl, publicFeed.Direct)));
                    }));
                }
            }

            // An app WinGet already offers an update for needs no second answer, unless the person said where it comes from: then that is the answer. Apps from one repository are asked about together, one after another, so they share one request.
            // The ones no package manager covers come first: they have no other answer, should there be more than are asked about in one check.
            var reader = new CachedReader(this, mode);
            var published = installed.Where(x => x.Manager == ManagerKind.Winget && !x.Held && (x.AvailableVersion is null && x.StoreVersion is null || HasChosenSource(x)) && x.Origin != AppOrigin.StoreApp
                    && !fed.Contains(x.Key) && ManagedPackage.UsableVersion(x.Version) is not null)
                .Select(x => (App: x, Source: SourceOf(x))).Where(x => x.Source is not null).OrderBy(x => x.App.Updatable)
                .GroupBy(x => x.Source!.Key).Take(MaxRepositories).ToArray();
            foreach (var group in published)
                work.Add(Guarded(limit, async () =>
                {
                    foreach (var (app, source) in group)
                        if (await ReleaseAsync(app, source!, reader, cacheOnly, budget.Token).ConfigureAwait(false) is { } info) lock (found) found.Add((app, info));
                }));
            await Task.WhenAll(work).ConfigureAwait(false);
            foreach (var (app, info) in found) result[app.Key] = info;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        // Offline, behind a firewall, too slow or an unreadable answer: no answer, not a problem.
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException or IOException) { }
        finally { if (!cacheOnly) Persist(); }
        return result;
    }

    private readonly record struct Mode(bool Force, bool CacheOnly);

    /// <summary>Where the app's own releases are. Without a <see cref="ReleaseFinder"/> only an app no package manager covers is looked up, by the GitHub repository its registry entry links to.</summary>
    private ReleaseSource? SourceOf(ManagedPackage app) =>
        Releases is { } finder ? finder.SourceOf(app)
        : !app.Updatable && Repository(app.UpdateUrl) is { } linked ? new(ReleaseSourceKind.GitHub, linked.Owner + "/" + linked.Repo) : null;

    private bool HasChosenSource(ManagedPackage app) => Releases?.Choices.Find(app)?.Repository is not null;

    private static readonly ReleaseFinder LinksOnly = new(new UpdateChoices());

    /// <summary>What a newer release of the app means for its row: an update TidyWindow can install, a link to the release page, or (for an app WinGet covers) nothing unless it can be installed.</summary>
    private async Task<VendorUpdateInfo?> ReleaseAsync(ManagedPackage app, ReleaseSource source, IReleaseReader reader, bool cacheOnly, CancellationToken token)
    {
        InstalledCopyDetails? copy = null;
        var finder = Releases;
        var release = await (finder ?? LinksOnly).FindAsync(app, source, () => copy = finder?.Describe(app), reader, token).ConfigureAwait(false);
        if (release is null) return null;
        ReleaseOffer? offer = null;
        if (release.Asset is { } asset && copy is not null && finder is not null)
        {
            // A first look must not wait for a signature check: until it is known, the app counts as one the person has to be asked about.
            var signature = cacheOnly ? InstallerSignature.Unsigned : finder.SignatureOf(copy.Program).Signature;
            // An installed copy whose signature is broken or cannot be checked has nothing to compare a download with, so it is not offered here; the page is.
            if (signature is InstallerSignature.Valid or InstallerSignature.Unsigned)
                offer = new(source.Key, source.Display, asset.Name, signature != InstallerSignature.Valid && !finder.Choices.IsApproved(app, source.Key));
        }
        return offer is null && (app.Updatable || release.PageUrl is null) ? null : new(release.Version, release.PageUrl, Direct: false, Authoritative: offer is not null && HasChosenSource(app), Offer: offer);
    }

    /// <summary>The web as the check sees it: every answer is shared, kept for <see cref="CacheFor"/> and, in a first look, never waited for.</summary>
    private sealed class CachedReader(VendorUpdateCheck check, Mode mode) : IReleaseReader
    {
        public Task<string?> LatestTagAsync(string owner, string repo, CancellationToken token) =>
            check.CachedAsync("github:" + owner.ToLowerInvariant() + "/" + repo.ToLowerInvariant(), () => LiveReleaseReader.LatestTagAsync(check.client, owner, repo, token), token, mode);
        public Task<string?> TextAsync(string url, CancellationToken token) => check.CachedAsync("text:" + url, () => LiveReleaseReader.TextAsync(check.client, url, token), token, mode);
    }

    private void Load()
    {
        lock (gate)
        {
            if (loaded) return;
            loaded = true;
            if (CachePath is null || DiskCache.Load<VendorCacheFile>(CachePath) is not { } file) return;
            foreach (var (key, entry) in file.Entries ?? [])
                cache.TryAdd(key, (entry.At, entry.Value));
        }
    }

    private void Persist()
    {
        VendorCacheFile file;
        lock (gate)
        {
            if (CachePath is null || !dirty) return;
            dirty = false;
            var now = DateTimeOffset.UtcNow;
            file = new(cache.Where(x => now - x.Value.At < CacheFor && (x.Value.Value?.Length ?? 0) <= MaxStoredBody)
                .ToDictionary(x => x.Key, x => new VendorCacheEntry(x.Value.At, x.Value.Value), StringComparer.OrdinalIgnoreCase));
        }
        DiskCache.Save(CachePath, file);
    }

    /// <summary>The newest version a public feed lists, or null. A GitHub release feed shares its answer (the release tag) with the lookup of unmanaged apps by repository, so one request serves both.</summary>
    private async Task<string?> LatestVersionAsync(Feed feed, CancellationToken token, Mode mode)
    {
        if (feed.Repository is { } repository)
        {
            var tag = await CachedAsync("github:" + repository.Owner.ToLowerInvariant() + "/" + repository.Repo.ToLowerInvariant(), () => LiveReleaseReader.LatestTagAsync(client, repository.Owner, repository.Repo, token), token, mode).ConfigureAwait(false);
            return VersionOfTag(tag);
        }
        var body = await CachedAsync("feed:" + feed.Url, () => FetchTextAsync(feed.Url, token), token, mode).ConfigureAwait(false);
        return body is null ? null : feed.Version(body);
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

    /// <summary>
    /// Discord's update manifest for this PC: the address its own updater asks (<c>updates.discord.com</c>) with the <c>install_id</c> it stored in <c>installer.db</c>. Authoritative only with that id: the answer then is the version this PC
    /// will really run (the manifest the website serves, and the same address without an id, ignore the staged rollout).
    /// </summary>
    private (string Url, bool Authoritative) DiscordFeedFor(ManagedPackage app, DiscordTarget discord)
    {
        var preferred = discord.Arch ?? Architecture;
        string? installId = null, stored = null;
        foreach (var root in DiscordApp.Roots(app.InstallLocation, discord, LocalAppData))
        {
            var database = Path.Combine(root, "installer.db");
            if (!FileExists(database)) continue;
            (installId, stored) = ReadDiscordInstallState(database, discord.Channel, preferred);
            break;
        }
        var url = $"https://updates.discord.com/distributions/app/manifests/latest?channel={discord.Channel}&platform=win&arch={discord.Arch ?? stored ?? Architecture}";
        return installId is null ? (url, false) : (url + "&install_id=" + installId, true);
    }

    private async Task Guarded(SemaphoreSlim limit, Func<Task> run)
    {
        await limit.WaitAsync().ConfigureAwait(false);
        try { await run().ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException or IOException) { /* One lookup failing says nothing. */ }
        finally { limit.Release(); }
    }

    /// <summary>A fresh answer, or the last one within <see cref="CacheFor"/>. A failed request (exception) is not remembered, so the next check tries again; "no release" is.</summary>
    private async Task<string?> CachedAsync(string key, Func<Task<string?>> fetch, CancellationToken token, Mode mode)
    {
        lock (gate) if (!mode.Force && cache.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.At < CacheFor) return hit.Value;
        // A first look never waits for the network: what is not stored says nothing yet.
        if (mode.CacheOnly) return null;
        token.ThrowIfCancellationRequested();
        var value = await fetch().ConfigureAwait(false);
        lock (gate) { cache[key] = (DateTimeOffset.UtcNow, value); dirty = true; }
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
