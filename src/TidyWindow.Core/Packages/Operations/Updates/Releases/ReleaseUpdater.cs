using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <param name="Result">What the installer returned, or null when nothing was run.</param>
/// <param name="Refusal">Why nothing was run or replaced, in words that finish the sentence "X was not updated: …".</param>
/// <param name="Trail">What was done, in order, as sentences a person can read.</param>
public sealed record ReleaseUpdateResult(CommandResult? Result, string? Refusal, IReadOnlyList<string> Trail);

/// <summary>
/// Installs an app's newest release from where the app itself is published (<see cref="ReleaseFinder"/>): a GitHub release, or the update feed inside an Electron app. Nothing that was found when updates were checked is trusted; the source
/// and the release are looked up again. What has to be true before anything runs:
/// <list type="bullet">
/// <item>The download matches the checksum published beside it (GitHub's own SHA-256, or the feed's SHA-512), over HTTPS all the way.</item>
/// <item>When the installed copy is signed, the download carries a valid signature (revocation checked) of the same company. An unsigned download never replaces a signed app.</item>
/// <item>When the installed copy is not signed, nobody but the project can vouch for the file: it is only run after the person said they trust that source, and only with a checksum.</item>
/// <item>The file is the same kind of installer as the one that installed the app (and, for Windows Installer, the same product line), read from its own bytes, so a second copy is never put beside the first.</item>
/// </list>
/// The file is held open (nobody can change, replace or delete it) from the moment it is checked until its setup has finished. A portable app has its files replaced instead, with the old ones put back if anything goes wrong.
/// </summary>
public sealed partial class ReleaseUpdater(ReleaseFinder finder, ICommandRunner runner, IUninstallHost host, IExecutableLocator locator)
{
    private const long MaxDownloadBytes = 2L * 1024 * 1024 * 1024;

    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan InstallTimeout { get; init; } = PackageService.OperationTimeout;
    /// <summary>The folder each run's own folder is made in. Replaceable in tests.</summary>
    public string TempRoot { get; init; } = Path.Combine(Path.GetTempPath(), "TidyWindow.Next", "Releases");
    /// <summary>Makes the handler requests go through. Redirects are followed here, not by the handler, so every hop can be checked. Replaceable in tests.</summary>
    public Func<HttpMessageHandler> Handler { get; init; } = () => FastFileDownloader.CreateHandler();
    /// <summary>The text a setup program's own version details give, or null when they cannot be read. Replaceable in tests.</summary>
    public Func<string, string?> Details { get; init; } = VendorFeedUpdater.DefaultDetails;
    /// <summary>A Windows Installer package's <c>UpgradeCode</c>, and why it must not be used, if anything. Replaceable in tests.</summary>
    public Func<string, (string? UpgradeCode, string? Problem)> ReadMsi { get; init; } = DefaultReadMsi;
    /// <summary>The upgrade code Windows keeps for an installed product code. Replaceable in tests.</summary>
    public Func<string, string?> UpgradeCodeOf { get; init; } = code => OperatingSystem.IsWindows() ? WindowsInstalledApps.UpgradeCodeOf(code) : null;

    public ReleaseFinder Finder => finder;

    /// <summary>Gets what runs from the app's folder out of the way, or says why it could not (<see cref="UpdateRecovery.MakeRoomAsync"/>).</summary>
    public delegate Task<string?> MakeRoom(ManagedPackage app, string folder, List<string> trail, IProgress<CommandOutput>? progress, CancellationToken token);

