namespace TidyWindow.Next.Core;

/// <param name="Markdown">The notes themselves, or null when only a page is known.</param>
/// <param name="PageUrl">Where they are published, always an HTTPS address, or null.</param>
public sealed record ReleaseNotes(string? Markdown, string? PageUrl);

/// <summary>
/// What changed in the version an app is offered: the GitHub release's own notes, or the ones in WinGet's manifest of exactly that version. Asked only when the person opens them, never while updates are checked. What it finds is text
/// written by whoever published the app: it is shown, and nothing in it is acted on.
/// </summary>
public sealed class ReleaseNotesLookup(IReleaseReader reader)
{
    private const int MaxLength = 60_000;

    /// <summary>Whether there is somewhere to look, without looking.</summary>
    public static bool Has(ManagedPackage app) => Release(app) is not null || Manifest(app) is not null;

    private static (string Owner, string Repo, string Tag)? Release(ManagedPackage app) => app.HasExternalUpdate ? Release(app.ExternalReleaseUrl) : null;

    private static (string Owner, string Repo, string Tag)? Release(string? page) =>
        VendorUpdateCheck.Repository(page) is { } repository && Uri.TryCreate(page, UriKind.Absolute, out var url) && VendorUpdateCheck.TagOf(url) is { } tag ? (repository.Owner, repository.Repo, tag) : null;

    /// <summary>The manifest of the offered version: WinGet's own, so only for an update WinGet lists.</summary>
    private static string? Manifest(ManagedPackage app) =>
        app.Manager == ManagerKind.Winget && !app.Held && ManagedPackage.UsableVersion(app.AvailableVersion) is { } version && WingetWebsiteLookup.IsCommunityId(app.UpdateId)
            ? WingetWebsiteLookup.ManifestUrls(app.UpdateId, version).Locale : null;

    /// <summary>The notes of the offered version, or null when none were found. Throws <see cref="HttpRequestException"/> when nothing could be reached.</summary>
    public async Task<ReleaseNotes?> FindAsync(ManagedPackage app, CancellationToken token)
    {
        if (Release(app) is { } release) return new(await GitHubNotesAsync(release, token).ConfigureAwait(false), app.ExternalLink);
        if (Manifest(app) is not { } manifest || await reader.TextAsync(manifest, token).ConfigureAwait(false) is not { } yaml) return null;
        var page = WebAddress.Http(WingetWebsiteLookup.ValueOf(yaml, "ReleaseNotesUrl"));
        var notes = Block(yaml, "ReleaseNotes");
        // Many manifests only link to the GitHub release, where the notes are.
        if (notes is null && Release(page) is { } linked) notes = await GitHubNotesAsync(linked, token).ConfigureAwait(false);
        return notes is null && page is null ? null : new(notes, page);
    }

    private async Task<string?> GitHubNotesAsync((string Owner, string Repo, string Tag) release, CancellationToken token)
    {
        // Without the notes there is still the page to open, so a rate limit is not an error.
        try { return await reader.TextAsync(GitHubReleasePages.ApiUrl(release.Owner, release.Repo, release.Tag), token).ConfigureAwait(false) is { } json ? Cut(GitHubReleasePages.ParseApiNotes(json)) : null; }
        catch (HttpRequestException) { return null; }
    }

    private static string? Cut(string? text) => text is { Length: > MaxLength } ? text[..MaxLength] + "\n\n…" : text;

    /// <summary>The value of a top-level key that is written as a block (<c>Key: |-</c> and the indented lines under it), or as one plain line.</summary>
    internal static string? Block(string yaml, string key)
    {
        var lines = yaml.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, x => x.StartsWith(key + ":", StringComparison.Ordinal));
        if (start < 0) return null;
        var head = lines[start][(key.Length + 1)..].Trim();
        if (head.Length > 0 && head[0] is not ('|' or '>')) return Cut(WingetWebsiteLookup.ValueOf(yaml, key));
        var body = lines.Skip(start + 1).TakeWhile(x => x.Length == 0 || char.IsWhiteSpace(x[0])).ToArray();
        var indent = body.Where(x => x.Trim().Length > 0).Select(x => x.Length - x.TrimStart().Length).DefaultIfEmpty(0).Min();
        var text = string.Join('\n', body.Select(x => x.Length > indent ? x[indent..].TrimEnd() : "")).Trim();
        return text.Length > 0 ? Cut(text) : null;
    }
}
