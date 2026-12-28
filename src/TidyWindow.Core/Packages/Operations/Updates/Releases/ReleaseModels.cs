namespace TidyWindow.Next.Core;

/// <summary>Where an app's newest release is published, when no package manager is the answer.</summary>
public enum ReleaseSourceKind
{
    /// <summary>The latest release of a GitHub repository: the one the app's own Windows entry links to, or the one the person named.</summary>
    GitHub,
    /// <summary>A GitHub repository named by the app's own <c>resources\app-update.yml</c> (electron-builder), whose releases carry an update file with checksums.</summary>
    ElectronGitHub,
    /// <summary>A web folder named by the app's own <c>resources\app-update.yml</c>, holding the same update file.</summary>
    ElectronFeed
}

/// <param name="Location"><c>owner/repo</c>, or the HTTPS folder of the update file.</param>
/// <param name="Channel">The update file's name without its extension (<c>latest</c>, <c>beta</c>, <c>nightly</c>). Unused for <see cref="ReleaseSourceKind.GitHub"/>.</param>
public sealed record ReleaseSource(ReleaseSourceKind Kind, string Location, string Channel = "latest")
{
    /// <summary>What an approval is tied to: the place the files come from. A different repository is a different decision.</summary>
    public string Key => Kind == ReleaseSourceKind.ElectronFeed ? "feed:" + Location : "github:" + Location.ToLowerInvariant();
    /// <summary>The place in words a person can check: <c>github.com/owner/repo</c>, or the feed's host.</summary>
    public string Display => Kind != ReleaseSourceKind.ElectronFeed ? "github.com/" + Location : Uri.TryCreate(Location, UriKind.Absolute, out var url) ? url.Host : Location;
    internal (string Owner, string Repo) Repository => Location.Split('/') is [var owner, var repo] ? (owner, repo) : ("", "");
}

/// <summary>A newer release TidyWindow can install itself. It says what was found when updates were checked; the update looks everything up again and trusts none of this.</summary>
/// <param name="SourceKey">The <see cref="ReleaseSource.Key"/> it came from.</param>
/// <param name="SourceName">The <see cref="ReleaseSource.Display"/> it came from.</param>
/// <param name="AssetName">The file that would be downloaded.</param>
/// <param name="NeedsApproval">The installed copy is not signed, so no signature can vouch for the download: the person has to say once that they trust where it comes from.</param>
public sealed record ReleaseOffer(string SourceKey, string SourceName, string AssetName, bool NeedsApproval);

/// <summary>How the installed copy was put on this PC, which decides which file of a release can replace it.</summary>
public enum InstalledForm { Unknown, Inno, Nsis, Electron, Msi, Burn, Portable }

/// <param name="Sha256">The digest GitHub computed when the file was uploaded, in lower-case hex; null for a release from before GitHub kept one.</param>
public sealed record ReleaseAsset(string Name, Uri Url, string? Sha256 = null);

/// <summary>The newest release of an app and the one file of it that fits the installed copy. <paramref name="Asset"/> is null when there is no such file, or more than one that could be it.</summary>
public sealed record FoundRelease(string Version, string? PageUrl, ReleaseAsset? Asset, byte[]? Sha512 = null);

/// <summary>Reads the web for <see cref="ReleaseFinder"/>: the check for updates answers from its cache, the update itself always asks again.</summary>
public interface IReleaseReader
{
    /// <summary>The tag of a repository's latest release, or null when it has none.</summary>
    Task<string?> LatestTagAsync(string owner, string repo, CancellationToken token);
    /// <summary>A small text, or null when it does not exist. Throws <see cref="HttpRequestException"/> when the answer says nothing.</summary>
    Task<string?> TextAsync(string url, CancellationToken token);
}
