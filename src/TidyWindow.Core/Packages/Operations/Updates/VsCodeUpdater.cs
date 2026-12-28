using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Visual Studio Code and the editors built on it (Cursor, Windsurf) have no updater program to run (<c>Code.exe</c> has no update switch and <c>inno_updater.exe</c> only swaps files for the running app), so the
/// update is the product's own: its official update service names the latest setup program, which is downloaded over HTTPS and run only when everything checks out. Each product is one row of <see cref="Products"/>:
/// its program, folders, update service and the companies allowed to sign it. Before anything is downloaded the installed copy must be one TidyWindow can tell for certain (one folder, user or system, 64-bit) and
/// signed by the product's company; a per-user copy is never updated while TidyWindow has administrator rights. The download has to carry a valid Authenticode signature (revocation checked) of the same company
/// that signed the installed copy and of the product's own company, match the service's SHA-256 whenever the service gives one (VS Code and Windsurf always do; Cursor's does not, and then its details must name
/// Cursor as well), and name the product in its own details where the product's installer reliably does. It is held open (nobody can change, replace or delete it) from the moment it is checked until the setup has
/// finished, so what runs is exactly what was checked.
/// </summary>
public partial class VsCodeUpdater(ICommandRunner runner, IUninstallHost host)
{
    // The same cap as SignedInstallerUpdate.MaxDownloadBytes, which is Windows-only and so cannot be read from here.
    private const long MaxDownloadBytes = 512L * 1024 * 1024;

