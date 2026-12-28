using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// The files of a GitHub release and the newest pre-release of a channel, read from GitHub's own web pages: they have no 60-requests-an-hour limit, which its API does. The API is only asked when a page could not be read.
/// Only addresses on <c>https://github.com/…/releases/download/…</c> are ever returned.
/// </summary>
public static partial class GitHubReleasePages
{
    private static string Root(string owner, string repo) => $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}";
    public static string AssetsUrl(string owner, string repo, string tag) => $"{Root(owner, repo)}/releases/expanded_assets/{Uri.EscapeDataString(tag)}";
    public static string ApiUrl(string owner, string repo, string tag) => $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/tags/{Uri.EscapeDataString(tag)}";
    public static string FeedUrl(string owner, string repo) => $"{Root(owner, repo)}/releases.atom";
    public static string PageUrl(string owner, string repo, string tag) => $"https://github.com/{owner}/{repo}/releases/tag/{Uri.EscapeDataString(tag)}";
    public static Uri DownloadUrl(string owner, string repo, string tag, string file) => new($"{Root(owner, repo)}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(file)}");

    [GeneratedRegex("""href="(?<path>/[^/"]+/[^/"]+/releases/download/[^"/]+/(?<file>[^"/?#]+))["?#]""", RegexOptions.IgnoreCase)]
    private static partial Regex AssetLink();

    [GeneratedRegex(@"sha256:(?<hash>[0-9a-fA-F]{64})(?![0-9a-fA-F])")]
    private static partial Regex Digest();

    [GeneratedRegex("""/releases/tag/(?<tag>[^"<>?#]+)""")]
    private static partial Regex TagLink();

    /// <summary>The files a release's <c>expanded_assets</c> page lists, each with the SHA-256 shown beside it. Each file is one list item, so a digest is never taken from its neighbour.</summary>
    public static IReadOnlyList<ReleaseAsset> ParseAssets(string html)
    {
        var assets = new List<ReleaseAsset>();
        foreach (var item in html.Split("<li", StringSplitOptions.None).Skip(1))
        {
            if (AssetLink().Match(item) is not { Success: true } link) continue;
            if (!Uri.TryCreate("https://github.com" + WebUtility.HtmlDecode(link.Groups["path"].Value), UriKind.Absolute, out var url)) continue;
            // More than one digest in an item would mean the page changed shape: none is then trusted.
            var digests = Digest().Matches(item).Select(x => x.Groups["hash"].Value.ToLowerInvariant()).Distinct().ToArray();
            Add(assets, new(Uri.UnescapeDataString(WebUtility.HtmlDecode(link.Groups["file"].Value)), url, digests.Length == 1 ? digests[0] : null));
        }
        return assets;
    }

    /// <summary>The same from the API's answer for one release.</summary>
    public static IReadOnlyList<ReleaseAsset> ParseApiAssets(string json)
    {
        var assets = new List<ReleaseAsset>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("assets", out var list) || list.ValueKind != JsonValueKind.Array) return assets;
            foreach (var item in list.EnumerateArray())
            {
                if (Text(item, "name") is not { Length: > 0 } name || !Uri.TryCreate(Text(item, "browser_download_url"), UriKind.Absolute, out var url) || !IsDownload(url)) continue;
                Add(assets, new(name, url, Text(item, "digest") is { } digest && Digest().Match(digest) is { Success: true } match ? match.Groups["hash"].Value.ToLowerInvariant() : null));
            }
        }
        catch (JsonException) { }
        return assets;
    }

    /// <summary>The release's own notes (Markdown) in the API's answer for one release, or null.</summary>
    public static string? ParseApiNotes(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return Text(document.RootElement, "body") is { } body && body.Trim().Length > 0 ? body.Trim() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsDownload(Uri url) => url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 && url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && url.AbsolutePath.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase);

    private static void Add(List<ReleaseAsset> assets, ReleaseAsset asset)
    { if (assets.Count < 1000 && !assets.Any(x => x.Name.Equals(asset.Name, StringComparison.OrdinalIgnoreCase))) assets.Add(asset); }

    /// <summary>The newest release tag of a pre-release channel in a repository's <c>releases.atom</c>: the first (newest) one whose version's pre-release part starts with the channel's name.</summary>
    public static string? NewestTag(string atom, string channel)
    {
        foreach (Match match in TagLink().Matches(atom))
        {
            var tag = Uri.UnescapeDataString(WebUtility.HtmlDecode(match.Groups["tag"].Value));
            if (VendorUpdateCheck.VersionOfTag(tag) is { } version && channel.Equals(ChannelOf(version), StringComparison.OrdinalIgnoreCase)) return tag;
        }
        return null;
    }

    [GeneratedRegex(@"^[vV]?\d+(?:\.\d+)*-(?<channel>[A-Za-z]+)")]
    private static partial Regex PreRelease();

    /// <summary>The channel a version belongs to: <c>nightly</c> for <c>0.1.19-nightly.20261228</c>, null for a plain release.</summary>
    public static string? ChannelOf(string version) => PreRelease().Match(version.Trim()) is { Success: true } match ? match.Groups["channel"].Value.ToLowerInvariant() : null;
}
