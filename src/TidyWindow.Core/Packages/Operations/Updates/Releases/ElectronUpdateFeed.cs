using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Apps built with electron-builder carry the address of their own update feed in <c>resources\app-update.yml</c>, which their built-in updater reads. It is written by whoever built the app and sits inside the installed copy, so it is a
/// better answer than any catalog to "where does this app's next version come from". The feed is an update file (<c>latest.yml</c>) with the version, the setup program and its SHA-512.
/// Both files are read line by line for the few plain values needed; nothing else in them is looked at.
/// </summary>
public static partial class ElectronUpdateFeed
{
    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,100}$")]
    private static partial Regex PlainName();

    /// <summary>Where the app's updates come from, or null for a provider (or a private repository) TidyWindow cannot read.</summary>
    /// <param name="installedVersion">Decides the channel when the file names none: a beta follows the betas, as the app's own updater does.</param>
    public static ReleaseSource? ParseConfig(string yml, string? installedVersion)
    {
        string? Value(string key) => VendorFeedUpdater.TopLevel(yml, key) is { Length: > 0 } text ? text : null;
        bool Plain(string? text) => text is not null && PlainName().IsMatch(text);
        ReleaseSource? Feed(string? address, string channel) => Folder(address) is { } url ? new(ReleaseSourceKind.ElectronFeed, url, channel) : null;

        if ("true".Equals(Value("private"), StringComparison.OrdinalIgnoreCase)) return null;
        var provider = Value("provider");
        var channel = Value("channel") ?? (provider == "github" ? GitHubReleasePages.ChannelOf(installedVersion ?? "") : null) ?? "latest";
        if (!Plain(channel)) return null;
        switch (provider)
        {
            case "github":
                if (Value("host") is { } host && !host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return null;
                return Value("owner") is { } owner && Value("repo") is { } repo && VendorUpdateCheck.Repository($"https://github.com/{owner}/{repo}") is { } found
                    ? new(ReleaseSourceKind.ElectronGitHub, found.Owner + "/" + found.Repo, channel) : null;
            case "generic":
                return Feed(Value("url"), channel);
            case "s3":
                if (Value("bucket") is not { } bucket || !Plain(bucket) || Value("endpoint") is not null) return null;
                var region = Value("region") is { } named && named != "us-east-1" ? named : null;
                if (region is not null && !Plain(region)) return null;
                var store = region is null ? "s3.amazonaws.com" : $"s3.{region}.amazonaws.com";
                // A bucket with a dot in its name does not fit Amazon's certificate as a host name, so it goes in the path.
                return Feed((bucket.Contains('.') ? $"https://{store}/{bucket}" : $"https://{bucket}.{store}") + Tail(Value("path")), channel);
            case "spaces":
                var (space, place) = (Value("name"), Value("region"));
                return Plain(space) && Plain(place) ? Feed($"https://{space}.{place}.digitaloceanspaces.com" + Tail(Value("path")), channel) : null;
            default:
                return null;
        }
    }

    private static string Tail(string? path) => path is null ? "" : "/" + path.Trim('/');

    /// <summary>The address as a folder (with its closing slash) when it is a plain HTTPS one. A template (<c>${arch}</c>) or an address with a query is not one.</summary>
    private static string? Folder(string? address) =>
        address is not null && !address.Contains('$') && Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0 ? url.AbsoluteUri : null;

    /// <param name="RolledOut">False while the release is only offered to a share of the PCs (<c>stagingPercentage</c>): which ones is the app's own decision.</param>
    internal sealed record Update(string Version, Uri Url, byte[] Sha512, bool RolledOut);

    /// <summary>What an update file offers this copy: its version, the setup program for <paramref name="architecture"/> and that file's SHA-512. Null when anything is missing or the setup is not an HTTPS <c>.exe</c>.</summary>
    /// <param name="gitHub">GitHub replaces the spaces of a file name with hyphens when it is uploaded.</param>
    internal static Update? ParseUpdate(string yml, Uri feed, string architecture, bool gitHub)
    {
        if (VendorUpdateCheck.ElectronBuilderVersion(yml) is not { } version) return null;
        var files = Files(yml).Where(x => x.Url.Split('?')[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
        // An older electron-builder wrote only the top-level pair.
        if (files.Count == 0 && VendorFeedUpdater.TopLevel(yml, "path") is { Length: > 0 } path && VendorFeedUpdater.TopLevel(yml, "sha512") is { Length: > 0 } sha) files.Add(new(path, sha));
        // Several setups are one per processor; a setup that names none holds them all.
        var chosen = files.FirstOrDefault(x => ReleaseAssetPicker.ArchitectureOf(x.Url) == architecture) ?? files.FirstOrDefault(x => ReleaseAssetPicker.ArchitectureOf(x.Url) is null);
        if (chosen is null) return null;
        var bytes = new byte[64];
        if (!Convert.TryFromBase64String(chosen.Sha512, bytes, out var written) || written != 64) return null;
        var name = gitHub ? chosen.Url.Replace(' ', '-') : chosen.Url;
        if (name.Contains('\\') || name.Contains("..", StringComparison.Ordinal)) return null;
        if (!Uri.TryCreate(feed, name, out var url) || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length > 0 || !url.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        var staged = VendorFeedUpdater.TopLevel(yml, "stagingPercentage");
        return new(version, url, bytes, staged is null || double.TryParse(staged, System.Globalization.CultureInfo.InvariantCulture, out var share) && share >= 100);
    }

    private sealed record Listed(string Url, string Sha512);

    /// <summary>The entries of the <c>files:</c> list that have both an address and a checksum.</summary>
    private static List<Listed> Files(string yml)
    {
        var files = new List<Listed>();
        string? url = null, sha = null; var inside = false;
        void Close() { if (url is not null && sha is not null) files.Add(new(url, sha)); url = sha = null; }
        foreach (var raw in yml.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.TrimEnd();
            if (!inside) { inside = line == "files:"; continue; }
            if (line.Length == 0) continue;
            if (line[0] is not (' ' or '-')) break;
            var text = line.TrimStart();
            if (text.StartsWith('-')) { Close(); text = text[1..].TrimStart(); }
            if (text.StartsWith("url:", StringComparison.Ordinal)) url = text[4..].Trim().Trim('\'', '"');
            else if (text.StartsWith("sha512:", StringComparison.Ordinal)) sha = text[7..].Trim().Trim('\'', '"');
        }
        Close();
        return files;
    }
}
