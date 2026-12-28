using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>Which installed apps the Installed page shows.</summary>
public enum InstalledFilterMode
{
    All,
    /// <summary>Apps that have a newer version, whether TidyWindow can install it or can only point to it.</summary>
    Updates,
    /// <summary>Apps TidyWindow can update: a package manager installed them, or the WinGet catalog was verified to know them.</summary>
    Managed,
    /// <summary>Everything else Windows lists: programs and apps with no package-manager update path.</summary>
    Other,
    /// <summary>Apps the person turned updates off for, or whose offered version they skipped: the way back to them.</summary>
    Silenced
}

/// <summary>The order of the Installed list.</summary>
public enum InstalledSort
{
    /// <summary>Apps with an update first, then by name.</summary>
    Updates,
    Name,
    /// <summary>The biggest first. An app whose installer registered no size is last.</summary>
    Size,
    /// <summary>The newest first. An app whose installer registered no date is last.</summary>
    Installed
}

/// <summary>What a row says about the last queue entry of its app. The queue's own states and outcomes, reduced to what a person reading the list needs to know before clicking again.</summary>
public enum QueueMark { None, Queued, Working, Updated, UpToDate, Uninstalled, RestartRequired, CheckResult, Failed }

/// <summary>One thing the "more" menu of a row can do. <see cref="Id"/> is what the page acts on.</summary>
/// <param name="StartsGroup">A line is drawn above it: what follows is about something else.</param>
public sealed record RowAction(string Id, string Label, string Glyph, bool StartsGroup = false);

/// <summary>The rules behind the Installed page that do not need a window to be tested: what each filter shows, how an update is described, and what a row offers when it has no update of its own.</summary>
public static class InstalledViews
{
    /// <summary>A row whose picture was already asked for and came back empty looks again when what is known about it changed (the saved list, then Windows, then WinGet each know more), because the new facts may point at the real icon.</summary>
    public static bool IconNeedsReload(bool requested, bool hasIcon, string keyBefore, string keyNow) => requested && !hasIcon && keyBefore != keyNow;

    /// <summary>
    /// What the queue's entry for an app means for its row. A failure and a restart stay until something newer happens to the app; the rest describe a change that a full read has since looked at for itself
    /// (<paramref name="readSince"/>), so the row then shows what the read found.
    /// </summary>
    /// <param name="readSince">The entry finished before the latest full read of the installed apps began.</param>
    public static QueueMark MarkOf(QueueEntry? entry, bool readSince) => entry switch
    {
        { State: QueueItemState.Waiting } => QueueMark.Queued,
        { State: QueueItemState.Running } => QueueMark.Working,
        { State: QueueItemState.Finished, Result: { } result } => result.Outcome switch
        {
            ActionOutcome.Failed => QueueMark.Failed,
            ActionOutcome.RestartRequired => QueueMark.RestartRequired,
            _ when readSince => QueueMark.None,
            ActionOutcome.Unverified => QueueMark.CheckResult,
            _ => entry.Operation.Kind switch
            {
                PackageOperationKind.Update => result.UpdatedPackage is null ? QueueMark.UpToDate : QueueMark.Updated,
                PackageOperationKind.Uninstall => QueueMark.Uninstalled,
                _ => QueueMark.None
            }
        },
        _ => QueueMark.None
    };

    public static string StatusText(QueueMark mark) => mark switch
    {
        QueueMark.Queued => L.Get("installed.queued"), QueueMark.Working => L.Get("installed.working"), QueueMark.Updated => L.Get("installed.updated"), QueueMark.UpToDate => L.Get("installed.up_to_date"), QueueMark.Uninstalled => L.Get("installed.uninstalled"),
        QueueMark.RestartRequired => L.Get("installed.restart_required"), QueueMark.CheckResult => L.Get("installed.check_result"), QueueMark.Failed => L.Get("installed.failed_see_logs"), _ => ""
    };

    /// <summary>The status is a way to the queue entry behind it. A failure has its own way, to the Logs; a finished change needs none.</summary>
    public static bool LinksToQueue(QueueMark mark) => mark is QueueMark.Queued or QueueMark.Working or QueueMark.RestartRequired or QueueMark.CheckResult;

