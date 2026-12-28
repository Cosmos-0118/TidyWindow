using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>An app's own updater, run directly with the switches that make it quiet.</summary>
/// <param name="Engine">Who updates it, in words a person can read ("the Visual Studio Installer").</param>
/// <param name="Background">The updater hands the work to a background service and returns at once, so a version that has not changed yet is not a failure.</param>
/// <param name="SignedBy">Set for an updater in a folder the person's own account can write to (Roblox, a per-user Chrome): the publisher its Authenticode signature must name. The file is held open and checked again right before it starts (<see cref="NativeUpdate.HoldAsync"/>).</param>
public sealed record NativeUpdatePlan(string Engine, string FileName, IReadOnlyList<string> Arguments, bool Elevate, bool Background, string? SignedBy = null)
{
    /// <summary>
    /// A way to do the update in this process that is better than running <see cref="FileName"/> (a browser's on-demand COM interface: it waits for the update and ignores the updater's schedule; VS Code's
    /// official update service, which has no updater program at all and so leaves <see cref="FileName"/> empty). It returns null when it cannot be used, and nothing was started: the caller then runs
    /// <see cref="FileName"/> with <see cref="Arguments"/>, or, with no <see cref="FileName"/>, goes on with WinGet. A result is final, except one that says
    /// <see cref="CommandResult.LeaveToWinget"/>: WinGet is used then too.
    /// </summary>
    public Func<IProgress<CommandOutput>?, CancellationToken, Task<CommandResult?>>? InProcess { get; init; }
    /// <summary>How <see cref="InProcess"/> does the work, for the trail ("its COM interface"). Null reads as "its own updater".</summary>
    public string? InProcessMethod { get; init; }
    /// <summary>The update is complete when <see cref="InProcess"/> returns. False when it only starts a background updater (Firefox's), so <see cref="Background"/> stays and a version that has not changed yet is not a failure.</summary>
    public bool InProcessWaits { get; init; } = true;
}