    public string ProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public string ProgramFilesX86 { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public string LocalAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(20);
    public TimeSpan InstallTimeout { get; init; } = PackageService.OperationTimeout;
    /// <summary>The folder each run's own folder is made in. Replaceable in tests.</summary>
    public string TempRoot { get; init; } = Path.Combine(Path.GetTempPath(), "TidyWindow.Next", "VendorUpdates");
    public Func<string, bool> FileExists { get; init; } = File.Exists;
    public Func<string, IEnumerable<string>> SubFolders { get; init; } = NativeUpdate.DefaultSubFolders;
    /// <summary>The text of a file (<c>product.json</c>), or null when it cannot be read. Replaceable in tests.</summary>
    public Func<string, string?> ReadText { get; init; } = DefaultReadText;
    /// <summary>The <c>Machine</c> field of a program's PE header (0x8664 x64, 0xAA64 ARM64, 0x014C 32-bit), or null when it cannot be read. Replaceable in tests.</summary>
    public Func<string, ushort?> ReadMachine { get; init; } = DefaultReadMachine;
    public Func<string, bool> IsLink { get; init; } = NativeUpdate.DefaultIsLink;
    /// <summary>Windows' verdict on a file's Authenticode signature (revocation checked) and who signed it. Replaceable in tests.</summary>
    public Func<string, (InstallerSignature Signature, string Signer)> Verify { get; init; } = NativeUpdate.DefaultVerify;
    /// <summary>The text a setup program's own version details give, or null when they cannot be read. Replaceable in tests.</summary>
    public Func<string, string?> Details { get; init; } = DefaultDetails;
    /// <summary>Makes the handler requests go through. Redirects are followed by this class, not the handler, so every hop can be checked. Replaceable in tests.</summary>
    public Func<HttpMessageHandler> Handler { get; init; } = () => FastFileDownloader.CreateHandler();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Hex();

    [GeneratedRegex(@"^[0-9a-f]{10}$", RegexOptions.IgnoreCase)]
    private static partial Regex CommitFolder();

    /// <summary>
    /// One product this class updates. <paramref name="Signers"/> are the companies that may sign its installed program and its setup (any one of them: Windsurf has been signed by three names as the company changed);
    /// <paramref name="DetailsName"/> is what the setup's own details must name, or null where they cannot be relied on to (Windsurf's installer carries the name Devin since its maker's rebrand: the setup's checksum and
    /// its signer being the installed copy's own stand in). <paramref name="HashRequired"/> refuses a service answer without a SHA-256; a hash the service does give is always checked.
    /// <paramref name="CheckQuality"/> compares the <c>quality</c> of the folder's own <c>product.json</c> with <paramref name="Quality"/> (VS Code's stable and Insiders builds share every other trait).
    /// </summary>
    private sealed record CodeProduct(string Id, string Name, string Service, string Exe, string Folder, string SetupName, string Quality, bool CheckQuality, string[] Signers, string? DetailsName, bool HashRequired,
        string[] VersionFields, Func<string, string> Feed);

    private const string VsCodeStable = "Microsoft.VisualStudioCode";
    private const string VsCodeInsiders = "Microsoft.VisualStudioCode.Insiders";

    private static readonly CodeProduct[] Products =
    [
        new(VsCodeStable, "Visual Studio Code", "Visual Studio Code’s official update service", "Code.exe", "Microsoft VS Code", "VSCodeSetup.exe", "stable", true, ["Microsoft Corporation"], "Visual Studio Code", true,
            ["productVersion"], platform => $"https://update.code.visualstudio.com/api/update/{platform}/stable/latest"),
        new(VsCodeInsiders, "Visual Studio Code Insiders", "Visual Studio Code’s official update service", "Code - Insiders.exe", "Microsoft VS Code Insiders", "VSCodeSetup.exe", "insider", true, ["Microsoft Corporation"], "Visual Studio Code", true,
            ["productVersion"], platform => $"https://update.code.visualstudio.com/api/update/{platform}/insider/latest"),
        // Cursor's service gives no checksum: the setup is then trusted only when its signature is Anysphere's, the installed program's own, and its details name Cursor.
        new("Anysphere.Cursor", "Cursor", "Cursor’s official update service", "Cursor.exe", "cursor", "CursorSetup.exe", "stable", false, ["Anysphere"], "Cursor", false,
            ["productVersion"], platform => $"https://api2.cursor.sh/updates/api/update/{platform}/cursor/0.0.0/0000000000000000000000000000000000000000/stable"),
        // Windsurf's WinGet (and registry) version is its own number (windsurfVersion); productVersion is the VS Code it is built on.
        new("Codeium.Windsurf", "Windsurf", "Windsurf’s official update service", "Windsurf.exe", "Windsurf", "WindsurfSetup.exe", "stable", false, ["Exafunction", "Codeium", "Cognition"], null, true,
            ["windsurfVersion", "productVersion"], platform => $"https://windsurf-stable.codeium.com/api/update/{platform}/stable/latest")
    ];

    private static readonly Dictionary<string, CodeProduct> ProductsById = Products.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

    private static CodeProduct? ProductFor(string id) => ProductsById.GetValueOrDefault(id);

    /// <summary>Whether this WinGet package id is a product this class updates (VS Code, VS Code Insiders, Cursor, Windsurf).</summary>
    internal static bool Handles(string id) => ProductsById.ContainsKey(id);

    private sealed record Install(CodeProduct Product, string Root, string Exe, string Platform, string Quality, string InstalledSigner);

    private static string Companies(CodeProduct product) => string.Join(" or ", product.Signers);

    private static bool IsSigner(CodeProduct product, string signer) => product.Signers.Any(x => Same(signer, x));

    /// <summary>The update to run for an installed VS Code (or Insiders) and, when it cannot be updated this way, the reason (so the trail can say why WinGet was used). Nothing is downloaded here.</summary>
    public (NativeUpdatePlan? Plan, string? Note) Plan(ManagedPackage app, bool insiders, bool interactive) =>
        Plan(app, ProductsById[insiders ? VsCodeInsiders : VsCodeStable], interactive);

    /// <summary>The update to run for an installed product this class knows by the app's package id, or nothing at all (no plan, no reason) for any other app. Nothing is downloaded here. Virtual so a test can stand in a plan that cannot be used.</summary>
    public virtual (NativeUpdatePlan? Plan, string? Note) Plan(ManagedPackage app, bool interactive) =>
        ProductFor(app.UpdateId) is { } product ? Plan(app, product, interactive) : (null, null);

    private (NativeUpdatePlan? Plan, string? Note) Plan(ManagedPackage app, CodeProduct product, bool interactive)
    {
        var name = product.Name;
        (NativeUpdatePlan?, string?) Said(string reason) => (null, $"TidyWindow did not update {name} with its official update service: {reason} It used WinGet instead.");
        var exeName = product.Exe;
        var (root, problem) = Locate(app, product);
        if (root is null) return Said(problem!);
        var exe = Path.Combine(root, exeName);

        var (target, quality) = Describe(root, product);
        if (target is null) return Said("it could not be told whether this is a per-user or a PC-wide installation.");
        if (product.CheckQuality && !quality.Equals(product.Quality, StringComparison.Ordinal)) return Said($"its own record says it is the {quality} build, not the one WinGet lists.");
        // A per-user setup run elevated would install into the administrator's profile and leave the person's own copy as it was.
        if (target == "user" && host.IsAdministrator) return Said("it is installed for this account only, and TidyWindow is running as administrator.");

        var machine = ReadMachine(exe);
        var architecture = machine switch { 0x8664 => "x64", 0xAA64 => "arm64", _ => null };
        if (architecture is null) return Said(machine == 0x014C ? "this is a 32-bit installation, which VS Code no longer updates." : "its program type could not be read.");

        if (IsLink(exe)) return Said($"{exe} is a link, and a link can be pointed at any program.");
        var (signature, signer) = Verify(exe);
        if (signature != InstallerSignature.Valid) return Said($"the installed {Path.GetFileName(exe)} {Why(signature)}.");
        if (!IsSigner(product, signer)) return Said($"the installed {Path.GetFileName(exe)} is signed by {(signer.Length > 0 ? signer : "someone else")}, not by {Companies(product)}.");

        var install = new Install(product, root, exe, $"win32-{architecture}{(target == "user" ? "-user" : "")}", quality, signer);
        return (new NativeUpdatePlan(product.Service, "", [], false, Background: false)
        {
            InProcessMethod = "its official update service",
            InProcess = async (progress, token) => await UpdateAsync(app, name, install, interactive, progress, token).ConfigureAwait(false)
        }, null);
    }

    // ---- The installed copy ----

    /// <summary>The folder the product is installed in: the one the registry names, else the only standard folder that holds it, else (user and system both there) the one the entry's own name says.</summary>
    private (string? Root, string? Problem) Locate(ManagedPackage app, CodeProduct product)
    {
        var exeName = product.Exe;
        if (app.InstallLocation?.Trim().Trim('"') is { Length: > 0 } where)
            return Path.IsPathFullyQualified(where) && FileExists(Path.Combine(where, exeName)) ? (where, null) : (null, $"{exeName} was not found in {where}.");
        var folder = product.Folder;
        var user = Path.Combine(LocalAppData, "Programs", folder);
        var system = Path.Combine(ProgramFiles, folder);
        var (hasUser, hasSystem) = (FileExists(Path.Combine(user, exeName)), FileExists(Path.Combine(system, exeName)));
        if (!hasUser && !hasSystem) return (null, $"{exeName} was not found in its standard folders.");
        if (hasUser != hasSystem) return (hasUser ? user : system, null);
        var label = app.Id + " " + app.Name;
        var (forUser, forSystem) = (label.Contains(@"ARP\User\", StringComparison.OrdinalIgnoreCase) || label.Contains("(User)", StringComparison.OrdinalIgnoreCase),
            label.Contains(@"ARP\Machine\", StringComparison.OrdinalIgnoreCase) || label.Contains("(System)", StringComparison.OrdinalIgnoreCase));
        if (forUser != forSystem) return (forUser ? user : system, null);
        return (null, "a per-user and a PC-wide installation are both there, and nothing says which one this is.");
    }

    /// <summary>Whether this is a <c>user</c> or <c>system</c> installation and which <c>quality</c> it is, from its own <c>product.json</c> (in the folder itself, or in the newest commit folder of the side-by-side layout), else from where it is.</summary>
    private (string? Target, string Quality) Describe(string root, CodeProduct product)
    {
        string? target = null, quality = null;
        foreach (var file in ProductFiles(root))
        {
            if (ReadText(file) is not { } text) continue;
            try
            {
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
                string? Field(string key) => document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (Field("target") is ("user" or "system") and var t) target = t;
                if (Field("quality") is ("stable" or "insider") and var q) quality = q;
            }
            catch (JsonException) { continue; }
            if (target is not null || quality is not null) break;
        }
        static bool Under(string path, string parent) => parent.Length > 0 && path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        target ??= Under(root, LocalAppData) ? "user" : Under(root, ProgramFiles) || Under(root, ProgramFilesX86) ? "system" : null;
        return (target, quality ?? product.Quality);
    }

    private IEnumerable<string> ProductFiles(string root)
    {
        yield return Path.Combine(root, "resources", "app", "product.json");
        // Since the side-by-side layout the files live in a folder named by the first ten characters of the build's commit; the newest one is the current build.
        foreach (var folder in SubFolders(root).Where(x => CommitFolder().IsMatch(Path.GetFileName(x))).OrderByDescending(NativeUpdate.Created))
            yield return Path.Combine(folder, "resources", "app", "product.json");
    }

    // ---- The update ----

    private async Task<CommandResult?> UpdateAsync(ManagedPackage app, string name, Install install, bool interactive, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        try { return await UpdateCoreAsync(app, name, install, interactive, progress, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Failed(name, "the request took too long"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or System.Security.SecurityException or Win32Exception or InvalidOperationException or JsonException or TimeoutException)
        {
            return Failed(name, $"something went wrong before the setup program could be run ({ex.Message.Trim()})");
        }
    }

    private static CommandResult Failed(string name, string reason) => new(-1, "", $"{name} was not updated: {reason}.");

    private async Task<CommandResult> UpdateCoreAsync(ManagedPackage app, string name, Install install, bool interactive, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(DownloadTimeout);
        using var client = new HttpClient(Handler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TidyWindow");

        // 1. What the update service says is the latest build.
        var product = install.Product;
        Say(progress, $"Asking {product.Service} for the latest {name}…");
        var (latest, url, hash, metadataProblem) = await ReadLatestAsync(client, install, timeout.Token).ConfigureAwait(false);
        if (latest is null) return Failed(name, metadataProblem!);
        // The service can trail WinGet (Cursor's still answered 3.36.4 when WinGet had 3.36.16). Installing its build, or calling the app current, would leave the version the person was offered out of reach.
        // Only the number counts: the Insiders service writes 1.151.0-insider for what WinGet lists as 1.151.0.
        if (PackageVersionComparer.IsNewer(app.Version, app.AvailableVersion) && PackageVersionComparer.IsNewer(latest.Split('-', '+')[0], app.AvailableVersion))
        {
            var behind = $"{product.Service} has {latest}, but WinGet already lists {app.AvailableVersion}, so TidyWindow used WinGet.";
            Say(progress, behind);
            return new(0, behind, "") { LeaveToWinget = true };
        }
        if (ManagedPackage.UsableVersion(app.Version) is not null && !PackageVersionComparer.IsNewer(app.Version, latest))
            return new(0, $"{name} is already up to date ({app.Version}).", "") { NoUpdateOffered = true };

        // 2. Download into a folder of its own, then hold the file open so it cannot change between being checked and being run.
        var folder = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
        FileStream? hold = null;
        try
        {
            Directory.CreateDirectory(folder);
            Say(progress, $"Downloading {name} {latest} from {url!.Host}…");
            var (path, downloadProblem) = await DownloadAsync(client, product, url, folder, progress, timeout.Token).ConfigureAwait(false);
            if (path is null) return Failed(name, downloadProblem!);
            if (IsLink(path)) return Failed(name, "the downloaded file is a link to somewhere else");
            // Read-sharing only: nothing can write to, rename or delete the file while this handle is open, yet Windows can still read it to check it and to run it.
            hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (IsLink(path)) return Failed(name, "the downloaded file is a link to somewhere else");

            // 3. Everything that has to be true of the file while it is held.
            Say(progress, hash is null ? "Checking the setup program’s signature…" : "Checking the setup program’s checksum and signature…");
            // A checksum the service gives is always checked; a service that gives none (Cursor's) leaves the signature and the program's own details to vouch for the file.
            if (hash is not null)
            {
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(hold, timeout.Token).ConfigureAwait(false));
                if (!actual.Equals(hash, StringComparison.OrdinalIgnoreCase)) return Failed(name, "the downloaded setup program does not match the checksum the update service gave");
            }
            var (signature, signer) = Verify(path);
            if (signature != InstallerSignature.Valid) return Failed(name, $"the downloaded setup program {Why(signature)}");
            if (signer.Trim().Length == 0) return Failed(name, "the downloaded setup program’s signer could not be read");
            if (!IsSigner(product, signer)) return Failed(name, $"the downloaded setup program is signed by {signer}, not by {Companies(product)}");
            if (!Same(signer, install.InstalledSigner)) return Failed(name, $"the downloaded setup program is signed by {signer}, but the installed {name} is signed by {install.InstalledSigner}");
            if (product.DetailsName is { } brand)
            {
                var details = Details(path);
                if (details is null) return Failed(name, "the downloaded setup program’s own details could not be read");
                if (!Names(details, brand)) return Failed(name, $"the downloaded setup program’s own details do not name {brand}");
            }

            // 4. Run exactly what was checked, still held. /MERGETASKS=!runcode keeps the app from starting itself afterwards. The shell starts it, never TidyWindow's own administrator prompt:
            // the per-user setup asks for none, and the PC-wide one asks for it in a prompt that shows Microsoft as the verified publisher.
            string[] arguments = interactive ? ["/SILENT", "/NORESTART", "/MERGETASKS=!runcode"] : ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/MERGETASKS=!runcode"];
            Say(progress, $"Running {name}’s verified setup program…");
            try { return await runner.RunAsync(new CommandSpec(path, arguments, InstallTimeout) { Progress = progress, MayShowInstaller = true, ShellExecute = true }, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { return new(-1, "", ex.Message); }
        }
        finally
        {
            hold?.Dispose();
            DeleteFolder(folder);
        }
    }

    /// <summary>The version, setup address and SHA-256 (null when the product's service gives none and the product does not require one) of the latest build, or why they cannot be trusted. The address must be HTTPS.</summary>
    private async Task<(string? Version, Uri? Url, string? Hash, string? Problem)> ReadLatestAsync(HttpClient client, Install install, CancellationToken token)
    {
        var product = install.Product;
        var (response, problem) = await GetAsync(client, new Uri(product.Feed(install.Platform)), token).ConfigureAwait(false);
        if (response is null) return (null, null, null, problem);
        using (response)
        {
            if (!response.IsSuccessStatusCode) return (null, null, null, $"the update service answered {(int)response.StatusCode}");
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
            var root = document.RootElement;
            string? Field(string key) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            // The first of the product's version fields that holds a usable version (Windsurf's own number before the VS Code number it is built on).
            var version = product.VersionFields.Select(Field).FirstOrDefault(PackageVersionComparer.IsComparable);
            if (version is null) return (null, null, null, "the update service gave no usable version");
            if (!Uri.TryCreate(Field("url"), UriKind.Absolute, out var url) || url.Host.Length == 0) return (null, null, null, "the update service gave a setup address that is not a web address");
            if (url.Scheme != Uri.UriSchemeHttps) return (null, null, null, $"the setup program’s address is not HTTPS ({url.Scheme}), so it was not downloaded");
            if (url.UserInfo.Length > 0) return (null, null, null, "the setup program’s address carries a user name or password, so it was not downloaded");
            var hash = Field("sha256hash");
            if (hash is null ? product.HashRequired : !Sha256Hex().IsMatch(hash)) return (null, null, null, "the update service gave no usable SHA-256 checksum");
            return (version.Trim(), url, hash, null);
        }
    }

    /// <summary>A GET whose redirects are followed one at a time, so none can lead off HTTPS. The caller disposes the response.</summary>
    internal static async Task<(HttpResponseMessage? Response, string? Problem)> GetAsync(HttpClient client, Uri url, CancellationToken token)
    {
        var current = url;
        for (var hop = 0; hop <= 8; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                if (next.Scheme != Uri.UriSchemeHttps) return (null, $"the request was redirected to an address that is not HTTPS ({next.Scheme}), so it was stopped");
                current = next;
                continue;
            }
            return (response, null);
        }
        return (null, "the request was redirected too many times");
    }

    private async Task<(string? Path, string? Problem)> DownloadAsync(HttpClient client, CodeProduct product, Uri url, string folder, IProgress<CommandOutput>? progress, CancellationToken token)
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

    private static string Why(InstallerSignature signature) => signature switch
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

    private static string? DefaultReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static ushort? DefaultReadMachine(string path)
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

    private static string? DefaultDetails(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.Join(' ', info.ProductName, info.FileDescription, info.InternalName, info.OriginalFilename, info.CompanyName, Path.GetFileName(path));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }
}