    /// <summary>The app was just updated, removed, or left in a state that updating again cannot improve, so Update stays off until a read says otherwise.</summary>
    public static bool BlocksUpdate(QueueMark mark) => mark is QueueMark.Updated or QueueMark.UpToDate or QueueMark.Uninstalled or QueueMark.RestartRequired or QueueMark.CheckResult;

    /// <summary>
    /// The row's package once its update went through: the verified one from the manager's own list, with what only the first reads of this page knew (publisher, folder, icon, family name, update address)
    /// kept, and no update left to offer. Without a verified package (the app was already current) the old one just stops offering its update.
    /// </summary>
    public static ManagedPackage AfterUpdate(ManagedPackage previous, ManagedPackage? updated) => updated is null
        ? previous with { AvailableVersion = null, StoreVersion = null, StoreProductId = null, ExternalVersion = null, ExternalReleaseUrl = null, Release = null }
        : WithoutUpdates(updated) with
        {
            Publisher = updated.Publisher ?? previous.Publisher, InstallLocation = updated.InstallLocation ?? previous.InstallLocation, DisplayIcon = updated.DisplayIcon ?? previous.DisplayIcon,
            PackageFamilyName = updated.PackageFamilyName ?? previous.PackageFamilyName, UpdateUrl = updated.UpdateUrl ?? previous.UpdateUrl,
            SizeKb = updated.SizeKb > 0 ? updated.SizeKb : previous.SizeKb, InstalledOn = updated.InstalledOn ?? previous.InstalledOn,
            // The id the row was listed under before stays tied to it, so a later read that lists the program by its registry id again still finds this row.
            MergedIds = KeptIds(previous, updated)
        };

    /// <summary>The ids a row keeps after an update. The previous list itself when nothing changed, so doing it again leaves the row equal to itself.</summary>
    private static IReadOnlyList<string>? KeptIds(ManagedPackage previous, ManagedPackage updated)
    {
        var merged = ManagedPackage.MergeIds(updated.Id, (updated.MergedIds ?? []).Concat(previous.MergedIds ?? []).Append(previous.Id));
        if (merged is not null && previous.MergedIds is { } same && same.SequenceEqual(merged)) return same;
        return merged;
    }

    /// <summary>A saved row is a guess from an earlier run: an update it remembers may have been installed since, so none is shown until a real read confirms it.</summary>
    public static ManagedPackage WithoutUpdates(ManagedPackage package) => package.WithoutUpdates();

    /// <summary>
    /// What the page already knew about updates, put on the same app's first answer (what is installed, before its check for updates) so the list does not blink while the check runs.
    /// An update the installed version has already caught up with (the person just installed it) is not carried: it would show for the whole check.
    /// </summary>
    public static ManagedPackage CarryUpdates(ManagedPackage before, ManagedPackage package)
    {
        var available = PackageVersionComparer.IsNewer(package.Version, before.AvailableVersion) ? before.AvailableVersion : package.AvailableVersion;
        var store = Version.TryParse(before.StoreVersion, out var storeVersion) && StoreUpdateCheck.IsNewer(package.Version, storeVersion);
        var external = PackageVersionComparer.IsNewer(package.Version, before.ExternalVersion);
        // A note belongs to the version it was written about: once the installed version changes, it is stale.
        var note = before.Note.Length > 0 && package.Version.Equals(before.Version, StringComparison.OrdinalIgnoreCase);
        return package with
        {
            AvailableVersion = available,
            StoreVersion = store ? before.StoreVersion : null, StoreProductId = store ? before.StoreProductId : null,
            ExternalVersion = external ? before.ExternalVersion : null, ExternalReleaseUrl = external ? before.ExternalReleaseUrl : null, Release = external ? before.Release : null,
            Held = package.Held || before.Held,
            UpdateUrl = package.UpdateUrl ?? before.UpdateUrl,
            Note = note ? before.Note : package.Note, NoteKind = note ? before.NoteKind : package.NoteKind
        };
    }

