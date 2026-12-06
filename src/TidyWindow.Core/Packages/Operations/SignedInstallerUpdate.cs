using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// What running a vendor's installer directly came to. <see cref="Refusal"/> is the plain-English reason nothing was run; otherwise <see cref="Result"/> is what the installer returned.
/// </summary>
public sealed record SignedUpdateOutcome(CommandResult? Result, string? Refusal, string Signer = "", string Engine = "")
{
    public static SignedUpdateOutcome Refused(string reason) => new(null, reason);
}

/// <summary>
/// The last resort for an update WinGet refuses because the vendor replaced the installer at the same address before WinGet's catalog caught up (0x8A150011). WinGet's checksum check is never
/// switched off. Instead the installer the catalog names is downloaded over HTTPS and run only when Windows itself vouches for it: its Authenticode signature is valid (checked for revocation),
/// it is signed by the same company that signed the copy of the app already on this PC (and that the app's own record names as its publisher), and, for a setup program, its own details name
/// the app. The installed copy has to be validly signed too, because without it there is nobody to compare the download with. Only installer types whose silent switches are known for certain are run.
/// The downloaded file is held open (nobody can change, replace or delete it) from the moment it is checked until the installer has finished, so what runs is exactly what was checked.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class SignedInstallerUpdate(IInstallSystem system, IUninstallHost host, ICommandRunner runner, IExecutableLocator locator)
{
    public const long MaxDownloadBytes = 512L * 1024 * 1024;

    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(20);
    public TimeSpan InstallTimeout { get; init; } = PackageService.OperationTimeout;
    public TimeSpan ShowTimeout { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>The folder each run's own folder is made in. Replaceable in tests.</summary>
    public string TempRoot { get; init; } = Path.Combine(Path.GetTempPath(), "TidyWindow.Next", "SignedUpdates");
    /// <summary>Makes the handler downloads go through. Redirects are followed by this class, not the handler, so every hop can be checked. Replaceable in tests.</summary>
    public Func<HttpMessageHandler> Handler { get; init; } = () => new SocketsHttpHandler { AllowAutoRedirect = false };
    public Func<string, (InstallerSignature Signature, string Signer)> Verify { get; init; } = InstallerTrust.Verify;
    /// <summary>The text a setup program's own version details give (product, description, company, file name), or null when they cannot be read. Replaceable in tests.</summary>
    public Func<string, string?> Details { get; init; } = ReadDetails;

    private enum Kind { Inno, Nsis, Burn, Msi }

    private sealed record Manifest(Uri Url, Kind Kind);

    public async Task<SignedUpdateOutcome> RunAsync(ManagedPackage app, bool interactive, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        try { return await RunCoreAsync(app, interactive, progress, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or System.Security.SecurityException or Win32Exception or InvalidOperationException)
        {
            return SignedUpdateOutcome.Refused($"something went wrong before the installer could be run ({ex.Message.Trim()})");
        }
    }

    private async Task<SignedUpdateOutcome> RunCoreAsync(ManagedPackage app, bool interactive, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        // 1. What WinGet's catalog says the installer is.
        var winget = locator.Find(ManagerKind.Winget);
        if (winget is null) return SignedUpdateOutcome.Refused("WinGet could not be found to read the installer’s details");
        Say(progress, "Reading the installer’s details from WinGet’s catalog…");
        var show = await runner.RunAsync(new CommandSpec(winget, ["show", "--id", app.Id, "--exact", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"], ShowTimeout), token).ConfigureAwait(false);
        if (show.ExitCode != 0) return SignedUpdateOutcome.Refused("WinGet could not show the installer’s details");
        var (manifest, manifestProblem) = ReadManifest(PackageOutputParser.Clean(show.Output));
        if (manifest is null) return SignedUpdateOutcome.Refused(manifestProblem!);

        // 2. The signature of the copy already installed is what the download is compared with.
        var uninstall = new UninstallRecovery(system, host, runner);
        var entry = UninstallRecovery.Safe(() => uninstall.FindEntry(app));
        if (entry is null) return SignedUpdateOutcome.Refused($"{app.Name} is not in Windows’ list of installed apps, so there is no installed copy to take the publisher from");
        var (installedExe, installedSigner, anchorProblem) = Anchor(app, entry, uninstall);
        if (installedExe is null) return SignedUpdateOutcome.Refused(anchorProblem!);

        // 3. Download into a folder of its own, then hold the file open so it cannot change between being checked and being run.
        var folder = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        FileStream? hold = null;
        try
        {
            Directory.CreateDirectory(folder);
            Say(progress, $"Downloading {app.Name}’s installer from {manifest.Url.Host}…");
            var (path, downloadProblem) = await DownloadAsync(manifest.Url, folder, manifest.Kind == Kind.Msi ? ".msi" : ".exe", token).ConfigureAwait(false);
            if (path is null) return SignedUpdateOutcome.Refused(downloadProblem!);
            if (IsLink(path)) return SignedUpdateOutcome.Refused("the downloaded file is a link to somewhere else");
            // Read-sharing only: nothing can write to, rename or delete the file while this handle is open, yet Windows can still read it to check it and to run it.
            hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (IsLink(path)) return SignedUpdateOutcome.Refused("the downloaded file is a link to somewhere else");

            // 4. Everything that has to be true of the file while it is held.
            Say(progress, "Checking the installer’s signature…");
            var (signature, signer) = Verify(path);
            if (signature != InstallerSignature.Valid) return SignedUpdateOutcome.Refused($"the downloaded installer {Why(signature)}");
            if (signer.Trim().Length == 0) return SignedUpdateOutcome.Refused("the downloaded installer’s signer could not be read");
            if (!InstallerTrust.SamePublisher(signer, installedSigner))
                return SignedUpdateOutcome.Refused($"the downloaded installer is signed by {signer}, but the installed {app.Name} is signed by {installedSigner}");
            var publisher = PublisherNames.Tidy(entry.Publisher);
            if (publisher.Length > 0 && !InstallerTrust.SamePublisher(signer, publisher))
                return SignedUpdateOutcome.Refused($"the downloaded installer is signed by {signer}, not by {publisher}, which the installed app’s record names as its publisher");
            // A Windows Installer package carries no version details of its own; every setup program does, and has to name the app so another product of the same company cannot stand in.
            if (manifest.Kind != Kind.Msi)
            {
                var details = Details(path);
                if (details is null) return SignedUpdateOutcome.Refused("the downloaded installer’s own details could not be read");
                if (!InstallerTrust.Names(details, app.Name, wholeName: false)) return SignedUpdateOutcome.Refused($"the downloaded installer’s own details do not name {app.Name}");
            }

            // 5. Run exactly what was checked, still held.
            var (command, commandProblem) = Command(manifest.Kind, path, entry, interactive, progress);
            if (command is null) return SignedUpdateOutcome.Refused(commandProblem!);
            Say(progress, $"Running {app.Name}’s verified installer ({EngineName(manifest.Kind)})…");
            CommandResult result;
            try { result = await runner.RunAsync(command, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { result = new(-1, "", ex.Message); }
            return new(result, null, signer, EngineName(manifest.Kind));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return SignedUpdateOutcome.Refused("the download took too long");
        }
        finally
        {
            hold?.Dispose();
            DeleteFolder(folder);
        }
    }

    // ---- What the catalog says ----

    /// <summary>The installer address and kind from <c>winget show</c>, or why they cannot be trusted. Only kinds with silent switches known for certain are accepted.</summary>
    private static (Manifest? Manifest, string? Problem) ReadManifest(string output)
    {
        var urls = new List<string>(); var types = new List<string>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var label = line[..colon].Trim(); var value = line[(colon + 1)..].Trim();
            if (label.Equals("Installer Url", StringComparison.OrdinalIgnoreCase) && value.Length > 0) urls.Add(value);
            else if (label.Equals("Installer Type", StringComparison.OrdinalIgnoreCase) && value.Length > 0) types.Add(value);
        }
        if (urls.Count == 0) return (null, "WinGet’s catalog gives no installer address to download from");
        if (urls.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1) return (null, "WinGet’s catalog lists more than one installer, so TidyWindow could not tell which one belongs on this PC");
        if (!Uri.TryCreate(urls[0], UriKind.Absolute, out var url) || url.Host.Length == 0) return (null, "WinGet’s catalog gives an installer address that is not a web address");
        if (url.Scheme != Uri.UriSchemeHttps) return (null, $"the installer’s address is not HTTPS ({url.Scheme}), so it was not downloaded");
        if (url.UserInfo.Length > 0) return (null, "the installer’s address carries a user name or password, so it was not downloaded");
        if (types.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) return (null, "WinGet’s catalog does not say clearly what kind of installer this is, so TidyWindow did not guess its silent switches");
        Kind? kind = types[0].ToLowerInvariant() switch
        {
            "inno" => Kind.Inno,
            // WinGet calls an NSIS installer "nullsoft".
            "nsis" or "nullsoft" => Kind.Nsis,
            "burn" or "wix" => Kind.Burn,
            "msi" => Kind.Msi,
            _ => null
        };
        return kind is { } known ? (new Manifest(url, known), null) : (null, $"the installer type ({types[0]}) has no silent switches TidyWindow knows for certain, so it did not guess them");
    }

    // ---- The installed copy ----

    /// <summary>A program of the installed app whose signature is valid, and who signed it; or why there is none.</summary>
    private (string? Exe, string Signer, string? Problem) Anchor(ManagedPackage app, UninstallEntry entry, UninstallRecovery uninstall)
    {
        var folder = UninstallRecovery.Safe(() => uninstall.ProgramFolder(entry));
        if (folder is null) return (null, "", $"TidyWindow could not tell which folder {app.Name} is installed in, so it has no installed copy to take the publisher from");
        var candidates = Candidates(app, entry, folder);
        if (candidates.Count == 0) return (null, "", $"TidyWindow found no program of {app.Name} in {folder} to take the publisher from");
        string? first = null;
        foreach (var candidate in candidates)
        {
            var (signature, signer) = Verify(candidate);
            if (signature == InstallerSignature.Valid && signer.Trim().Length > 0) return (candidate, signer, null);
            first ??= signature == InstallerSignature.Valid ? "its signer could not be read" : Why(signature);
        }
        return (null, "", $"the installed {app.Name} {first}, so there is no verified publisher to compare the download with");
    }

    [GeneratedRegex(@"^(unins|uninst|setup)", RegexOptions.IgnoreCase)]
    private static partial Regex Helper();

    private List<string> Candidates(ManagedPackage app, UninstallEntry entry, string folder)
    {
        var found = new List<string>();
        string root;
        try { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return found; }

        void Add(string? path, bool main)
        {
            if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                var full = Path.GetFullPath(path);
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full) || IsLink(full)) return;
                if (main && Helper().IsMatch(Path.GetFileName(full))) return;
                if (!found.Contains(full, StringComparer.OrdinalIgnoreCase)) found.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException) { }
        }

        // The program the app's own list entry uses as its icon is the surest sign of what the app's main program is.
        Func<string, string> expand = InstallRepair.IsMachine(entry.Key) ? MachineEnvironment.Expand : system.Expand;
        var icon = entry.DisplayIcon.Trim();
        icon = icon.StartsWith('"') && icon.IndexOf('"', 1) is > 0 and var end ? icon[1..end] : icon;
        if (icon.LastIndexOf(',') is > 0 and var comma && int.TryParse(icon[(comma + 1)..], out _)) icon = icon[..comma];
        Add(expand(icon.Trim().Trim('"')), main: true);

        var brand = InstallerTrust.Brand(app.Name).FirstOrDefault() ?? "";
        List<string> files;
        try { files = Directory.EnumerateFiles(folder, "*.exe", SearchOption.TopDirectoryOnly).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { files = []; }
        var ordered = files.OrderByDescending(x => brand.Length > 0 && Path.GetFileName(x).Contains(brand, StringComparison.OrdinalIgnoreCase)).ThenBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var file in ordered) Add(file, main: true);
        // Only an uninstaller or setup program is there: it is still signed by the app's publisher.
        if (found.Count == 0) foreach (var file in ordered) Add(file, main: false);
        return found.Take(6).ToList();
    }

    // ---- Download ----

    private async Task<(string? Path, string? Problem)> DownloadAsync(Uri url, string folder, string extension, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(DownloadTimeout);
        using var client = new HttpClient(Handler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TidyWindow");
        var current = url;
        // Each redirect is followed here, one at a time, so none can lead off HTTPS.
        for (var hop = 0; hop <= 8; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (next.Scheme != Uri.UriSchemeHttps) return (null, $"the download was redirected to an address that is not HTTPS ({next.Scheme}), so it was stopped");
                current = next;
                continue;
            }
            if (!response.IsSuccessStatusCode) return (null, $"the vendor’s server answered {(int)response.StatusCode} instead of sending the installer");
            if (response.Content.Headers.ContentLength is > MaxDownloadBytes) return (null, $"the installer is larger than the {MaxDownloadBytes / (1024 * 1024)} MB TidyWindow allows");
            var file = Path.Combine(folder, FileName(url, extension));
            await using (var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            await using (var target = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920]; long total = 0; int read;
                while ((read = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxDownloadBytes) return (null, $"the installer is larger than the {MaxDownloadBytes / (1024 * 1024)} MB TidyWindow allows");
                    await target.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                }
                if (total == 0) return (null, "the vendor’s server sent an empty file");
            }
            return (file, null);
        }
        return (null, "the download was redirected too many times");
    }

    [GeneratedRegex(@"[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeCharacters();

    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)$", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedName();

    /// <summary>The file's name from the address, kept to plain characters and given the extension of the installer's kind.</summary>
    private static string FileName(Uri url, string extension)
    {
        var last = Uri.UnescapeDataString(url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "");
        var stem = UnsafeCharacters().Replace(Path.GetFileNameWithoutExtension(last), "").Trim('.', '-', '_');
        return stem.Length is 0 or > 80 || ReservedName().IsMatch(stem) ? "installer" + extension : stem + extension;
    }

    private static bool IsLink(string path)
    {
        try { var file = new FileInfo(path); return file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return true; }
    }

    private static void DeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A leftover in the temporary folder harms nothing. */ }
    }

    // ---- Running it ----

    private (CommandSpec? Command, string? Problem) Command(Kind kind, string path, UninstallEntry entry, bool interactive, IProgress<CommandOutput>? progress)
    {
        if (kind == Kind.Msi)
        {
            var spec = new CommandSpec(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), ["/i", path, interactive ? "/qb" : "/qn", "/norestart", "REBOOT=ReallySuppress"], InstallTimeout,
                Elevate: InstallRepair.IsMachine(entry.Key) && !host.IsAdministrator) { Progress = progress, MayShowInstaller = interactive };
            try { return (ElevatedProgram.Checked(spec, locator), null); }
            catch (InvalidOperationException ex) { return (null, ex.Message.Trim()); }
        }
        // A setup program is started by the shell, never with TidyWindow's own administrator prompt: if its manifest asks for administrator rights Windows shows the prompt with the
        // publisher it verified, and if it does not it runs without them.
        string[] arguments = kind switch
        {
            Kind.Inno => interactive ? ["/SILENT", "/NORESTART"] : ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"],
            Kind.Nsis => interactive ? [] : ["/S"],
            _ => interactive ? ["/passive", "/norestart"] : ["/quiet", "/norestart"]
        };
        return (new CommandSpec(path, arguments, InstallTimeout) { Progress = progress, MayShowInstaller = true, ShellExecute = true }, null);
    }

    private static string EngineName(Kind kind) => kind switch
    {
        Kind.Inno => "Inno Setup",
        Kind.Nsis => "NSIS",
        Kind.Burn => "WiX Burn",
        _ => "Windows Installer package"
    };

    private static string Why(InstallerSignature signature) => signature switch
    {
        InstallerSignature.Unsigned => "is not signed",
        InstallerSignature.Revoked => "was signed with a certificate that has since been revoked",
        InstallerSignature.Unchecked => "has a signing certificate that could not be checked for revocation (this PC may be offline)",
        InstallerSignature.Invalid => "has a signature Windows does not accept",
        InstallerSignature.Valid => "is signed",
        _ => "could not have its signature checked"
    };

    private static string? ReadDetails(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.Join(' ', info.ProductName, info.FileDescription, info.InternalName, info.OriginalFilename, info.CompanyName, Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    private static void Say(IProgress<CommandOutput>? progress, string text)
    {
        try { progress?.Report(new(text, CommandOutputKind.Notice)); }
        catch { /* A display failure must not stop the update. */ }
    }
}
