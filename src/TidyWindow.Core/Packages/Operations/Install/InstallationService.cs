using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

public enum PackageAction { Update, Uninstall }
public enum ActionOutcome { Completed, RestartRequired, Unverified, Failed }
/// <summary>Where an installed app came from. WinGet also lists what it did not install: registry programs and Store apps, which it can still uninstall.</summary>
/// <remarks><see cref="Portable"/> is a program found on disk (a folder under the user's profile, a Start menu shortcut) that has no uninstall entry anywhere: it can be opened and checked against WinGet's catalog, never uninstalled by guesswork. A game the Epic Games Launcher installed (<c>EPIC\</c>) is treated the same way: the launcher, not WinGet, removes and updates it.</remarks>
public enum AppOrigin { Package, WindowsProgram, StoreApp, Portable }
/// <summary>Why a package carries a <see cref="ManagedPackage.Note"/>, so the page can tell an app that is fine from one that needs a look.</summary>
public enum PackageNoteKind
{
    /// <summary>No note.</summary>
    None,
    /// <summary>The package manager reported a problem (Scoop's "Install failed", "Deprecated").</summary>
    Attention,
    /// <summary>An environment or launcher that updates itself (Steam, MSYS2, Rustup): nothing is wrong, the note says how it updates.</summary>
    SelfManaged,
    /// <summary>A pre-release build that is not offered the older stable release.</summary>
    PreRelease,
    /// <summary>An update WinGet cannot apply: the app has to update itself.</summary>
    UpdateInApp,
    /// <summary>The person turned off updates for the app (<see cref="UpdateChoices"/>).</summary>
    UpdatesOff,
    /// <summary>The person skipped the version that is offered.</summary>
    Skipped
}
public sealed record ManagedPackage(ManagerKind Manager, string Id, string Name, string Version,
    string? AvailableVersion = null, bool Global = false, bool Held = false, string Note = "", string Source = "", string? StoreVersion = null,
    IReadOnlyList<InstalledCopy>? Copies = null, InstalledCopy? OnlyCopy = null, bool AllCopies = false, string? StoreProductId = null,
    string? CatalogId = null, string? InstallLocation = null, string? Publisher = null, string? UninstallString = null, string? UpdateUrl = null, string? ProductCode = null, bool VersionUnknown = false,
    string? ExternalVersion = null, string? ExternalReleaseUrl = null, PackageNoteKind NoteKind = PackageNoteKind.None,
    string? DisplayIcon = null, string? PackageFamilyName = null, IReadOnlyList<string>? Companions = null,
    IReadOnlyList<string>? MergedIds = null, ReleaseOffer? Release = null, long SizeKb = 0, DateOnly? InstalledOn = null)
{
    /// <summary>The distinct ids (case-insensitive, never <paramref name="exclude"/>) in <paramref name="ids"/>, or null when there are none: what a row remembers of the other ids it was folded together from (an <c>ARP\…</c> or <c>MSIX\…</c> row and the package WinGet correlated it to).</summary>
    public static IReadOnlyList<string>? MergeIds(string exclude, IEnumerable<string?> ids)
    {
        var merged = ids.Where(x => !string.IsNullOrWhiteSpace(x) && !x.Equals(exclude, StringComparison.OrdinalIgnoreCase)).Select(x => x!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return merged.Length == 0 ? null : merged;
    }

    /// <summary>Whether this row was folded together with the row that has <paramref name="id"/>.</summary>
    public bool HasMergedId(string? id) => id is { Length: > 0 } && MergedIds is { } merged && merged.Contains(id, StringComparer.OrdinalIgnoreCase);

    /// <summary>The WinGet package this app was verified to be (see <see cref="WingetCatalogIndex"/>) when WinGet itself did not tie it to one: a registry program, Store app or portable app that the catalog knows.</summary>
    public bool IsCorrelated => CatalogId is { Length: > 0 };
    /// <summary>An app with an updater of its own that TidyWindow can run (the browsers, Visual Studio, Microsoft 365, VS Code and its forks Cursor and Windsurf, Roblox, Discord and the other Squirrel.Windows apps, and headful self-updaters such as Vivaldi, Spotify, Signal, Notion, Telegram, Obsidian, Bitwarden, Zoom, 1Password and Git for Windows): by its WinGet id or verified catalog id, or, for any other Squirrel app, by its uninstall entry (<c>Update.exe --uninstall</c>). See <see cref="NativeUpdate"/>.</summary>
    public bool HasNativeUpdater => NativeUpdate.Handles(this);
    /// <summary>The id WinGet is asked about for this app: the catalog id when it was correlated, else its own id.</summary>
    public string UpdateId => CatalogId ?? Id;
    /// <summary>The package is installed more than once (two versions, or 32-bit and 64-bit), which WinGet will not choose between.</summary>
    public bool HasCopies => Copies is { Count: > 1 };
    /// <summary>A newer version the Microsoft Store lists that WinGet's own catalog does not know of. It can be installed from the Store when its product id is known (<see cref="CanUpdateFromStore"/>); otherwise it is shown, not acted on.</summary>
    public bool HasStoreUpdate => StoreVersion is { Length: > 0 } && AvailableVersion is null && !Held;
    /// <summary>The Store update can be queued: WinGet applies it from the <c>msstore</c> source by the Store's own product id (for example <c>9PLM9XGG6VKS</c>).</summary>
    public bool CanUpdateFromStore => HasStoreUpdate && IsStoreProductId(StoreProductId);
    /// <summary>A Microsoft Store product id: twelve letters and digits for Store packages (9…), or fourteen for Store-listed desktop apps (XP…).</summary>
    public static bool IsStoreProductId(string? id) => id is { Length: 12 or 14 } && Regex.IsMatch(id, "^[A-Za-z0-9]{12,14}$");
    /// <summary>A Microsoft Store product id of a Store package (MSIX): twelve letters and digits (<c>9N4WGH0Z6VHQ</c>). The fourteen-character ids of Store-listed desktop apps (<c>XP…</c>) are not, and Windows' Store install service does not update those.</summary>
    public static bool IsMsixStoreProductId(string? id) => id is { Length: 12 } && Regex.IsMatch(id, "^[A-Za-z0-9]{12}$");
    /// <summary>The Store app can be updated through Windows' own Store install service (see <see cref="IStoreAppUpdater"/>): a Store update by product id or an <c>msstore</c> package, with a package family or a twelve-character product id to name it.</summary>
    /// <remarks>An update WinGet's own catalog lists (a version, from a source other than <c>msstore</c>) stays WinGet's.</remarks>
    public static bool CanUpdateViaStoreApi(ManagedPackage app)
    {
        if (app.Manager != ManagerKind.Winget) return false;
        var fromMsstore = app.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase);
        if (app.AvailableVersion is not null && !fromMsstore) return false;
        return (app.CanUpdateFromStore || fromMsstore) && (app.StoreFamily is { Length: > 0 } || IsMsixStoreProductId(app.StoreProductId) || IsMsixStoreProductId(app.Id));
    }
    /// <summary>A Store app's package family name: the one Windows' list gave, else the one its <c>MSIX\Name_Version_Arch_ResourceId_PublisherId</c> id carries (the name and the publisher id). It stays the same when the app is updated and its id changes.</summary>
    public string? StoreFamily => PackageFamilyName is { Length: > 0 } family ? family
        : Id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase) && Id[5..].Split('_') is { Length: >= 5 } parts && parts[0].Length > 0 && parts[4].Length > 0 ? parts[0] + "_" + parts[4] : null;
    /// <summary>Something newer exists, whether TidyWindow can install it or only point to where it can be installed.</summary>
    public bool HasUpdateInfo => AvailableVersion is not null && !Held || HasStoreUpdate || HasExternalUpdate;
    /// <summary>A newer release the app's own vendor announces (a GitHub release, the feed inside the app) that no package manager offers. TidyWindow installs it when it can (<see cref="CanUpdateFromRelease"/>); otherwise it is shown with a link.</summary>
    public bool HasExternalUpdate => ExternalVersion is { Length: > 0 } && AvailableVersion is null && !Held && !HasStoreUpdate;
    /// <summary>The release has a file that fits the installed copy, so <see cref="ReleaseUpdater"/> can install it.</summary>
    public bool CanUpdateFromRelease => Release is not null && HasExternalUpdate;
    /// <summary>The app is not signed, so the person has to say once that they trust where its releases come from before the update runs.</summary>
    public bool NeedsReleaseApproval => CanUpdateFromRelease && Release!.NeedsApproval;
    /// <summary>The app with nothing offered: no update from any source, and no note about one.</summary>
    public ManagedPackage WithoutUpdates() =>
        this with { AvailableVersion = null, StoreVersion = null, StoreProductId = null, ExternalVersion = null, ExternalReleaseUrl = null, Release = null, Note = "", NoteKind = PackageNoteKind.None };
    /// <summary>The release page of <see cref="ExternalVersion"/>, only when it is a web address.</summary>
    public string? ExternalLink => HasExternalUpdate && ExternalReleaseUrl is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? url : null;
    public string Key => $"{Manager}:{Id}:{Global}";
    public string ManagerName => ManagerDefinition.All.Single(x => x.Kind == Manager).Name;
    public AppOrigin Origin => Manager != ManagerKind.Winget ? AppOrigin.Package
        : Id.StartsWith(@"ARP\", StringComparison.Ordinal) ? AppOrigin.WindowsProgram
        : Id.StartsWith(@"MSIX\", StringComparison.Ordinal) ? AppOrigin.StoreApp
        : Id.StartsWith(@"PORTABLE\", StringComparison.Ordinal) || Id.StartsWith(@"EPIC\", StringComparison.Ordinal) ? AppOrigin.Portable : AppOrigin.Package;
    /// <summary>TidyWindow can update it: a package manager installed it, or its identity in WinGet's catalog was verified (and then its own updater or WinGet is used).</summary>
    /// <remarks>A program Windows lists whose own updater TidyWindow runs (Roblox) counts, though WinGet's catalog was never matched to it: the updater, not WinGet, does the work.</remarks>
    /// <remarks>Never an environment that updates itself (MSYS2, Cygwin, Conda, Rustup, TeX): its installer only works on a fresh machine. See <see cref="SelfManagedEnvironments"/>.</remarks>
    public bool Updatable => (Origin == AppOrigin.Package || IsCorrelated || Origin == AppOrigin.WindowsProgram && HasNativeUpdater) && SelfManagedEnvironments.Find(this) is null;
    /// <summary>An update can be queued: WinGet lists one, the Store has one WinGet can install by product id, or the app's own release has a file that fits.</summary>
    public bool CanQueueUpdate => !Held && SelfManagedEnvironments.Find(this) is null && (Updatable && AvailableVersion is not null || CanUpdateFromStore || CanUpdateFromRelease);
    /// <summary>The version, only when it is a plain version WinGet can match with <c>--version</c>: not "Unknown", not a cut-off cell (…), not a range (&lt; 1.2).</summary>
    public static string? UsableVersion(string? version) =>
        version?.Trim() is { Length: > 0 and <= 64 } v && !v.Equals("Unknown", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(v, @"^[0-9A-Za-z][0-9A-Za-z._+\-]*$") ? v : null;
}
/// <summary>One of several installed copies of a package, as WinGet lists it.</summary>
public sealed record InstalledCopy(string Name, string Version);
/// <param name="LocalOnly">Only what this PC itself reports, told before WinGet's own list has been read: a list that is still missing WinGet-only packages and whose update versions are not yet checked.</param>
public sealed record ManagedInventory(ManagerKind Manager, IReadOnlyList<ManagedPackage> Packages, string? Error = null, string? UpdateError = null, bool LocalOnly = false);
/// <param name="UpdatedPackage">After a verified update: the app as it is listed now, so a page can show the new version without waiting for a full refresh.</param>
/// <param name="Findings">What a fix found, repaired and left to do, the most important first. Null for everything else.</param>
public sealed record PackageActionResult(ActionOutcome Outcome, string Message, string Detail, ManagedPackage? UpdatedPackage = null, IReadOnlyList<FixFinding>? Findings = null);

/// <summary>Manages exact installed identities. Shares the install/setup operation gate.</summary>
/// <param name="store">Asked about newer Microsoft Store versions after WinGet has answered. Without it only the package managers' own answers are shown.</param>
/// <param name="websites">Asked, apart from the check for updates (<see cref="FindWebsitesAsync"/>), for the website of a package whose Windows entry names none.</param>
/// <param name="chocolatey">Chocolatey's updates asked of its community feed directly. Without it (or when it cannot answer) <c>choco outdated</c> is run.</param>
/// <param name="disk">WinGet's installed packages and updates read from its own files. Without it (or when it cannot answer) <c>winget list</c> and <c>winget upgrade</c> are run.</param>
/// <param name="indexSync">Keeps a copy of WinGet's package index fresh in the background, which the disk reader and the page's other catalog reads use when it is newer than WinGet's own.</param>
/// <param name="releases">Installs an app's own newest release (GitHub, or the feed inside an Electron app) when no package manager has it. Without it such a release is only shown.</param>
/// <param name="choices">What the person decided about updates: apps to leave alone, versions to skip. Without it everything found is offered.</param>
/// <param name="storeUpdater">Updates a Store (MSIX) app through Windows' own Store install service, which sees products WinGet's <c>msstore</c> source does not list. Without it (or when it cannot be used) WinGet is asked.</param>
public sealed class InstallationService(PackageService packages, ICommandRunner runner, IExecutableLocator locator, SkippedUpdates? skipped = null, UninstallRecovery? recovery = null, StoreUpdateCheck? store = null, UpdateRecovery? updateRecovery = null,
    LocalInventory? local = null, UnknownVersionTracker? applied = null, VendorUpdateCheck? vendor = null, WingetWebsiteLookup? websites = null,
    ChocolateyUpdateCheck? chocolatey = null, WingetDiskInventory? disk = null, WingetIndexSync? indexSync = null, IStoreAppUpdater? storeUpdater = null,
    ReleaseUpdater? releases = null, UpdateChoices? choices = null)
{
    private readonly SkippedUpdates skipped = skipped ?? new();
    private readonly UnknownVersionTracker applied = applied ?? new();

    /// <summary>Windows' Store install service is wired in, so a Store (MSIX) update can run even on a PC without WinGet.</summary>
    public bool HasStoreUpdater => storeUpdater is not null;
    /// <summary>An app's own releases can be installed, which needs no package manager at all.</summary>
    public bool HasReleaseUpdater => releases is not null;

    /// <summary>Scoop and Chocolatey are read from their own files on disk (milliseconds) instead of through their command lines (seconds). Off, they are always asked.</summary>
    public bool UseDiskReaders { get; init; } = true;
    /// <summary>Whether a Visual Studio entry is a leftover of an instance that Visual Studio's installer no longer has (see <see cref="InstallRepair.StudioLeftover(IInstallSystem, UninstallEntry, string)"/>). Never true off Windows or when the installer's records cannot be told.</summary>
    public Func<ManagedPackage, bool> IsVisualStudioLeftover { get; init; } = VisualStudioLeftovers.Check;
    /// <summary>Where Scoop keeps apps installed for all users. Null leaves them out (tests).</summary>
    public string? ScoopGlobal { get; init; } = ScoopDisk.GlobalRoot();

    /// <summary>Scoop's folder, taken from where its executable is (the <c>shims</c> folder sits inside it). Null when that cannot be told, and Scoop is then asked.</summary>
    private static string? ScoopRoot(string? executable) =>
        Path.GetDirectoryName(executable) is { } shims && Path.GetFileName(shims).Equals("shims", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(shims) is { } root
        && Directory.Exists(Path.Combine(root, "apps")) ? root : null;

    /// <summary>Chocolatey's folder: the one holding the <c>bin</c> folder its executable is in.</summary>
    private static string? ChocolateyRoot(string? executable) =>
        Path.GetDirectoryName(executable) is { } bin && Path.GetFileName(bin).Equals("bin", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(bin) is { } root
        && Directory.Exists(Path.Combine(root, "lib")) ? root : null;

    /// <param name="updatesReady">Told what the PC can know about updates at once, before any live feed has been asked: WinGet's own files, Scoop's buckets and the answers of the feeds that are still fresh. A page can show them (and act on them) while the live check runs;
    /// the return value is the final answer, with the live feeds' say. Not told when WinGet's command line has to be asked instead.</param>
    /// <param name="forceNetwork">Asks the live feeds (the Store, Windows Update, the vendors, Chocolatey's) again even when an earlier answer is still fresh: the page's Refresh button.</param>
    public async Task<ManagedInventory> ReadAsync(ManagerStatus manager, bool checkUpdates = true, CancellationToken token = default, IProgress<ManagedInventory>? installedReady = null,
        IProgress<ManagedInventory>? updatesReady = null, bool forceNetwork = false)
    {
        if (choices is null || !checkUpdates) return await ReadAllAsync(manager, checkUpdates, token, installedReady, updatesReady, forceNetwork).ConfigureAwait(false);
        // What the person decided is applied to everything that is told about updates, the early answers too: an update they skipped must not flash by.
        var early = updatesReady is null ? null : new Relay(x => updatesReady.Report(choices.Apply(x)));
        return choices.Apply(await ReadAllAsync(manager, checkUpdates, token, installedReady, early, forceNetwork).ConfigureAwait(false));
    }

    private sealed class Relay(Action<ManagedInventory> report) : IProgress<ManagedInventory> { public void Report(ManagedInventory value) => report(value); }

    private async Task<ManagedInventory> ReadAllAsync(ManagerStatus manager, bool checkUpdates, CancellationToken token, IProgress<ManagedInventory>? installedReady, IProgress<ManagedInventory>? updatesReady, bool forceNetwork)
    {
        var kind = manager.Definition.Kind;
        if (kind == ManagerKind.Winget && local is not null) return await ReadWingetAsync(manager, checkUpdates, token, installedReady, updatesReady, forceNetwork).ConfigureAwait(false);
        if (manager.Health != ManagerHealth.Ready || manager.Executable is null)
            return new(kind, [], $"{manager.Definition.Name} is unavailable. Check Overview.");
        try
        {
            var (installed, error) = await ReadInstalledOnlyAsync(manager, token).ConfigureAwait(false);
            if (error is not null) return new(kind, [], error);
            if (!checkUpdates || installed.Count == 0) return new(kind, installed);
            Report(installedReady, new(kind, installed));
            // Chocolatey's feed answers are kept for a quarter of an hour: when they are still fresh the updates are known at once, and the live check only confirms them.
            if (updatesReady is not null && kind == ManagerKind.Chocolatey && chocolatey is not null && ChocolateyRoot(manager.Executable) is { } chocolateyRoot
                && chocolatey.CachedOutdated(chocolateyRoot, installed) is { } cached)
                Report(updatesReady, new(kind, Reconcile(manager, installed, cached)));
            return await WithUpdatesAsync(manager, installed, token, forceNetwork).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(kind, [], ex.Message); }
    }

    private static void Report(IProgress<ManagedInventory>? progress, ManagedInventory inventory)
    {
        try { progress?.Report(inventory); }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* A display failure must not stop the update check. */ }
    }

    /// <summary>WinGet's list (when WinGet works) merged with what the PC itself reports, so the page is complete even when WinGet is missing, broken or slow.</summary>
    private async Task<ManagedInventory> ReadWingetAsync(ManagerStatus manager, bool checkUpdates, CancellationToken token, IProgress<ManagedInventory>? installedReady, IProgress<ManagedInventory>? updatesReady, bool forceNetwork)
    {
        const ManagerKind kind = ManagerKind.Winget;
        var ready = manager.Health == ManagerHealth.Ready && manager.Executable is not null;
        try
        {
            // With WinGet's files readable, what is installed and what has an update comes from them and WinGet's command line is not started at all. Without that reader, WinGet's list starts first (it is the slow one), and the local layer is read while it runs.
            var useDisk = disk is not null && ready && checkUpdates;
            var listing = ready && !useDisk ? packages.ReadInstalledAsync(manager, token, windowsApps: true) : null;
            var localApps = await Task.Run(() =>
            {
                try { return local!.Read(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { return new LocalApps([], [ex.Message]); }
            }, token).ConfigureAwait(false);
            if (useDisk && localApps.Apps.Count > 0 && disk!.Read(localApps.Apps) is { } fast)
                return await ReadWingetFastAsync(manager, localApps, fast, token, installedReady, updatesReady, forceNetwork).ConfigureAwait(false);
            listing ??= ready && useDisk ? packages.ReadInstalledAsync(manager, token, windowsApps: true) : null;
            if (checkUpdates && localApps.Apps.Count > 0 && (listing is null || !listing.IsCompleted))
            {
                // The catalog's version of an update is from an earlier look and unverified: it is shown only once WinGet and the vendors have confirmed it, never as a flash that later vanishes.
                var early = InstallationOutput.WithoutPlatformComponents(localApps.Apps);
                Report(installedReady, ready ? new(kind, [.. early.Select(x => x.AvailableVersion is null ? x : x with { AvailableVersion = null })], LocalOnly: true) : new(kind, early));
            }
            string? wingetError = ready ? null : $"{manager.Definition.Name} is unavailable. Check Overview.";
            IReadOnlyList<ManagedPackage> wingetRows = [];
            if (listing is not null)
            {
                var inventory = await listing.ConfigureAwait(false);
                if (inventory.Error is not null) wingetError = inventory.Error;
                else wingetRows = inventory.Apps.Select(x => new ManagedPackage(kind, x.Id!, x.Name, x.Version, Source: x.Source, Copies: x.Copies,
                    VersionUnknown: x.Version.Length == 0 || x.Version.Equals("Unknown", StringComparison.OrdinalIgnoreCase))).ToArray();
            }
            var mergedApps = InstallationOutput.MergeWindowsApps(wingetRows, localApps.Apps);
            var merged = InstallationOutput.WithoutPlatformComponents(UseDiskReaders ? InstallationOutput.WithWingetPackageFolders(mergedApps) : mergedApps);
            // WinGet failing does not empty the page: what Windows itself reports is still shown, and the failure is told as a problem with updates.
            // A PC without WinGet is not an error here: Windows' own list is the whole answer, empty or not, so what was uninstalled can be seen to be gone.
            if (wingetError is not null) return merged.Count == 0 && ready ? new(kind, [], wingetError) : new(kind, merged, UpdateError: wingetError);
            if (!checkUpdates || merged.Count == 0) return new(kind, merged);
            Report(installedReady, new(kind, merged));
            return await WithUpdatesAsync(manager, merged, token, forceNetwork).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(kind, [], ex.Message); }
    }

    /// <summary>
    /// The two-stage read of WinGet's page, for a PC whose WinGet files can be read. Stage one (milliseconds) is what the PC and WinGet's files say: the list, the updates WinGet's index offers each package, and the
    /// answers of the vendors', the Store's and Windows Update's feeds that are still fresh; it passes every guard a live answer does (self-managed environments, pre-releases, skipped updates, version order, unknown versions),
    /// and an app whose vendor feed is the final word (Roblox, Discord) shows no update of the index's until that feed has said so. Stage two asks the live feeds, side by side, and is the return value.
    /// </summary>
    private async Task<ManagedInventory> ReadWingetFastAsync(ManagerStatus manager, LocalApps localApps, WingetDiskRead fast, CancellationToken token, IProgress<ManagedInventory>? installedReady,
        IProgress<ManagedInventory>? updatesReady, bool forceNetwork)
    {
        const ManagerKind kind = ManagerKind.Winget;
        var mergedApps = InstallationOutput.MergeWindowsApps(fast.Installed, fast.Remaining);
        var merged = InstallationOutput.WithoutPlatformComponents(UseDiskReaders ? InstallationOutput.WithWingetPackageFolders(mergedApps) : mergedApps);
        if (merged.Count == 0) return new(kind, merged);
        // The list as the page first shows it: what is installed, with no update information yet.
        Report(installedReady, new(kind, [.. merged.Select(x => x.AvailableVersion is null ? x : x with { AvailableVersion = null })]));
        // Kept up to date in the background so the next look sees a release made since WinGet last refreshed its own copy; this look does not wait for it.
        if (indexSync is not null) _ = indexSync.CheckAsync(forceNetwork, CancellationToken.None);
        var reconciled = Reconcile(manager, merged, fast.Updates, fast.ArpRangeVerified);
        if (updatesReady is not null)
        {
            var cachedVendor = vendor?.CachedNewer(merged, reportCurrent: true);
            var firstLook = reconciled.Select(app => cachedVendor is not null && cachedVendor.ContainsKey(app.Key) ? app
                // An index offer for an app whose vendor is the final word is not shown until that vendor has said so.
                : vendor is not null && app.AvailableVersion is not null && vendor.HasAuthoritativeFeed(app) ? app with { AvailableVersion = null } : app).ToArray();
            var cachedStore = store?.CachedNewer(merged);
            Report(updatesReady, new(kind, Overlay(firstLook, cachedVendor, cachedStore)));
        }
        try
        {
            using var live = CancellationTokenSource.CreateLinkedTokenSource(token);
            var vendorAsk = vendor?.NewerAsync(merged, live.Token, reportCurrent: true, forceNetwork);
            var storeAsk = store?.NewerAsync(merged, live.Token, forceNetwork);
            var announced = vendorAsk is null ? null : await vendorAsk.ConfigureAwait(false);
            var newer = storeAsk is null ? null : await storeAsk.ConfigureAwait(false);
            return new(kind, Overlay(reconciled, announced, newer));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return new(kind, reconciled, UpdateError: ex.Message); }
    }

    /// <summary>A vendor's own feed puts its version in place of WinGet's older one, and the Store's catalog adds the updates WinGet does not list, onto apps that are already reconciled.</summary>
    private ManagedPackage[] Overlay(ManagedPackage[] reconciled, IReadOnlyDictionary<string, VendorUpdateInfo>? announced, IReadOnlyDictionary<string, StoreUpdateInfo>? newer)
    {
        // A vendor's feed can be ahead of WinGet (Roblox), and a release page covers apps no package manager knows (GitHub). Applied before the Store's answer, which skips what is already settled.
        if (announced is { Count: > 0 }) reconciled = reconciled.Select(app => announced.TryGetValue(app.Key, out var info) ? WithVendorUpdate(app, info) : app).Select(WithoutFutileRelease).ToArray();
        // The Store was asked before WinGet and the vendors answered: an app they already have an update for, or that is held, is not offered a second one.
        if (newer is { Count: > 0 }) reconciled = reconciled.Select(app => app.AvailableVersion is null && !app.Held && newer.TryGetValue(app.Key, out var info)
            ? app with { StoreVersion = info.Version, StoreProductId = IsStoreSkipped(app, info) ? null : info.ProductId } : app).ToArray();
        return reconciled;
    }

    /// <summary>A release whose setup ran and changed nothing (its version is not the one the app registers) is not offered as an update again; its page still is.</summary>
    private ManagedPackage WithoutFutileRelease(ManagedPackage app) => app.CanUpdateFromRelease && skipped.IsSkipped(app, ReleaseSkip(app.ExternalVersion!)) ? app with { Release = null } : app;

    internal static string ReleaseSkip(string version) => "release:" + version;

    /// <summary>A skip written after Windows' Store install service itself refused or failed to deliver a version, kept separate from an older WinGet <c>0x8A150014</c> skip so existing PCs get the new Store updater without clearing their skip file.</summary>
    internal static string StoreServiceSkip(string version) => "store:" + version;

    private bool IsStoreSkipped(ManagedPackage app, StoreUpdateInfo info) =>
        storeUpdater is not null && ManagedPackage.CanUpdateViaStoreApi(app with { StoreVersion = info.Version, StoreProductId = info.ProductId })
            ? skipped.IsSkipped(app, StoreServiceSkip(info.Version))
            : skipped.IsSkipped(app, info.Version);

    /// <summary>The website of a WinGet package whose Windows entry names none, found in its manifest: asked apart from the check for updates, which never waits for it. Package key → address.</summary>
    public async Task<IReadOnlyDictionary<string, string>> FindWebsitesAsync(IReadOnlyList<ManagedPackage> installed, CancellationToken token = default, bool forceNetwork = false) =>
        websites is null ? new Dictionary<string, string>() : await websites.FindAsync(installed, token, forceNetwork).ConfigureAwait(false);

    private async Task<(IReadOnlyList<ManagedPackage> Installed, string? Error)> ReadInstalledOnlyAsync(ManagerStatus manager, CancellationToken token)
    {
        var kind = manager.Definition.Kind;
        if (kind == ManagerKind.Scoop)
        {
            if (UseDiskReaders && ScoopRoot(manager.Executable) is { } root && ScoopDisk.ReadInstalled(root, ScoopGlobal) is { } fast) return (fast, null);
            var fallbackRoot = UseDiskReaders ? ScoopRoot(manager.Executable) : null;
            var list = await packages.RunListAsync(kind, ScoopJson(manager, "list", "Name,Version,Source,Info"), token).ConfigureAwait(false);
            if (list.ExitCode == 1 && list.Output.Contains("There aren't any apps installed", StringComparison.OrdinalIgnoreCase)) return ([], null);
            if (list.ExitCode != 0) return ([], Failure(list));
            var parsed = InstallationOutput.ParseScoop(list.Output, updates: false);
            return (fallbackRoot is null ? parsed : ScoopDisk.WithDetails(fallbackRoot, ScoopGlobal, parsed), null);
        }
        if (kind == ManagerKind.Chocolatey && UseDiskReaders && ChocolateyRoot(manager.Executable) is { } chocolatey && ChocolateyDisk.ReadInstalled(chocolatey) is { } onDisk)
            return (InstallationOutput.WithoutPlatformComponents(onDisk), null);
        var inventory = await packages.ReadInstalledAsync(manager, token, windowsApps: true).ConfigureAwait(false);
        if (inventory.Error is not null) return ([], inventory.Error);
        return (InstallationOutput.WithoutPlatformComponents(inventory.Apps.Select(x => new ManagedPackage(kind, x.Id!, x.Name, x.Version, Source: x.Source, Copies: x.Copies,
            VersionUnknown: x.Version.Length == 0 || x.Version.Equals("Unknown", StringComparison.OrdinalIgnoreCase))).ToArray()), null);
    }

    /// <summary>The check for updates, and the answer put onto <paramref name="installed"/>. A failure here never empties the list.</summary>
    private async Task<ManagedInventory> WithUpdatesAsync(ManagerStatus manager, IReadOnlyList<ManagedPackage> installed, CancellationToken token, bool forceNetwork = false)
    {
        var kind = manager.Definition.Kind;
        try
        {
            // If WinGet's upgrade list fails, the vendor and Store lookups running beside it are stopped with it.
            using var updateCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            // Vendors' own feeds and the Store's catalog are asked while WinGet works out its list, so they add no waiting of their own.
            var vendorAsk = kind == ManagerKind.Winget && vendor is not null ? vendor.NewerAsync(installed, updateCts.Token, reportCurrent: true, forceNetwork) : null;
            // WinGet lists no update for a Store app that updates itself, and its catalog lags a vendor's release. The Store's own catalog does not.
            var storeAsk = kind == ManagerKind.Winget && store is not null ? store.NewerAsync(installed, updateCts.Token, forceNetwork) : null;
            IReadOnlyList<ManagedPackage> updates;
            if (kind == ManagerKind.Scoop && UseDiskReaders && ScoopRoot(manager.Executable) is { } scoopRoot)
                updates = ScoopDisk.WithUpdates(scoopRoot, ScoopGlobal, installed).Where(x => x.AvailableVersion is not null).ToArray();
            // Chocolatey's community feed asked directly (one small request per package, side by side) in place of `choco outdated`, which starts the .NET Framework command line.
            else if (kind == ManagerKind.Chocolatey && chocolatey is not null && ChocolateyRoot(manager.Executable) is { } chocolateyRoot && await chocolatey.OutdatedAsync(chocolateyRoot, installed, forceNetwork, token).ConfigureAwait(false) is { } direct)
                updates = direct;
            else
            {
                var command = kind switch
                {
                    // No --source: msstore and any other source WinGet has are asked too. --include-unknown: a program whose version WinGet cannot read still has an update.
                    ManagerKind.Winget => packages.BuildCommand(kind, manager.Executable!,
                        ["upgrade", "--include-unknown", "--accept-source-agreements", "--disable-interactivity"], TimeSpan.FromSeconds(45)),
                    ManagerKind.Chocolatey => packages.BuildCommand(kind, manager.Executable!,
                        ["outdated", "--limit-output", "--no-progress"], TimeSpan.FromSeconds(45)),
                    _ => ScoopJson(manager, "status --local", "Name,'Installed Version','Latest Version',Info")
                };
                var result = await packages.RunListAsync(kind, command, token).ConfigureAwait(false);
                // WinGet has no upgrades (or no sources) to offer; the vendors' feeds and the Store's catalog may still have some.
                if (kind == ManagerKind.Winget && result.ExitCode is unchecked((int)0x8A150014) or unchecked((int)0x8A15002B)) updates = [];
                else
                {
                    if (result.ExitCode != 0 && !(kind == ManagerKind.Chocolatey && result.ExitCode == 2))
                    {
                        updateCts.Cancel();
                        return new(kind, installed, UpdateError: Failure(result));
                    }
                    updates = kind == ManagerKind.Scoop ? InstallationOutput.ParseScoop(result.Output, updates: true)
                        : InstallationOutput.ParseUpdates(kind, result.Output);
                }
            }
            var reconciled = Reconcile(manager, installed, updates);
            var announced = vendorAsk is null ? null : await vendorAsk.ConfigureAwait(false);
            var newer = storeAsk is null ? null : await storeAsk.ConfigureAwait(false);
            // The website of a package whose Windows entry names none is not asked here: the page asks for it afterwards (FindWebsitesAsync), so no update waits for it.
            return new(kind, Overlay(reconciled, announced, newer));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return new(kind, installed, UpdateError: ex.Message); }
    }

    // "its COM interface" read after a name: "Google Chrome’s own updater’s COM interface".
    private static string PlainMethod(string? method) => method is null ? "own updater" : method.StartsWith("its ", StringComparison.Ordinal) ? method[4..] : method;

    /// <summary>A vendor's own feed puts its version in place of WinGet's older one, for an app TidyWindow can update itself; a release page is only noted, never queued.</summary>
    internal static ManagedPackage WithVendorUpdate(ManagedPackage app, VendorUpdateInfo info)
    {
        // The source the person named goes before a package manager's offer: for a portable app that offer would install a second copy.
        if (info is { Direct: false, Authoritative: true }) app = app with { AvailableVersion = null, StoreVersion = null, StoreProductId = null, Note = "", NoteKind = PackageNoteKind.None };
        if (!info.Direct) return app.AvailableVersion is null ? app with { ExternalVersion = info.Version, ExternalReleaseUrl = info.ReleaseUrl, Release = info.Offer } : app;
        if (!app.HasNativeUpdater) return app;
        if (!PackageVersionComparer.IsNewer(app.Version, info.Version))
            // The vendor says the installed client is current: whatever WinGet offered (Roblox Studio's 1.6.x bootstrapper number) is not an update.
            return info.Authoritative && app.AvailableVersion is not null ? app with { AvailableVersion = null } : app;
        // An authoritative feed replaces WinGet's offer even when that looks numerically larger (1.6.3.172 against 0.750.0.7502041).
        if (!info.Authoritative && app.AvailableVersion is { Length: > 0 } listed && !PackageVersionComparer.IsNewer(listed, info.Version)) return app;
        return app with { AvailableVersion = info.Version, Note = "", NoteKind = PackageNoteKind.None };
    }

    internal const string LeftoverNote = "This Visual Studio entry is left over from a removed installation. Remove it in Repair or Uninstall to clear it.";

    private static bool Safe(Func<bool> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    private ManagedPackage[] Reconcile(ManagerStatus manager, IReadOnlyList<ManagedPackage> installed, IReadOnlyList<ManagedPackage> updates, IReadOnlySet<string>? arpRangeVerified = null)
    {
        var kind = manager.Definition.Kind;
        var updatesById = updates.ToLookup(x => x.Id, StringComparer.OrdinalIgnoreCase);
        return installed.Select(app =>
        {
            // WinGet still offers these a newer installer, which only works on a fresh machine: it is never shown or applied, and the page says how the environment updates itself.
            if (kind == ManagerKind.Winget && SelfManagedEnvironments.Find(app) is { } environment) return app with { AvailableVersion = null, Note = environment.Note, NoteKind = PackageNoteKind.SelfManaged };
            // The installer left this entry behind when it removed the instance: WinGet still offers it a newer version, which can only fail, so none is shown and the page says what the entry is.
            if (kind == ManagerKind.Winget && NativeUpdate.IsVisualStudioId(app.UpdateId) && Safe(() => IsVisualStudioLeftover(app)))
                return app with { AvailableVersion = null, Note = LeftoverNote, NoteKind = PackageNoteKind.Attention };
            // Scoop status has no scope column. Reconcile by name AND installed version;
            // list supplies global scope and hold state for the actual command.
            var update = updatesById[app.Id].FirstOrDefault(x => kind != ManagerKind.Scoop || x.Version == app.Version);
            if (update is null) return app;
            // A pre-release build is never offered the stable release of the same or an older number: that is a downgrade.
            if (update.AvailableVersion is { Length: > 0 } stable && PreReleaseGuard.WouldDowngrade(app.Version, stable))
                return app with { Note = $"{app.Version} is a pre-release build, so TidyWindow does not offer the older release {stable}.", NoteKind = PackageNoteKind.PreRelease };
            // An app with an updater of its own (Edge) is updated through it, so a version WinGet once rejected is not hidden.
            if (update.AvailableVersion is { Length: > 0 } latest && !(NativeUpdate.Handles(app) && updateRecovery?.Native is not null) && skipped.IsSkipped(app, latest))
                return app with { Note = $"{manager.Definition.Name} can’t apply the {latest} update. Update it from the app itself.", NoteKind = PackageNoteKind.UpdateInApp };
            if (update.AvailableVersion is { Length: > 0 } offered)
            {
                // WinGet could not read the installed version, but Windows' own records could: when they say it is already this version, there is nothing to update.
                // Skip this check when the catalog's ARP version range (e.g. Python Launcher 3.15.2150.0 vs 3.15.3150.0 for release 3.15.3) already proved the installed ARP number is older.
                if ((arpRangeVerified is null || !arpRangeVerified.Contains(app.Id)) && PackageVersionComparer.Compare(app.Version, offered) is >= 0) return app;
                if ((app.VersionUnknown || update.VersionUnknown) && applied.WasApplied(app, offered)) return app;
            }
            return app with
            {
                AvailableVersion = update.AvailableVersion, Held = app.Held || update.Held,
                Source = app.Source.Length > 0 ? app.Source : update.Source,
                VersionUnknown = app.VersionUnknown || update.VersionUnknown && ManagedPackage.UsableVersion(app.Version) is null
            };
        }).ToArray();
    }

    /// <summary>Waits between re-reads. Installers and uninstallers often finish registering their change after the process exits.</summary>
    public IReadOnlyList<TimeSpan> VerifyDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4)];

    /// <summary>
    /// Extra waits for a WinGet uninstall that reported success while the app is still listed. Many uninstallers (NSIS ones especially) copy themselves to a
    /// temporary folder, end the process WinGet is waiting for, and keep deleting files for a while.
    /// </summary>
    public IReadOnlyList<TimeSpan> LateVerifyDelays { get; init; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)];

    /// <summary>Reads the inventory, re-reading for a bounded time until <paramref name="settled"/> holds. Returns the last read.</summary>
    internal async Task<ManagedInventory> ReadSettledAsync(ManagerStatus manager, Func<ManagedInventory, bool> settled, CancellationToken token, IReadOnlyList<TimeSpan>? delays = null)
    {
        var inventory = await ReadAsync(manager, checkUpdates: false, token).ConfigureAwait(false);
        foreach (var delay in delays ?? VerifyDelays)
        {
            if (inventory.Error is not null || settled(inventory)) break;
            await Task.Delay(delay, token).ConfigureAwait(false);
            packages.ClearSearchCache();
            inventory = await ReadAsync(manager, checkUpdates: false, token).ConfigureAwait(false);
        }
        return inventory;
    }

    private CommandSpec ScoopJson(ManagerStatus manager, string command, string fields)
    {
        // Select objects before formatting to retain long names, custom manifests, scope and holds.
        var script = "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); $ErrorActionPreference='Stop'; try { $items = @(& '" +
            manager.Executable!.Replace("'", "''") + "' " + command + " | Select-Object " + fields +
            "); $code=$LASTEXITCODE; Write-Output ('TIDYWINDOW_JSON:' + (ConvertTo-Json -InputObject $items -Compress -Depth 4)); if ($code) { exit $code } } catch { [Console]::Error.WriteLine($_); exit 1 }";
        return new(locator.PowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], TimeSpan.FromSeconds(30));
    }

    /// <param name="withoutSource">For a WinGet uninstall, leaves out <c>--source</c> so WinGet works from what is installed on this PC, not from its catalog.</param>
    /// <param name="version">For a WinGet uninstall, adds <c>--version</c>: which of several installed versions goes.</param>
    /// <param name="allVersions">For a WinGet uninstall, adds <c>--all-versions</c>: every installed copy goes.</param>
    /// <param name="productCode">For a WinGet uninstall, names one installed copy by the key of its list entry. WinGet then needs no package id, which is the only way to pick between copies that have the same version.</param>
    /// <param name="useStore">For a WinGet update, installs the Store's copy by its product id from the <c>msstore</c> source, even when WinGet's own catalog lists the app too.</param>
    /// <param name="install">For the update of a program WinGet itself never tied to a package: <c>winget install</c> of the verified catalog package, which most installers apply over the existing copy. Used when <c>winget upgrade</c> answers that nothing is installed.</param>
    public CommandSpec ActionCommand(ManagerStatus manager, ManagedPackage app, PackageAction action, bool interactive = false, bool withoutSource = false, string? version = null, bool allVersions = false, string? productCode = null, bool useStore = false, bool install = false)
    {
        if (manager.Health != ManagerHealth.Ready || manager.Executable is null || manager.Definition.Kind != app.Manager)
            throw new InvalidOperationException("The package manager is unavailable. Check Overview.");
        if (!Enum.IsDefined(action) || !PackageOutputParser.IsSafeInstalledId(app.Id) || app.Id.Equals("all", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The installed package identifier is incomplete or invalid.");
        if (action == PackageAction.Update && app.Held) throw new InvalidOperationException("This package is pinned or held in its package manager.");
        if (action == PackageAction.Update && SelfManagedEnvironments.Find(app) is { } environment) throw new InvalidOperationException(environment.Note);
        if (action == PackageAction.Update && !app.Updatable && !app.CanUpdateFromStore) throw new InvalidOperationException("WinGet did not install this app, so it can’t update it. Use the app itself.");
        if (action == PackageAction.Uninstall && app.Origin == AppOrigin.Portable) throw new InvalidOperationException(LauncherGames.UpdatedBy(app.Id) is { } launcher ? $"{launcher} installed this game and removes it. Uninstall it there, or open its folder." : "This app was found in a folder and has no uninstaller. Open its folder to remove it yourself.");
        // A program that WinGet did not install is updated through the catalog package it was verified to be.
        var viaCatalog = app.IsCorrelated && app.Origin != AppOrigin.Package;
        if (action == PackageAction.Update && viaCatalog && !PackageOutputParser.IsSafeId(app.CatalogId!)) throw new ArgumentException("The catalog package identifier is incomplete or invalid.");
        var updateId = viaCatalog ? app.CatalogId! : app.Id;
        var uninstall = action == PackageAction.Uninstall;
        // A Store app is updated by the Store's own product id, which WinGet only knows in its msstore source; --include-unknown lets it update an app whose installed version it cannot read.
        var storeId = !uninstall && app.Manager == ManagerKind.Winget && ManagedPackage.IsStoreProductId(app.StoreProductId) && (useStore || app.CanUpdateFromStore) ? app.StoreProductId : null;
        var fromStore = storeId is not null || !uninstall && app.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase);
        // WinGet's own packages keep their source; a registry program or Store app has none to name, and Store packages are uninstalled from msstore.
        string[] winget = withoutSource || app.Origin != AppOrigin.Package ? []
            : app.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) ? ["--source", "msstore"] : ["--source", "winget"];
        // Chocolatey asks, and ignores --yes, whether to remove `id.install` (or .portable, .commandline) along with `id`; naming them in the same command is the same as answering yes, without removing any dependency.
        string[] companions = app.Manager == ManagerKind.Chocolatey && uninstall && app.Companions is { Count: > 0 } named
            ? [.. named.Where(x => InstallationOutput.IsChocolateyCompanionOf(app.Id, x) && PackageOutputParser.IsSafeInstalledId(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(InstallationOutput.ChocolateyCompanionSuffixes.Count)] : [];
        string[] args = app.Manager switch
        {
            ManagerKind.Winget when uninstall && productCode is not null && Regex.IsMatch(productCode, @"^[\w{}.() \-]{1,128}$") =>
                ["uninstall", "--product-code", productCode, "--accept-source-agreements", .. (interactive ? new[] { "--interactive" } : ["--disable-interactivity"])],
            ManagerKind.Winget => uninstall
                ? ["uninstall", "--id", app.Id, "--exact", .. winget,
                    .. (!allVersions && ManagedPackage.UsableVersion(version) is { } pinned ? new[] { "--version", pinned } : []),
                    .. (allVersions ? new[] { "--all-versions" } : []),
                    "--accept-source-agreements", .. (interactive ? new[] { "--interactive" } : ["--disable-interactivity"])]
                : install
                    ? fromStore
                        ? ["install", "--id", storeId ?? updateId, "--exact", "--source", "msstore", "--force", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"]
                        : ["install", "--id", updateId, "--exact", "--source", "winget", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"]
                    // --include-unknown: an installed version WinGet cannot read (or that Windows' own records supplied) must not make it refuse the update.
                    : ["upgrade", "--id", storeId ?? updateId, "--exact", "--source", fromStore ? "msstore" : "winget", "--include-unknown",
                    "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"],
            ManagerKind.Chocolatey => [uninstall ? "uninstall" : "upgrade", app.Id, .. companions, "--yes", "--no-progress"],
            _ => app.Global ? [uninstall ? "uninstall" : "update", app.Id, "--global"] : [uninstall ? "uninstall" : "update", app.Id]
        };
        // WinGet only: Chocolatey's --not-silent wipes the package's own installer arguments (see PackageService.InstallCommand).
        if (interactive && !uninstall && app.Manager == ManagerKind.Winget) args = [.. args, "--interactive"];
        // What an elevated run sends the administrator helper: these same choices as fields, which it turns into the command line itself. Null when the helper would not build exactly this.
        var productCoded = app.Manager == ManagerKind.Winget && uninstall && productCode is not null && Regex.IsMatch(productCode, @"^[\w{}.() \-]{1,128}$");
        var request = app.Manager switch
        {
            ManagerKind.Chocolatey => new PackageRequest(app.Manager, uninstall ? PackageHostAction.Uninstall : PackageHostAction.Upgrade, app.Id, Companions: companions.Length > 0 ? companions : null),
            ManagerKind.Winget when productCoded => new(app.Manager, PackageHostAction.Uninstall, app.Id, ProductCode: productCode, Interactive: interactive),
            ManagerKind.Winget when uninstall => new(app.Manager, PackageHostAction.Uninstall, app.Id, winget.Length > 0 ? winget[1] : null,
                !allVersions ? ManagedPackage.UsableVersion(version) : null, allVersions, Interactive: interactive),
            ManagerKind.Winget when install => new(app.Manager, PackageHostAction.Install, fromStore ? storeId ?? updateId : updateId, fromStore ? "msstore" : "winget", Force: fromStore, Interactive: interactive),
            ManagerKind.Winget => new(app.Manager, PackageHostAction.Upgrade, storeId ?? updateId, fromStore ? "msstore" : "winget", IncludeUnknown: true, Interactive: interactive),
            _ => null
        };
        return packages.BuildCommand(app.Manager, manager.Executable, args, PackageService.OperationTimeout) with
        { Elevate = app.Manager == ManagerKind.Chocolatey || app.Manager == ManagerKind.Scoop && app.Global, MayShowInstaller = true, Package = request is null ? null : PackagePlanner.Matching(request, args) };
    }

    /// <summary>
    /// The command ready to run. One that asks for administrator rights is refused unless its program lives where only administrators can change it (see <see cref="ElevatedProgram"/>);
    /// for Scoop that includes the script the PowerShell host would run, which Scoop keeps in the person's profile, so Scoop's all-users operations are refused here.
    /// </summary>
    private CommandSpec Launchable(CommandSpec command, ManagerStatus manager)
    {
        try { return ElevatedProgram.Checked(command, locator, manager.Definition.Kind == ManagerKind.Scoop ? manager.Executable : null); }
        catch (InvalidOperationException ex) when (manager.Definition.Kind == ManagerKind.Scoop)
        { throw new InvalidOperationException(ex.Message + " Use an administrator PowerShell window for Scoop apps installed for all users.", ex); }
    }

    public async Task<PackageActionResult> RunAsync(ManagerStatus manager, ManagedPackage app, PackageAction action, CancellationToken token = default, IProgress<CommandOutput>? progress = null, bool interactive = false)
    {
        // A program or Store app that only Windows knows can still be uninstalled when WinGet itself is missing: the ladder's own native steps (its uninstall command, msiexec, Remove-AppxPackage) do the work.
        var wingetMissing = app.Manager == ManagerKind.Winget && app.Origin is AppOrigin.WindowsProgram or AppOrigin.StoreApp && action == PackageAction.Uninstall && recovery is not null
            && (manager.Health != ManagerHealth.Ready || manager.Executable is null) && PackageOutputParser.IsSafeInstalledId(app.Id);
        // A Store (MSIX) update goes through Windows' own Store install service, which does not need WinGet: a PC without WinGet can still run it.
        var storeOnly = !wingetMissing && action == PackageAction.Update && storeUpdater is not null && app.CanQueueUpdate && ManagedPackage.CanUpdateViaStoreApi(app)
            && (manager.Health != ManagerHealth.Ready || manager.Executable is null) && PackageOutputParser.IsSafeInstalledId(app.Id);
        // The app's own release is downloaded and installed here, so no package manager is needed for it.
        var viaRelease = action == PackageAction.Update && releases is not null && app.CanUpdateFromRelease && PackageOutputParser.IsSafeInstalledId(app.Id);
        // Validate before taking the gate, and again against the fresh inventory below.
        if (!wingetMissing && !storeOnly && !viaRelease) ActionCommand(manager, app, action);
        if (!await packages.OperationGate.WaitAsync(0, token).ConfigureAwait(false)) throw new InvalidOperationException("Another package operation is already running.");
        try
        {
            var before = await ReadAsync(manager, checkUpdates: false, token).ConfigureAwait(false);
            if (before.Error is not null) return new(ActionOutcome.Failed, "Couldn’t verify the installed app", before.Error);
            var current = FindBefore(before.Packages, app);
            if (current is null) return new(ActionOutcome.Unverified, "This app is no longer listed", "Refresh the list before trying again. No command was started.");
            if (action == PackageAction.Update && (viaRelease ? app.ExternalVersion : app.AvailableVersion) is { Length: > 0 } target && (current.Version == target || PackageVersionComparer.Same(current.Version, target)))
                return new(ActionOutcome.Completed, $"{app.Name} is already up to date", "The queued target version is already installed. No update was started.");
            // Several installed copies of one package: the person chose which go (see the Installed page), and that decides how WinGet is told.
            string? version = null, productCode = null; var allCopies = false; InstalledCopy? onlyCopy = null;
            // The row WinGet lists now can carry another id than the one that was queued (a registry entry WinGet correlated to its package): the package then stands for several copies, and the queued entry is just one of them.
            var differentKey = !current.Key.Equals(app.Key, StringComparison.OrdinalIgnoreCase);
            if (action == PackageAction.Uninstall && app.Manager == ManagerKind.Winget && current.HasCopies)
            {
                var impliedCopy = differentKey && !app.AllCopies && app.OnlyCopy is null;
                if (app.AllCopies) allCopies = true;
                else if ((app.OnlyCopy ?? (impliedCopy ? new InstalledCopy(app.Name, app.Version) : null)) is { } only)
                {
                    onlyCopy = only;
                    if (impliedCopy && app.ProductCode is { Length: > 0 } ownCode) productCode = ownCode;
                    else if (current.Copies!.Count(c => PackageOutputParser.SameVersion(c.Version, only.Version)) == 1 && ManagedPackage.UsableVersion(only.Version) is { } unique) version = unique;
                    else if (recovery?.CopyProductCode(only) is { } code) productCode = code;
                    else return new(ActionOutcome.Failed, $"Couldn’t tell which copy of {app.Name} to remove",
                        $"{only.Name} can’t be told apart from the other copy by version, and Windows’ list of programs has no single entry for it. Nothing was uninstalled. Remove it from Windows’ Installed apps.");
                }
            }
            // What the queued row knew about a newer Store version (the fresh read above does not look for updates) decides whether the Store's own copy is installed.
            var subject = action == PackageAction.Update ? current with { AvailableVersion = app.AvailableVersion, StoreVersion = app.StoreVersion, StoreProductId = app.StoreProductId, PackageFamilyName = current.PackageFamilyName ?? app.PackageFamilyName } : current;
            // A Chocolatey metapackage (7zip) and the companion packages that carry its files (7zip.install) are one app: all of them must be gone for the uninstall to count.
            List<string> watched = action == PackageAction.Uninstall && app.Manager == ManagerKind.Chocolatey ? [.. current.Companions ?? []] : [];
            var started = DateTimeOffset.UtcNow;
            var trailLines = new List<string>();
            // Tier 1: an app with an updater of its own (Visual Studio, Microsoft 365, Edge, Chrome) is updated by it, when it is installed where it can be trusted.
            CommandResult? nativeResult = null; NativeUpdatePlan? plan = null;
            if (viaRelease)
            {
                var installed = await releases!.RunAsync(current, interactive, updateRecovery is null ? null : updateRecovery.MakeRoomAsync, progress, token).ConfigureAwait(false);
                trailLines.AddRange(installed.Trail);
                nativeResult = installed.Result ?? new CommandResult(-1, "", $"{app.Name} was not updated: {installed.Refusal}.");
            }
            else if (action == PackageAction.Update && updateRecovery?.Native is { } nativeUpdate)
            {
                // The fresh read does not look for updates, so the offered version comes from the queued row: an updater whose own service is behind it leaves the update to WinGet.
                var (found, note) = await nativeUpdate.PlanAsync(current with { AvailableVersion = app.AvailableVersion }, interactive, token).ConfigureAwait(false);
                if (note is not null) trailLines.Add(note);
                if (found is not null)
                {
                    // An updater in a folder this account can write to is held open (no one can swap it) and checked once more on that very file while it runs.
                    var (held, holdProblem) = string.IsNullOrEmpty(found.FileName) ? (null, null) : nativeUpdate.Hold(found);
                    if (holdProblem is not null) trailLines.Add($"Did not run {found.Engine}: {holdProblem} TidyWindow used WinGet instead.");
                    else try
                    {
                        try { progress?.Report(new($"Updating {app.Name} with {found.Engine}…", CommandOutputKind.Notice)); } catch { /* A display failure must not stop the update. */ }
                        // An app's own in-process way (a browser's COM interface: it waits for the update and does not obey the scheduler's cooldown; VS Code's update service) goes first. Without one, its command line runs.
                        var direct = found.InProcess is { } inProcess ? await inProcess(progress, token).ConfigureAwait(false) : null;
                        // A refusal before anything started (a negative code, no output, only a reason): the reason says it, and there is no installer exit code to report.
                        var notStarted = direct is { ExitCode: < 0, Output.Length: 0, Error.Length: > 0 };
                        if (direct is { LeaveToWinget: true }) trailLines.Add(direct.Output);
                        else if (direct is not null)
                        {
                            nativeResult = direct;
                            plan = found.InProcessWaits ? found with { Background = false } : found;
                            trailLines.Add(notStarted ? $"Did not start {found.Engine}: {direct.Error.Trim()}"
                                : $"Asked {found.Engine} to update {app.Name} through {found.InProcessMethod ?? "its own updater"}; it returned {direct.ExitCode}.");
                        }
                        else if (string.IsNullOrEmpty(found.FileName)) trailLines.Add($"{found.Engine} could not be used here and has no program to run, so TidyWindow used WinGet.");
                        else
                        {
                            if (found.InProcess is not null) trailLines.Add($"{found.Engine}’s {PlainMethod(found.InProcessMethod)} was not available, so its command line was used.");
                            var spec = ElevatedProgram.Checked(new CommandSpec(found.FileName, found.Arguments, PackageService.OperationTimeout, found.Elevate) { Progress = progress, MayShowInstaller = true }, locator);
                            nativeResult = await runner.RunAsync(spec, token).ConfigureAwait(false);
                            plan = found;
                            trailLines.Add($"Ran {found.Engine} ({found.FileName}); it returned {nativeResult.ExitCode}.");
                        }
                        // The browser's updater service is switched off in Windows. Its command line prints that and still exits 0, so without this the update would be reported as "still working" when nothing can run.
                        // WinGet may still be able to install it, and if it cannot, the reason stays in what the person reads.
                        if (nativeResult is not null && OmahaComUpdater.IsServiceDisabled(nativeResult))
                        {
                            trailLines.Add($"{found.Engine}’s Windows update service is disabled (0x80070422), so it cannot update {app.Name}. Turn the service back on in Windows Services, or update {app.Name} from inside the app. TidyWindow tried WinGet instead.");
                            nativeResult = null; plan = null;
                        }
                        if (!notStarted && nativeResult is { ExitCode: not (0 or 1641 or 3010) } && !nativeResult.Error.Contains("declined", StringComparison.OrdinalIgnoreCase))
                            nativeResult = nativeResult with { Output = (nativeResult.Output + $"\nInstaller failed with exit code: {nativeResult.ExitCode}").Trim() };
                    }
                    catch (InvalidOperationException ex) { trailLines.Add($"Did not run {found.Engine}: {ex.Message} TidyWindow used WinGet instead."); }
                    finally { held?.Dispose(); }
                }
            }
            // Tier 2a: Windows' own Store install service, for a Store (MSIX) app. It sees products WinGet's msstore source does not list (0x8A150014), and what it answers is final: WinGet is only used when it could not be asked.
            var usedStoreApi = false;
            var msixProductId = ManagedPackage.IsMsixStoreProductId(subject.StoreProductId) ? subject.StoreProductId : ManagedPackage.IsMsixStoreProductId(subject.Id) ? subject.Id : null;
            async Task<CommandResult?> TryStoreApiAsync(ManagedPackage target, bool allowForcedRestart)
            {
                if (storeUpdater is null) return null;
                try { return await storeUpdater.UpdateAsync(new StoreAppUpdateRequest(target.Name, msixProductId, target.StoreFamily, allowForcedRestart), progress, token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    trailLines.Add($"Microsoft Store’s install service could not be used: {ex.Message.Trim()}");
                    return null;
                }
            }
            void NoteStoreApi(CommandResult storeResult)
            {
                trailLines.Add(storeResult.ExitCode == 0 ? "Updated through the Microsoft Store’s install service."
                    : storeResult.ExitCode == unchecked((int)0x8A15002B) ? "Microsoft Store’s install service reported no update for this PC (0x8A15002B)."
                    : $"Microsoft Store’s install service returned 0x{unchecked((uint)storeResult.ExitCode):X8}.");
            }
            CommandResult? storeApiResult = null;
            var storeApiTried = false;
            if (action == PackageAction.Update && nativeResult is null && storeUpdater is not null && ManagedPackage.CanUpdateViaStoreApi(subject))
            {
                storeApiTried = true;
                storeApiResult = await TryStoreApiAsync(subject, allowForcedRestart: false).ConfigureAwait(false);
                if (storeApiResult is not null) { usedStoreApi = true; NoteStoreApi(storeApiResult); }
                else if (storeOnly) trailLines.Add("Microsoft Store’s install service is not available and WinGet is not installed on this PC.");
            }
            // Tier 2: WinGet. With recovery, the ladder owns asking for administrator rights, so the first try is a plain run.
            var ladder = action == PackageAction.Uninstall ? recovery : null;
            var updateLadder = action == PackageAction.Update && plan is null && !viaRelease ? updateRecovery : null;
            CommandResult result;
            // After `winget upgrade` answers that nothing is installed (WinGet's own matcher never tied this program to the package), `winget install` of the verified package is used for the rest of the operation.
            var useInstall = false;
            var missingWinget = new CommandResult(-1, "", "WinGet is not installed on this PC.");
            if (nativeResult is not null) result = nativeResult;
            else if (storeApiResult is not null) result = storeApiResult;
            else if (storeOnly) result = missingWinget;
            else if (wingetMissing) { result = missingWinget; trailLines.Add("WinGet is not available, so the app’s own uninstall command is used."); }
            else
            {
                var command = Launchable(ActionCommand(manager, subject, action, interactive, false, version, allCopies, productCode) with { Progress = progress }, manager);
                result = app.Manager == ManagerKind.Winget && ladder is null && updateLadder is null ? await InstallFailure.RunAsync(runner, command, app.Name, token, locator).ConfigureAwait(false) : await runner.RunAsync(command, token).ConfigureAwait(false);
                if (action == PackageAction.Update && subject.IsCorrelated && subject.Origin != AppOrigin.Package && result.ExitCode == unchecked((int)0x8A150014) && SelfManagedEnvironments.Find(subject) is null)
                {
                    useInstall = true;
                    trailLines.Add($"WinGet has no installed copy of {subject.CatalogId} matching this program (0x8A150014), so TidyWindow ran winget install {subject.CatalogId} to put the newer version over it.");
                    var install = Launchable(ActionCommand(manager, subject, action, interactive, install: true) with { Progress = progress }, manager);
                    result = await runner.RunAsync(install, token).ConfigureAwait(false);
                    trailLines.Add($"winget install returned {result.ExitCode}.");
                }
                else if (action == PackageAction.Update && subject.CanUpdateFromStore && result.ExitCode is unchecked((int)0x8A15002B) or unchecked((int)0x8A150014))
                {
                    // WinGet's msstore source reports Version: Unknown while the installed MSIX has a known version, so `winget upgrade` often refuses with 0x8A15002B.
                    // `winget install --source msstore --force` bypasses that comparison and asks App Installer to fetch the latest applicable Store package directly.
                    useInstall = true;
                    trailLines.Add($"WinGet’s Microsoft Store source reports no version for {subject.StoreProductId} (0x{unchecked((uint)result.ExitCode):X8}), so TidyWindow ran winget install --source msstore --force.");
                    var install = Launchable(ActionCommand(manager, subject, action, interactive, useStore: true, install: true) with { Progress = progress }, manager);
                    result = await runner.RunAsync(install, token).ConfigureAwait(false);
                    trailLines.Add($"winget install --source msstore --force returned {result.ExitCode}.");
                }
                // WinGet could not see the product (0x8A150014) or reports none to update (0x8A15002B), which does not mean the Store has none: its own install service is asked once.
                if (action == PackageAction.Update && !usedStoreApi && !storeApiTried && storeUpdater is not null && result.ExitCode is unchecked((int)0x8A150014) or unchecked((int)0x8A15002B)
                    && (subject.StoreFamily is { Length: > 0 } || ManagedPackage.IsMsixStoreProductId(subject.StoreProductId)))
                {
                    storeApiTried = true;
                    if (await TryStoreApiAsync(subject, allowForcedRestart: false).ConfigureAwait(false) is { } fallback) { result = fallback; usedStoreApi = true; NoteStoreApi(fallback); }
                }
                // WinGet can exit 0 while Windows' package system refused the update; its own log has the real error.
                if (updateLadder is not null && app.Manager == ManagerKind.Winget && !usedStoreApi && result.ExitCode == 0) result = updateLadder.Diagnose(subject, result, started);
            }
            IReadOnlyList<string> trail = trailLines;
            var entryRemoved = false;
            // After a partly finished Chocolatey uninstall the metapackage can be gone while a companion stays; naming the removed one again would only fail with "not installed", so the retry names what is still installed.
            async Task<ManagedPackage> RemainingAsync()
            {
                if (watched.Count == 0) return subject;
                var now = await ReadAsync(manager, checkUpdates: false, token).ConfigureAwait(false);
                if (now.Error is not null) return subject;
                if (now.Packages.FirstOrDefault(x => x.Key.Equals(app.Key, StringComparison.OrdinalIgnoreCase)) is { } parent) return subject with { Companions = parent.Companions };
                var left = watched.FirstOrDefault(id => now.Packages.Any(x => x.Manager == ManagerKind.Chocolatey && x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
                return left is null ? subject : subject with { Id = left, Name = left, Companions = null };
            }
            async Task<CommandResult> RerunWith(bool elevated, bool interactiveRun, bool withoutSource, bool useStore)
            {
                // A retry of a Store update goes back to the Store install service (an app closed for it, a network problem passed), not to WinGet, which cannot see the product. Administrator rights are WinGet's to ask for.
                if (usedStoreApi && !elevated && storeUpdater is not null && await TryStoreApiAsync(await RemainingAsync().ConfigureAwait(false), allowForcedRestart: false).ConfigureAwait(false) is { } viaStore) return viaStore;
                if (wingetMissing || storeOnly) return missingWinget;
                var target = await RemainingAsync().ConfigureAwait(false);
                var again = Launchable(ActionCommand(manager, target, action, interactiveRun, withoutSource, version, allCopies, productCode, useStore, useInstall) with { Progress = progress }, manager);
                if (elevated && !again.Elevate)
                {
                    // Nothing starts when the program must not be given administrator rights, the same way nothing starts when the prompt is declined; the ladder reads the reason from the error text.
                    var (file, problem) = locator.Elevated(again.FileName);
                    if (problem is not null) return new CommandResult(-1, "", problem);
                    again = again with { FileName = file, Elevate = true };
                }
                return await runner.RunAsync(again, token).ConfigureAwait(false);
            }
            Task<CommandResult> Rerun(UninstallRecovery.Variant variant) => RerunWith(variant.Elevated, variant.Interactive, variant.WithoutSource, false);
            if (ladder is not null && result.ExitCode is not (0 or 1641 or 3010))
            {
                var recovered = await ladder.RecoverAsync(current, result, Rerun, progress, token).ConfigureAwait(false);
                result = recovered.Result; trail = recovered.Trail; entryRemoved = recovered.EntryRemoved;
            }
            if (updateLadder is not null && result.ExitCode is not (0 or 1641 or 3010))
            {
                var recovered = await updateLadder.RecoverAsync(subject, result, variant => RerunWith(variant.Elevated, variant.Interactive || interactive, false, variant.Store), RefreshSourceAsync, progress, token).ConfigureAwait(false);
                result = recovered.Result; trail = [.. trailLines, .. recovered.Trail];
            }

            // Refreshing WinGet's catalog is how a vendor's republished installer reaches WinGet; nothing else about the check changes.
            Task<CommandResult> RefreshSourceAsync() => packages.RunWingetReadAsync(packages.BuildCommand(manager.Definition.Kind, manager.Executable!,
                ["source", "update", "--name", "winget", "--disable-interactivity"], TimeSpan.FromMinutes(3)) with { Progress = progress }, token);
            var reason = InstallFailure.Explain(result, action == PackageAction.Uninstall);
            var detail = $"{current.ManagerName} · {current.Id}\n" + (trail.Count > 0 ? "What TidyWindow tried:\n" + string.Join("\n", trail.Select(x => "• " + x)) + "\n" : "")
                + $"Exit code: {result.ExitCode}\n" + (reason is null ? "" : reason + "\n") + PackageOutputParser.Clean(result.Output + "\n" + result.Error).Trim();
            if (result.ExitCode is not (0 or 1641 or 3010))
            {
                if (action == PackageAction.Update && InstallFailure.UpdateCannotBeApplied(result) && app.AvailableVersion is { Length: > 0 } rejected)
                {
                    skipped.Skip(current, rejected);
                    if (differentKey) skipped.Skip(app, rejected);
                    detail += $"\nTidyWindow won’t offer version {rejected} again. A newer version will be offered when one is released.";
                }
                else if (action == PackageAction.Update && subject.CanUpdateFromStore && app.StoreVersion is { Length: > 0 } rejectedStore && result.ExitCode is unchecked((int)0x8A15002B) or unchecked((int)0x8A150014))
                {
                    var marker = usedStoreApi ? StoreServiceSkip(rejectedStore) : rejectedStore;
                    skipped.Skip(current, marker);
                    if (differentKey) skipped.Skip(app, marker);
                    detail += $"\nThe Microsoft Store didn’t offer version {rejectedStore} for this PC. Open it in the Microsoft Store to check for updates.";
                }
                return new(ActionOutcome.Failed, $"Couldn’t {(action == PackageAction.Update ? "update" : "uninstall")} {app.Name}", detail);
            }
            // The app's own updater said nothing is offered to this PC (a staged rollout that has not reached it): no installer ran, so waiting for a version change would only delay an honest answer.
            if (action == PackageAction.Update && result.NoUpdateOffered)
                return app.AvailableVersion is { Length: > 0 }
                    ? new(ActionOutcome.Unverified, $"{app.Name}: no update offered for this PC yet", detail + $"\n{plan?.Engine ?? "The app’s updater"} confirmed that no update is available for this PC yet, so {app.AvailableVersion} may still be rolling out to other PCs first. Check again later.")
                    : new(ActionOutcome.Completed, $"{app.Name} is up to date", detail);
            packages.ClearSearchCache();
            // An app whose installed version cannot be read would be offered this same version again after every refresh; remember that it was applied.
            if (action == PackageAction.Update && app.AvailableVersion is { Length: > 0 } appliedVersion && (current.VersionUnknown || ManagedPackage.UsableVersion(current.Version) is null))
            {
                applied.Record(current, appliedVersion);
                if (differentKey) applied.Record(app, appliedVersion);
            }
            if (result.ExitCode is 1641 or 3010) return new(ActionOutcome.RestartRequired, $"{app.Name}: restart required", detail + "\nRestart Windows to finish applying the change.");
            var chocolateyUninstalled = action == PackageAction.Uninstall && app.Manager == ManagerKind.Chocolatey && result.ExitCode == 0;
            // Chocolatey could not tell how to uninstall the app silently, so it skipped the app's own uninstaller, forgot the package, and still exited 0. The package is gone from its list; the app may not be.
            if (chocolateyUninstalled && InstallFailure.SkippedNonSilentUninstaller(result))
                return new(ActionOutcome.Unverified, $"{app.Name}: Chocolatey package removed; app may still be installed",
                    detail + $"\nChocolatey removed its own record of {app.Name} but skipped the app’s uninstaller, because it could not confirm that the uninstaller runs silently. Check Installed apps or Windows’ Installed apps, and remove {app.Name} there if it is still listed.");
            // Chocolatey says a companion is still installed (it was not named in the command): that companion is part of this app, so it is watched and removed too.
            var foreignCompanion = false;
            if (chocolateyUninstalled)
                foreach (var unfinished in InstallFailure.UnfinishedCompanions(result))
                {
                    if (!InstallationOutput.IsChocolateyCompanionOf(app.Id, unfinished) || !PackageOutputParser.IsSafeInstalledId(unfinished)) foreignCompanion = true;
                    else if (!watched.Contains(unfinished, StringComparer.OrdinalIgnoreCase)) watched.Add(unfinished);
                }
            // A program updated through its verified catalog package can come back under a new registry key (a new MSI product code), and a Store app's MSIX id embeds its version,
            // so when the exact key is gone we match by verified catalog id or Store package family name.
            // Once the Store product has been installed through the msstore source, WinGet lists the app by that product id instead of its MSIX id: the family name (kept by the merge with Windows' own list) or the product id still tie the two.
            var currentFamily = action == PackageAction.Update && (current.Origin == AppOrigin.StoreApp || app.Origin == AppOrigin.StoreApp) ? current.StoreFamily ?? app.StoreFamily : null;
            var catalogId = action == PackageAction.Update && (current.Origin != AppOrigin.Package || app.Origin != AppOrigin.Package) && (current.CatalogId ?? app.CatalogId) is { Length: > 0 } verifiedCatalog ? verifiedCatalog : null;
            var storeProductId = action == PackageAction.Update && ManagedPackage.IsStoreProductId(subject.StoreProductId) ? subject.StoreProductId : null;
            // The row as WinGet lists it now (current) and the row that was queued (app) may differ in id; either one, or an id one of them was merged with, finds it again.
            bool Linked(ManagedPackage p) => p.Manager == app.Manager && p.Global == app.Global
                && (p.HasMergedId(current.Id) || p.HasMergedId(app.Id) || current.HasMergedId(p.Id) || app.HasMergedId(p.Id));
            ManagedPackage? Find(ManagedInventory x) => x.Packages.FirstOrDefault(p => p.Key.Equals(current.Key, StringComparison.OrdinalIgnoreCase))
                ?? x.Packages.FirstOrDefault(p => p.Key.Equals(app.Key, StringComparison.OrdinalIgnoreCase))
                ?? x.Packages.FirstOrDefault(Linked)
                ?? (currentFamily is not null ? x.Packages.FirstOrDefault(p => p.StoreFamily is { } fam && fam.Equals(currentFamily, StringComparison.OrdinalIgnoreCase)) : null)
                ?? (storeProductId is not null ? x.Packages.FirstOrDefault(p => p.Id.Equals(storeProductId, StringComparison.OrdinalIgnoreCase)) : null)
                ?? (catalogId is not null
                    ? x.Packages.FirstOrDefault(p => p.Id.Equals(catalogId, StringComparison.OrdinalIgnoreCase) || p.CatalogId is not null && p.CatalogId.Equals(catalogId, StringComparison.OrdinalIgnoreCase) && InstalledInventory.NameKey(p.Name) == InstalledInventory.NameKey(current.Name))
                    : null)
                ?? (viaRelease ? Renewed(x) : null);
            // A Windows Installer package is listed under a new product code after an update, and nothing else ties the two: the one program with the same name (its version aside) that was not there before is it.
            ManagedPackage? Renewed(ManagedInventory x)
            {
                var name = UpdateChoices.PlainName(current.Name);
                var fresh = x.Packages.Where(p => p.Origin == AppOrigin.WindowsProgram && UpdateChoices.PlainName(p.Name).Equals(name, StringComparison.OrdinalIgnoreCase)
                    && !before.Packages.Any(old => old.Key.Equals(p.Key, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
                return fresh.Length == 1 ? fresh[0] : null;
            }
            static bool VersionChanged(string before, string after) => before != after && !PackageVersionComparer.Same(before, after);
            // After one copy of several is removed, the others stay listed under the same id: only the copy that was chosen must be gone.
            bool Gone(ManagedPackage? p) => p is null || onlyCopy is not null
                && !(p.Copies ?? [new InstalledCopy(p.Name, p.Version)]).Any(c => c.Name == onlyCopy.Name && PackageOutputParser.SameVersion(c.Version, onlyCopy.Version));
            if (allCopies) detail += $"\nAll {current.Copies!.Count} installed copies of {app.Name} were removed.";
            else if (onlyCopy is not null) detail += $"\nOnly “{onlyCopy.Name}” was removed; the other {(current.Copies!.Count == 2 ? "copy was" : "copies were")} kept.";
            // The companions of a Chocolatey package that are still installed: once the metapackage is gone, a surviving companion is listed on its own.
            string[] Leftover(ManagedInventory x) => watched.Count == 0 ? [] : [.. x.Packages.Where(p => p.Manager == ManagerKind.Chocolatey && watched.Contains(p.Id, StringComparer.OrdinalIgnoreCase)).Select(p => p.Id)];
            Func<ManagedInventory, bool> settled = x => action == PackageAction.Uninstall ? Gone(Find(x)) && Leftover(x).Length == 0 : Find(x) is { } now && VersionChanged(current.Version, now.Version);
            var after = await ReadSettledAsync(manager, settled, token).ConfigureAwait(false);
            if ((action == PackageAction.Uninstall && app.Manager == ManagerKind.Winget || plan?.Background == true) && after.Error is null && !settled(after) && LateVerifyDelays.Count > 0)
            {
                try { progress?.Report(new(plan?.Background == true ? $"Waiting for {plan.Engine} to finish…" : "Waiting for the uninstaller to finish removing files…", CommandOutputKind.Notice)); }
                catch { /* A display failure must not stop verification. */ }
                after = await ReadSettledAsync(manager, settled, token, LateVerifyDelays).ConfigureAwait(false);
            }
            var remaining = Find(after);
            if (after.Error is not null) return new(ActionOutcome.Unverified, "The manager finished; verification failed", detail + "\n" + after.Error);
            var verified = action == PackageAction.Uninstall ? Gone(remaining) && Leftover(after).Length == 0 : remaining is not null && VersionChanged(current.Version, remaining.Version);
            // Scoop prints "ERROR … still running" and exits 0. A manager that says success while the app is still installed has failed in everything but its exit code.
            if (!verified && ladder is not null && app.Manager != ManagerKind.Winget && (remaining is not null || Leftover(after).Length > 0))
            {
                var silent = await ladder.RecoverAsync(current, result with { ExitCode = 1 }, Rerun, progress, token).ConfigureAwait(false);
                if (silent.Trail.Count > 0) detail += "\nThe manager reported success, but the app is still installed.\nWhat TidyWindow tried:\n" + string.Join("\n", silent.Trail.Select(x => "• " + x));
                if (silent.Result.ExitCode is 0 or 1641 or 3010 && silent.Trail.Count > 0)
                {
                    packages.ClearSearchCache();
                    after = await ReadSettledAsync(manager, settled, token).ConfigureAwait(false);
                    remaining = Find(after);
                    if (after.Error is not null) return new(ActionOutcome.Unverified, "The manager finished; verification failed", detail + "\n" + after.Error);
                    verified = remaining is null && Leftover(after).Length == 0;
                }
            }
            // Chocolatey named a companion that is not this package's own: it may be unfinished work this app does not account for.
            if (verified && foreignCompanion)
                return new(ActionOutcome.Unverified, $"{app.Name}: Chocolatey says removal is unfinished", detail + "\nChocolatey reported another package still to remove. Check Installed apps.");
            if (verified && watched.Count > 0) detail += $"\nAlso removed {string.Join(", ", watched)}.";
            if (!verified && action == PackageAction.Uninstall && remaining is null && Leftover(after) is { Length: > 0 } leftover)
                return new(ActionOutcome.Unverified, $"{app.Name}: {string.Join(", ", leftover)} is still installed", detail + $"\nChocolatey removed {app.Id} but not {string.Join(", ", leftover)}, which carries the app’s files. Close {app.Name} if it is running and try again.");
            if (verified && entryRemoved) detail += "\nThe program itself was already gone from this PC. Only its leftover entry in Windows’ list was removed.";
            // An updater that hands the work to a background service returns before the new version is installed; saying so is honest, saying it failed is not.
            if (!verified && plan?.Background == true)
                return new(ActionOutcome.Unverified, $"{app.Name}: {plan.Engine} is still working", detail + $"\n{plan.Engine} updates in the background and may need a few minutes, or for {app.Name} to be closed and opened again. Refresh later to see the new version.");
            if (!verified && viaRelease)
            {
                skipped.Skip(current, ReleaseSkip(app.ExternalVersion!));
                if (differentKey) skipped.Skip(app, ReleaseSkip(app.ExternalVersion!));
                // It said it succeeded, the old version is still there, and so is a new entry of the same name: the person has to know there are two now.
                if (Renewed(after) is { } second)
                    return new(ActionOutcome.Unverified, $"{app.Name}: version {second.Version} was installed beside the old one", detail + $"\nIts installer added {second.Name} {second.Version} instead of replacing {current.Version}, so both are installed now. Uninstall the one you don’t need.");
                return new(ActionOutcome.Unverified, $"{app.Name}: no version change detected", detail + $"\nThe installer of {app.ExternalVersion} finished, but Windows still lists {current.Version}. Some apps do not update the version they register. TidyWindow won’t offer this version again; a newer one will be offered.");
            }
            if (!verified && action == PackageAction.Update && subject.CanUpdateFromStore && app.StoreVersion is { Length: > 0 } undeliveredStore)
            {
                var marker = usedStoreApi ? StoreServiceSkip(undeliveredStore) : undeliveredStore;
                skipped.Skip(current, marker);
                if (differentKey) skipped.Skip(app, marker);
                var undelivered = $"The Microsoft Store did not deliver version {undeliveredStore} for this PC: {app.Name} is still {current.Version}. Some hardware companion apps are only offered for matching drivers or devices. Use Open in Store to check directly.";
                // The manager's own output ("Successfully installed") fills the command output; the reason has to be said there too.
                try { progress?.Report(new(undelivered, CommandOutputKind.Notice)); } catch { /* A display failure must not stop the result. */ }
                return new(ActionOutcome.Unverified, $"{app.Name}: no version change detected", detail + "\n" + undelivered);
            }
            return verified ? new(ActionOutcome.Completed, $"{(onlyCopy?.Name ?? app.Name)} {(action == PackageAction.Update ? "updated" : "uninstalled")}", detail, action == PackageAction.Update ? remaining : null)
                : new(ActionOutcome.Unverified, action == PackageAction.Update ? $"{app.Name}: no version change detected" : $"{app.Name} is still listed", detail + "\nFollow any installer window, then refresh. The manager’s exit code alone does not confirm the change.");
        }
        finally { packages.OperationGate.Release(); }
    }

    /// <summary>
    /// The row of a fresh inventory that a queued app is. The same key first; then an id one of the two was merged with; then a verified WinGet identity (the catalog id a program was proved to be, the Store family, the product code).
    /// Each step answers only when it finds exactly one row: with two candidates nothing is guessed, so an action never runs against the wrong app.
    /// </summary>
    internal static ManagedPackage? FindBefore(IReadOnlyList<ManagedPackage> packages, ManagedPackage app)
    {
        static bool Same(string? a, string? b) => a is { Length: > 0 } && b is { Length: > 0 } && a.Equals(b, StringComparison.OrdinalIgnoreCase);
        // Returns true when the step decided (found one, or was ambiguous), so the caller stops.
        static bool Step(IEnumerable<ManagedPackage> candidates, out ManagedPackage? found)
        {
            found = null; var count = 0;
            foreach (var candidate in candidates) { if (++count > 1) { found = null; return true; } found = candidate; }
            return count > 0;
        }
        if (Step(packages.Where(x => x.Key.Equals(app.Key, StringComparison.OrdinalIgnoreCase)), out var exact)) return exact;
        var sameKind = packages.Where(x => x.Manager == app.Manager && x.Global == app.Global).ToArray();
        if (Step(sameKind.Where(x => x.HasMergedId(app.Id) || app.HasMergedId(x.Id)), out var merged)) return merged;
        if (app.Manager != ManagerKind.Winget) return null;
        if (app.Origin != AppOrigin.Package && app.CatalogId is { Length: > 0 } catalog && Step(sameKind.Where(x => x.Origin == AppOrigin.Package && Same(x.Id, catalog)), out var verified)) return verified;
        if (app.Origin == AppOrigin.Package && Step(sameKind.Where(x => x.Origin != AppOrigin.Package && Same(x.CatalogId, app.Id)), out var correlated)) return correlated;
        if (app.StoreFamily is { Length: > 0 } family && Step(sameKind.Where(x => Same(x.StoreFamily, family)), out var store)) return store;
        if (app.ProductCode is { Length: > 0 } code && Step(sameKind.Where(x => Same(x.ProductCode, code)), out var product)) return product;
        return null;
    }

    private static string Failure(CommandResult result) => $"Exit {result.ExitCode}: " + PackageOutputParser.Clean(string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error).Trim();
}

public static partial class InstallationOutput
{
    // WinGet's table of pinned packages is introduced by a sentence that names pins; it is not a list of updates to offer.
    [GeneratedRegex(@"\bpins?\b|\bpinned\b", RegexOptions.IgnoreCase)]
    private static partial Regex PinSentence();

    // Store packages that other apps depend on or that make up Windows itself. Windows' own Installed apps list hides them, and removing one breaks what depends on it.
    [GeneratedRegex(@"^MSIX\\(?:[^_\\]*\.)?(?:NET\.Native|VCLibs|UI\.Xaml|WinAppRuntime|WindowsAppRuntime|DirectX|Services\.Store\.Engagement|Winget\.Source|WidgetsPlatformRuntime|StartExperiencesApp|StorePurchaseApp|Xbox\.TCUI|XboxIdentityProvider|ApplicationCompatibilityEnhancements|Client\.(?:WebExperience|CBS|Core|FileExp|AIX)|Speech\.[\w-]+|OfficePushNotificationUtility|Office\.ActionsServer)[\w.\-]*_", RegexOptions.IgnoreCase)]
    private static partial Regex PlatformStorePackage();

    /// <summary>A Store package that is part of Windows or a library for other apps, not something a person installed to use. The package managers themselves count too:
    /// they are updated and repaired on Overview, and removing or upgrading one from inside itself would cut off the branch the queue is sitting on.</summary>
    public static bool IsPlatformComponent(ManagedPackage package) =>
        package.Origin == AppOrigin.StoreApp && PlatformStorePackage().IsMatch(package.Id) || IsPackageManager(package) || IsRuntimeLibrary(package) || IsChocolateyHelper(package);

    // The same libraries as the Store ones above, when WinGet's own source lists them as packages (Microsoft.VCLibs.140.00.UWPDesktop, Microsoft.UI.Xaml.2.8, Microsoft.WindowsAppRuntime.1.8).
    // The Visual C++ redistributables (Microsoft.VCRedist.*) are programs Windows' own list shows, so they stay.
    [GeneratedRegex(@"^Microsoft\.(?:VCLibs|UI\.Xaml|WindowsAppRuntime|DotNet\.Native|NET\.Native)(?:[.\-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex RuntimeLibraryId();
    // Chocolatey's own extensions (chocolatey-core.extension) and Windows update packages (KB1234567): plumbing for other packages, never an app someone chose.
    [GeneratedRegex(@"^(?:chocolatey[\w.\-]*\.extension|chocolatey\.extension|KB\d{6,8})$", RegexOptions.IgnoreCase)]
    private static partial Regex ChocolateyHelperId();

    private static bool IsRuntimeLibrary(ManagedPackage package) => package.Manager == ManagerKind.Winget && package.Origin == AppOrigin.Package && RuntimeLibraryId().IsMatch(package.Id);
    private static bool IsChocolateyHelper(ManagedPackage package) => package.Manager == ManagerKind.Chocolatey && ChocolateyHelperId().IsMatch(package.Id);

    /// <summary>
    /// <paramref name="packages"/> without the platform components, and without a Chocolatey <c>.install</c> or <c>.portable</c> companion whose parent package (the one it is named after)
    /// is installed too: the parent is the app, the companion carries its files. A companion installed alone is kept, because then it is the app.
    /// </summary>
    public static IReadOnlyList<ManagedPackage> WithoutPlatformComponents(IEnumerable<ManagedPackage> packages)
    {
        var list = packages.Where(x => !IsPlatformComponent(x)).ToList();
        var chocolatey = list.Where(x => x.Manager == ManagerKind.Chocolatey).Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<ManagedPackage>(list.Count);
        foreach (var package in list)
        {
            if (package.Manager != ManagerKind.Chocolatey) { result.Add(package); continue; }
            if (ChocolateyCompanionParent(package.Id) is { } parent && chocolatey.Contains(parent)) continue;
            // The ids as installed (their own casing), in Chocolatey's own order.
            var companions = ChocolateyCompanionSuffixes.Select(suffix => chocolatey.TryGetValue(package.Id + suffix, out var actual) ? actual : null).OfType<string>().ToArray();
            result.Add(companions.Length > 0 ? package with { Companions = companions } : package);
        }
        return result;
    }

    /// <summary>The suffixes Chocolatey itself treats as a package's companions: after uninstalling <c>x</c> it offers to uninstall <c>x.install</c>, <c>x.portable</c> and <c>x.commandline</c> too.</summary>
    public static readonly IReadOnlyList<string> ChocolateyCompanionSuffixes = [".install", ".portable", ".commandline"];

    /// <summary>The package a Chocolatey companion id is named after (<c>7zip</c> for <c>7zip.install</c>), or null when the id has none of the companion suffixes.</summary>
    public static string? ChocolateyCompanionParent(string id) =>
        ChocolateyCompanionSuffixes.FirstOrDefault(suffix => id.Length > suffix.Length && id.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) is { } found ? id[..^found.Length] : null;

    /// <summary>Whether <paramref name="id"/> is exactly <paramref name="parent"/> plus one of Chocolatey's companion suffixes.</summary>
    public static bool IsChocolateyCompanionOf(string parent, string? id) =>
        id is not null && ChocolateyCompanionSuffixes.Any(suffix => id.Equals(parent + suffix, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// One row per physical app. WinGet's rows (packages, plus <c>ARP\</c> and <c>MSIX\</c> rows for what it did not install) and what the PC itself reports (<paramref name="local"/>) overlap:
    /// the same program is often in both. A local entry with WinGet's identity (the same id), or that was verified to be a package WinGet lists (<see cref="ManagedPackage.CatalogId"/>),
    /// or that has exactly the same normalized name as exactly one package, is folded into that row, which keeps WinGet's identity and inherits what only Windows knows: the install
    /// folder, publisher, uninstall command, vendor update page, product code, and a real version when WinGet printed "Unknown". Anything left is its own row.
    /// </summary>
    public static IReadOnlyList<ManagedPackage> MergeWindowsApps(IReadOnlyList<ManagedPackage> winget, IReadOnlyList<ManagedPackage> local)
    {
        var result = winget.ToList();
        var byId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < result.Count; i++) byId.TryAdd(result[i].Id, i);
        var byName = new Dictionary<string, List<int>>();
        for (var i = 0; i < result.Count; i++)
            if (result[i].Origin == AppOrigin.Package && InstalledInventory.NameKey(result[i].Name) is { Length: > 0 } key)
            {
                if (!byName.TryGetValue(key, out var indexes)) byName[key] = indexes = [];
                indexes.Add(i);
            }
        foreach (var app in local)
        {
            if (byId.TryGetValue(app.Id, out var same)) { result[same] = Inherit(result[same], app, carryUpdate: true); continue; }
            var target = -1;
            if (app.CatalogId is { } catalog && byId.TryGetValue(catalog, out var verified) && result[verified].Origin == AppOrigin.Package) target = verified;
            else if (InstalledInventory.NameKey(app.Name) is { Length: > 0 } key && byName.TryGetValue(key, out var named) && named.Count == 1) target = named[0];
            if (target >= 0) { result[target] = Inherit(result[target], app, carryUpdate: false); continue; }
            result.Add(app);
            byId[app.Id] = result.Count - 1;
        }
        return result;
    }

    /// <summary>
    /// A package WinGet installed into its own <c>Packages</c> folder (a portable app, or one with no registered install folder) is in <c>Packages\&lt;Id&gt;_&lt;source&gt;</c>:
    /// that folder is the app's when nothing else named one. Only the id's own folder is looked at, never a path built from anything else.
    /// </summary>
    /// <param name="roots">The <c>Packages</c> folders to look in. Defaults to the current user's and the machine's.</param>
    public static IReadOnlyList<ManagedPackage> WithWingetPackageFolders(IReadOnlyList<ManagedPackage> apps, IEnumerable<string>? roots = null)
    {
        roots ??= [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinGet", "Packages")];
        var existing = roots.Where(x => Path.IsPathFullyQualified(x) && Directory.Exists(x)).ToArray();
        if (existing.Length == 0) return apps;
        return apps.Select(app => app.Manager == ManagerKind.Winget && app.Origin == AppOrigin.Package && app.InstallLocation is null && PackageOutputParser.IsSafeId(app.Id)
            && app.Id.IndexOfAny(['*', '?', '\\', '/', ':']) < 0 ? app with { InstallLocation = WingetPackageFolder(existing, app.Id) } : app).ToArray();
    }

    private static string? WingetPackageFolder(IEnumerable<string> roots, string id)
    {
        foreach (var root in roots)
        {
            try
            {
                var folder = Directory.EnumerateDirectories(root, id + "_*", SearchOption.TopDirectoryOnly).OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault();
                if (folder is not null) return folder;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { /* Not readable: no folder from this root. */ }
        }
        return null;
    }

    private static ManagedPackage Inherit(ManagedPackage winget, ManagedPackage local, bool carryUpdate)
    {
        var version = winget.Version; var unknown = winget.VersionUnknown;
        if (ManagedPackage.UsableVersion(winget.Version) is null)
        {
            // WinGet printed "Unknown" (or a range): Windows' own record of the version is the better answer when it has one.
            if (ManagedPackage.UsableVersion(local.Version) is not null) { version = local.Version; unknown = false; }
            else unknown = winget.Version.Length == 0 || winget.Version.Equals("Unknown", StringComparison.OrdinalIgnoreCase) || winget.VersionUnknown;
        }
        return winget with
        {
            Version = version, VersionUnknown = unknown,
            InstallLocation = winget.InstallLocation ?? local.InstallLocation, Publisher = winget.Publisher ?? local.Publisher,
            UninstallString = winget.UninstallString ?? local.UninstallString, UpdateUrl = winget.UpdateUrl ?? local.UpdateUrl, ProductCode = winget.ProductCode ?? local.ProductCode,
            SizeKb = winget.SizeKb > 0 ? winget.SizeKb : local.SizeKb, InstalledOn = winget.InstalledOn ?? local.InstalledOn,
            DisplayIcon = winget.DisplayIcon ?? local.DisplayIcon, PackageFamilyName = winget.PackageFamilyName ?? local.PackageFamilyName,
            CatalogId = winget.CatalogId ?? (winget.Origin == AppOrigin.Package ? null : local.CatalogId),
            AvailableVersion = carryUpdate ? winget.AvailableVersion ?? local.AvailableVersion : winget.AvailableVersion,
            // The local row's own id disappears into the WinGet row; remembering it keeps the two tied even when no catalog id was verified.
            MergedIds = ManagedPackage.MergeIds(winget.Id, (winget.MergedIds ?? []).Append(local.Id).Concat(local.MergedIds ?? []))
        };
    }

    /// <summary>WinGet's own App Installer package, or Chocolatey's own package, as the manager lists it among the apps it installed.</summary>
    public static bool IsPackageManager(ManagedPackage package) => package.Manager switch
    {
        ManagerKind.Winget => package.Id.Equals("Microsoft.AppInstaller", StringComparison.OrdinalIgnoreCase)
            || package.Id.StartsWith(@"MSIX\Microsoft.DesktopAppInstaller_", StringComparison.OrdinalIgnoreCase),
        ManagerKind.Chocolatey => package.Id.Equals("chocolatey", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    public static IReadOnlyList<ManagedPackage> ParseScoop(string output, bool updates)
    {
        var line = PackageOutputParser.Clean(output).Split('\n').LastOrDefault(x => x.StartsWith("TIDYWINDOW_JSON:", StringComparison.Ordinal))
            ?? throw new FormatException("Scoop returned an unreadable inventory. Refresh or check Scoop on Overview.");
        using var document = JsonDocument.Parse(line["TIDYWINDOW_JSON:".Length..]);
        var result = new List<ManagedPackage>();
        foreach (var row in document.RootElement.EnumerateArray())
        {
            string Field(string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            var name = Field("Name");
            if (!PackageOutputParser.IsSafeId(name)) continue;
            var info = Field("Info");
            var version = Field(updates ? "Installed Version" : "Version");
            var latest = updates ? Field("Latest Version") : "";
            // "Global install" and "Held package" are already Global and Held: only what is left ("Install failed", "Deprecated") is something to look at.
            var note = string.Join(", ", info.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(x => !x.Equals("Global install", StringComparison.OrdinalIgnoreCase) && !x.Equals("Held package", StringComparison.OrdinalIgnoreCase)));
            result.Add(new(ManagerKind.Scoop, name, name, version, latest.Length == 0 ? null : latest,
                info.Contains("Global install", StringComparison.OrdinalIgnoreCase), info.Contains("Held package", StringComparison.OrdinalIgnoreCase), note,
                NoteKind: note.Length > 0 ? PackageNoteKind.Attention : PackageNoteKind.None));
        }
        return result;
    }

    public static IReadOnlyList<ManagedPackage> ParseUpdates(ManagerKind manager, string output)
    {
        var lines = PackageOutputParser.Clean(output).Split('\n').Select(x => x.TrimEnd('\r')).ToArray();
        var result = new List<ManagedPackage>();
        if (manager == ManagerKind.Chocolatey)
        {
            foreach (var line in lines)
            {
                var fields = line.Trim().Split('|');
                if (fields.Length == 4 && PackageOutputParser.IsSafeId(fields[0]) && bool.TryParse(fields[3], out var pinned) && fields[2].Length > 0)
                    result.Add(new(manager, fields[0], fields[0], fields[1], fields[2], Held: pinned));
            }
            if (result.Count == 0 && lines.Any(x => x.Contains('|'))) throw new FormatException("Chocolatey’s update list could not be read.");
            return result;
        }
        // `winget upgrade` prints up to three tables: what can be upgraded, what needs explicit targeting, and what a pin holds back. Each is read on its own,
        // and the one that follows a sentence about pins is skipped: a pinned package must not be offered as an update.
        var tables = 0; var previousEnd = 0;
        for (var i = 1; i < lines.Length; i++)
        {
            if (!Regex.IsMatch(lines[i], @"^\s*-{2,}[\s-]*$")) continue;
            tables++;
            var columns = PackageOutputParser.HeaderColumns(lines[i - 1]);
            if (columns.Length < 4) throw new FormatException("WinGet’s update list could not be read.");
            var pinned = lines.Skip(previousEnd).Take(Math.Max(0, i - 1 - previousEnd)).Any(x => PinSentence().IsMatch(x));
            var end = i + 1;
            for (; end < lines.Length; end++)
            {
                var row = lines[end];
                // A table has no blank rows and no sentence rows: a line whose second cell does not start under the Id column ends it ("5 upgrades available."), and so does the next table's header.
                if (string.IsNullOrWhiteSpace(row) || end + 1 < lines.Length && Regex.IsMatch(lines[end + 1], @"^\s*-{2,}[\s-]*$")
                    || columns[1] > 0 && PackageOutputParser.SliceCells(row, columns[1] - 1, columns[1]).Trim().Length > 0) break;
                if (pinned) continue;
                var fields = columns.Select((start, index) => PackageOutputParser.SliceCells(row, start, index + 1 < columns.Length ? columns[index + 1] : int.MaxValue).Trim()).ToArray();
                if (PackageOutputParser.IsSafeId(fields[1]) && fields[0].Length > 0 && fields[3].Length > 0 && !fields[3].Contains('…') && !fields[3].Equals("Available", StringComparison.OrdinalIgnoreCase))
                {
                    // A 5-column table names the source (winget, msstore or a custom one); a 4-column one only has WinGet's own.
                    var source = columns.Length >= 5 && fields[4].Length > 0 && !fields[4].Contains('…') ? fields[4] : "winget";
                    result.Add(new(manager, fields[1], fields[0], fields[2], fields[3], Source: source, VersionUnknown: fields[2].Length == 0 || fields[2].Equals("Unknown", StringComparison.OrdinalIgnoreCase)));
                }
            }
            previousEnd = end;
            i = end - 1;
        }
        if (tables > 0) return result.DistinctBy(x => x.Key).ToArray();
        // With nothing to update, WinGet prints a sentence instead of a table (and may still exit 0).
        if (string.IsNullOrWhiteSpace(output) || Regex.IsMatch(string.Join("\n", lines), @"No installed package found|No applicable upgrade|No available upgrade|No newer package versions", RegexOptions.IgnoreCase)) return result;
        throw new FormatException("WinGet’s update list could not be read. No update status was assumed.");
    }
}