    /// <summary>The Available column: a version to update to, or in a word why there is none ("Pinned", "Updates itself", "Pre-release", "Update in app"). "Needs attention" is kept for a real problem the package manager reported.</summary>
    public static string AvailableStatus(ManagedPackage package)
    {
        if (package.Held) return L.Get("installed.pinned");
        if (package.AvailableVersion is { Length: > 0 } available) return available;
        if (package.HasStoreUpdate) return package.StoreVersion!;
        if (package.HasExternalUpdate) return package.ExternalVersion!;
        if (package.NoteKind == PackageNoteKind.SelfManaged || SelfManagedEnvironments.Find(package) is not null) return L.Get("installed.updates_itself");
        if (package.NoteKind == PackageNoteKind.UpdatesOff) return L.Get("installed.updates_off");
        if (package.NoteKind == PackageNoteKind.Skipped) return L.Get("installed.version_skipped");
        if (package.NoteKind == PackageNoteKind.PreRelease) return "Pre-release";
        if (package.NoteKind == PackageNoteKind.UpdateInApp) return L.Get("installed.update_in_app");
        if (package.Note.Length > 0) return L.Get("installed.needs_attention");
        return "—";
    }

    /// <summary>The tooltip of the Available column: the update path in words, or null (never an empty string, which would show an empty box) when there is nothing to say.</summary>
    public static string? AvailableTooltip(ManagedPackage package) => UpdatePath(package) is { Length: > 0 } tip ? tip : null;