    public async Task<ReleaseUpdateResult> RunAsync(ManagedPackage app, bool interactive, MakeRoom? makeRoom, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        var trail = new List<string>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(DownloadTimeout);
        try { return await RunCoreAsync(app, interactive, makeRoom, trail, progress, timeout.Token, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(null, "the download took too long", trail); }
        catch (PortableReplaceException ex)
        {
            return new(null, $"its files could not be replaced ({ex.Message.TrimEnd('.')}). " + (ex.Backup is null ? "The old version was put back" : $"Some of the old version could not be put back; its files are kept in {ex.Backup}"), trail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or System.Security.SecurityException or Win32Exception or InvalidOperationException or TimeoutException)
        {
            return new(null, $"something went wrong before anything was changed ({ex.Message.Trim().TrimEnd('.')})", trail);
        }
    }

    private async Task<ReleaseUpdateResult> RunCoreAsync(ManagedPackage app, bool interactive, MakeRoom? makeRoom, List<string> trail, IProgress<CommandOutput>? progress, CancellationToken download, CancellationToken token)
    {
        ReleaseUpdateResult Refused(string reason) => new(null, reason, trail);

        // 1. The installed copy and where its releases come from, both read again now.
        if (finder.SourceOf(app) is not { } source) return Refused("nothing on this PC says where its releases are published");
        if (finder.Describe(app) is not { } copy) return Refused("its installed program could not be found, so there is nothing to compare a download with");
        if (copy.Form == InstalledForm.Unknown) return Refused("TidyWindow could not tell how it was installed, so it would not know which file replaces it");
        if (copy.Form == InstalledForm.Msi && copy.PerUser is null) return Refused("Windows Installer does not say whether it is installed for this account or for the whole PC, and guessing could add a second copy");
        // A per-user setup run elevated would install into the administrator's profile and leave the person's own copy as it was.
        if (copy.PerUser != false && host.IsAdministrator) return Refused("it is installed for this account only, and TidyWindow is running as administrator");
        if (copy.Form == InstalledForm.Portable && SharedFolder(copy.Folder)) return Refused($"it runs from {copy.Folder}, which is not a folder of its own");
        var (installed, owner) = finder.SignatureOf(copy.Program);
        var signed = installed == InstallerSignature.Valid && owner.Trim().Length > 0;
        if (!signed && installed != InstallerSignature.Unsigned) return Refused($"the installed {Path.GetFileName(copy.Program)} {VendorFeedUpdater.Why(installed)}, so there is no publisher to compare the download with");
        if (!signed && !finder.Choices.IsApproved(app, source.Key)) return Refused($"it is not signed, and you have not yet said that you trust {source.Display}");

        // 2. The newest release, and the one file of it that fits this copy.
        using var client = new HttpClient(Handler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TidyWindow");
        Say(progress, $"Asking {source.Display} for the latest {app.Name}…");
        var release = await finder.FindAsync(app, source, () => copy, new ClientReader(client), download).ConfigureAwait(false);
        if (release is null) return new(new CommandResult(0, $"{app.Name} is already up to date ({app.Version}).", "") { NoUpdateOffered = true }, null, trail);
        if (release.Asset is not { } asset) return Refused($"version {release.Version} has no file that clearly fits the installed copy. Download it from {release.PageUrl ?? source.Display}");
        if (release.Sha512 is null && asset.Sha256 is null && !signed) return Refused($"{source.Display} gives no checksum for {asset.Name}, and an unsigned download without one cannot be checked at all");

        var folder = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        FileStream? hold = null;
        try
        {
            Directory.CreateDirectory(folder);
            // 3. Download into a folder of its own, then hold the file open so it cannot change between being checked and being used.
            Say(progress, $"Downloading {app.Name} {release.Version} from {asset.Url.Host}…");
            var (path, downloadProblem) = await DownloadAsync(client, asset, folder, progress, download).ConfigureAwait(false);
            if (path is null) return Refused(downloadProblem!);
            if (NativeUpdate.DefaultIsLink(path)) return Refused("the downloaded file is a link to somewhere else");
            // Read-sharing only: nothing can write to, rename or delete the file while this handle is open, yet Windows can still read it to check it and to run it.
            hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (NativeUpdate.DefaultIsLink(path)) return Refused("the downloaded file is a link to somewhere else");
            trail.Add($"Downloaded {asset.Name} ({release.Version}) from {source.Display}.");

            // 4. Everything that has to be true of the file while it is held.
            Say(progress, "Checking the download…");
            if (await ChecksumProblemAsync(hold, release, asset, download).ConfigureAwait(false) is { } mismatch) return Refused(mismatch);
            if (release.Sha512 is not null || asset.Sha256 is not null) trail.Add("Its checksum matches the published one.");
            var engine = finder.Sniff(path);
            if (Fits(copy.Form, engine, asset.Name) is { } wrong) return Refused(wrong);

            string program = path;
            if (engine == InstallerEngine.Zip)
            {
                var unpacked = Path.Combine(folder, "unpacked");
                Directory.CreateDirectory(unpacked);
                if (PortableReplacer.Extract(path, unpacked, download) is { } bad) return Refused(bad);
                if (PortableReplacer.FindRoot(unpacked, Path.GetFileName(copy.Program)) is not { } root) return Refused($"{asset.Name} does not hold one {Path.GetFileName(copy.Program)}");
                program = Path.Combine(root, Path.GetFileName(copy.Program));
            }
            if (SignatureProblem(program, signed ? owner : null, app.Name) is { } untrusted) return Refused(untrusted);
            trail.Add(signed ? $"It is signed by {owner}, like the installed copy." : $"It is not signed; you said you trust {source.Display}.");
            if (copy.Form == InstalledForm.Msi)
            {
                if (MsiProblem(app, path) is { } other) return Refused(other);
            }
            // The feed inside the app names its own setup. A repository can publish several products, so its file has to name this one.
            else if (source.Kind == ReleaseSourceKind.GitHub && copy.Form != InstalledForm.Portable && !NamesApp(app, copy, path, asset.Name)) return Refused($"{asset.Name} does not name {app.Name}");
            if (copy.Form == InstalledForm.Portable && finder.ReadMachine(program) != finder.ReadMachine(copy.Program)) return Refused($"{asset.Name} is built for another kind of processor");

            // 5. Nothing of the app may run while its files are replaced. A window is never ended without the person saying so.
            if (await (makeRoom ?? CloseBackgroundAsync)(app, copy.Folder, trail, progress, token).ConfigureAwait(false) is { } blocked) return Refused(blocked);

            // 6. Use exactly what was checked, still held.
            if (copy.Form == InstalledForm.Portable) return new(ReplacePortable(app, copy, engine, program, folder, release.Version, trail, progress), null, trail);
            return await InstallAsync(app, copy, path, interactive, trail, progress, token).ConfigureAwait(false);
        }
        finally
        {
            hold?.Dispose();
            DeleteFolder(folder);
        }
    }

    // ---- The download ----

    private sealed class ClientReader(HttpClient client) : IReleaseReader
    {
        public Task<string?> LatestTagAsync(string owner, string repo, CancellationToken token) => LiveReleaseReader.LatestTagAsync(client, owner, repo, token);
        public Task<string?> TextAsync(string url, CancellationToken token) => LiveReleaseReader.TextAsync(client, url, token);
    }

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeCharacters();

    private static async Task<(string? Path, string? Problem)> DownloadAsync(HttpClient client, ReleaseAsset asset, string folder, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        using var downloader = new FastFileDownloader(client) { MaxBytes = MaxDownloadBytes };
        // The prefix keeps a reserved name (con.exe) or a leading dot from meaning anything to Windows.
        var stem = UnsafeCharacters().Replace(Path.GetFileNameWithoutExtension(asset.Name), "-");
        var file = Path.Combine(folder, "release-" + stem[..Math.Min(stem.Length, 80)] + Path.GetExtension(asset.Name).ToLowerInvariant());
        var transfer = new TransferReporter(progress);
        FastDownloadResult result;
        try { result = await downloader.DownloadAsync(asset.Url, file, transfer, token).ConfigureAwait(false); }
        finally { transfer.Clear(); }
        return result.Failure switch
        {
            FastDownloadFailure.None => (file, null),
            FastDownloadFailure.NotHttps => (null, $"the download was redirected to an address that is not HTTPS ({result.Detail}), so it was stopped"),
            FastDownloadFailure.TooManyRedirects => (null, "the download was redirected too many times"),
            FastDownloadFailure.HttpStatus => (null, $"{asset.Url.Host} answered {result.StatusCode} instead of sending the file"),
            FastDownloadFailure.TooLarge => (null, $"the file is larger than the {MaxDownloadBytes / (1024 * 1024)} MB TidyWindow allows"),
            FastDownloadFailure.Empty => (null, $"{asset.Url.Host} sent an empty file"),
            _ => (null, result.Detail ?? "the download was refused")
        };
    }

    // ---- What has to be true of it ----

    private static async Task<string?> ChecksumProblemAsync(FileStream file, FoundRelease release, ReleaseAsset asset, CancellationToken token)
    {
        if (release.Sha512 is { } wanted)
        {
            file.Position = 0;
            if (!CryptographicOperations.FixedTimeEquals(await SHA512.HashDataAsync(file, token).ConfigureAwait(false), wanted)) return "the download does not match the checksum its update feed gives";
        }
        if (asset.Sha256 is { } digest)
        {
            file.Position = 0;
            if (!CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(file, token).ConfigureAwait(false), Convert.FromHexString(digest))) return "the download does not match the checksum GitHub gives for it";
        }
        return null;
    }

    private static string? Fits(InstalledForm form, InstallerEngine engine, string name)
    {
        var right = form switch
        {
            InstalledForm.Inno => engine == InstallerEngine.Inno, InstalledForm.Nsis or InstalledForm.Electron => engine == InstallerEngine.Nsis, InstalledForm.Burn => engine == InstallerEngine.Burn, InstalledForm.Msi => engine == InstallerEngine.Msi,
            // A bare program is fine; a setup under a portable name is not.
            InstalledForm.Portable => name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? engine == InstallerEngine.Zip : engine == InstallerEngine.Unknown,
            _ => false
        };
        return right ? null : $"{name} is not the same kind of installer as the one that installed it, and running it could add a second copy";
    }

    /// <param name="owner">Who signed the installed copy, or null when it is not signed.</param>
    private string? SignatureProblem(string file, string? owner, string name)
    {
        var (signature, signer) = finder.Verify(file);
        if (owner is null) return signature is InstallerSignature.Unsigned or InstallerSignature.Valid ? null : $"the download {VendorFeedUpdater.Why(signature)}";
        if (signature != InstallerSignature.Valid) return $"the installed {name} is signed by {owner}, but the download {VendorFeedUpdater.Why(signature)}";
        if (signer.Trim().Length == 0) return "the download’s signer could not be read";
        return NativeUpdate.SamePublisher(signer, owner) ? null : $"the download is signed by {signer}, but the installed {name} is signed by {owner}";
    }

    private bool NamesApp(ManagedPackage app, InstalledCopyDetails copy, string path, string assetName)
    {
        // A setup program without details of its own is named by the project's file name instead.
        var text = Details(path) is { } details && details.Trim().Length > 0 ? details : assetName;
        return OperatingSystem.IsWindows() && (InstallerTrust.Names(text, UpdateChoices.PlainName(app.Name), wholeName: false) || InstallerTrust.Names(text, Path.GetFileNameWithoutExtension(copy.Program), wholeName: false));
    }

    private string? MsiProblem(ManagedPackage app, string path)
    {
        var (upgrade, problem) = ReadMsi(path);
        if (problem is not null) return problem;
        if (app.ProductCode is not { Length: > 0 } product || UpgradeCodeOf(product) is not { } installed) return "Windows has no record of which product line the installed copy belongs to";
        return installed.Equals(upgrade, StringComparison.OrdinalIgnoreCase) ? null : "the download belongs to a different product line than the installed copy, and running it would add a second copy";
    }

    private static (string?, string?) DefaultReadMsi(string path)
    {
        if (!OperatingSystem.IsWindows()) return (null, "Windows Installer is not available");
        if (WindowsInstallerOps.HasExternalCabinets(path)) return (null, "the download is only part of an installer: its other files are not included");
        return WindowsInstallerOps.ReadProperty(path, "UpgradeCode") is { } upgrade ? (upgrade, null) : (null, "the download’s product line could not be read");
    }

    /// <summary>A folder that holds more than this app: programs in it are not all the app's, and files put in it would be scattered among the person's own.</summary>
    private bool SharedFolder(string folder)
    {
        string[] shared = ["Downloads", "Desktop", "Documents", ""];
        return WindowsInstalledApps.IsExcludedInstallFolder(folder) || shared.Any(x => Path.TrimEndingDirectorySeparator(Path.Combine(finder.UserProfile, x)).Equals(folder, StringComparison.OrdinalIgnoreCase));
    }

    // ---- Putting it in place ----

    /// <summary>Without <see cref="UpdateRecovery"/> there is nobody to ask: background programs are closed, and anything else is named.</summary>
    private async Task<string?> CloseBackgroundAsync(ManagedPackage app, string folder, List<string> trail, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        var blockers = UninstallRecovery.Safe(() => host.InspectBlockers([folder], [])) ?? RunningBlockers.None;
        if (blockers.Any && !blockers.HasUserFacingOrPrivileged)
        {
            Say(progress, $"Closing {app.Name}’s background programs…");
            await host.CloseProgramsInAsync(folder, token).ConfigureAwait(false);
            blockers = UninstallRecovery.Safe(() => host.InspectBlockers([folder], [])) ?? RunningBlockers.None;
        }
        return blockers.Any ? $"it is running ({blockers.Describe()}). Save your work, quit it completely (including its icon by the clock), then update again" : null;
    }

    private CommandResult ReplacePortable(ManagedPackage app, InstalledCopyDetails copy, InstallerEngine engine, string program, string temporary, string version, List<string> trail, IProgress<CommandOutput>? progress)
    {
        Say(progress, $"Replacing {app.Name}’s files…");
        string source;
        if (engine == InstallerEngine.Zip) source = Path.GetDirectoryName(program)!;
        else
        {
            // The release's program can carry its version in its name; the installed one keeps the name its shortcuts know.
            source = Path.Combine(temporary, "program");
            Directory.CreateDirectory(source);
            File.Copy(program, Path.Combine(source, Path.GetFileName(copy.Program)));
        }
        // Beside the app, so the old files are moved within one drive: instant, and there is always room to put them back.
        var backup = copy.Folder + ".tidywindow-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(backup);
        var done = false;
        try
        {
            var kept = PortableReplacer.Replace(source, copy.Folder, backup);
            done = true;
            trail.Add($"Replaced the files in {copy.Folder} with version {version}.");
            if (kept.Count > 0) trail.Add($"Kept {(kept.Count == 1 ? "a settings file" : $"{kept.Count} settings files")} you had changed: {string.Join(", ", kept.Take(5))}{(kept.Count > 5 ? "…" : "")}.");
            return new(0, $"{app.Name} {version} is in place.", "");
        }
        // Old files that could not be put back stay where the message says they are.
        catch (PortableReplaceException ex) when (ex.Backup is null) { done = true; throw; }
        finally { if (done) DeleteFolder(backup); }
    }

    private async Task<ReleaseUpdateResult> InstallAsync(ManagedPackage app, InstalledCopyDetails copy, string path, bool interactive, List<string> trail, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        CommandSpec command;
        if (copy.Form == InstalledForm.Msi)
        {
            var spec = new CommandSpec(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), ["/i", path, interactive ? "/qb" : "/qn", "/norestart", "REBOOT=ReallySuppress", .. MsiScope(copy.PerUser == true)], InstallTimeout, Elevate: copy.PerUser == false && !host.IsAdministrator)
            { Progress = progress, MayShowInstaller = interactive };
            try { command = ElevatedProgram.Checked(spec, locator); }
            catch (InvalidOperationException ex) { return new(null, ex.Message.Trim().TrimEnd('.'), trail); }
        }
        // A setup program is started by the shell, never with TidyWindow's own administrator prompt: if its manifest asks for administrator rights, Windows shows the prompt with the publisher it verified (or says that there is none).
        else
        {
            var (arguments, tail) = Arguments(copy, interactive);
            command = new(path, arguments, InstallTimeout) { Progress = progress, MayShowInstaller = true, ShellExecute = true, RawTail = tail };
        }
        Say(progress, $"Running {app.Name}’s checked installer…");
        CommandResult result;
        try { result = await runner.RunAsync(command, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { result = new(-1, "", ex.Message); }
        trail.Add(result is { ExitCode: -1, Output.Length: 0, Error.Length: > 0 } ? $"Did not run its installer: {result.Error.Trim().TrimEnd('.')}." : $"Ran its installer; it returned {result.ExitCode}.");
        return new(result, null, trail);
    }

    /// <summary>A package that supports both kinds of installation picks its own default when it is not told, which would put a second copy beside one of the other kind.</summary>
    internal static string[] MsiScope(bool perUser) => perUser ? ["ALLUSERS=2", "MSIINSTALLPERUSER=1"] : ["ALLUSERS=1"];

    /// <summary>The switches each kind of setup takes to update a copy where it is, without questions.</summary>
    internal static (string[] Arguments, string? Tail) Arguments(InstalledCopyDetails copy, bool interactive) => copy.Form switch
    {
        // Inno Setup finds the installed copy by its own AppId and keeps its folder and choices.
        InstalledForm.Inno => ([.. interactive ? new[] { "/SILENT", "/NORESTART" } : ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS"], .. copy.PerUser switch { true => new[] { "/CURRENTUSER" }, false => ["/ALLUSERS"], _ => [] }], null),
        // What the app's own updater passes: --updated keeps the shortcuts as the person left them. The setup remembers its folder.
        InstalledForm.Electron => (["--updated", .. interactive ? Array.Empty<string>() : ["/S"], .. copy.PerUser switch { true => new[] { "/currentuser" }, false => ["/allusers"], _ => [] }], null),
        // NSIS reads /D= as everything up to the end of the line, and only without quotes.
        InstalledForm.Nsis => (interactive ? [] : ["/S"], "/D=" + copy.Folder),
        _ => (interactive ? ["/passive", "/norestart"] : ["/quiet", "/norestart"], null)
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
}
