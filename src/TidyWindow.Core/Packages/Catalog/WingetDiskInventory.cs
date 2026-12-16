using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>What WinGet's own files say is installed and what has an update, for the Installed page's first look: <paramref name="Installed"/> are the packages WinGet tracks, as <c>winget list</c> prints them
/// (WinGet's ids, its source, the version Windows reports now); <paramref name="Updates"/> are the newer versions, as <c>winget upgrade</c> prints them; <paramref name="Remaining"/> is what the PC lists that WinGet does not track.</summary>
public sealed record WingetDiskRead(IReadOnlyList<ManagedPackage> Installed, IReadOnlyList<ManagedPackage> Updates, IReadOnlyList<ManagedPackage> Remaining, IReadOnlySet<string>? ArpRangeVerified = null);

/// <summary>
/// WinGet's installed packages and their updates read from its own files, in a few milliseconds and with no WinGet process (<c>winget list</c> and <c>winget upgrade</c> take over a second each, one after
/// the other). Three files are read: <c>installed.db</c> (the packages WinGet installed, and the Windows-list key and package family each was registered under), the <c>StoreEdgeFD</c> copy of it for
/// Store packages, and the package index (<see cref="WingetCatalogIndex"/>) for the newest version of each. The version of an app is always the one Windows reports now (<c>installed.db</c> remembers what WinGet installed, and an
/// app that updates itself has moved on), so a self-updated Chrome or VS Code is never offered an update it already has.
/// The answer is <c>null</c>, which makes the caller ask WinGet's command line, whenever anything is not plain: a source added by policy or by the user, a database that is locked or not what is expected, a Store
/// desktop app (<c>XP…</c>) that is installed, or an index that cannot be read. Every database is closed at the end of the read.
/// </summary>
/// <param name="catalog">Opens WinGet's package index for one read.</param>
/// <param name="appx">The Store apps, for the ones WinGet tracks that the PC's own list leaves out (Windows' own packages).</param>
/// <param name="localState">App Installer's local state folder, which holds the databases.</param>
/// <param name="packagesRoot">The folder WinGet unpacks its portable packages into.</param>
public sealed class WingetDiskInventory(Func<WingetCatalogIndex> catalog, IAppxInventory? appx = null, string? localState = null, string? packagesRoot = null)
{
    public const string CommunitySource = "Microsoft.Winget.Source_8wekyb3d8bbwe";

    private readonly string? state = localState ?? DefaultLocalState();
    private readonly string? portables = packagesRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");

    /// <summary>Turns the disk reader off, so WinGet's command line is always asked: the environment variable <c>TIDYWINDOW_WINGET_CLI=1</c> does the same.</summary>
    public bool Enabled { get; init; } = Environment.GetEnvironmentVariable("TIDYWINDOW_WINGET_CLI") != "1";
    /// <summary>Whether this PC has a WinGet source other than the community one (a group policy, a source the person added). Replaceable in tests.</summary>
    public Func<string, bool>? HasCustomSources { get; init; }
    /// <summary>Reads a group policy key. Replaceable in tests.</summary>
    internal Func<string, bool> PolicyKeyExists { get; init; } = RegistryKeyExists;

    /// <summary>Whether a Windows list entry of Visual Studio is only a leftover of an instance the installer removed. Replaceable in tests.</summary>
    public Func<ManagedPackage, bool> IsVisualStudioLeftover { get; init; } = VisualStudioLeftovers.Check;