    /// <summary>
    /// Which of the rows already on the page each incoming package is, so it is updated where it stands instead of being replaced. Best evidence first: the same key; WinGet's id for a program the PC first named
    /// by its registry id (and the other way round); a Store app's MSIX id and its Store product id; then the same name, only when no other app on either side has it and <paramref name="nameMayMatch"/> allows it.
    /// </summary>
    /// <param name="nameMayMatch">Whether the previous package at that index may be matched by its name alone: only while the list is still settling, never between two settled reads.</param>
    /// <returns>For each incoming package, the index of the previous one it is (each at most once), or -1.</returns>
    public static int[] MatchPrevious(IReadOnlyList<ManagedPackage> previous, IReadOnlyList<ManagedPackage> incoming, Func<int, bool> nameMayMatch)
    {
        var result = new int[incoming.Count];
        Array.Fill(result, -1);
        var taken = new bool[previous.Count];
        void Pass(Func<ManagedPackage, string?> incomingKey, Func<ManagedPackage, string?> previousKey, StringComparer comparer)
        {
            var lookup = new Dictionary<string, int>(comparer);
            for (var p = 0; p < previous.Count; p++)
                if (!taken[p] && previousKey(previous[p]) is { Length: > 0 } key) lookup.TryAdd(key, p);
            for (var i = 0; i < incoming.Count; i++)
            {
                if (result[i] >= 0 || incomingKey(incoming[i]) is not { Length: > 0 } key || !lookup.TryGetValue(key, out var p) || taken[p]) continue;
                result[i] = p; taken[p] = true;
            }
        }
        Pass(x => x.Key, x => x.Key, StringComparer.Ordinal);
        // The first answer names a program by its registry id and WinGet's names it by its package id; the row carries the one it was matched to.
        // A row remembers the ids it was folded together from (registry id -> package id -> registry id), which holds even when no catalog id was ever verified.
        void PassMany(Func<ManagedPackage, IEnumerable<string>?> incomingKeys, Func<ManagedPackage, IEnumerable<string>?> previousKeys)
        {
            var lookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var p = 0; p < previous.Count; p++)
                if (!taken[p] && previousKeys(previous[p]) is { } keys)
                    foreach (var key in keys) lookup.TryAdd(key, p);
            for (var i = 0; i < incoming.Count; i++)
            {
                if (result[i] >= 0 || incomingKeys(incoming[i]) is not { } keys) continue;
                foreach (var key in keys)
                    if (lookup.TryGetValue(key, out var p) && !taken[p]) { result[i] = p; taken[p] = true; break; }
            }
        }
        PassMany(x => new[] { x.Id }, x => x.MergedIds);
        PassMany(x => x.MergedIds, x => new[] { x.Id });
        Pass(x => x.Id, x => x.CatalogId, StringComparer.OrdinalIgnoreCase);
        Pass(x => x.CatalogId, x => x.Id, StringComparer.OrdinalIgnoreCase);
        // A Store app updated through the msstore source is listed by its Store product id instead of its MSIX id (and the other way round): its package family name, or the product id the row knew, is the same.
        Pass(x => x.StoreFamily, x => x.StoreFamily, StringComparer.OrdinalIgnoreCase);
        Pass(x => x.Id, x => ManagedPackage.IsStoreProductId(x.StoreProductId) ? x.StoreProductId : null, StringComparer.OrdinalIgnoreCase);
        Pass(x => ManagedPackage.IsStoreProductId(x.StoreProductId) ? x.StoreProductId : null, x => x.Id, StringComparer.OrdinalIgnoreCase);
        var before = previous.Select(x => InstalledInventory.NameKey(x.Name)).ToArray();
        var after = incoming.Select(x => InstalledInventory.NameKey(x.Name)).ToArray();
        var beforeCount = before.Where(x => x.Length > 0).GroupBy(x => x).ToDictionary(x => x.Key, x => x.Count());
        var afterCount = after.Where(x => x.Length > 0).GroupBy(x => x).ToDictionary(x => x.Key, x => x.Count());
        for (var i = 0; i < incoming.Count; i++)
        {
            if (result[i] >= 0 || after[i].Length == 0 || afterCount[after[i]] != 1 || beforeCount.GetValueOrDefault(after[i]) != 1) continue;
            var p = Array.IndexOf(before, after[i]);
            if (p < 0 || taken[p] || !nameMayMatch(p)) continue;
            result[i] = p; taken[p] = true;
        }
        return result;
    }
    public static bool Matches(ManagedPackage package, InstalledFilterMode mode) => mode switch
    {
        InstalledFilterMode.Updates => package.HasUpdateInfo,
        InstalledFilterMode.Managed => IsManaged(package),
        InstalledFilterMode.Other => !IsManaged(package),
        InstalledFilterMode.Silenced => IsSilenced(package),
        _ => true
    };

    private static bool IsManaged(ManagedPackage package) => package.Updatable || package.CanUpdateFromStore || package.CanUpdateFromRelease;

    /// <summary>The person turned off the app's updates or skipped the version that is offered.</summary>
    public static bool IsSilenced(ManagedPackage package) => package.NoteKind is PackageNoteKind.UpdatesOff or PackageNoteKind.Skipped;

    /// <summary>The list in the order the person chose. Names settle every tie, so the order never depends on which package manager answered first.</summary>
    public static IEnumerable<T> Sort<T>(IEnumerable<T> rows, Func<T, ManagedPackage> package, InstalledSort sort)
    {
        var first = sort switch
        {
            InstalledSort.Updates => rows.OrderByDescending(x => package(x).HasUpdateInfo),
            InstalledSort.Size => rows.OrderByDescending(x => package(x).SizeKb),
            InstalledSort.Installed => rows.OrderByDescending(x => package(x).InstalledOn ?? DateOnly.MinValue),
            _ => rows.OrderBy(_ => 0)
        };
        return first.ThenBy(x => package(x).Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(x => package(x).Manager);
    }

    /// <summary>What the size column says: the size the installer registered (or its folder's, see <see cref="AppSizes"/>), or the day it was installed when the list is in that order. Empty when it registered neither.</summary>
    public static string Footprint(ManagedPackage package, InstalledSort sort) =>
        sort == InstalledSort.Installed && package.InstalledOn is { } day ? day.ToString("d", L.Culture) : package.SizeKb > 0 ? StorageText.Size(package.SizeKb * 1024) : "";

    /// <summary>What "Update all" queues: apps with an update TidyWindow can install, not pinned ones, and not ones whose only update is in the Microsoft Store's own page.</summary>
    public static IReadOnlyList<ManagedPackage> Updatable(IEnumerable<ManagedPackage> packages) =>
        packages.Where(x => x.CanQueueUpdate && !(x.AvailableVersion is null && x.HasStoreUpdate && !x.CanUpdateFromStore)).ToArray();

    /// <summary>Who updates the app, in words: the update path a person would otherwise have to guess.</summary>
    public static string UpdatePath(ManagedPackage package)
    {
        if (package.Held) return L.Get("installed.pinned_in_package_manager");
        // A game a launcher installs is updated by that launcher; neither WinGet nor TidyWindow can do it.
        // An environment that updates itself (MSYS2, Conda, Rustup) is never run through its fresh-only installer.
        if (SelfManagedEnvironments.Find(package) is { } environment) return environment.Note;
        if (LauncherGames.UpdatedBy(package.Id, package.Publisher, package.InstallLocation, package.UninstallString) is { } launcher) return L.Format("installed.updated_by_open_to_update_it", ("launcher", launcher));
        if (package.AvailableVersion is { Length: > 0 } latest)
        {
            if (package.Origin == AppOrigin.Package) return L.Format("installed.update_to_using", ("latest", latest), ("source", package.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase) ? L.Get("installed.winget_and_store") : package.ManagerName));
            if (package.HasNativeUpdater)
                return package.IsCorrelated ? L.Format("installed.update_to_with_the_apps_own_updater", ("latest", latest), ("catalogId", package.CatalogId)) : L.Format("installed.update_to_with_the_apps_own_updater_2", ("latest", latest));
            if (package.IsCorrelated) return L.Format("installed.update_to_using_winget_matched_to_its", ("latest", latest), ("catalogId", package.CatalogId));
            return L.Format("installed.update_to", ("latest", latest));
        }
        if (package.CanUpdateFromRelease)
            return package.NeedsReleaseApproval ? L.Format("installed.update_from_release_unsigned", ("version", package.ExternalVersion), ("source", package.Release!.SourceName))
                : L.Format("installed.update_from_release", ("version", package.ExternalVersion), ("source", package.Release!.SourceName));
        if (package.NoteKind == PackageNoteKind.UpdatesOff) return L.Get("installed.you_turned_off_updates");
        if (package.NoteKind == PackageNoteKind.Skipped) return L.Get("installed.you_skipped_this_version");
        if (package.HasExternalUpdate)
            return VendorUpdateCheck.Repository(package.ExternalReleaseUrl) is not null ? L.Format("installed.version_on_github", ("version", package.ExternalVersion)) : L.Format("installed.version_from_vendor", ("version", package.ExternalVersion));
        if (package.CanUpdateFromStore) return L.Format("installed.the_microsoft_store_has_version_update", ("storeVersion", package.StoreVersion));
        if (package.HasStoreUpdate) return L.Format("installed.the_microsoft_store_has_version_cant", ("storeVersion", package.StoreVersion), ("managerName", package.ManagerName));
        if (package.Note.Length > 0) return package.Note;
        if (package.HasNativeUpdater) return L.Get("installed.keeps_itself_up_to_date_use_the_menu_to");
        if (package.Origin == AppOrigin.Portable) return L.Get("installed.found_in_a_folder_it_has_no_installer_or");
        if (package.IsCorrelated) return L.Format("installed.matched_to_wingets_up_to_date", ("catalogId", package.CatalogId));
        return "";
    }

    /// <summary>Where the Store can update this app: its own page by product id when the Store catalog gave one, else by its own id when that is one (WinGet's <c>msstore</c> packages), else by the family name (a Store app's id carries it), else a search for its name.</summary>
    public static string StoreLink(ManagedPackage package, string name) =>
        ManagedPackage.IsStoreProductId(package.StoreProductId) ? $"ms-windows-store://pdp/?ProductId={package.StoreProductId}"
        : ManagedPackage.IsStoreProductId(package.Id) ? $"ms-windows-store://pdp/?ProductId={package.Id}"
        : package.StoreFamily is { Length: > 0 } family ? $"ms-windows-store://pdp/?PFN={Uri.EscapeDataString(family)}"
        : $"ms-windows-store://search/?query={Uri.EscapeDataString(name)}";

    /// <summary>A Microsoft Store app: one Windows lists as a Store package, or one WinGet installed from its <c>msstore</c> source (its id is the Store's product id).</summary>
    public static bool IsStoreApp(ManagedPackage package) =>
        package.Origin == AppOrigin.StoreApp || package.Source.Equals("msstore", StringComparison.OrdinalIgnoreCase)
        || ManagedPackage.IsStoreProductId(package.Id) || ManagedPackage.IsStoreProductId(package.StoreProductId);

    /// <summary>
    /// What a row offers beside Update and Uninstall, so an app with no package-manager update still has a way forward without every row growing a button.
    /// Empty when there is nothing worth a menu. Whatever is listed also gets "Copy details".
    /// </summary>
    public static IReadOnlyList<RowAction> Fallbacks(ManagedPackage package)
    {
        var actions = new List<RowAction>();
        // The command is only copied: pacman.exe is unsigned and can end its own terminal, so TidyWindow never runs it in the background.
        if (SelfManagedEnvironments.Find(package) is { Command: { Length: > 0 } command }) actions.Add(new("copy-update-cmd", L.Format("installed.copy", ("command", command)), ""));
        // One TidyWindow can install itself has its page behind "What's new" instead.
        if (package.ExternalLink is not null && !package.CanUpdateFromRelease) actions.Add(new("release", L.Get("installed.get_update_open_the_release_page"), ""));
        // The app's own updater is always worth running for an app that keeps itself current, even when no newer version was found.
        if (package.HasNativeUpdater && !package.CanQueueUpdate && !package.Held && package.Updatable) actions.Add(new("run-updater", L.Get("installed.check_for_updates_run_its_updater"), ""));
        if (IsStoreApp(package) && !package.CanUpdateFromStore) actions.Add(new("store", L.Get("installed.open_in_microsoft_store"), ""));
        if (package.UpdateUrl is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            actions.Add(new("website", L.Get("installed.open_website"), ""));
        if (package.InstallLocation is { Length: > 0 } && Path.IsPathFullyQualified(package.InstallLocation))
            actions.Add(new("folder", L.Get("installed.open_install_folder"), ""));
        if (actions.Count > 0) actions.Add(new("copy", L.Get("installed.copy_details"), ""));
        return actions;
    }

    /// <summary>
    /// What the person can decide about the app's updates: read what is new, skip this version, turn updates off or on again, and say where the app comes from. Listed above <see cref="Fallbacks"/> in the same menu.
    /// </summary>
    public static IReadOnlyList<RowAction> UpdateActions(ManagedPackage package)
    {
        var actions = new List<RowAction>();
        var offered = UpdateChoices.Offered(package);
        if (offered is not null && ReleaseNotesLookup.Has(package)) actions.Add(new("whats-new", L.Get("installed.whats_new"), "\uE8A5"));
        if (offered is not null) actions.Add(new("skip", L.Format("installed.skip_version", ("version", offered)), "\uE893"));
        if (IsSilenced(package)) actions.Add(new("resume", L.Get("installed.offer_updates_again"), "\uE72C"));
        else if (!package.Held && (offered is not null || IsManaged(package)) && SelfManagedEnvironments.Find(package) is null) actions.Add(new("ignore", L.Get("installed.stop_offering_updates"), "\uE711"));
        // Only for what no package manager installed: a package's source is its manager.
        if (package.Origin is AppOrigin.WindowsProgram or AppOrigin.Portable && ReleaseFinder.CanHaveSource(package)) actions.Add(new("source", L.Get("installed.set_update_source"), "\uE71B"));
        return actions;
    }

    /// <summary>The whole "more" menu of a row, with a line between the two parts.</summary>
    public static IReadOnlyList<RowAction> Menu(ManagedPackage package)
    {
        var updates = UpdateActions(package); var others = Fallbacks(package);
        return updates.Count == 0 ? others : others.Count == 0 ? updates : [.. updates, others[0] with { StartsGroup = true }, .. others.Skip(1)];
    }

    /// <summary>The text "Copy details" puts on the clipboard: everything the page knows that helps someone find or fix the app.</summary>
    public static string Details(ManagedPackage package)
    {
        var lines = new List<string> { package.Name, $"Id: {package.Id}", $"Version: {(package.Version.Length > 0 ? package.Version : "Unknown")}" };
        if (package.AvailableVersion is { Length: > 0 } available) lines.Add($"Available: {available}");
        if (package.CatalogId is { Length: > 0 } catalog) lines.Add($"WinGet package: {catalog}");
        if (package.Publisher is { Length: > 0 } publisher) lines.Add($"Publisher: {publisher}");
        if (package.InstallLocation is { Length: > 0 } location) lines.Add($"Folder: {location}");
        if (package.UpdateUrl is { Length: > 0 } update) lines.Add($"Website: {update}");
        if (package.CanUpdateFromRelease) lines.Add($"Release: {package.ExternalVersion} from {package.Release!.SourceName} ({package.Release.AssetName})");
        if (package.SizeKb > 0) lines.Add($"Size: {StorageText.Size(package.SizeKb * 1024)}");
        if (package.InstalledOn is { } day) lines.Add($"Installed on: {day:yyyy-MM-dd}");
        if (package.ProductCode is { Length: > 0 } code) lines.Add($"Product code: {code}");
        return string.Join(Environment.NewLine, lines);
    }
}
