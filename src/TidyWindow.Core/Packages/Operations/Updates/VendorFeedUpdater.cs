using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Signal, Notion, Bitwarden, Obsidian and Telegram Desktop are windowed apps with no updater program that can be run quietly (starting one only opens its window, and an Electron app installs a downloaded update when
/// it is next quit), so the update is the vendor's own: its public release feed names the setup program, which is downloaded over HTTPS and run silently only when everything checks out. Each app is one row of
/// <see cref="Products"/>: where its feed is, which program it installs, which kind of installer it uses (NSIS or Inno Setup) and the companies allowed to sign it. Before anything is downloaded the installed copy must be one
/// TidyWindow can tell for certain (one folder, per user or PC-wide) and signed by the app's company; a per-user copy is never updated while TidyWindow has administrator rights. The download has to carry a valid
/// Authenticode signature (revocation checked) of the same company that signed the installed copy and of the app's own company, match the feed's SHA-512 whenever the feed gives one (an electron-builder
/// <c>latest.yml</c> always does), and name the app in its own details. It is held open (nobody can change, replace or delete it) from the moment it is checked until the setup has finished, so what runs is exactly what
/// was checked. The app's own background programs are closed first; a window that is open is never closed here (the person may be working in it): the update stops and says so.
/// </summary>
public partial class VendorFeedUpdater(ICommandRunner runner, IUninstallHost host)
{
    // The same cap as SignedInstallerUpdate.MaxDownloadBytes, which is Windows-only and so cannot be read from here.
    private const long MaxDownloadBytes = 512L * 1024 * 1024;
    private const long MaxFeedBytes = 1024 * 1024;

    public string ProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public string ProgramFilesX86 { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public string LocalAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string AppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(20);
    public TimeSpan InstallTimeout { get; init; } = PackageService.OperationTimeout;
    /// <summary>The folder each run's own folder is made in. Replaceable in tests.</summary>
    public string TempRoot { get; init; } = Path.Combine(Path.GetTempPath(), "TidyWindow.Next", "VendorUpdates");
    public Func<string, bool> FileExists { get; init; } = File.Exists;
    /// <summary>The <c>Machine</c> field of a program's PE header (0x8664 x64, 0xAA64 ARM64, 0x014C 32-bit), or null when it cannot be read. Replaceable in tests.</summary>
    public Func<string, ushort?> ReadMachine { get; init; } = DefaultReadMachine;
    public Func<string, bool> IsLink { get; init; } = NativeUpdate.DefaultIsLink;
    /// <summary>Windows' verdict on a file's Authenticode signature (revocation checked) and who signed it. Replaceable in tests.</summary>
    public Func<string, (InstallerSignature Signature, string Signer)> Verify { get; init; } = NativeUpdate.DefaultVerify;
    /// <summary>The text a setup program's own version details give, or null when they cannot be read. Replaceable in tests.</summary>
    public Func<string, string?> Details { get; init; } = DefaultDetails;
    /// <summary>Makes the handler requests go through. Redirects are followed by this class, not the handler, so every hop can be checked. Replaceable in tests.</summary>
    public Func<HttpMessageHandler> Handler { get; init; } = () => FastFileDownloader.CreateHandler();

    private enum Setup { Nsis, Inno }
    private enum Feed { ElectronYml, GitHubRelease, BitwardenDownload }
    private enum Base { LocalPrograms, Local, Roaming, ProgramFiles }

    /// <summary>
    /// One app this class updates. <paramref name="UserFolders"/> and <paramref name="SystemFolders"/> are where it installs for this account and for the PC (the first of each is its default folder, which the setup
    /// program needs no telling about); <paramref name="Signers"/> are the companies that may sign its program and its setup; <paramref name="DetailsName"/> is what the setup's own details must name.
    /// <paramref name="Source"/> is how the newest setup is found and <paramref name="Location"/> the feed's address, or the repository (<c>owner/repo</c>) of a GitHub release.
    /// </summary>
    private sealed record Product(string Id, string Name, string Service, string Exe, (Base Root, string Folder)[] UserFolders, (Base Root, string Folder)[] SystemFolders, string SetupName, Setup Installer, string[] Signers,
        string DetailsName, Feed Source, string Location);

    private static readonly Product[] Products =
    [
        new("OpenWhisperSystems.Signal", "Signal", "Signal’s official update feed", "Signal.exe", [(Base.LocalPrograms, "signal-desktop")], [(Base.ProgramFiles, "Signal")], "Signal-Setup.exe", Setup.Nsis,
            ["Signal Messenger"], "Signal", Feed.ElectronYml, "https://updates.signal.org/desktop/latest.yml"),
        new("Notion.Notion", "Notion", "Notion’s official update feed", "Notion.exe", [(Base.LocalPrograms, "Notion")], [(Base.ProgramFiles, "Notion")], "Notion-Setup.exe", Setup.Nsis,
            ["Notion Labs"], "Notion", Feed.ElectronYml, "https://desktop-release.notion-static.com/latest.yml"),
        // Bitwarden's desktop releases share a repository with its browser, CLI and web builds, so GitHub's "latest release" is no answer; its own download address names the desktop installer.
        new("Bitwarden.Bitwarden", "Bitwarden", "Bitwarden’s official download address", "Bitwarden.exe", [(Base.LocalPrograms, "Bitwarden")], [(Base.ProgramFiles, "Bitwarden")], "Bitwarden-Setup.exe", Setup.Nsis,
            ["Bitwarden", "8bit Solutions"], "Bitwarden", Feed.BitwardenDownload, "https://vault.bitwarden.com/download/?app=desktop&platform=windows"),
        new("Obsidian.Obsidian", "Obsidian", "Obsidian’s latest GitHub release", "Obsidian.exe", [(Base.LocalPrograms, "Obsidian"), (Base.Local, "Obsidian")], [(Base.ProgramFiles, "Obsidian")], "Obsidian-Setup.exe", Setup.Nsis,
            ["Dynalist", "Obsidian"], "Obsidian", Feed.GitHubRelease, "obsidianmd/obsidian-releases"),
        new("Telegram.TelegramDesktop", "Telegram Desktop", "Telegram’s latest GitHub release", "Telegram.exe", [(Base.Roaming, "Telegram Desktop")], [(Base.ProgramFiles, "Telegram Desktop")], "Telegram-Setup.exe", Setup.Inno,
            ["Telegram FZ-LLC"], "Telegram", Feed.GitHubRelease, "telegramdesktop/tdesktop")
    ];

    private static readonly Dictionary<string, Product> ProductsById = Products.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether this WinGet package id is an app this class updates (Signal, Notion, Bitwarden, Obsidian, Telegram Desktop).</summary>
    internal static bool Handles(string id) => ProductsById.ContainsKey(id);

    private sealed record Install(Product Product, string Root, string Exe, bool PerUser, string? Directory, string Architecture, string InstalledSigner);

    internal sealed record Release(string Version, Uri Url, byte[]? Sha512);

    [GeneratedRegex(@"^Bitwarden-Installer-(?<version>\d+(?:\.\d+){1,3})\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex BitwardenSetup();

    private static string Companies(Product product) => string.Join(" or ", product.Signers);

    private static bool IsSigner(Product product, string signer) => product.Signers.Any(x => Same(signer, x));

    /// <summary>The update to run for an installed app this class knows by the app's package id, or nothing at all (no plan, no reason) for any other app. Nothing is downloaded here. Virtual so a test can stand in a plan that cannot be used.</summary>
    public virtual (NativeUpdatePlan? Plan, string? Note) Plan(ManagedPackage app, bool interactive)
    {
        if (ProductsById.GetValueOrDefault(app.UpdateId) is not { } product) return (null, null);
        var name = product.Name;
        (NativeUpdatePlan?, string?) Said(string reason) => (null, $"TidyWindow did not update {name} with {product.Service}: {reason} It used WinGet instead.");
        var (root, problem) = Locate(app, product);
        if (root is null) return Said(problem!);
        var exe = Path.Combine(root, product.Exe);

        if (PerUserOrSystem(app, root) is not { } perUser) return Said("it could not be told whether this is a per-user or a PC-wide installation.");
        // A per-user setup run elevated would install into the administrator's profile and leave the person's own copy as it was.
        if (perUser && host.IsAdministrator) return Said("it is installed for this account only, and TidyWindow is running as administrator.");

        var architecture = ReadMachine(exe) switch { 0x8664 => "x64", 0xAA64 => "arm64", 0x014C => "x86", _ => null };
        if (architecture is null) return Said("its program type could not be read.");

        if (IsLink(exe)) return Said($"{exe} is a link, and a link can be pointed at any program.");
        var (signature, signer) = Verify(exe);
        if (signature != InstallerSignature.Valid) return Said($"the installed {Path.GetFileName(exe)} {Why(signature)}.");
        if (!IsSigner(product, signer)) return Said($"the installed {Path.GetFileName(exe)} is signed by {(signer.Length > 0 ? signer : "someone else")}, not by {Companies(product)}.");

        // The setup program installs into its own default folder unless it is told otherwise; a copy somewhere else is told where (NSIS wants /D= last and unquoted, which a folder with spaces cannot be given safely).
        string? directory = null;
        if (!IsDefaultFolder(product, perUser, root))
        {
            if (root.Contains('"') || root.Contains('\0')) return Said("its folder name is not one an installer can be told about.");
            if (product.Installer == Setup.Nsis && root.Any(char.IsWhiteSpace)) return Said($"it is installed in {root}, a folder with spaces in its name, which its installer cannot be told about safely.");
            directory = root;
        }

        var install = new Install(product, root, exe, perUser, directory, architecture, signer);
        return (new NativeUpdatePlan(product.Service, "", [], false, Background: false)
        {
            InProcessMethod = "its official setup program",
            InProcess = async (progress, token) => await UpdateAsync(app, install, interactive, progress, token).ConfigureAwait(false)
        }, null);
    }

    // ---- The installed copy ----

    private string BaseFolder(Base root) => root switch
    {
        Base.LocalPrograms => Path.Combine(LocalAppData, "Programs"),
        Base.Local => LocalAppData,
        Base.Roaming => AppData,
        _ => ProgramFiles
    };

    private IEnumerable<string> StandardFolders(Product product, bool perUser) =>
        (perUser ? product.UserFolders : product.SystemFolders).Select(x => Path.Combine(BaseFolder(x.Root), x.Folder));

    private bool IsDefaultFolder(Product product, bool perUser, string root) =>
        StandardFolders(product, perUser).FirstOrDefault() is { } standard && Normalize(standard).Equals(Normalize(root), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(path.Trim());

    /// <summary>The folder the app is installed in: the one the registry names, else the only standard folder that holds it, else (per user and PC-wide both there) the one the entry's own name says. Two folders of one kind are never told apart.</summary>
    private (string? Root, string? Problem) Locate(ManagedPackage app, Product product)
    {
        var exeName = product.Exe;
        if (app.InstallLocation?.Trim().Trim('"') is { Length: > 0 } where)
            return Path.IsPathFullyQualified(where) && FileExists(Path.Combine(where, exeName)) ? (where, null) : (null, $"{exeName} was not found in {where}.");
        var users = StandardFolders(product, perUser: true).Where(x => FileExists(Path.Combine(x, exeName))).ToList();
        var systems = StandardFolders(product, perUser: false).Where(x => FileExists(Path.Combine(x, exeName))).ToList();
        if (users.Count == 0 && systems.Count == 0) return (null, $"{exeName} was not found in its standard folders.");
        if (users.Count > 1 || systems.Count > 1) return (null, "more than one copy of it is installed in the standard folders, and nothing says which one this is.");
        if (users.Count + systems.Count == 1) return (users.Count == 1 ? users[0] : systems[0], null);
        var label = app.Id + " " + app.Name;
        var (forUser, forSystem) = (label.Contains(@"ARP\User\", StringComparison.OrdinalIgnoreCase) || label.Contains("(User)", StringComparison.OrdinalIgnoreCase),
            label.Contains(@"ARP\Machine\", StringComparison.OrdinalIgnoreCase) || label.Contains("(System)", StringComparison.OrdinalIgnoreCase));
        if (forUser != forSystem) return (forUser ? users[0] : systems[0], null);
        return (null, "a per-user and a PC-wide installation are both there, and nothing says which one this is.");
    }

    /// <summary>True for a per-user installation, false for a PC-wide one, null when neither the entry's own name nor the folder says.</summary>
    private bool? PerUserOrSystem(ManagedPackage app, string root)
    {
        var label = app.Id + " " + app.Name;
        var (forUser, forSystem) = (label.Contains(@"ARP\User\", StringComparison.OrdinalIgnoreCase) || label.Contains("(User)", StringComparison.OrdinalIgnoreCase),
            label.Contains(@"ARP\Machine\", StringComparison.OrdinalIgnoreCase) || label.Contains("(System)", StringComparison.OrdinalIgnoreCase));
        if (forUser != forSystem) return forUser;
        static bool Under(string path, string parent) => parent.Length > 0 && path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (Under(root, LocalAppData) || Under(root, AppData)) return true;
        if (Under(root, ProgramFiles) || Under(root, ProgramFilesX86)) return false;
        return null;
    }

    // ---- The update ----

    private async Task<CommandResult?> UpdateAsync(ManagedPackage app, Install install, bool interactive, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        var name = install.Product.Name;
        try { return await UpdateCoreAsync(app, install, interactive, progress, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Failed(name, "the request took too long"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or System.Security.SecurityException or Win32Exception or InvalidOperationException or TimeoutException)
        {
            return Failed(name, $"something went wrong before the setup program could be run ({ex.Message.Trim()})");
        }
    }

    private static CommandResult Failed(string name, string reason) => new(-1, "", $"{name} was not updated: {reason}.");

    private async Task<CommandResult> UpdateCoreAsync(ManagedPackage app, Install install, bool interactive, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        var product = install.Product;
        var name = product.Name;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(DownloadTimeout);
        using var client = new HttpClient(Handler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TidyWindow");

        // 1. What the vendor says is the latest build.
        Say(progress, $"Asking {product.Service} for the latest {name}…");
        var (release, problem) = await ResolveAsync(client, install, timeout.Token).ConfigureAwait(false);
        if (release is null) return Failed(name, problem!);
        if (ManagedPackage.UsableVersion(app.Version) is not null && !PackageVersionComparer.IsNewer(app.Version, release.Version))
            return new CommandResult(0, $"{name} is already up to date ({app.Version}).", "") { NoUpdateOffered = true };

        // 2. Download into a folder of its own, then hold the file open so it cannot change between being checked and being run.
        var folder = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        FileStream? hold = null;
        try
        {
            Directory.CreateDirectory(folder);
            Say(progress, $"Downloading {name} {release.Version} from {release.Url.Host}…");
            var (path, downloadProblem) = await DownloadAsync(client, product, release.Url, folder, progress, timeout.Token).ConfigureAwait(false);
            if (path is null) return Failed(name, downloadProblem!);
            if (IsLink(path)) return Failed(name, "the downloaded file is a link to somewhere else");
            // Read-sharing only: nothing can write to, rename or delete the file while this handle is open, yet Windows can still read it to check it and to run it.
            hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (IsLink(path)) return Failed(name, "the downloaded file is a link to somewhere else");

            // 3. Everything that has to be true of the file while it is held.
            Say(progress, release.Sha512 is null ? "Checking the setup program’s signature…" : "Checking the setup program’s checksum and signature…");
            if (release.Sha512 is not null)
            {
                var actual = await SHA512.HashDataAsync(hold, timeout.Token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(actual, release.Sha512)) return Failed(name, "the downloaded setup program does not match the checksum the vendor’s feed gave");
            }
            var (signature, signer) = Verify(path);
            if (signature != InstallerSignature.Valid) return Failed(name, $"the downloaded setup program {Why(signature)}");
            if (signer.Trim().Length == 0) return Failed(name, "the downloaded setup program’s signer could not be read");
            if (!IsSigner(product, signer)) return Failed(name, $"the downloaded setup program is signed by {signer}, not by {Companies(product)}");
            if (!Same(signer, install.InstalledSigner)) return Failed(name, $"the downloaded setup program is signed by {signer}, but the installed {name} is signed by {install.InstalledSigner}");
            var details = Details(path);
            if (details is null) return Failed(name, "the downloaded setup program’s own details could not be read");
            if (!Names(details, product.DetailsName)) return Failed(name, $"the downloaded setup program’s own details do not name {product.DetailsName}");

            // 4. A silent setup ends the app's programs itself, and some end them by force. What runs in the background is closed here; a window is never ended, whatever it may hold unsaved.
            if (!interactive && await BlockersAsync(name, install.Root, progress, token).ConfigureAwait(false) is { } blocked) return Failed(name, blocked);

            // 5. Run exactly what was checked, still held. The shell starts it, never TidyWindow's own administrator prompt: the per-user setup asks for none, and the PC-wide one asks for it
            // in a prompt that shows the vendor as the verified publisher.
            Say(progress, $"Running {name}’s verified setup program…");
            try { return await runner.RunAsync(new CommandSpec(path, Arguments(install, interactive), InstallTimeout) { Progress = progress, MayShowInstaller = true, ShellExecute = true }, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { return new(-1, "", ex.Message); }
        }
        finally
        {
            hold?.Dispose();
            DeleteFolder(folder);
        }
    }

    /// <summary>
    /// The setup program's switches. NSIS (electron-builder) takes <c>/S</c> for silent, <c>/currentuser</c> or <c>/allusers</c> for the kind of installation and <c>/D=folder</c>, which has to come last and unquoted;
    /// an interactive run leaves out <c>/S</c> so the installer shows itself. Inno Setup takes <c>/VERYSILENT</c> (<c>/SILENT</c> when interactive), <c>/CURRENTUSER</c> or <c>/ALLUSERS</c> and <c>/DIR</c>; it closes the app's programs itself.
    /// </summary>
    internal static string[] SetupArguments(bool nsis, bool perUser, string? directory, bool interactive)
    {
        var arguments = new List<string>();
        if (nsis)
        {
            if (!interactive) arguments.Add("/S");
            arguments.Add(perUser ? "/currentuser" : "/allusers");
            if (directory is not null) arguments.Add("/D=" + directory);
        }
        else
        {
            arguments.AddRange(interactive ? ["/SILENT", "/NORESTART"] : ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS"]);
            arguments.Add(perUser ? "/CURRENTUSER" : "/ALLUSERS");
            if (directory is not null) arguments.Add("/DIR=" + directory);
        }
        return [.. arguments];
    }

    private static string[] Arguments(Install install, bool interactive) => SetupArguments(install.Product.Installer == Setup.Nsis, install.PerUser, install.Directory, interactive);

    /// <summary>Why the setup must not start yet, or null when nothing of the app is running. Background programs are closed; a window, an administrator program or a service is put to the person, and nothing is ended.</summary>
    private async Task<string?> BlockersAsync(string name, string root, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        var blockers = UninstallRecovery.Safe(() => host.InspectBlockers([root], [])) ?? RunningBlockers.None;
        if (!blockers.Any) return null;
        if (blockers.HasUserFacingOrPrivileged) return Quit(name, blockers);
        Say(progress, $"Closing {name}’s background programs…");
        var closed = await host.CloseProgramsInAsync(root, token).ConfigureAwait(false);
        var left = UninstallRecovery.Safe(() => host.InspectBlockers([root], [])) ?? RunningBlockers.None;
        return closed.StillOpen.Count > 0 || left.Any ? Quit(name, left.Any ? left : new RunningBlockers([], closed.StillOpen, [], [])) : null;
    }

    private static string Quit(string name, RunningBlockers blockers) =>
        $"{name} is running ({blockers.Describe()}). Save your work, quit {name} completely (including its icon by the clock), then update again";

    // ---- What the vendor offers ----

    private async Task<(Release? Release, string? Problem)> ResolveAsync(HttpClient client, Install install, CancellationToken token) =>
        install.Product.Source switch
        {
            Feed.ElectronYml => await ReadElectronFeedAsync(client, install.Product, token).ConfigureAwait(false),
            Feed.GitHubRelease => await ReadGitHubReleaseAsync(client, install, token).ConfigureAwait(false),
            _ => await ReadBitwardenAsync(client, install.Product, token).ConfigureAwait(false)
        };

    /// <summary>The version, setup program and SHA-512 an electron-builder <c>latest.yml</c> names. The setup must sit beside the file on the same HTTPS host.</summary>
    private async Task<(Release?, string?)> ReadElectronFeedAsync(HttpClient client, Product product, CancellationToken token)
    {
        var feed = new Uri(product.Location);
        var (text, problem) = await ReadTextAsync(client, feed, token).ConfigureAwait(false);
        if (text is null) return (null, problem);
        var release = ParseLatestYml(text, feed);
        return release is null ? (null, "the update feed gave no usable version, setup program and SHA-512 checksum") : (release, null);
    }

    /// <summary>
    /// The release GitHub's <c>/releases/latest</c> page redirects to (the page, not the API: no rate limit) and the setup program of that release, named by the repository's own convention. A release carries no checksum
    /// here, so the setup's signature, the installed copy's signer and the setup's own details have to vouch for it.
    /// </summary>
    private async Task<(Release?, string?)> ReadGitHubReleaseAsync(HttpClient client, Install install, CancellationToken token)
    {
        var product = install.Product;
        var repository = product.Location;
        var (location, problem) = await ReadRedirectAsync(client, new Uri($"https://github.com/{repository}/releases/latest"), token).ConfigureAwait(false);
        if (location is null) return (null, problem);
        if (VendorUpdateCheck.TagOf(location) is not { } tag || VendorUpdateCheck.VersionOfTag(tag) is not { } version) return (null, "GitHub did not name a release version");
        var asset = product.Id.Equals("Telegram.TelegramDesktop", StringComparison.OrdinalIgnoreCase)
            ? install.Architecture switch { "x64" => $"tsetup-x64.{version}.exe", "arm64" => $"tsetup-arm64.{version}.exe", _ => $"tsetup.{version}.exe" }
            : $"Obsidian-{version}.exe";
        return (new Release(version, new Uri($"https://github.com/{repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(asset)}"), null), null);
    }

    /// <summary>
    /// Bitwarden's own download address for the desktop app redirects to its installer (<c>Bitwarden-Installer-&lt;version&gt;.exe</c>, in a <c>desktop-v&lt;version&gt;</c> release folder). Only its redirects are read: the
    /// answer must stay on HTTPS and name that file on one of Bitwarden's or GitHub's hosts. The release folder's <c>latest.yml</c> is asked for the file's SHA-512 and used when it names that same file.
    /// </summary>
    private async Task<(Release?, string?)> ReadBitwardenAsync(HttpClient client, Product product, CancellationToken token)
    {
        var current = new Uri(product.Location);
        Uri? setup = null;
        for (var hop = 0; hop < 6 && setup is null; hop++)
        {
            var (location, problem) = await ReadRedirectAsync(client, current, token).ConfigureAwait(false);
            if (location is null) return (null, problem);
            if (BitwardenInstaller(location) is not null) setup = location;
            else if (IsBitwardenHost(location.Host)) current = location;
            else return (null, $"Bitwarden’s download address led to {location.Host}, which is neither Bitwarden’s nor GitHub’s, so it was not followed");
        }
        if (setup is null) return (null, "Bitwarden’s download address did not lead to the desktop installer");
        var version = BitwardenInstaller(setup)!;
        byte[]? hash = null;
        // The release folder's electron-builder file, when there is one, says which SHA-512 the installer has. A missing or different one only means there is no checksum to compare.
        if (setup.AbsolutePath.Contains("/desktop-v", StringComparison.OrdinalIgnoreCase))
        {
            var (text, _) = await ReadTextAsync(client, new Uri(setup, "latest.yml"), token).ConfigureAwait(false);
            if (text is not null && ParseLatestYml(text, setup) is { } listed && listed.Version == version && listed.Url.AbsolutePath.Equals(setup.AbsolutePath, StringComparison.OrdinalIgnoreCase)) hash = listed.Sha512;
        }
        return (new Release(version, setup, hash), null);
    }

    private static bool IsBitwardenHost(string host) =>
        host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || host.Equals("bitwarden.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".bitwarden.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".bitwarden.net", StringComparison.OrdinalIgnoreCase);

    /// <summary>The version a Bitwarden installer address names, or null when it is not an HTTPS address of the installer on one of Bitwarden's or GitHub's hosts.</summary>
    private static string? BitwardenInstaller(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 && IsBitwardenHost(url.Host) && BitwardenSetup().Match(Path.GetFileName(Uri.UnescapeDataString(url.AbsolutePath))) is { Success: true } match
            ? match.Groups["version"].Value : null;

    /// <summary>
    /// What an electron-builder update file (<c>latest.yml</c>) says: its top-level <c>version</c>, <c>path</c> (the setup program, resolved against <paramref name="feed"/>) and <c>sha512</c> (Base64 of the 64 bytes).
    /// Nothing else is read and it is not parsed as YAML. Null unless all three are usable and the setup is an <c>.exe</c> on the feed's own HTTPS host.
    /// </summary>
    internal static Release? ParseLatestYml(string yml, Uri feed)
    {
        var version = VendorUpdateCheck.ElectronBuilderVersion(yml);
        var path = TopLevel(yml, "path");
        var sha = TopLevel(yml, "sha512");
        if (version is null || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha)) return null;
        if (path.Contains('\\') || path.Contains("..", StringComparison.Ordinal) || path.StartsWith('/') || path.Contains("://", StringComparison.Ordinal) || path.Contains('?') || path.Contains('#') || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        var bytes = new byte[64];
        if (!Convert.TryFromBase64String(sha.Trim(), bytes, out var written) || written != 64) return null;
        if (!Uri.TryCreate(feed, path, out var url) || url.Scheme != Uri.UriSchemeHttps || !url.Host.Equals(feed.Host, StringComparison.OrdinalIgnoreCase) || url.UserInfo.Length > 0) return null;
        return new Release(version, url, bytes);
    }

    /// <summary>The value of a top-level <c>key:</c> line, without quotes or a trailing comment; null when there is none.</summary>
    internal static string? TopLevel(string yml, string key)
    {
        foreach (var raw in yml.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith(key + ":", StringComparison.Ordinal)) continue;
            var value = line[(key.Length + 1)..].Trim();
            if (value.Length > 0 && value[0] is '"' or '\'')
            {
                var end = value.IndexOf(value[0], 1);
                return end < 0 ? null : value[1..end];
            }
            if (value.IndexOf('#') is var hash and >= 0 && (hash == 0 || char.IsWhiteSpace(value[hash - 1]))) value = value[..hash];
            return value.Trim();
        }
        return null;
    }

    /// <summary>The small text of a feed, followed through HTTPS redirects one at a time.</summary>
    private static async Task<(string? Text, string? Problem)> ReadTextAsync(HttpClient client, Uri url, CancellationToken token)
    {
        var (response, problem) = await VsCodeUpdater.GetAsync(client, url, token).ConfigureAwait(false);
        if (response is null) return (null, problem);
        using (response)
        {
            if (!response.IsSuccessStatusCode) return (null, $"{url.Host} answered {(int)response.StatusCode}");
            if (response.Content.Headers.ContentLength > MaxFeedBytes) return (null, "the update feed is larger than expected");
            return (await response.Content.ReadAsStringAsync(token).ConfigureAwait(false), null);
        }
    }

    /// <summary>Where one request is redirected to (not followed): an HTTPS address, absolute or resolved against the request's own.</summary>
    private static async Task<(Uri? Location, string? Problem)> ReadRedirectAsync(HttpClient client, Uri url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if ((int)response.StatusCode is not (>= 300 and < 400) || response.Headers.Location is not { } location) return (null, $"{url.Host} answered {(int)response.StatusCode} instead of naming the latest release");
        var next = location.IsAbsoluteUri ? location : new Uri(url, location);
        if (next.Scheme != Uri.UriSchemeHttps) return (null, $"the request was redirected to an address that is not HTTPS ({next.Scheme}), so it was stopped");
        if (next.UserInfo.Length > 0) return (null, "the setup program’s address carries a user name or password, so it was not downloaded");
        return (next, null);
    }

    private static async Task<(string? Path, string? Problem)> DownloadAsync(HttpClient client, Product product, Uri url, string folder, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        // Redirects are followed by the downloader, one at a time, so none can lead off HTTPS. A big setup program comes over several connections at once.
        using var downloader = new FastFileDownloader(client) { MaxBytes = MaxDownloadBytes };
        var file = Path.Combine(folder, product.SetupName);
        var transfer = new TransferReporter(progress);
        FastDownloadResult result;
        try { result = await downloader.DownloadAsync(url, file, transfer, token).ConfigureAwait(false); }
        finally { transfer.Clear(); }
        return result.Failure switch
        {
            FastDownloadFailure.None => (file, null),
            FastDownloadFailure.NotHttps => (null, $"the request was redirected to an address that is not HTTPS ({result.Detail}), so it was stopped"),
            FastDownloadFailure.TooManyRedirects => (null, "the request was redirected too many times"),
            FastDownloadFailure.HttpStatus => (null, $"the vendor’s server answered {result.StatusCode} instead of sending the setup program"),
            FastDownloadFailure.TooLarge => (null, $"the setup program is larger than the {MaxDownloadBytes / (1024 * 1024)} MB TidyWindow allows"),
            FastDownloadFailure.Empty => (null, "the vendor’s server sent an empty file"),
            _ => (null, result.Detail ?? "the download was refused")
        };
    }

    // ---- Helpers ----

    private static bool Same(string signer, string publisher) => NativeUpdate.SamePublisher(signer, publisher);

    private static bool Names(string details, string program) => OperatingSystem.IsWindows() && InstallerTrust.Names(details, program, wholeName: false);

    internal static string Why(InstallerSignature signature) => signature switch
    {
        InstallerSignature.Unsigned => "is not signed",
        InstallerSignature.Revoked => "was signed with a certificate that has since been revoked",
        InstallerSignature.Unchecked => "has a signing certificate that could not be checked for revocation (this PC may be offline)",
        InstallerSignature.Invalid => "has a signature Windows does not accept",
        InstallerSignature.Valid => "is signed",
        _ => "could not have its signature checked"
    };

    private static void DeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A leftover in the temporary folder harms nothing. */ }
    }

    private static void Say(IProgress<CommandOutput>? progress, string text)
    {
        try { progress?.Report(new(text, CommandOutputKind.Notice)); }
        catch { /* A display failure must not stop the update. */ }
    }

    internal static ushort? DefaultReadMachine(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D) return null;
            stream.Position = 0x3C;
            var header = reader.ReadInt32();
            if (header < 0 || header > stream.Length - 6) return null;
            stream.Position = header;
            return reader.ReadUInt32() == 0x00004550 ? reader.ReadUInt16() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The setup program's own product, description, name and company: not its file name, which is TidyWindow's own and would name the app whatever it holds.</summary>
    internal static string? DefaultDetails(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.Join(' ', info.ProductName, info.FileDescription, info.InternalName, info.OriginalFilename, info.CompanyName);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }
}