    private bool Leftover(string id, ManagedPackage app)
    {
        try { return NativeUpdate.IsVisualStudioId(id) && IsVisualStudioLeftover(app); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    private static string? DefaultLocalState() =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } local ? Path.Combine(local, "Packages", "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", "LocalState") : null;

    private static bool RegistryKeyExists(string key)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return Exists(key); }
        // A key that cannot be looked at may exist: ask WinGet.
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or ArgumentException) { return true; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool Exists(string key)
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default);
        using var opened = hive.OpenSubKey(key);
        return opened is not null;
    }

    /// <summary>A source an administrator or the person added: policy keys for extra or allowed sources, or a folder or a source list in WinGet's state that the community and Store sources do not account for.</summary>
    private bool CustomSources(string stateFolder)
    {
        const string Policy = @"SOFTWARE\Policies\Microsoft\Windows\AppInstaller";
        if (PolicyKeyExists(Policy + @"\AdditionalSources") || PolicyKeyExists(Policy + @"\AllowedSources")) return true;
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(stateFolder).Select(Path.GetFileName))
                if (folder is not (null or "DiagOutputDir" or "Settings" or "StoreEdgeFD") && !folder.StartsWith("Microsoft.Winget.Source_", StringComparison.OrdinalIgnoreCase)) return true;
            return File.Exists(Path.Combine(stateFolder, "Settings", "user_sources"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    // ── What WinGet tracks ─────────────────────────────────────────────────────────────────────────────

    private sealed class Tracked
    {
        public HashSet<string> Ids { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string>> Versions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, HashSet<string>> ByKey { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The packages a tracking database holds, or null when it is there but cannot be read. A database that does not exist is a PC that never installed through that source: nothing is tracked.</summary>
    private static Tracked? ReadTracked(string path)
    {
        var tracked = new Tracked();
        if (!File.Exists(path)) return tracked;
        using var db = SqliteDb.OpenReadOnly(path);
        if (db is null) return null;
        var manifests = db.Query("SELECT m.rowid, i.id, n.name, v.version FROM manifest m JOIN ids i ON i.rowid = m.id JOIN names n ON n.rowid = m.name JOIN versions v ON v.rowid = m.version");
        var codes = db.Query("SELECT m.manifest, p.productcode FROM productcodes_map m JOIN productcodes p ON p.rowid = m.productcode");
        var families = db.Query("SELECT m.manifest, p.pfn FROM pfns_map m JOIN pfns p ON p.rowid = m.pfn");
        if (manifests is null || codes is null || families is null) return null;
        var idOf = new Dictionary<string, string>();
        foreach (var row in manifests)
        {
            if (row[0] is not { } rowid || row[1] is not { Length: > 0 } id || !PackageOutputParser.IsSafeId(id)) continue;
            idOf[rowid] = id;
            tracked.Ids.Add(id);
            tracked.Names.TryAdd(id, row[2] ?? id);
            if (!tracked.Versions.TryGetValue(id, out var list)) tracked.Versions[id] = list = [];
            if (row[3] is { Length: > 0 } version) list.Add(version);
        }
        foreach (var row in codes.Concat(families))
        {
            if (row[0] is not { } manifest || row[1] is not { Length: > 0 } key || !idOf.TryGetValue(manifest, out var id)) continue;
            if (!tracked.ByKey.TryGetValue(key, out var ids)) tracked.ByKey[key] = ids = new(StringComparer.OrdinalIgnoreCase);
            ids.Add(id);
        }
        return tracked;
    }

    private enum PinKind { Held, Gated }
    private sealed record Pin(PinKind Kind, string? Gate);

    /// <summary>The pins WinGet keeps (<c>winget pin</c>), by package id, or null when the pin database is there but cannot be read. A pin that blocks, pins the installed version or is the manifest's own holds the package; a gating pin
    /// (<c>1.*</c>) only lets versions that fit the pattern through.</summary>
    private Dictionary<string, Pin>? ReadPins()
    {
        var pins = new Dictionary<string, Pin>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(state!, "pinning.db");
        if (!File.Exists(path)) return pins;
        using var db = SqliteDb.OpenReadOnly(path);
        if (db?.Query("SELECT package_id, source_id, type, version FROM pin") is not { } rows) return null;
        foreach (var row in rows)
        {
            if (row[0] is not { Length: > 0 } id || !int.TryParse(row[2], out var type)) continue;
            // 1 pinned by the manifest, 2 pinning, 3 blocking, 4 gating (a version pattern).
            pins[id] = type == 4 ? new(PinKind.Gated, row[3]) : new(PinKind.Held, null);
        }
        return pins;
    }

    // ── The answer ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The packages WinGet tracks among what this PC lists, and their updates; null when WinGet's command line has to be asked (see the type's remarks).</summary>
    /// <param name="local">What the PC itself lists (<see cref="LocalInventory"/>): Windows' program list, Store apps and portable apps, each with its live version.</param>
    public WingetDiskRead? Read(IReadOnlyList<ManagedPackage> local)
    {
        if (!Enabled || state is null || !Directory.Exists(state) || (HasCustomSources ?? CustomSources)(state)) return null;
        try
        {
            var community = ReadTracked(Path.Combine(state, CommunitySource, "installed.db"));
            var store = ReadTracked(Path.Combine(state, "StoreEdgeFD", "installed.db"));
            var pins = ReadPins();
            if (community is null || store is null || pins is null) return null;
            using var index = catalog();
            if (!index.IsAvailable) return null;

            var groups = new Dictionary<string, (string Source, List<ManagedPackage> Apps)>(StringComparer.OrdinalIgnoreCase);
            var remaining = new List<ManagedPackage>();
            foreach (var app in local)
            {
                var found = Match(app, community, "winget") ?? Match(app, store, "msstore");
                // A package WinGet tracks that is installed several times (Visual Studio's 18.13.0, 18.12.1 and 18.11.3) is one id with several copies, but only one copy is recorded under its own key:
                // the others are the programs the index proved to be that same package.
                if (found is null && app.Origin is AppOrigin.WindowsProgram or AppOrigin.StoreApp && app.CatalogId is { Length: > 0 } verified && community.Ids.TryGetValue(verified, out var tracked)) found = (tracked, "winget");
                if (found is not { } hit) { remaining.Add(app); continue; }
                // A Store desktop app (XP…) is checked through WinGet's own Store source, which is not read here.
                if (hit.Source == "msstore" && hit.Id.StartsWith("XP", StringComparison.OrdinalIgnoreCase)) return null;
                if (!groups.TryGetValue(hit.Id, out var group)) groups[hit.Id] = group = (hit.Source, []);
                group.Apps.Add(app);
            }

            var installed = new List<ManagedPackage>();
            foreach (var (id, (source, apps)) in groups)
            {
                // A copy the installer removed but left in Windows' list never stands for the package while a live copy exists, whatever its version.
                var best = apps.OrderBy(x => Leftover(id, x) ? 1 : 0).ThenByDescending(x => x.Version, VersionOrder.Instance).First();
                installed.Add(best with
                {
                    // The index's own newest version (below) decides, not the catalog's earlier note on the Windows entry.
                    Id = id, Source = source, AvailableVersion = null, VersionUnknown = best.Version.Length == 0,
                    Copies = apps.Count > 1 ? [.. apps.Select(x => new InstalledCopy(x.Name, x.Version))] : null,
                    Held = pins.TryGetValue(id, out var pin) && pin.Kind == PinKind.Held,
                    // The registry or Store ids the promoted entries were listed under, so the row can still be found from them.
                    MergedIds = ManagedPackage.MergeIds(id, apps.SelectMany(x => (x.MergedIds ?? []).Prepend(x.Id)))
                });
            }
            AddUnlistedStoreApps(installed, store);
            AddUnlistedPortables(installed, community, groups.Keys);

            var latest = index.LookupLatest(installed.Where(x => x.Source == "winget").Select(x => x.Id));
            var updates = new List<ManagedPackage>();
            var arpRangeVerified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in installed.Where(x => x.Source == "winget" && !x.Held))
            {
                if (!latest.TryGetValue(app.Id, out var newest)) continue;
                if (pins.TryGetValue(app.Id, out var pin) && pin.Kind == PinKind.Gated && !FitsGate(pin.Gate, newest.Latest)) continue;
                // An app whose version Windows does not give is offered the newest one, as WinGet does with --include-unknown; the page remembers what it already applied.
                var update = app.VersionUnknown || newest.IsUpdateFor(app.Version);
                if (!update) continue;
                if (!app.VersionUnknown && newest.ArpMax is { Length: > 0 }) arpRangeVerified.Add(app.Id);
                updates.Add(new(ManagerKind.Winget, app.Id, app.Name, app.Version, newest.Latest, Source: "winget", VersionUnknown: app.VersionUnknown));
            }
            return new(installed, updates, remaining, arpRangeVerified.Count > 0 ? arpRangeVerified : null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        { return null; }
    }

    /// <summary>The tracked package the app is: the one Windows' program list key, product code or package family it was registered under belongs to. Several candidates are only resolved by the app's verified catalog id.</summary>
    private static (string Id, string Source)? Match(ManagedPackage app, Tracked tracked, string source)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Look(string? key) { if (!string.IsNullOrWhiteSpace(key) && tracked.ByKey.TryGetValue(key.Trim(), out var ids)) candidates.UnionWith(ids); }
        if (app.Id.StartsWith(@"ARP\", StringComparison.OrdinalIgnoreCase)) Look(app.Id[(app.Id.LastIndexOf('\\') + 1)..]);
        Look(app.ProductCode);
        Look(app.PackageFamilyName ?? app.StoreFamily);
        if (candidates.Count == 0) return null;
        if (candidates.Count == 1) return (candidates.First(), source);
        return app.CatalogId is { Length: > 0 } catalogId && candidates.TryGetValue(catalogId, out var spelled) ? (spelled, source) : null;
    }

    /// <summary>Store packages WinGet tracks that the PC's own list leaves out because Windows owns them (the Store itself, Clock): they are listed with the version the package manager reports.</summary>
    private void AddUnlistedStoreApps(List<ManagedPackage> installed, Tracked store)
    {
        if (appx is null || store.ByKey.Count == 0) return;
        var listed = installed.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<AppxPackageInfo> packages;
        try { packages = appx.Read(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return; }
        foreach (var package in packages.Where(x => x.SystemSigned))
            if (store.ByKey.TryGetValue(package.FamilyName, out var ids) && ids.Count == 1 && ids.First() is { } id && !listed.Contains(id) && !id.StartsWith("XP", StringComparison.OrdinalIgnoreCase))
            {
                listed.Add(id);
                installed.Add(new(ManagerKind.Winget, id, package.DisplayName, package.Version, Source: "msstore", InstallLocation: package.InstallLocation, Publisher: package.Publisher, PackageFamilyName: package.FamilyName));
            }
    }

    /// <summary>A portable package WinGet unpacked into its own folder that Windows' list does not show: listed with the highest version WinGet tracked for it.</summary>
    private void AddUnlistedPortables(List<ManagedPackage> installed, Tracked community, IEnumerable<string> matched)
    {
        if (portables is null || !Directory.Exists(portables)) return;
        var listed = installed.Select(x => x.Id).Concat(matched).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, versions) in community.Versions)
        {
            if (listed.Contains(id)) continue;
            var folder = Path.Combine(portables, id + "_" + CommunitySource);
            if (!Directory.Exists(folder) || versions.OrderByDescending(x => x, VersionOrder.Instance).FirstOrDefault() is not { } version) continue;
            listed.Add(id);
            installed.Add(new(ManagerKind.Winget, id, community.Names.GetValueOrDefault(id, id), version, Source: "winget", InstallLocation: folder));
        }
    }

    /// <summary>Whether a version fits a gating pin's pattern (<c>1.*</c>, <c>1.2.*</c>, or a plain version).</summary>
    internal static bool FitsGate(string? gate, string version)
    {
        if (string.IsNullOrWhiteSpace(gate)) return true;
        var pattern = gate.Trim();
        return pattern.EndsWith('*') ? version.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase) : PackageVersionComparer.Same(version, pattern);
    }

    private sealed class VersionOrder : IComparer<string>
    {
        public static VersionOrder Instance { get; } = new();
        public int Compare(string? x, string? y) => PackageVersionComparer.Compare(x, y) ?? (string.IsNullOrEmpty(x) ? -1 : string.IsNullOrEmpty(y) ? 1 : 0);
    }
}
