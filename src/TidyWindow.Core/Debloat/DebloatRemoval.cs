namespace TidyWindow.Next.Core;

/// <summary>The part of the Windows app registry that the removal steps touch. Every name given here has already passed <see cref="DebloatGuard.IsToken"/>.</summary>
public interface IAppxStore
{
    /// <summary>The account ids Windows keeps app records for.</summary>
    IReadOnlyList<string> UserSids();
    /// <summary>Removes the record that marks a package as part of Windows. False if there was none.</summary>
    bool DeleteInbox(string fullName);
    /// <summary>Adds the temporary "end of life" mark that lets Windows remove a locked package. False if it was already there.</summary>
    bool CreateEndOfLife(string sid, string fullName);
    void DeleteEndOfLife(string sid, string fullName);
    bool HasDeprovisioned(string family);
    /// <summary>Tells Windows not to install this app for new accounts again.</summary>
    void CreateDeprovisioned(string family);
    void DeleteDeprovisioned(string family);
    /// <summary>Every app family that has the "do not install again" mark.</summary>
    IReadOnlyList<string> Deprovisioned();
}

/// <summary>The commands that remove packages. Each returns what went wrong, or null; the caller reads the PC again to see whether it worked.</summary>
public interface IAppxOps
{
    /// <summary>Unlocks a package Windows marks as not removable.</summary>
    string? ClearNonRemovable(string family);
    /// <summary>Marks a package as not removable again, after a removal that did not work: the reverse of <see cref="ClearNonRemovable"/>.</summary>
    string? RestoreNonRemovable(string family);
    /// <summary>Removes a package for each account that has it, then for all accounts.</summary>
    string? RemovePackage(string fullName, IReadOnlyList<string> sids);
    /// <summary>Stops Windows installing a package for new accounts.</summary>
    string? RemoveProvisioned(string packageName);
}

/// <summary>
/// Removes an app so that it stays removed. A plain Remove-AppxPackage leaves the app installed for new accounts, fails on apps Windows marks as locked,
/// and lets the next update bring it back. This does all of it, in an order that Windows accepts, and undoes what it added if the app would not go.
/// </summary>
/// <param name="stopProcesses">Ends the programs of a package (its full name, its folder) before it is removed: a running program holds its files open, which makes Windows refuse the removal, and a running WidgetBoard.exe installs Widgets back. Null does nothing; the helper passes <see cref="DebloatProcesses.StopForPackage"/>.</param>
public sealed class AppxRemover(IDebloatSystem system, IAppxStore store, IAppxOps ops, Action<string, string>? stopProcesses = null)
{
    /// <summary>The account Windows itself uses. A locked package also needs its end-of-life mark here.</summary>
    public const string SystemSid = "S-1-5-18";