/// <summary>
/// Tier 1 of an update: some apps are kept current by their own engine, and WinGet fights it (Visual Studio, Microsoft 365) or cannot do it at all (Edge and Chrome update
/// themselves; so do Discord and Vivaldi, whose own updaters run in the person's profile and show or start the app). Where such an engine is installed in a place only administrators can change, it is run directly. An updater in the person's own profile (Roblox, a per-user
/// Chrome) is run only when Windows vouches for its signature (certificate not revoked) and the signer is the app's publisher, and only without administrator rights: a program
/// anyone running as this account could replace is never trusted by its location. Nothing is guessed: no engine, no match, or an updater that fails either test, and the caller goes on with WinGet.
/// <para>Five kinds of own updater are known beside the browsers and Microsoft's: the Squirrel.Windows apps (<c>Update.exe --processStart</c>: the ones in <see cref="KnownSquirrels"/> by their WinGet id, and any other
/// Squirrel app by the <c>Update.exe --uninstall</c> command of its uninstall entry, with its main program found and signature-checked together with <c>Update.exe</c>), the VS Code family (<see cref="VsCodeUpdater"/>:
/// VS Code, Cursor, Windsurf), the apps whose vendor publishes a feed and a silent setup program (<see cref="VendorFeedUpdater"/>: Signal, Notion, Bitwarden, Obsidian, Telegram Desktop), and the self-updaters of
/// <see cref="Headfuls"/> that update when asked (Vivaldi's update notifier, Git for Windows). A windowed app that only updates when it is started and quit (Spotify, Zoom, 1Password) has none: starting it would block the
/// update until the person closed it, so it goes to WinGet and its recovery.</para>
/// </summary>
public sealed partial class NativeUpdate(ICommandRunner runner, IUninstallHost host)
{
    public string ProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public string ProgramFilesX86 { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public string CommonProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
    public Func<string, bool> FileExists { get; init; } = File.Exists;
    public Func<string, bool> FolderExists { get; init; } = Directory.Exists;
    /// <summary>Why a program must not run with administrator rights, or null when it may (<see cref="ElevatedProgram.ProtectedPathProblem"/>). Replaceable in tests.</summary>
    public Func<string, string?> ProtectedProblem { get; init; } = ElevatedProgram.ProtectedPathProblem;
    /// <summary>The current user's local application data folder, where per-user apps and updaters live.</summary>
    public string LocalAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    /// <summary>The folders directly inside a folder. Replaceable in tests.</summary>
    public Func<string, IEnumerable<string>> SubFolders { get; init; } = DefaultSubFolders;
    /// <summary>The programs (<c>*.exe</c>) directly inside a folder: where a Squirrel app's own program is looked for. Replaceable in tests.</summary>
    public Func<string, IEnumerable<string>> Files { get; init; } = DefaultFiles;
    /// <summary>Whether a file is a link (symbolic link or junction) that could be pointed at another program. Replaceable in tests.</summary>
    public Func<string, bool> IsLink { get; init; } = DefaultIsLink;
    /// <summary>Windows' verdict on a file's Authenticode signature (revocation checked) and who signed it. Replaceable in tests.</summary>
    public Func<string, (InstallerSignature Signature, string Signer)> Verify { get; init; } = DefaultVerify;
    /// <summary>Visual Studio Code has no updater program: its update service, the installer it names and that installer's checks are in <see cref="VsCodeUpdater"/>. Replaceable in tests.</summary>
    public VsCodeUpdater VsCode { get; init; } = new(runner, host);
    /// <summary>Signal, Notion, Bitwarden, Obsidian and Telegram Desktop are updated by the setup program their vendor's feed names, checked before it runs (<see cref="VendorFeedUpdater"/>). Replaceable in tests.</summary>
    public VendorFeedUpdater VendorFeed { get; init; } = new(runner, host);

    /// <summary>Opens a browser updater's on-demand COM interface: its ProgID and the application id of the app. Null (the default) leaves the COM path off, so only the command line is used; the app sets <see cref="OmahaComUpdater.OpenBundle"/>. Replaceable in tests.</summary>
    public Func<string, string, IOmahaBundle>? OpenOmaha { get; init; }
    /// <summary>Whether an Omaha application id is registered under the updater's <c>Clients</c> key for the PC (true) or for this account (false): where the browser is installed. Replaceable in tests.</summary>
    public Func<bool, string, string, bool> ClientRegistered { get; init; } = DefaultClientRegistered;
    /// <summary>The program that serves a per-user updater's COM class, or null. Replaceable in tests.</summary>
    public Func<string, string?> ComServer { get; init; } = DefaultComServer;
    /// <summary>Whether a browser's updater is Omaha 4 (Chromium Updater), which dropped <c>/ua</c> and understands <c>--wake</c> instead. Replaceable in tests.</summary>
    public Func<string, bool> IsOmaha4 { get; init; } = DefaultIsOmaha4;
    /// <summary>How often the on-demand interface is asked how far the update has got.</summary>
    public TimeSpan OmahaPoll { get; init; } = TimeSpan.FromMilliseconds(400);

    private static bool DefaultClientRegistered(bool machine, string clients, string appId)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            // Registry32 is HKLM\SOFTWARE\WOW6432Node: the 32-bit updater of a PC-wide browser registers there.
            foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry32, Microsoft.Win32.RegistryView.Registry64 })
            {
                using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(machine ? Microsoft.Win32.RegistryHive.LocalMachine : Microsoft.Win32.RegistryHive.CurrentUser, view);
                using var key = root.OpenSubKey($@"SOFTWARE\{clients}\{appId}");
                if (key is not null) return true;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return false;
    }

    private static string? DefaultComServer(string progId)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var progKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"Software\Classes\{progId}\CLSID");
            if (progKey?.GetValue("") is not string clsid) return null;
            // Per-user Omaha 4 (GoogleUpdate.Update3WebUser) registers its 32-bit CLSID under WOW6432Node.
            foreach (var subkey in new[] { $@"Software\Classes\CLSID\{clsid}\LocalServer32", $@"Software\Classes\WOW6432Node\CLSID\{clsid}\LocalServer32" })
            {
                using var server = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subkey);
                if (server?.GetValue("") is not string command) continue;
                var end = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (end >= 0) return command[..(end + 4)].Trim().Trim('"');
            }
            return null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    private static bool DefaultIsOmaha4(string updater)
    {
        try
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(updater);
            // Omaha 3 is 1.3.x; the Chromium Updater is numbered like the browser (159.0.x) and calls itself an updater ("Google Updater (x64)").
            if (info.FileMajorPart >= 100 || info.ProductName?.Contains("Updater", StringComparison.OrdinalIgnoreCase) == true) return true;
            // It also keeps its own versions in a GoogleUpdater folder beside Update, and leaves a copy of itself as GoogleUpdate.exe.
            var folder = Path.GetDirectoryName(updater);
            return folder is not null && Path.GetDirectoryName(folder) is { } vendor && Directory.Exists(Path.Combine(vendor, "GoogleUpdater"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static IEnumerable<string> DefaultSubFolders(string folder)
    {
        try { return Directory.EnumerateDirectories(folder).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static IEnumerable<string> DefaultFiles(string folder)
    {
        try { return Directory.EnumerateFiles(folder, "*.exe").ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    // Version folders are named by a hash, so the newest is the one created last.
    internal static DateTime Created(string folder)
    {
        try { return Directory.GetCreationTimeUtc(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return DateTime.MinValue; }
    }

    internal static bool DefaultIsLink(string path)
    {
        try { var file = new FileInfo(path); return file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return true; }
    }

    internal static (InstallerSignature Signature, string Signer) DefaultVerify(string path) =>
        OperatingSystem.IsWindows() ? InstallerTrust.Verify(path) : (InstallerSignature.Unknown, "");

    // One Omaha updater serves every channel of a browser (Stable, Beta, Dev, Canary/Nightly): the channels share the updater's folder and the signer.
    // ProgIdPrefix + Machine/User is the updater's on-demand COM class; Clients is its registry key of installed apps, which holds each app's application id (Apps).
    private sealed record Omaha(string Name, string Folder, string File, string Publisher, string ProgIdPrefix, string Clients, IReadOnlyDictionary<string, string> Apps);
    private static readonly Omaha Edge = new("Microsoft Edge", @"Microsoft\EdgeUpdate", "MicrosoftEdgeUpdate.exe", "Microsoft Corporation", "MicrosoftEdgeUpdate.Update3Web", @"Microsoft\EdgeUpdate\Clients", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft.Edge"] = "{56EB18F8-B008-4CBD-B6D2-8C97FE7E9062}", ["Microsoft.Edge.Beta"] = "{2CD8A007-E189-409D-A2C8-9AF4EF3C72AA}",
        ["Microsoft.Edge.Dev"] = "{0D50BFEC-CD6A-4F9A-964C-C7416E3ACB10}", ["Microsoft.Edge.Canary"] = "{65C35B14-6C1D-4122-AC46-7148CC9D6497}"
    });
    private static readonly Omaha Chrome = new("Google Chrome", @"Google\Update", "GoogleUpdate.exe", "Google LLC", "GoogleUpdate.Update3Web", @"Google\Update\Clients", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Google.Chrome"] = "{8A69D345-D564-463C-AFF1-A69D9E530F96}", ["Google.Chrome.EXE"] = "{8A69D345-D564-463C-AFF1-A69D9E530F96}",
        ["Google.Chrome.Beta"] = "{8237E44A-0054-442C-B6B6-EA0509993955}", ["Google.Chrome.Beta.EXE"] = "{8237E44A-0054-442C-B6B6-EA0509993955}",
        ["Google.Chrome.Dev"] = "{401C381F-E0DE-4B85-8BD8-3F3F14FBDA57}", ["Google.Chrome.Dev.EXE"] = "{401C381F-E0DE-4B85-8BD8-3F3F14FBDA57}",
        ["Google.Chrome.Canary"] = "{4EA16AC7-FD5A-47C3-875B-DBF4A2008C20}"
    });
    private static readonly Omaha Brave = new("Brave", @"BraveSoftware\Update", "BraveUpdate.exe", "Brave Software", "BraveUpdate.Update3Web", @"BraveSoftware\Update\Clients", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Brave.Brave"] = "{AFE6A462-C574-4B8A-AF43-4CC60DF4563B}", ["Brave.Brave.Beta"] = "{103BD053-949B-43A8-9120-2E424887DE11}",
        ["Brave.Brave.Dev"] = "{CB2150F2-595F-4633-891A-E39720CE0531}", ["Brave.Brave.Nightly"] = "{C6CB981E-DB30-4876-8639-109F8933582C}"
    });

    // WinGet ids: Chrome has an MSI (Google.Chrome) and an .EXE (Google.Chrome.EXE) build of each of Stable, Beta and Dev, and Canary.
    [GeneratedRegex(@"^Google\.Chrome(?:\.(?:Beta|Dev))?(?:\.EXE)?$|^Google\.Chrome\.Canary$", RegexOptions.IgnoreCase)]
    private static partial Regex ChromeId();

    [GeneratedRegex(@"^Microsoft\.Edge(?:\.(?:Beta|Dev|Canary))?$", RegexOptions.IgnoreCase)]
    private static partial Regex EdgeId();

    [GeneratedRegex(@"^Brave\.Brave(?:\.(?:Beta|Dev|Nightly))?$", RegexOptions.IgnoreCase)]
    private static partial Regex BraveId();

    // Opera, Opera GX and Opera Air, each with its Beta and Developer builds.
    [GeneratedRegex(@"^Opera\.(?<product>Opera|OperaGX|OperaAir)(?:\.(?:Beta|Dev|Developer))?$", RegexOptions.IgnoreCase)]
    private static partial Regex OperaId();

    private static Omaha? BrowserFor(string id) => ChromeId().IsMatch(id) ? Chrome : EdgeId().IsMatch(id) ? Edge : BraveId().IsMatch(id) ? Brave : null;

    [GeneratedRegex(@"^Microsoft\.VisualStudio\.(?:(\d{4})\.)?(Community|Professional|Enterprise|BuildTools)(\.(?:Preview|Insiders))?$", RegexOptions.IgnoreCase)]
    private static partial Regex VisualStudioId();

    /// <summary>Whether a WinGet package id is one of Visual Studio's editions (Community, Professional, Enterprise, Build Tools, with or without a year, Preview or Insiders).</summary>
    public static bool IsVisualStudioId(string id) => VisualStudioId().IsMatch(id);

    // Roblox by its WinGet id, or by the key its installer registers (ARP\User\X64\roblox-player).
    [GeneratedRegex(@"^(?:Roblox\.(?<winget>Roblox|RobloxStudio)|ARP\\[^\\]+\\[^\\]+\\roblox-(?<arp>player|studio))$", RegexOptions.IgnoreCase)]
    private static partial Regex RobloxId();

    // Firefox's and Thunderbird's ids carry a locale after the edition (Mozilla.Firefox.de, Mozilla.Firefox.ESR.en-GB); the edition alone says which product folder and feed are meant.
    [GeneratedRegex(@"^Mozilla\.Firefox(?:\.(?<edition>Beta|DeveloperEdition|ESR))?(?:\.[A-Za-z]{2,3}(?:-[A-Za-z0-9]+)*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex FirefoxId();

    [GeneratedRegex(@"^Mozilla\.Thunderbird(?:\.(?<edition>Beta|ESR))?(?:\.[A-Za-z]{2,3}(?:-[A-Za-z0-9]+)*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ThunderbirdId();

    /// <summary>A Squirrel.Windows app TidyWindow knows by its WinGet id: its name, its folder under <c>%LOCALAPPDATA%</c> (where its <c>Update.exe</c> lives), its main program and the companies that sign it.</summary>
    private sealed record SquirrelApp(string Name, string Folder, string Exe, string[] Publishers);

    // Squirrel installs per user: Update.exe sits in the app's folder and the app itself in its newest app-<version> folder. (Discord is no longer one of these: see Discord.)
    private static readonly Dictionary<string, SquirrelApp> KnownSquirrels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GitHub.GitHubDesktop"] = new("GitHub Desktop", "GitHubDesktop", "GitHubDesktop.exe", ["GitHub"]),
        ["SlackTechnologies.Slack"] = new("Slack", "slack", "slack.exe", ["Slack Technologies", "Salesforce"]),
        ["Postman.Postman"] = new("Postman", "Postman", "Postman.exe", ["Postman"]),
        ["Figma.Figma"] = new("Figma", "Figma", "Figma.exe", ["Figma"])
    };

    /// <summary>
    /// An app whose own program updates it when asked and then ends: the program to run and its switches, the folders it may be in (the registry's own folder, if any, is given to
    /// <paramref name="Folders"/>) and the companies that sign it. Whatever is outside Program Files must carry a valid signature of one of them (<c>RefusedUserScoped</c>). A windowed app that only updates when
    /// it is started is not one of these: starting it would not end until the person quit it.
    /// </summary>
    private sealed record HeadfulApp(string Name, string File, string[] Arguments, string[] Publishers, Func<NativeUpdate, string?, IEnumerable<string>> Folders);

    private static IEnumerable<string> Within(string? folder, params string[] relative) => folder is null ? [] : relative.Select(x => x.Length == 0 ? folder : Path.Combine(folder, x));

    private static readonly Dictionary<string, HeadfulApp> Headfuls = new(StringComparer.OrdinalIgnoreCase)
    {
        // Vivaldi: its update notifier checks and applies a new version; Snapshot has its own folders.
        ["Vivaldi.Vivaldi"] = new("Vivaldi", "update_notifier.exe", ["--auto-check"], ["Vivaldi Technologies AS"],
            (n, where) => [.. Within(where, "", "Application"), Path.Combine(n.ProgramFiles, "Vivaldi", "Application"), Path.Combine(n.LocalAppData, "Vivaldi", "Application")]),
        ["Vivaldi.Vivaldi.Snapshot"] = new("Vivaldi Snapshot", "update_notifier.exe", ["--auto-check"], ["Vivaldi Technologies AS"],
            (n, where) => [.. Within(where, "", "Application"), Path.Combine(n.ProgramFiles, "Vivaldi Snapshot", "Application"), Path.Combine(n.LocalAppData, "Vivaldi Snapshot", "Application")])
    };

    // Git for Windows updates itself on request: git.exe downloads and starts its own signed installer. It has a method of its own because its exit code says what happened (see GitResult).
    private const string GitId = "Git.Git";
    private static readonly HeadfulApp GitForWindows = new("Git for Windows", "git.exe", ["update-git-for-windows", "--yes"], ["Johannes Schindelin", "Git for Windows"],
        (n, where) => [.. Within(where, "cmd", "bin"), Path.Combine(n.ProgramFiles, "Git", "cmd"), Path.Combine(n.LocalAppData, "Programs", "Git", "cmd")]);

    /// <summary>
    /// Whether TidyWindow knows an updater of the app's own for this package id (Visual Studio, Microsoft 365, the browsers, VS Code and its forks Cursor and Windsurf, Roblox, Git for Windows, the apps of
    /// <see cref="VendorFeedUpdater"/>, and the Squirrel and headful apps of <see cref="KnownSquirrels"/> and <see cref="Headfuls"/>). It does not say the updater is installed. A Squirrel app that is in neither list is recognised by its uninstall entry: use <see cref="Handles(ManagedPackage)"/>.
    /// </summary>
    public static bool Handles(string id) =>
        VisualStudioId().IsMatch(id) || RobloxId().IsMatch(id) || id.Equals("Microsoft.Office", StringComparison.OrdinalIgnoreCase) || BrowserFor(id) is not null || OperaId().IsMatch(id)
        || VsCodeUpdater.Handles(id) || FirefoxId().IsMatch(id) || ThunderbirdId().IsMatch(id) || KnownSquirrels.ContainsKey(id) || Headfuls.ContainsKey(id) || id.Equals(GitId, StringComparison.OrdinalIgnoreCase) || VendorFeedUpdater.Handles(id) || DiscordApp.Handles(id);

    /// <summary>Whether TidyWindow has an updater of the app's own for it: one it knows by the app's package id (<see cref="Handles(string)"/>), or the app is a Squirrel.Windows app (<see cref="IsSquirrel"/>).</summary>
    public static bool Handles(ManagedPackage app) => Handles(app.UpdateId) || DiscordApp.Match(app) is not null || IsSquirrel(app);

    /// <summary>
    /// Whether the app is a Squirrel.Windows install WinGet or the registry lists: its uninstall command is <c>Update.exe --uninstall</c>. Read from the command alone, nothing on disk is touched. A Store app and a
    /// portable app have no such entry.
    /// </summary>
    public static bool IsSquirrel(ManagedPackage app) =>
        app.Manager == ManagerKind.Winget && app.Origin != AppOrigin.StoreApp && app.Origin != AppOrigin.Portable && SquirrelUpdateExe(app.UninstallString) is not null;

    /// <summary>
    /// The <c>Update.exe</c> an uninstall command runs with <c>--uninstall</c> (<c>"C:\Users\x\AppData\Local\Linear\Update.exe" --uninstall -s</c>, quoted or not), or null when the command is anything else.
    /// </summary>
    internal static string? SquirrelUpdateExe(string? command)
    {
        var text = command?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        string path, rest;
        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            if (end < 0) return null;
            (path, rest) = (text[1..end].Trim(), text[(end + 1)..]);
        }
        else
        {
            var end = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (end < 0) return null;
            (path, rest) = (text[..(end + 4)], text[(end + 4)..]);
            if (rest.Length > 0 && !char.IsWhiteSpace(rest[0])) return null;
        }
        if (path.Length == 0 || !Path.GetFileName(path).Equals("Update.exe", StringComparison.OrdinalIgnoreCase)) return null;
        return rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Any(x => x.Trim('"').Equals("--uninstall", StringComparison.OrdinalIgnoreCase)) ? path : null;
    }

    /// <summary>
    /// Edge listed as a Microsoft Store package (<c>MSIX\Microsoft.MicrosoftEdge.Stable_…</c>, as Windows 11 shows it). It is still updated by its own Omaha updater, not by the Store, so it is the one
    /// Store app this class plans for. <see cref="VendorUpdateCheck"/> uses the same rule, so it offers a vendor update only where this class will install it.
    /// </summary>
    public static bool IsStoreEdge(ManagedPackage app) => app.Manager == ManagerKind.Winget && app.Origin == AppOrigin.StoreApp && EdgeId().IsMatch(app.UpdateId);

    /// <summary>The updater to run for <paramref name="app"/> and, when the app has one that could not be used, the reason (so the trail can say why WinGet was used).</summary>
    public async Task<(NativeUpdatePlan? Plan, string? Note)> PlanAsync(ManagedPackage app, bool interactive, CancellationToken token)
    {
        // A registry program WinGet never tied to a package (ARP\Machine\X86\Google Chrome) has its package id in CatalogId once the catalog proved who it is; either way the same engine is meant.
        var id = app.UpdateId;
        if (app.Manager != ManagerKind.Winget || app.Origin == AppOrigin.StoreApp && !IsStoreEdge(app) || app.Origin == AppOrigin.Portable || !Handles(app)) return (null, null);
        // Discord has an updater of its own kind, whatever the key it was found by.
        if (DiscordApp.Match(app) is { } discord) return Discord(app, discord);
        // Not an app TidyWindow knows by its id: a Squirrel app found by its uninstall entry.
        if (!Handles(id)) return GenericSquirrel(app);
        if (RobloxId().Match(id) is { Success: true } roblox) return Roblox(app, roblox.Groups["winget"].Success ? roblox.Groups["winget"].Value.Equals("RobloxStudio", StringComparison.OrdinalIgnoreCase) : roblox.Groups["arp"].Value.Equals("studio", StringComparison.OrdinalIgnoreCase), interactive);
        if (VisualStudioId().Match(id) is { Success: true } vs) return await VisualStudioAsync(app, vs, interactive, token).ConfigureAwait(false);
        if (id.Equals("Microsoft.Office", StringComparison.OrdinalIgnoreCase))
        {
            var client = Path.Combine(CommonProgramFiles, "Microsoft Shared", "ClickToRun", "OfficeC2RClient.exe");
            if (!FileExists(client)) return (null, "Microsoft 365’s own updater (OfficeC2RClient) was not found, so TidyWindow used WinGet.");
            if (Refused(client, "Microsoft 365’s updater") is { } refused) return (null, refused);
            return (new("Microsoft 365’s own updater", client, ["/update", "user", $"displaylevel={(interactive ? "true" : "false")}", "forceappshutdown=false"], false, Background: true), null);
        }
        if (OperaId().Match(id) is { Success: true } opera) return Opera(app, opera.Groups["product"].Value);
        if (KnownSquirrels.TryGetValue(id, out var squirrel)) return KnownSquirrel(app, squirrel);
        if (Headfuls.TryGetValue(id, out var headful)) return Headful(app, headful);
        if (id.Equals(GitId, StringComparison.OrdinalIgnoreCase)) return Git(app);
        if (VendorFeedUpdater.Handles(id)) return VendorFeed.Plan(app, interactive);
        if (VsCodeUpdater.Handles(id)) return VsCode.Plan(app, interactive);
        if (FirefoxId().Match(id) is { Success: true } firefox) return Mozilla(app, thunderbird: false, firefox.Groups["edition"].Value);
        if (ThunderbirdId().Match(id) is { Success: true } thunderbird) return Mozilla(app, thunderbird: true, thunderbird.Groups["edition"].Value);
        var browser = BrowserFor(id)!;
        // The PC-wide updater (an administrators-only folder) first; a per-user installation keeps its updater in the person's own profile and is trusted by its signature instead.
        var updater = Path.Combine(ProgramFilesX86, browser.Folder, browser.File);
        string? blocked = null;
        var machineOk = false;
        if (FileExists(updater))
        {
            blocked = Refused(updater, $"{browser.Name}’s updater");
            machineOk = blocked is null;
        }
        var perUser = Path.Combine(LocalAppData, browser.Folder, browser.File);
        var userExists = FileExists(perUser);
        // Where the browser is installed, when its updater can be asked directly: true for this PC, false for this account, null when the command line is all there is.
        var appId = OpenOmaha is not null && browser.Apps.TryGetValue(id, out var known) ? known : null;
        var scope = appId is null ? null : OmahaScope(app, browser, appId, machineOk, userExists);
        if (machineOk && scope != false) return (BrowserPlan(browser, updater, machine: true, scope == true ? appId : null), null);
        if (userExists)
        {
            var untrusted = RefusedUserScoped(perUser, $"{browser.Name}’s updater", browser.Publisher);
            if (untrusted is null) return (BrowserPlan(browser, perUser, machine: false, scope == false ? appId : null), null);
            // The per-user copy was the one registered but is not trusted: the PC-wide updater, which is, still runs from its command line.
            return machineOk ? (BrowserPlan(browser, updater, machine: true, null), null) : (null, untrusted);
        }
        return (null, blocked ?? $"{browser.Name}’s own updater was not found, so TidyWindow used WinGet.");
    }

    /// <summary>Which of the two installations of a browser to update through its COM interface: true for the PC-wide one, false for the per-user one, null for neither (not registered with the updater).</summary>
    private bool? OmahaScope(ManagedPackage app, Omaha browser, string appId, bool machineOk, bool userExists)
    {
        var (forMachine, forUser) = (app.Id.Contains(@"ARP\Machine\", StringComparison.OrdinalIgnoreCase), app.Id.Contains(@"ARP\User\", StringComparison.OrdinalIgnoreCase));
        var machine = machineOk && !forUser && ClientRegistered(true, browser.Clients, appId);
        var user = userExists && !forMachine && ClientRegistered(false, browser.Clients, appId);
        // Both registered: the install folder tells them apart; without it the PC-wide one wins, as it does for the command line.
        if (machine && user) return !(app.InstallLocation is { Length: > 0 } where && where.StartsWith(LocalAppData, StringComparison.OrdinalIgnoreCase));
        return machine ? true : user ? false : null;
    }

    /// <summary>The updater's command line (Omaha 4 dropped <c>/ua</c> and has <c>--wake</c>, which obeys the scheduler's cooldown) and, with an application id, its COM interface.</summary>
    private NativeUpdatePlan BrowserPlan(Omaha browser, string updater, bool machine, string? appId)
    {
        string[] arguments = IsOmaha4(updater) ? machine ? ["--wake", "--system"] : ["--wake"] : ["/ua", "/installsource", "scheduler"];
        var plan = new NativeUpdatePlan($"{browser.Name}’s own updater", updater, arguments, false, Background: true, SignedBy: machine ? null : browser.Publisher);
        if (appId is null || OpenOmaha is not { } open) return plan;
        var progId = browser.ProgIdPrefix + (machine ? "Machine" : "User");
        // A per-user COM class names its own server in the account's registry: it must be either the verified updater itself (Omaha 3) or a verified, signed binary under the
        // same vendor folder (Omaha 4 keeps updater.exe under Google\GoogleUpdater\<version>\) that is held open while COM runs.
        string? heldServer = null;
        if (!machine)
        {
            if (ComServer(progId) is not { } server) return plan;
            var sameFile = Path.GetFullPath(server).Equals(Path.GetFullPath(updater), StringComparison.OrdinalIgnoreCase);
            if (!sameFile)
            {
                var vendorRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(updater)));
                var underVendor = vendorRoot is not null && Path.GetFullPath(server).StartsWith(vendorRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (!underVendor || !FileExists(server) || RefusedUserScoped(server, $"{browser.Name}’s updater", browser.Publisher) is not null) return plan;
                heldServer = server;
            }
        }
        return plan with
        {
            InProcessMethod = "its COM interface",
            InProcess = async (progress, token) =>
            {
                IDisposable? serverHold = null;
                if (heldServer is not null)
                {
                    var (hold, problem) = Hold(plan with { FileName = heldServer });
                    if (problem is not null) return null;
                    serverHold = hold;
                }
                using (serverHold) return await OmahaComUpdater.RunAsync(() => open(progId, appId), PackageService.OperationTimeout, OmahaPoll, progress, token).ConfigureAwait(false);
            }
        };
    }

    /// <summary>Roblox updates itself: its own bootstrapper, next to the client in the newest <c>Versions\version-…</c> folder, downloads and installs the new version for this account.</summary>
    private (NativeUpdatePlan?, string?) Roblox(ManagedPackage app, bool studio, bool interactive)
    {
        var (name, client, bootstrapper) = studio ? ("Roblox Studio", "RobloxStudioBeta.exe", "RobloxStudioInstaller.exe") : ("Roblox Player", "RobloxPlayerBeta.exe", "RobloxPlayerInstaller.exe");
        // The folder the registry names first, then the newest version folder of this account that holds the client; the client has to be there, or the app is not installed (Studio's shortcut alone is not Studio).
        var folders = new List<string>();
        if (app.InstallLocation is { Length: > 0 } where && Path.IsPathFullyQualified(where)) folders.Add(where);
        var versions = Path.Combine(LocalAppData, "Roblox", "Versions");
        folders.AddRange(SubFolders(versions).Where(x => Path.GetFileName(x).StartsWith("version-", StringComparison.OrdinalIgnoreCase)).OrderByDescending(Created));
        var folder = folders.FirstOrDefault(x => FileExists(Path.Combine(x, client)) && FileExists(Path.Combine(x, bootstrapper)));
        if (folder is null) return (null, $"{name}’s own updater ({bootstrapper}) was not found next to {client}, so TidyWindow used WinGet.");
        var file = Path.Combine(folder, bootstrapper);
        if (RefusedUserScoped(file, $"{name}’s updater", "Roblox Corporation") is { } refused) return (null, refused);
        // The bootstrapper hands extraction and registration to a child process and can exit 0 before the new version-* folder and its uninstall entry land (seconds later in practice),
        // so the late verification delays are allowed to wait for it.
        return (new($"{name}’s own updater", file, interactive ? [] : ["-background"], false, Background: true, SignedBy: "Roblox Corporation"), null);
    }

    // Opera has signed as "Opera Software AS" and, since 2020, "Opera Norway AS": one word of the name both share, the way "Google LLC" stands for Google, and the legal suffix is ignored (InstallerTrust.SamePublisher).
    private const string OperaPublisher = "Opera";

    /// <summary>
    /// Opera updates itself: <c>opera_autoupdate.exe</c> checks for and installs the new version for this account. It is looked for in the folder the registry names, then in the standard folders
    /// (Program Files, <c>%LOCALAPPDATA%\Programs</c>), directly in the folder or in its newest version folder (<c>&lt;version&gt;\opera_autoupdate.exe</c>, <c>&lt;version&gt;\autoupdate\opera_autoupdate.exe</c>).
    /// In Program Files only administrators can change it; in the person's profile it must carry a valid signature of Opera.
    /// </summary>
    private (NativeUpdatePlan?, string?) Opera(ManagedPackage app, string product)
    {
        var (name, folderName) = product.ToLowerInvariant() switch { "operagx" => ("Opera GX", "Opera GX"), "operaair" => ("Opera Air", "Opera Air"), _ => ("Opera", "Opera") };
        var roots = new List<string>();
        if (app.InstallLocation?.Trim().Trim('"') is { Length: > 0 } where && Path.IsPathFullyQualified(where)) roots.Add(where);
        roots.Add(Path.Combine(ProgramFiles, folderName));
        roots.Add(Path.Combine(LocalAppData, "Programs", folderName));
        const string Updater = "opera_autoupdate.exe";
        var file = roots.Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(root =>
        {
            var newest = SubFolders(root).Where(x => char.IsAsciiDigit(Path.GetFileName(x).FirstOrDefault())).OrderByDescending(x => Version.TryParse(Path.GetFileName(x), out var number) ? number : new Version()).ThenByDescending(Created).FirstOrDefault();
            string[] places = [Path.Combine(root, Updater), Path.Combine(root, "autoupdate", Updater)];
            return newest is null ? places : [.. places, Path.Combine(newest, Updater), Path.Combine(newest, "autoupdate", Updater)];
        }).FirstOrDefault(FileExists);
        if (file is null) return (null, $"{name}’s own updater ({Updater}) was not found, so TidyWindow used WinGet.");
        if (RefusedUserScoped(file, $"{name}’s updater", OperaPublisher) is { } refused) return (null, refused);
        // Only a file outside the protected folders is trusted by its signature, and so held and checked again right before it starts.
        var signedBy = ProtectedProblem(file) is null ? null : OperaPublisher;
        return (new($"{name}’s own updater", file, ["--scheduledtask", "--bypasslauncher"], false, Background: true, SignedBy: signedBy), null);
    }

    private static string? InstallFolder(ManagedPackage app) =>
        app.InstallLocation?.Trim().Trim('"') is { Length: > 0 } where && Path.IsPathFullyQualified(where) ? where : null;

    /// <summary>
    /// A Squirrel.Windows app TidyWindow knows (Discord and its channels, GitHub Desktop, Slack, Postman, Figma) updates itself through <c>Update.exe --processStart &lt;app.exe&gt;</c>: it checks for, downloads and applies a
    /// new version and then starts the app (so the window shows, headful). <c>Update.exe</c> sits in the app's folder under <c>%LOCALAPPDATA%</c>; the registry often names the <c>app-1.0.xxxx</c> folder inside it, so its parent is tried too.
    /// It lives in the person's profile, so it must carry a valid signature of one of the app's companies.
    /// </summary>
    private (NativeUpdatePlan?, string?) KnownSquirrel(ManagedPackage app, SquirrelApp squirrel)
    {
        const string Updater = "Update.exe";
        var candidates = new List<string>();
        if (InstallFolder(app) is { } where)
        {
            candidates.Add(Path.Combine(where, Updater));
            if (Path.GetDirectoryName(where.TrimEnd('\\', '/')) is { Length: > 0 } parent) candidates.Add(Path.Combine(parent, Updater));
        }
        candidates.Add(Path.Combine(LocalAppData, squirrel.Folder, Updater));
        var file = candidates.Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(FileExists);
        if (file is null) return (null, $"{squirrel.Name}’s own updater ({Updater}) was not found, so TidyWindow used WinGet.");
        if (RefusedUserScoped(file, $"{squirrel.Name}’s updater", squirrel.Publishers, out var publisher) is { } refused) return (null, refused);
        return (new($"{squirrel.Name}’s own updater", file, ["--processStart", squirrel.Exe], Elevate: false, Background: true, SignedBy: publisher), null);
    }

    /// <summary>
    /// Discord (and its PTB and Canary channels) updates itself when it is <b>started cold</b>: its launcher (<c>Discord.exe</c> in the channel's folder, which reads <c>install-state/app.toml</c>; older installs have Squirrel's
    /// <c>Update.exe --processStart</c>) asks <c>updates.discord.com</c> with this PC's <c>install_id</c>, applies what it is given, and starts the new version. When Discord is already running, even only in the tray, the launcher
    /// only hands over to the running copy, which never checks for an update: nothing would change. So nothing is started then, and the person is told to quit Discord; WinGet is not tried either (it would install a version
    /// the PC's rollout has not reached, and Discord would put the older one back at its next start). The launcher is signature-checked and held like any updater in the person's profile.
    /// </summary>
    private (NativeUpdatePlan?, string?) Discord(ManagedPackage app, DiscordTarget discord)
    {
        const string Updater = "Update.exe";
        string? root = null, file = null; string[] arguments = [];
        foreach (var candidate in DiscordApp.Roots(app.InstallLocation, discord, LocalAppData))
        {
            if (FileExists(Path.Combine(candidate, discord.Exe))) { (root, file, arguments) = (candidate, Path.Combine(candidate, discord.Exe), []); break; }
            if (FileExists(Path.Combine(candidate, Updater))) { (root, file, arguments) = (candidate, Path.Combine(candidate, Updater), ["--processStart", discord.Exe]); break; }
        }
        if (root is null || file is null) return (null, $"{discord.Name}’s own updater ({discord.Exe}) was not found, so TidyWindow used WinGet.");
        if (RefusedUserScoped(file, $"{discord.Name}’s updater", ["Discord Inc."], out var publisher) is { } refused) return (null, refused);
        var (folder, launcher, switches, name) = (root, file, arguments, discord.Name);
        return (new NativeUpdatePlan($"{name}’s own updater", launcher, switches, false, Background: true, SignedBy: publisher)
        {
            InProcessMethod = "its launcher",
            InProcessWaits = false,
            InProcess = async (progress, token) => host.RunningProgramsIn(folder).Count > 0
                ? new CommandResult(-1, "", $"{name} is currently running (including in the system tray). Quit {name} completely from the tray icon and try updating again.")
                : await runner.RunAsync(new CommandSpec(launcher, switches, PackageService.OperationTimeout) { Progress = progress, MayShowInstaller = true }, token).ConfigureAwait(false)
        }, null);
    }

    // Programs in an app-<version> folder that are part of the app but are not the app: they are never the program Update.exe is asked to start.
    private static readonly string[] HelperWords = ["crash", "helper", "elevat", "stub", "updater"];

    private static bool IsHelperProgram(string fileName) =>
        fileName.Equals("Update.exe", StringComparison.OrdinalIgnoreCase) || fileName.Equals("Squirrel.exe", StringComparison.OrdinalIgnoreCase) || fileName.StartsWith("unins", StringComparison.OrdinalIgnoreCase)
        || HelperWords.Any(x => fileName.Contains(x, StringComparison.OrdinalIgnoreCase));

    private static string Squash(string text) => new string(text.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    [GeneratedRegex(@"^app-(?<version>\d+(?:\.\d+){0,3})", RegexOptions.IgnoreCase)]
    private static partial Regex SquirrelFolder();

    // app-1.0.9272 → 1.0.9272; a folder whose name carries no version sorts last and is told apart by when it was created.
    private static Version SquirrelVersion(string folder)
    {
        if (SquirrelFolder().Match(Path.GetFileName(folder)) is not { Success: true } match) return new Version(0, 0);
        var text = match.Groups["version"].Value;
        return Version.TryParse(text.Contains('.') ? text : text + ".0", out var version) ? version : new Version(0, 0);
    }

    /// <summary>
    /// Any other Squirrel.Windows app (Linear, Loom, Insomnia…) is found by its uninstall entry (<c>Update.exe --uninstall</c>): <c>Update.exe</c> is that program, and the app's own program is the one in the newest
    /// <c>app-&lt;version&gt;</c> folder next to it that is not a helper (the one named like the app, else the only one). Nothing is guessed: no such program, or several that cannot be told apart, and WinGet is used.
    /// Because the program to start was found, not named, both files must carry a valid signature of the same company (and of the publisher the entry names), and neither may be a link; a copy anyone running as this account
    /// could change is never run while TidyWindow has administrator rights.
    /// </summary>
    private (NativeUpdatePlan?, string?) GenericSquirrel(ManagedPackage app)
    {
        const string Updater = "Update.exe";
        var what = $"{app.Name}’s updater";
        if (SquirrelUpdateExe(app.UninstallString) is not { } updateExe || !Path.IsPathFullyQualified(updateExe) || !FileExists(updateExe))
            return (null, $"{app.Name}’s own updater ({Updater}) was not found, so TidyWindow used WinGet.");
        string Said(string reason) => Declined(what, updateExe, reason);
        var root = Path.GetDirectoryName(updateExe)!;
        var newest = SubFolders(root).Where(x => Path.GetFileName(x).StartsWith("app-", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(SquirrelVersion).ThenByDescending(Created).FirstOrDefault();
        if (newest is null) return (null, $"{app.Name}’s own program was not found next to {Updater} (there is no app-<version> folder), so TidyWindow used WinGet.");

        var programs = Files(newest).Where(x => Path.GetExtension(x).Equals(".exe", StringComparison.OrdinalIgnoreCase) && !IsHelperProgram(Path.GetFileName(x))).ToList();
        var names = new[] { Squash(app.Name), Squash(Path.GetFileName(root)) }.Where(x => x.Length > 0).ToHashSet();
        var named = programs.Where(x => names.Contains(Squash(Path.GetFileNameWithoutExtension(x)))).ToList();
        var chosen = named.Count == 1 ? named[0] : programs.Count == 1 ? programs[0] : null;
        if (chosen is null) return (null, programs.Count == 0 ? $"No program of {app.Name} was found in {newest}, so TidyWindow used WinGet." : $"{app.Name}’s main program could not be told apart from the other programs in {newest}, so TidyWindow used WinGet.");

        var protectedUpdater = ProtectedProblem(updateExe) is null;
        if (!protectedUpdater)
        {
            if (host.IsAdministrator) return (null, Said("it is in a folder this account can change, and TidyWindow is running as administrator."));
            if (IsLink(updateExe)) return (null, Said("it is a link, and a link can be pointed at any program."));
            if (IsLink(chosen)) return (null, Said($"{Path.GetFileName(chosen)} is a link, and a link can be pointed at any program."));
        }
        var (updateSignature, updateSigner) = Verify(updateExe);
        if (updateSignature != InstallerSignature.Valid) return (null, Said(SignatureProblem(updateSignature)));
        var (appSignature, appSigner) = Verify(chosen);
        if (appSignature != InstallerSignature.Valid) return (null, Said($"{Path.GetFileName(chosen)} is not trusted: {SignatureProblem(appSignature)}"));
        if (updateSigner.Trim().Length == 0 || appSigner.Trim().Length == 0) return (null, Said("the name of the company that signed it or the app’s program could not be read."));
        if (!SamePublisher(updateSigner, appSigner)) return (null, Said($"it is signed by {updateSigner}, but {Path.GetFileName(chosen)} is signed by {appSigner}."));
        if (PublisherNames.Tidy(app.Publisher) is { Length: > 0 } publisher && !SamePublisher(updateSigner, publisher)) return (null, Said($"it is signed by {updateSigner}, not by {publisher}, the publisher of {app.Name}."));
        return (new($"{app.Name}’s own updater", updateExe, ["--processStart", Path.GetFileName(chosen)], Elevate: false, Background: true, SignedBy: protectedUpdater ? null : updateSigner), null);
    }

    /// <summary>
    /// A headful self-updater (<see cref="Headfuls"/>) is its own program, run with its own switches: Vivaldi's update notifier asks its update service and applies a new version. The folder the registry names is tried first, then the
    /// standard folders. In Program Files only administrators can change it; anywhere else it must carry a valid signature of one of the app's companies and is held while it runs.
    /// </summary>
    private (NativeUpdatePlan?, string?) Headful(ManagedPackage app, HeadfulApp headful)
    {
        var file = headful.Folders(this, InstallFolder(app)).Distinct(StringComparer.OrdinalIgnoreCase).Select(x => Path.Combine(x, headful.File)).FirstOrDefault(FileExists);
        if (file is null) return (null, $"{headful.Name}’s own updater ({headful.File}) was not found, so TidyWindow used WinGet.");
        if (RefusedUserScoped(file, $"{headful.Name}’s updater", headful.Publishers, out var publisher) is { } refused) return (null, refused);
        return (new($"{headful.Name}’s own updater", file, headful.Arguments, Elevate: false, Background: true, SignedBy: publisher), null);
    }

    /// <summary>
    /// Git for Windows updates itself on request: <c>git update-git-for-windows --yes</c> downloads its signed installer and starts it. It is found and trusted like any headful updater (<see cref="Headful"/>), but run
    /// in this process so its exit code can be read (<see cref="GitResult"/>) and, since the installer it starts keeps working after <c>git.exe</c> has ended, the update is not complete when it returns.
    /// </summary>
    private (NativeUpdatePlan?, string?) Git(ManagedPackage app)
    {
        var (plan, note) = Headful(app, GitForWindows);
        if (plan is null) return (null, note);
        var (file, arguments) = (plan.FileName, plan.Arguments);
        return (plan with
        {
            InProcessMethod = "its own update command",
            InProcessWaits = false,
            InProcess = async (progress, token) => GitResult(await runner.RunAsync(new CommandSpec(file, arguments, PackageService.OperationTimeout) { Progress = progress, MayShowInstaller = true }, token).ConfigureAwait(false))
        }, null);
    }

    /// <summary>
    /// What <c>git update-git-for-windows</c>'s exit code means: 0 is "already up to date" (nothing ran, so nothing is waited for), 2 is "an update is available and its installer was started" (the installer goes on in the
    /// background), and anything else is a refusal or a failure to download or start. curl's progress bar, which the command writes to its output, is dropped from what is kept.
    /// </summary>
    internal static CommandResult GitResult(CommandResult result)
    {
        var output = WithoutProgressBars(result.Output);
        var error = WithoutProgressBars(result.Error);
        switch (result.ExitCode)
        {
            case 2:
                return result with { ExitCode = 0, Output = (output + "\nGit for Windows found an update and started its installer.").Trim(), Error = error };
            case 0:
                return result with { Output = (output + "\nGit for Windows is already up to date.").Trim(), Error = error, NoUpdateOffered = true };
            default:
                return result with
                {
                    Output = output,
                    Error = (error + $"\nGit for Windows’ own updater stopped with exit code {result.ExitCode} without starting an installer: the update was declined, or its installer could not be downloaded or started.").Trim()
                };
        }
    }

    /// <summary>The text without curl's progress bar (<c>#=#=#</c>, <c>###### 42.0%</c>), which it redraws on one line with carriage returns.</summary>
    internal static string WithoutProgressBars(string text) =>
        string.Join('\n', text.Split(['\r', '\n']).Where(x => x.Trim().Length > 0 && !ProgressBar().IsMatch(x)).Select(x => x.TrimEnd())).Trim();

    [GeneratedRegex(@"^(?=.*[#%])\s*(?:[#=O\-]+\s*)?(?:\d{1,3}(?:\.\d+)?%)?\s*$")]
    private static partial Regex ProgressBar();

    // Thunderbird has been signed by Mozilla Corporation and, since it moved to its own company, by MZLA Technologies Corporation; Firefox only by Mozilla Corporation.
    private static readonly string[] ThunderbirdPublishers = ["MZLA Technologies Corporation", "Mozilla Corporation"];

    /// <summary>
    /// Firefox and Thunderbird update themselves in the background: <c>--backgroundtask backgroundupdate</c> asks Mozilla's update service (the Mozilla Maintenance Service applies a Program Files installation
    /// without a prompt) and exits. The folder the registry names is tried first, then the standard folders of the product and edition. In Program Files only administrators can change the program; in the
    /// person's profile it must carry a valid signature of Mozilla and is held while it runs. The task's own exit codes say why nothing was updated (<see cref="MozillaResult"/>).
    /// </summary>
    private (NativeUpdatePlan?, string?) Mozilla(ManagedPackage app, bool thunderbird, string edition)
    {
        edition = edition.ToLowerInvariant();
        var (name, exe, folders) = thunderbird
            ? ("Thunderbird", "thunderbird.exe", new[] { "Mozilla Thunderbird" })
            : edition switch
            {
                "developeredition" => ("Firefox Developer Edition", "firefox.exe", new[] { "Firefox Developer Edition" }),
                "beta" => ("Firefox Beta", "firefox.exe", new[] { "Mozilla Firefox Beta", "Mozilla Firefox" }),
                _ => ("Firefox", "firefox.exe", new[] { "Mozilla Firefox" })
            };
        var roots = new List<string>();
        if (app.InstallLocation?.Trim().Trim('"') is { Length: > 0 } where && Path.IsPathFullyQualified(where)) roots.Add(where);
        foreach (var folder in folders)
            foreach (var parent in new[] { ProgramFiles, ProgramFilesX86 }) roots.Add(Path.Combine(parent, folder));
        // Beta installs only per machine under its own folder or Firefox's; every other edition may also be per user.
        if (!folders.Contains("Mozilla Firefox Beta")) foreach (var folder in folders) roots.Add(Path.Combine(LocalAppData, folder));
        var file = roots.Distinct(StringComparer.OrdinalIgnoreCase).Select(root => Path.Combine(root, exe)).FirstOrDefault(FileExists);
        if (file is null) return (null, $"{name}’s own updater ({exe}) was not found, so TidyWindow used WinGet.");
        if (RefusedUserScoped(file, $"{name}’s updater", thunderbird ? ThunderbirdPublishers : ["Mozilla Corporation"], out var publisher) is { } refused) return (null, refused);
        // Only a file outside the protected folders is trusted by its signature, and so held and checked again right before it starts: publisher is null for the others.
        var signedBy = publisher;
        string[] arguments = ["--backgroundtask", "backgroundupdate"];
        return (new NativeUpdatePlan($"{name}’s own updater", file, arguments, false, Background: true, SignedBy: signedBy)
        {
            InProcessMethod = "its background update task",
            InProcessWaits = false,
            InProcess = async (progress, token) => MozillaResult(name, await runner.RunAsync(new CommandSpec(file, arguments, PackageService.OperationTimeout) { Progress = progress, MayShowInstaller = true }, token).ConfigureAwait(false))
        }, null);
    }

    /// <summary>What the background update task's exit code means (Mozilla's <c>BackgroundUpdate</c>): 0 is done or started downloading, 21 another copy is open, 11 to 13 the default profile cannot be used.</summary>
    internal static CommandResult MozillaResult(string name, CommandResult result) => result.ExitCode switch
    {
        21 => result with { Error = $"{name} is currently open, so its background updater could not apply the update. Close {name} and try again." },
        11 or 12 or 13 => result with { Error = $"{name}’s background updater could not access the default profile (exit {result.ExitCode}). Open {name} once or update it directly." },
        _ => result
    };

    private string? Refused(string file, string what) =>
        ProtectedProblem(file) is { } problem ? $"TidyWindow did not run {what} ({file}): {problem} It used WinGet instead." : null;

    private static string Declined(string what, string file, string reason) => $"TidyWindow did not run {what} ({file}): {reason} It used WinGet instead.";

    private static string SignatureProblem(InstallerSignature signature) => signature switch
    {
        InstallerSignature.Unsigned => "it is not signed.",
        InstallerSignature.Revoked => "its signing certificate has been revoked.",
        InstallerSignature.Unchecked => "its signing certificate could not be checked for revocation (this PC may be offline).",
        InstallerSignature.Invalid => "Windows does not accept its signature.",
        _ => "its signature could not be checked."
    };

    /// <summary>
    /// Why an updater that lives in the person's own profile must not be run, or null when it may: TidyWindow itself is not running as administrator (the updater would inherit that),
    /// the file is a real file and not a link, Windows accepts its signature with the certificate not revoked, and the signer is <paramref name="publisher"/>.
    /// An updater in an administrators-only folder needs none of that (<see cref="ProtectedProblem"/> already vouches for it).
    /// </summary>
    private string? RefusedUserScoped(string file, string what, string publisher) => RefusedUserScoped(file, what, [publisher], out _);

    /// <summary>
    /// The same check for an app that has been signed by more than one company over the years: the signer must be one of <paramref name="publishers"/>. <paramref name="matched"/> is the one it
    /// is, for a file that is trusted by its signature (and so must be held and checked again: <see cref="NativeUpdatePlan.SignedBy"/>), and null for a file in a protected folder, which is trusted by where it is.
    /// </summary>
    private string? RefusedUserScoped(string file, string what, IReadOnlyList<string> publishers, out string? matched)
    {
        matched = null;
        string Said(string reason) => Declined(what, file, reason);
        if (ProtectedProblem(file) is null) return null;
        if (host.IsAdministrator) return Said("it is in a folder this account can change, and TidyWindow is running as administrator.");
        if (!FileExists(file)) return Said("it does not exist.");
        if (IsLink(file)) return Said("it is a link, and a link can be pointed at any program.");
        var (signature, signer) = Verify(file);
        if (signature != InstallerSignature.Valid) return Said(SignatureProblem(signature));
        matched = publishers.FirstOrDefault(x => SamePublisher(signer, x));
        if (matched is null) return Said($"it is signed by {(signer.Length > 0 ? signer : "someone else")}, not by {string.Join(" or ", publishers)}.");
        return null;
    }

    internal static bool SamePublisher(string signer, string publisher) => OperatingSystem.IsWindows() && InstallerTrust.SamePublisher(signer, publisher);

    /// <summary>
    /// For an updater in a folder this account can write to: opens the file so nobody can change or replace it (read access only is shared, not writing, renaming or deleting), then checks its
    /// signature and signer once more on that very file. Dispose the result after the updater has started. Null when the file passes; the reason when it does not.
    /// Plans of administrators-only folders hold nothing.
    /// </summary>
    public (IDisposable? Hold, string? Problem) Hold(NativeUpdatePlan plan)
    {
        if (plan.SignedBy is null) return (null, null);
        FileStream? stream = null;
        try
        {
            stream = new FileStream(plan.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (IsLink(plan.FileName)) { stream.Dispose(); return (null, "it is a link."); }
            var (signature, signer) = Verify(plan.FileName);
            if (signature != InstallerSignature.Valid || !SamePublisher(signer, plan.SignedBy)) { stream.Dispose(); return (null, "its signature or signer changed after it was checked."); }
            return (stream, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stream?.Dispose();
            return (null, "it could not be locked against changes: " + ex.Message);
        }
    }

    /// <summary>A plan that starts nothing and only says why, so the update ends here: neither WinGet nor an interactive retry is tried (see <see cref="NativeUpdatePlan.InProcess"/>).</summary>
    private static (NativeUpdatePlan?, string?) Refusal(string engine, string reason) =>
        (new NativeUpdatePlan(engine, "", [], false, false) { InProcess = (_, _) => Task.FromResult<CommandResult?>(new CommandResult(-1, "", reason)), InProcessMethod = "its installation list" }, null);

    private static string NormalizedFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Trim('"'))); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return ""; }
    }

    private async Task<(NativeUpdatePlan?, string?)> VisualStudioAsync(ManagedPackage app, Match id, bool interactive, CancellationToken token)
    {
        var installer = Path.Combine(ProgramFilesX86, "Microsoft Visual Studio", "Installer");
        var vswhere = Path.Combine(installer, "vswhere.exe");
        var setup = Path.Combine(installer, "setup.exe");
        if (!FileExists(vswhere) || !FileExists(setup)) return (null, "The Visual Studio Installer (vswhere.exe and setup.exe) was not found, so TidyWindow used WinGet.");
        if (Refused(vswhere, "vswhere") is { } a) return (null, a);
        if (Refused(setup, "the Visual Studio Installer") is { } b) return (null, b);

        var preview = id.Groups[3].Success;
        string[] arguments = preview ? ["-products", "*", "-prerelease", "-format", "json", "-utf8"] : ["-products", "*", "-format", "json", "-utf8"];
        var run = await runner.RunAsync(new CommandSpec(vswhere, arguments, TimeSpan.FromSeconds(30)), token).ConfigureAwait(false);
        if (run.ExitCode != 0) return (null, "vswhere could not list the Visual Studio installations, so TidyWindow used WinGet.");
        var edition = id.Groups[2].Value;
        var year = id.Groups[1].Success ? id.Groups[1].Value : null;
        if (Instances(run.Output) is not { } listed) return (null, "vswhere’s answer about the Visual Studio installations could not be read, so TidyWindow used WinGet.");
        var found = listed.Where(x => x.Product.Equals("Microsoft.VisualStudio.Product." + edition, StringComparison.OrdinalIgnoreCase) && x.Prerelease == preview).ToList();
        if (year is not null) found = found.Where(x => x.Line == year || x.Name.Contains(year, StringComparison.Ordinal)).ToList();
        // The installer answered and has no such installation: this is a leftover list entry, and WinGet's bootstrapper would only fail with the installer's own error window.
        if (found.Count == 0)
            return Refusal("the Visual Studio Installer", "Visual Studio Installer has no matching installation for this entry, so it looks like a leftover entry in Windows’ list of programs. Remove it in Repair or Uninstall instead of updating it.");
        // Which of several installations to update is not a guess to make, unless the entry itself says where it lives.
        if (found.Count > 1 && NormalizedFolder(app.InstallLocation) is { Length: > 0 } where
            && found.Where(x => NormalizedFolder(x.Path).Equals(where, StringComparison.OrdinalIgnoreCase)).ToList() is [var only])
            found = [only];
        if (found.Count != 1) return (null, "More than one matching Visual Studio installation is installed, so TidyWindow used WinGet.");
        var path = found[0].Path;
        if (!Path.IsPathFullyQualified(path) || path.Contains('"') || path.StartsWith(@"\\", StringComparison.Ordinal) || !FolderExists(path))
            return (null, "Visual Studio’s install folder could not be confirmed, so TidyWindow used WinGet.");
        string[] update = ["update", "--installPath", path, .. (interactive ? Array.Empty<string>() : new[] { "--passive" }), "--norestart", "--wait"];
        return (new NativeUpdatePlan("the Visual Studio Installer", setup, update, Elevate: !host.IsAdministrator, Background: false), null);
    }

    private sealed record Instance(string Product, string Path, string Name, string? Line, bool Prerelease);

    /// <summary>The installations vswhere listed; null when its answer is not a list at all (which says nothing about what is installed).</summary>
    private static List<Instance>? Instances(string output)
    {
        var result = new List<Instance>();
        try
        {
            var start = output.IndexOf('[');
            if (start < 0) return null;
            using var document = JsonDocument.Parse(output[start..]);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var row in document.RootElement.EnumerateArray())
            {
                string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var product = Text(row, "productId"); var path = Text(row, "installationPath");
                if (product is null || path is null) continue;
                var line = row.TryGetProperty("catalog", out var catalog) ? Text(catalog, "productLineVersion") : null;
                var pre = row.TryGetProperty("isPrerelease", out var p) && p.ValueKind == JsonValueKind.True;
                result.Add(new(product, path, Text(row, "displayName") ?? "", line, pre));
            }
        }
        catch (JsonException) { return null; }
        return result;
    }
}
