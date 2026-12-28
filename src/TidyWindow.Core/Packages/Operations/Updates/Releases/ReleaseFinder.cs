using System.Collections.Concurrent;

namespace TidyWindow.Next.Core;

/// <summary>The installed copy a release would replace: its folder, its main program, how it was installed, for which processor and for whom.</summary>
/// <param name="PerUser">Installed for this account only; null when neither its id nor its folder says.</param>
public sealed record InstalledCopyDetails(string Folder, string Program, InstalledForm Form, string Architecture, bool? PerUser);

/// <summary>
/// Finds where an app that no package manager keeps current publishes its releases, and which file of the newest one fits the installed copy. The place is taken only from what vouches for it: the person, the update address inside the
/// app itself (<see cref="ElectronUpdateFeed"/>), or the GitHub repository the app's installer wrote into Windows' list. Nothing is searched for and nothing is guessed from a name. Used by the check for updates
/// (<see cref="VendorUpdateCheck"/>) and again, from scratch, by the update itself (<see cref="ReleaseUpdater"/>).
/// </summary>
public sealed class ReleaseFinder(UpdateChoices choices)
{
    public Func<string, bool> FileExists { get; init; } = File.Exists;
    public Func<string, string?> ReadText { get; init; } = DefaultReadText;
    /// <summary>The <c>Machine</c> field of a program's PE header, or null. Replaceable in tests.</summary>
    public Func<string, ushort?> ReadMachine { get; init; } = VendorFeedUpdater.DefaultReadMachine;
    public Func<string, InstallerEngine> Sniff { get; init; } = InstallerSniffer.Read;
    /// <summary>The main program of a folder for an app of this name, or null. Replaceable in tests.</summary>
    public Func<string, string, string?> FindProgram { get; init; } = AppBinaryClassifier.FindApplication;
    /// <summary>The programs directly inside a folder. Replaceable in tests.</summary>
    public Func<string, IEnumerable<string>> Programs { get; init; } = NativeUpdate.DefaultFiles;
    public Func<string, (InstallerSignature Signature, string Signer)> Verify { get; init; } = NativeUpdate.DefaultVerify;
    /// <summary>Whether Windows Installer has a product for the whole PC (true) or this account (false), or null. Replaceable in tests.</summary>
    public Func<string, bool?> MsiPerMachine { get; init; } = code => OperatingSystem.IsWindows() ? MsiInstallLocator.IsPerMachine(code) : null;
    public string LocalAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string UserProfile { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string ProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public string ProgramFilesX86 { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    /// <summary>TidyWindow's own folder: it has an updater of its own and cannot replace itself from here.</summary>
    public string OwnFolder { get; init; } = AppContext.BaseDirectory;

    public UpdateChoices Choices => choices;

    /// <summary>Whether an app can have a release source at all: something Windows lists or a portable app, that no updater, launcher, environment or store of its own keeps current.</summary>
    public static bool CanHaveSource(ManagedPackage app) =>
        app.Manager == ManagerKind.Winget && !app.Held && app.Origin != AppOrigin.StoreApp && !app.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase)
        && !app.HasNativeUpdater && SelfManagedEnvironments.Find(app) is null && LauncherGames.UpdatedBy(app.Id, app.Publisher, app.InstallLocation, app.UninstallString) is null;

    /// <summary>Where the app's releases are: what the person said, else the feed inside the app, else the repository its Windows entry links to. Null when none of them says.</summary>
    public ReleaseSource? SourceOf(ManagedPackage app)
    {
        if (!CanHaveSource(app)) return null;
        if (choices.Find(app)?.Repository is { } named && VendorUpdateCheck.Repository("https://github.com/" + named) is { } chosen) return new(ReleaseSourceKind.GitHub, chosen.Owner + "/" + chosen.Repo);
        if (FolderOf(app) is { } folder && Path.Combine(folder, "resources", "app-update.yml") is var config && FileExists(config) && ReadText(config) is { } yml
            && ElectronUpdateFeed.ParseConfig(yml, app.Version) is { } feed) return feed;
        // A portable package WinGet unpacked itself is removed by WinGet's own command: only WinGet can replace it without losing track of it.
        if (app.Origin == AppOrigin.Package && WindowsInstalledApps.UninstallExecutable(app.UninstallString) is null && app.UninstallString?.Contains("msiexec", StringComparison.OrdinalIgnoreCase) != true) return null;
        return VendorUpdateCheck.Repository(app.UpdateUrl) is { } linked ? new(ReleaseSourceKind.GitHub, linked.Owner + "/" + linked.Repo) : null;
    }

    private static string? FolderOf(ManagedPackage app) =>
        app.InstallLocation?.Trim().Trim('"') is { Length: > 3 } where && Path.IsPathFullyQualified(where) ? Path.TrimEndingDirectorySeparator(where) : null;

    /// <summary>What is known about the installed copy, or null when its program cannot be told: nothing can then be compared with a download.</summary>
    public InstalledCopyDetails? Describe(ManagedPackage app)
    {
        if (FolderOf(app) is not { } folder || Inside(OwnFolder, folder)) return null;
        var program = app.Origin == AppOrigin.Portable
            // The portable scan names each app after its program, so the program is found again exactly, not guessed.
            ? Programs(folder).FirstOrDefault(x => new PortableApp(app.Name, "", null, x, folder).Id.Equals(app.Id, StringComparison.OrdinalIgnoreCase))
            : IconProgram(app.DisplayIcon, folder) ?? FindProgram(folder, UpdateChoices.PlainName(app.Name)) ?? FindProgram(Path.Combine(folder, "bin"), UpdateChoices.PlainName(app.Name));
        if (program is null) return null;
        var architecture = ReadMachine(program) switch { 0x8664 => "x64", 0xAA64 => "arm64", 0x014C => "x86", _ => null };
        if (architecture is null) return null;
        var form = FormOf(app, folder);
        // Only Windows Installer itself knows which way it installed a package that supports both.
        var perUser = form != InstalledForm.Msi ? PerUser(app, folder) : app.ProductCode is { Length: > 0 } code && MsiPerMachine(code) is { } machine ? !machine : null;
        return new(folder, program, form, architecture, perUser);
    }

    private string? IconProgram(string? icon, string folder)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        var path = icon.Trim().Trim('"');
        if (path.LastIndexOf(',') is > 1 and var comma && int.TryParse(path[(comma + 1)..], out _)) path = path[..comma].Trim('"');
        try
        {
            path = Path.GetFullPath(path);
            return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && Inside(path, folder) && !AppBinaryClassifier.IsAuxiliaryExecutable(path) && FileExists(path) ? path : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    internal static bool Inside(string path, string folder) =>
        folder.Length > 0 && (Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar).StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Ids(ManagedPackage app) => [app.Id, .. app.MergedIds ?? []];

    private InstalledForm FormOf(ManagedPackage app, string folder)
    {
        if (app.Origin == AppOrigin.Portable) return InstalledForm.Portable;
        var command = app.UninstallString ?? "";
        if (command.Contains("msiexec", StringComparison.OrdinalIgnoreCase)) return InstalledForm.Msi;
        if (WindowsInstalledApps.UninstallExecutable(command) is not { } uninstaller) return InstalledForm.Unknown;
        return Sniff(uninstaller) switch
        {
            InstallerEngine.Inno => InstalledForm.Inno,
            InstallerEngine.Burn => InstalledForm.Burn,
            // electron-builder's NSIS setups remember their folder and scope by themselves; any other NSIS setup has to be told.
            InstallerEngine.Nsis => FileExists(Path.Combine(folder, "resources", "app-update.yml")) || FileExists(Path.Combine(folder, "resources", "app.asar")) ? InstalledForm.Electron : InstalledForm.Nsis,
            // The uninstaller itself says nothing, but only Inno Setup names its keys this way.
            _ => Ids(app).Any(x => x.EndsWith("_is1", StringComparison.OrdinalIgnoreCase)) ? InstalledForm.Inno : InstalledForm.Unknown
        };
    }

    private bool? PerUser(ManagedPackage app, string folder)
    {
        var (user, machine) = (Ids(app).Any(x => x.StartsWith(@"ARP\User\", StringComparison.OrdinalIgnoreCase)), Ids(app).Any(x => x.StartsWith(@"ARP\Machine\", StringComparison.OrdinalIgnoreCase)));
        if (user != machine) return user;
        return Inside(folder, LocalAppData) || Inside(folder, UserProfile) ? true : Inside(folder, ProgramFiles) || Inside(folder, ProgramFilesX86) ? false : null;
    }

    // ---- The signature of the installed copy ----

    private readonly ConcurrentDictionary<string, (InstallerSignature Signature, string Signer)> signatures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Windows' verdict on the installed program. Checking one can take a tenth of a second, so it is remembered until the file changes.</summary>
    public (InstallerSignature Signature, string Signer) SignatureOf(string program)
    {
        var key = Stamp(program);
        return signatures.GetOrAdd(key, _ => Verify(program));
    }

    private static string Stamp(string program)
    {
        try { var file = new FileInfo(program); return $"{program}|{file.LastWriteTimeUtc.Ticks}|{(file.Exists ? file.Length : 0)}"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return program; }
    }

    // ---- The newest release ----

    /// <summary>The newest release of <paramref name="source"/> when it is newer than <paramref name="app"/>, with the file that fits the installed copy. Null when nothing newer is offered to this PC.</summary>
    /// <param name="describe">The installed copy (<see cref="Describe"/>), asked for only once something newer exists; without one the release is found but no file of it is chosen.</param>
    public async Task<FoundRelease?> FindAsync(ManagedPackage app, ReleaseSource source, Func<InstalledCopyDetails?> describe, IReleaseReader reader, CancellationToken token)
    {
        if (source.Kind == ReleaseSourceKind.ElectronFeed)
        {
            var file = new Uri(new Uri(source.Location), source.Channel + ".yml");
            return await reader.TextAsync(file.AbsoluteUri, token).ConfigureAwait(false) is { } feed ? FromFeed(app, feed, file, describe, null) : null;
        }
        var (owner, repo) = source.Repository;
        // A pre-release channel is not what GitHub calls the latest release: its newest tag is in the repository's list of releases.
        var tag = source.Kind == ReleaseSourceKind.ElectronGitHub && source.Channel != "latest"
            ? await reader.TextAsync(GitHubReleasePages.FeedUrl(owner, repo), token).ConfigureAwait(false) is { } atom ? GitHubReleasePages.NewestTag(atom, source.Channel) : null
            : await reader.LatestTagAsync(owner, repo, token).ConfigureAwait(false);
        if (tag is null || VendorUpdateCheck.VersionOfTag(tag) is not { } version || !PackageVersionComparer.IsPlausibleUpdate(app.Version, version)) return null;
        var page = GitHubReleasePages.PageUrl(owner, repo, tag);
        // A release published by hand can lack the update file. Its setup is then chosen from the list of files, which GitHub keeps a checksum of.
        if (source.Kind == ReleaseSourceKind.ElectronGitHub && GitHubReleasePages.DownloadUrl(owner, repo, tag, source.Channel + ".yml") is var update
            && await reader.TextAsync(update.AbsoluteUri, token).ConfigureAwait(false) is { } yml) return FromFeed(app, yml, update, describe, page);
        if (describe() is not { } copy || copy.Form == InstalledForm.Unknown) return new(version, page, null);
        var assets = await AssetsAsync(owner, repo, tag, reader, token).ConfigureAwait(false);
        return new(version, page, ReleaseAssetPicker.Pick(assets, copy.Form, copy.Architecture, [UpdateChoices.PlainName(app.Name), Path.GetFileNameWithoutExtension(copy.Program)], copy.PerUser));
    }

    private static async Task<IReadOnlyList<ReleaseAsset>> AssetsAsync(string owner, string repo, string tag, IReleaseReader reader, CancellationToken token)
    {
        try
        {
            if (await reader.TextAsync(GitHubReleasePages.AssetsUrl(owner, repo, tag), token).ConfigureAwait(false) is { } html && GitHubReleasePages.ParseAssets(html) is { Count: > 0 } listed) return listed;
        }
        catch (HttpRequestException) { /* The page could not be read: the API is asked instead. */ }
        try { return await reader.TextAsync(GitHubReleasePages.ApiUrl(owner, repo, tag), token).ConfigureAwait(false) is { } json ? GitHubReleasePages.ParseApiAssets(json) : []; }
        catch (HttpRequestException) { return []; }
    }

    /// <param name="page">The GitHub release the update file belongs to, or null for a feed of the vendor's own.</param>
    private static FoundRelease? FromFeed(ManagedPackage app, string yml, Uri file, Func<InstalledCopyDetails?> describe, string? page)
    {
        // The version alone decides whether there is anything to look at the installed copy for.
        if (!PackageVersionComparer.IsPlausibleUpdate(app.Version, VendorUpdateCheck.ElectronBuilderVersion(yml))) return null;
        var copy = describe();
        if (ElectronUpdateFeed.ParseUpdate(yml, file, copy?.Architecture ?? "x64", gitHub: page is not null) is not { RolledOut: true } update) return null;
        // The feed's setup is an NSIS one; a copy put here some other way (an MSI, a portable folder) is not what it updates.
        return new(update.Version, page, copy?.Form == InstalledForm.Electron ? new(Path.GetFileName(Uri.UnescapeDataString(update.Url.AbsolutePath)), update.Url) : null, update.Sha512);
    }

    private static string? DefaultReadText(string path)
    {
        try { return new FileInfo(path).Length <= 64 * 1024 ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>Reads release pages straight from the web, with nothing kept: what the update itself and the "where does this app come from" dialog use.</summary>
public sealed class LiveReleaseReader : IReleaseReader, IDisposable
{
    internal const long MaxBytes = 4L * 1024 * 1024;
    private readonly HttpClient client;

    public LiveReleaseReader(HttpMessageHandler? handler = null)
    {
        client = new(handler ?? new SocketsHttpHandler { ConnectCallback = RacingConnect.ConnectAsync, AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TidyWindow");
    }

    public Task<string?> LatestTagAsync(string owner, string repo, CancellationToken token) => LatestTagAsync(client, owner, repo, token);
    public Task<string?> TextAsync(string url, CancellationToken token) => TextAsync(client, url, token);

    /// <summary>
    /// The tag of a repository's latest release, read from the redirect of <c>/releases/latest</c> (GitHub sends it to <c>/releases/tag/&lt;tag&gt;</c>; a repository without releases gets no such redirect). A repository that was
    /// renamed is redirected to its new name first, which is followed. Null for no release. Throws when the answer says nothing (rate limit, server error).
    /// </summary>
    internal static async Task<string?> LatestTagAsync(HttpClient client, string owner, string repo, CancellationToken token)
    {
        var url = new Uri($"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/latest");
        for (var hop = 0; hop < 3; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status == 404) return null;
            if (status is not (301 or 302 or 303 or 307 or 308)) throw new HttpRequestException($"GitHub answered {status}");
            if (VendorUpdateCheck.TagOf(response.Headers.Location) is { } tag) return tag;
            if (response.Headers.Location is not { } location) return null;
            var next = location.IsAbsoluteUri ? location : new Uri(url, location);
            if (next.Scheme != Uri.UriSchemeHttps || !next.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || !next.AbsolutePath.EndsWith("/releases/latest", StringComparison.OrdinalIgnoreCase) || next == url) return null;
            url = next;
        }
        return null;
    }

    /// <summary>A small text, followed through HTTPS redirects one at a time. Null for 404.</summary>
    internal static async Task<string?> TextAsync(HttpClient client, string url, CancellationToken token)
    {
        var (response, problem) = await VsCodeUpdater.GetAsync(client, new Uri(url), token).ConfigureAwait(false);
        if (response is null) throw new HttpRequestException(problem);
        using (response)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"{new Uri(url).Host} answered {(int)response.StatusCode}");
            if (response.Content.Headers.ContentLength > MaxBytes) throw new HttpRequestException($"{new Uri(url).Host} sent more than expected");
            await response.Content.LoadIntoBufferAsync(MaxBytes, token).ConfigureAwait(false);
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
    }

    public void Dispose() => client.Dispose();
}