    public DebloatOutcome Remove(DebloatEntry entry)
    {
        var item = entry.Item;
        // The helper trusts nothing it was handed: everything is judged again against the catalog and the guard.
        foreach (var package in entry.Packages)
            if (!DebloatGuard.Covers(item, package.Name, package.Framework) || !DebloatGuard.IsToken(package.FullName) || !DebloatGuard.IsToken(package.FamilyName))
                return new(false, $"{package.Name} is something Windows needs and was not removed.") { ErrorKey = LocalizableText.Format("reply.needed_not_removed", ("name", package.Name)) };
        foreach (var staged in entry.Provisioned)
            if (!DebloatGuard.Covers(item, staged.DisplayName, false) || !DebloatGuard.IsToken(staged.PackageName))
                return new(false, $"{staged.DisplayName} is something Windows needs and was not removed.") { ErrorKey = LocalizableText.Format("reply.needed_not_removed", ("name", staged.DisplayName)) };
        if (entry.Packages.Any(x => x.Users.Any(u => !DebloatGuard.IsSid(u)))) return new(false, "An account id was not understood.");

        var families = entry.Packages.Select(x => x.FamilyName).Concat(StagedFamilies(entry)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var userSids = store.UserSids().Where(DebloatGuard.IsSid).ToList();
        var madeEndOfLife = new List<(string Sid, string Name)>();
        // Families Windows had marked as not removable and that were unlocked here. A removal that does not work locks them again, so the PC is left as it was.
        var unlocked = new List<string>();
        var errors = new List<string>();
        try
        {
            // The "do not install again" mark is not made yet: Windows makes it itself while it removes the app for everyone, and it refuses
            // (access denied) when the mark is already there. It is added afterwards for whatever Windows did not mark.
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // In the order the catalog lists them, whatever order the caller sent: see DebloatGuard.CatalogOrder. OrderBy keeps equal ones as they were.
            foreach (var package in entry.Packages.OrderBy(x => DebloatGuard.CatalogOrder(item, x.Name)))
            {
                if (package.NonRemovable && tried.Add(package.FamilyName))
                {
                    if (ops.ClearNonRemovable(package.FamilyName) is { } clearFailed) errors.Add(clearFailed);
                    else unlocked.Add(package.FamilyName);
                }
                // The record that marks the package as part of Windows must go before Windows will remove it. It is not put back: it only says whether Windows
                // treats the package as its own, and an app whose removal did not work stays installed and working without it.
                store.DeleteInbox(package.FullName);
                foreach (var sid in package.Users.Append(SystemSid).Distinct(StringComparer.OrdinalIgnoreCase))
                    if (store.CreateEndOfLife(sid, package.FullName)) madeEndOfLife.Add((sid, package.FullName));
                stopProcesses?.Invoke(package.FullName, package.InstallLocation);
                if (ops.RemovePackage(package.FullName, package.Users) is { } failed) errors.Add(failed);
            }

            foreach (var staged in entry.Provisioned.OrderBy(x => DebloatGuard.CatalogOrder(item, x.DisplayName)))
            {
                foreach (var sid in userSids.Append(SystemSid).Distinct(StringComparer.OrdinalIgnoreCase))
                    if (store.CreateEndOfLife(sid, staged.PackageName)) madeEndOfLife.Add((sid, staged.PackageName));
                if (ops.RemoveProvisioned(staged.PackageName) is { } failed) errors.Add(failed);
            }
        }
        catch
        {
            Relock(unlocked);
            throw;
        }
        finally
        {
            // Left behind, these marks can stop Windows Update from servicing the package, so they always go.
            foreach (var (sid, name) in madeEndOfLife) store.DeleteEndOfLife(sid, name);
        }

        var (left, kept) = StillThere(entry);
        if (left.Count > 0)
        {
            Relock(unlocked);
            var why = errors.FirstOrDefault(x => x.Length > 0);
            return new(false, $"{left.Count} app{(left.Count == 1 ? "" : "s")} could not be removed.{(why is null ? "" : " " + Trim(why))}");
        }

        // The apps that are gone stay blocked for new accounts and after updates.
        foreach (var family in families.Where(DebloatGuard.IsToken))
            if (!store.HasDeprovisioned(family)) store.CreateDeprovisioned(family);

        var notes = new List<string>();
        if (entry.Provisioned.Count > 0 || entry.Packages.Any(x => x.NonRemovable)) notes.Add("Windows will not install it again for new accounts.");
        if (kept.Count > 0) notes.Add(KeptNote(kept));
        return new(true, null, notes.Count == 0 ? null : string.Join(" ", notes), families)
        {
            NoteKey = kept.Count == 0 && notes.Count == 1 ? LocalizableText.Get("reply.note.not_for_new_accounts") : null
        };
    }

    private void Relock(IEnumerable<string> families)
    {
        foreach (var family in families) ops.RestoreNonRemovable(family);
    }

    /// <summary>The folders Windows kept for apps that no account has any more, such as when it refused the last step of the removal.</summary>
    private static string KeptNote(IReadOnlyList<string> folders)
    {
        var bytes = folders.Sum(FolderSize);
        var size = bytes >= 1_000_000 ? $" ({bytes / 1_000_000.0:0.#} MB)" : "";
        return $"Removed, but Windows kept the app's files{size} on disk.";
    }

    private static long FolderSize(string folder)
    {
        try { return new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(x => x.Length); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>A package's family is its name and its publisher id, which is the last part of its full name (Name_Version_Arch_Resource_Publisher).</summary>
    public static string FamilyOf(string fullName)
    {
        var parts = fullName.Split('_');
        return parts.Length >= 2 ? parts[0] + "_" + parts[^1] : fullName;
    }

    private static IEnumerable<string> StagedFamilies(DebloatEntry entry) => entry.Provisioned.Select(x => FamilyOf(x.PackageName));

    /// <summary>
    /// What is still installed or staged after the removal, and the folders of packages that no account has any more but that Windows still lists
    /// (it keeps them for itself when its last step is refused). Those are gone for the person, so they are reported, not failed.
    /// Packages are matched by family, not by full name: Windows can register an app again under another version while it is being removed, and that is the same app, still there.
    /// </summary>
    private (List<string> Left, List<string> Kept) StillThere(DebloatEntry entry)
    {
        var item = entry.Item;
        var families = entry.Packages.Select(x => x.FamilyName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var listed = system.PackagesFor(item.Packages).Where(x => families.Contains(x.FamilyName)).ToList();
        var left = listed.Where(x => x.Users.Count > 0).Select(x => x.FamilyName).ToList();
        left.AddRange(system.Provisioned().Where(x => DebloatGuard.Covers(item, x.DisplayName, false) && entry.Provisioned.Any(p => string.Equals(p.PackageName, x.PackageName, StringComparison.OrdinalIgnoreCase))).Select(x => x.DisplayName));
        var kept = listed.Where(x => x.Users.Count == 0 && x.InstallLocation.Length > 0 && Directory.Exists(x.InstallLocation)).Select(x => x.InstallLocation).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (left.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), kept);
    }

    private static string Trim(string text) => text.Length <= 220 ? text : text[..220] + "…";

    /// <summary>Lets Windows install the app for new accounts again. The app itself comes back from the Store.</summary>
    public DebloatOutcome Allow(DebloatItem item, IReadOnlyList<string> families)
    {
        // What the caller named is checked first and all of it, so one foreign family refuses the whole request before anything is changed.
        foreach (var family in families)
            if (!DebloatGuard.IsToken(family) || !DebloatGuard.Covers(item, DebloatGuard.NameOf(family), false)) return new(false, "That app does not belong to this item.");
        // Marks that an incomplete or older record of the removal did not list: any this item covers goes, so none of its packages stays blocked.
        var all = families.Concat(store.Deprovisioned().Where(x => DebloatGuard.IsToken(x) && DebloatGuard.Covers(item, DebloatGuard.NameOf(x), false))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var family in all) store.DeleteDeprovisioned(family);
        return new(true, null, null, all);
    }
}

/// <summary>The steps for OneDrive, Edge, Recall, Windows capabilities and optional features. Each says whether it worked, and may add a note (a restart that is still needed).</summary>
public interface IDebloatPlaybooks
{
    /// <param name="userSid">The account that asked. The steps run as whoever approved the permission prompt, so anything per account is looked for in that account's profile instead.</param>
    DebloatOutcome Remove(DebloatKind kind, string? userSid);
    DebloatOutcome Restore(DebloatKind kind);

    /// <summary>Removes the installed Feature on Demand that <paramref name="capability"/> names. The outcome's families are the full names that were removed, kept so that exactly those can be added again.</summary>
    DebloatOutcome RemoveCapability(string capability) => new(false, "Windows capabilities are not supported here.");
    /// <param name="savedNames">The full names the removal reported. Without them the capability is looked up by its name.</param>
    DebloatOutcome RestoreCapability(string capability, IReadOnlyList<string> savedNames) => new(false, "Windows capabilities are not supported here.");
    DebloatOutcome RemoveOptionalFeature(string feature) => new(false, "Windows optional features are not supported here.");
    DebloatOutcome RestoreOptionalFeature(string feature) => new(false, "Windows optional features are not supported here.");
}

/// <summary>
/// Makes one removal or put-back on this PC, after checking again that the item may be removed, and reads the PC back to be sure it worked.
/// This is the part that runs with administrator rights.
/// </summary>
public sealed class LocalDebloatChanger(IDebloatSystem system, AppxRemover appx, IDebloatPlaybooks playbooks, IReadOnlyList<DebloatItem> catalog) : IDebloatChanger
{
    public DebloatOutcome Change(DebloatRequest request)
    {
        // The account id only ever decides whose profile is looked at, and a profile is only ever found through Windows' own list of them.
        var userSid = DebloatCleanup.IsAccountSid(request.UserSid) ? request.UserSid : null;
        // An app found on this PC is not in the catalog, so nothing the app says about it is believed: it is judged again here.
        if (DebloatDiscovery.TryParsePackageName(request.Id, out var discovered)) return request.Restore ? RestoreDiscovered(discovered, request) : RemoveDiscovered(discovered);
        if (request.Id.StartsWith(DebloatDiscovery.Prefix, StringComparison.OrdinalIgnoreCase)) return new(false, "That app was not understood.") { ErrorKey = LocalizableText.Get("reply.app_not_understood") };
        var item = catalog.FirstOrDefault(x => string.Equals(x.Id, request.Id, StringComparison.OrdinalIgnoreCase));
        if (item is null) return new(false, "That item is not in the catalog.") { ErrorKey = LocalizableText.Get("reply.item_not_in_catalog") };
        return request.Restore ? Restore(item, request) : Remove(item, userSid);
    }

    /// <summary>Why an app found on this PC may not be touched, or null when it may be. The same rules that decided it could be offered.</summary>
    private LocalizableText? RefuseKey(string name)
    {
        if (DebloatGuard.IsProtected(name)) return LocalizableText.Format("reply.needed_not_touched", ("name", name));
        if (DebloatGuard.IsCatalogExcepted(catalog, name)) return LocalizableText.Format("reply.kept_on_purpose", ("name", name));
        if (catalog.Any(x => DebloatGuard.Covers(x, name, false))) return LocalizableText.Format("reply.belongs_to_own_item", ("name", name));
        return null;
    }

    private string? Refuse(string name)
    {
        if (DebloatGuard.IsProtected(name)) return $"{name} is something Windows needs and was not touched.";
        if (DebloatGuard.IsCatalogExcepted(catalog, name)) return $"{name} is kept on purpose and was not touched.";
        if (catalog.Any(x => DebloatGuard.Covers(x, name, false))) return $"{name} belongs to an item of its own and was not touched.";
        return null;
    }

    private DebloatOutcome RemoveDiscovered(string name)
    {
        if (Refuse(name) is { } refused) return new(false, refused) { ErrorKey = RefuseKey(name) };
        // Only an app Windows stages for new accounts is ever removed this way, as read from the PC just now. An app somebody installed themselves is not.
        var staged = system.Provisioned().Where(x => string.Equals(x.DisplayName, name, StringComparison.OrdinalIgnoreCase)).ToList();
        var installed = system.PackagesFor([name]).Where(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (staged.Count == 0) return installed.Count > 0
            ? new(false, $"{name} was not set up by Windows for new accounts, so it was not touched.") { ErrorKey = LocalizableText.Format("reply.not_set_up_for_new_accounts", ("name", name)) }
            : new(true, null, "It was already gone.") { NoteKey = LocalizableText.Get("reply.note.already_gone") };
        if (installed.Any(x => x.Framework)) return new(false, $"{name} is a shared component other apps use and was not removed.") { ErrorKey = LocalizableText.Format("reply.shared_component", ("name", name)) };
        return appx.Remove(new DebloatEntry(DebloatDiscovery.Synthesize(name), installed, staged, null));
    }

    private DebloatOutcome RestoreDiscovered(string name, DebloatRequest request)
    {
        if (Refuse(name) is { } refused) return new(false, refused) { ErrorKey = RefuseKey(name) };
        return appx.Allow(DebloatDiscovery.Synthesize(name), request.Families ?? []);
    }

    private DebloatOutcome Remove(DebloatItem item, string? userSid)
    {
        var entry = DebloatScan.Find(system, catalog, item.Id, userSid);
        if (entry is null) return new(true, null, "It was already gone.") { NoteKey = LocalizableText.Get("reply.note.already_gone") };
        if (!entry.CanRemove) return new(false, entry.Lock) { ErrorKey = LockReplies.For(entry.Lock) };
        if (item.Kind == DebloatKind.Appx) return appx.Remove(entry);

        DebloatOutcome outcome;
        try
        {
            outcome = item.Kind switch
            {
                DebloatKind.Capability => playbooks.RemoveCapability(item.Capability),
                DebloatKind.OptionalFeature => playbooks.RemoveOptionalFeature(item.Feature),
                _ => playbooks.Remove(item.Kind, userSid)
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException) { outcome = new(false, ex.Message); }
        // Recall is a Windows feature that stays installed when it is switched off, so it cannot be told apart by looking again; the others can.
        // A capability or optional feature that Windows finishes after a restart is still there until then, which is not a failure.
        var after = DebloatScan.Find(system, catalog, item.Id, userSid);
        var pendingRestart = outcome.Ok && outcome.Note is { Length: > 0 } && item.Kind is DebloatKind.Capability or DebloatKind.OptionalFeature;
        if (item.Kind != DebloatKind.Recall && after is not null && !pendingRestart) return new(false, outcome.Error ?? $"{item.Name} is still on this PC.") { ErrorKey = outcome.Error is null ? LocalizableText.Format("reply.still_on_pc", ("name", item.Name)) : outcome.ErrorKey };
        if (!outcome.Ok) return outcome;
        // What a capability removal reports is the exact names to add again; for the others there is nothing to remember.
        return new(true, null, outcome.Note, item.Kind == DebloatKind.Capability ? outcome.Families ?? [] : []) { NoteKey = outcome.NoteKey };
    }

    private DebloatOutcome Restore(DebloatItem item, DebloatRequest request)
    {
        if (item.Kind == DebloatKind.Appx) return appx.Allow(item, request.Families ?? []);
        try
        {
            switch (item.Kind)
            {
                case DebloatKind.Capability:
                    // The names came back from the app, so each is checked to be this capability and nothing else before it reaches DISM.
                    var saved = request.Families ?? [];
                    if (saved.Any(x => !DebloatGuard.IsToken(x) || !DebloatGuard.CapabilityMatches(item.Capability, x))) return new(false, "That capability does not belong to this item.");
                    return playbooks.RestoreCapability(item.Capability, saved);
                case DebloatKind.OptionalFeature:
                    return playbooks.RestoreOptionalFeature(item.Feature);
                default:
                    return playbooks.Restore(item.Kind);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException) { return new(false, ex.Message); }
    }
}
