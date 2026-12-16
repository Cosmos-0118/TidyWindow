using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Looks for what a removed program left behind: its own folder, its AppData and ProgramData folders, its registry keys, startup entries and broken shortcuts.
/// Every thing found carries the plain reasons it is thought to be a leftover and a score they add up to; nothing is ever changed here. The safety rules come first:
/// a folder or key that anything installed, running or started by Windows uses is never offered, however well its name matches.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LeftoverScanner(ILeftoverSystem system, Func<DateTimeOffset>? clock = null)
{
    private static readonly string[] DeadPathValues = ["InstallDir", "InstallPath", "InstallLocation", "ApplicationPath", "Path", "ExePath", "TargetDir"];
    private static readonly string[] RunKeys =
    [
        @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce"
    ];
    private const string AppCompatStore = @"HKCU\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store";
    private static readonly string[] SoftwareBases =
    [
        @"HKCU\SOFTWARE", @"HKLM\SOFTWARE", @"HKLM\SOFTWARE\WOW6432Node",
        @"HKCU\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE", @"HKCU\SOFTWARE\Classes\VirtualStore\MACHINE\SOFTWARE\WOW6432Node"
    ];
    private const string StartupApproved = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private const string MuiCache = @"HKCU\SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
    // How far a key is looked through for a value that names something that is there: levels, subkeys in one key, and keys in all, past which the key counts as in use.
    private const int LiveDepth = 6, MaxSubKeys = 64, MaxLiveKeys = 800, MaxInferred = 60;

    // Places a program does not live in: Windows, Store apps, scratch and download folders, OneDrive, installer caches, and TidyWindow.
    private static readonly HashSet<string> NotAnInstall = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "WindowsApps", "SystemApps", "Temp", "Downloads", "OneDrive", "Package Cache", "SquirrelTemp", "Documents", "Desktop"
    };

    private static readonly Regex BuildOutput = new(@"\\(?:bin\\(?:debug|release)|target|artifacts|worktrees)(?:\\|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SteamGame = new(@"^(?<lib>[A-Za-z]:\\.*?)\\steamapps\\common\\(?<game>[^\\]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PackageFamily = new(@"_[a-z0-9]{13}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex StartupSuffix = new(@"(?<=[a-z0-9])(?:UI|Stable)$", RegexOptions.CultureInvariant);

    // Startup entries that belong to Windows, to the hardware's own software, or to Microsoft: never judged.
    private static readonly string[] SystemStartupNames =
    [
        "securityhealth", "onedrive", "windowsdefender", "windowssecurity", "windows", "microsoft", "msedge", "rtk", "realtek", "intel", "amd", "nvidia", "nvbackend", "igfx", "ctfmon"
    ];

    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.Now))();
    private ILeftoverSystem Host => system;

    // ---- Public entry points ----

    /// <summary>Looks for what one removed app left. Nothing is returned for an app that still looks installed.</summary>
    public LeftoverScanResult ScanForApp(UninstalledAppFingerprint app)
    {
        system.BeginScan();
        var footprint = system.Footprint();
        var scan = new Scan(this, footprint, targeted: true);
        var findings = scan.ForApp(app);
        return new(findings, app.Name, Now);
    }

    /// <summary>Looks for what an app the person names left. Nothing is returned when a program of that name is installed.</summary>
    public LeftoverScanResult ScanForQuery(string appName)
    {
        var name = appName.Trim();
        if (LeftoverMatcher.Compact(name).Length < 4) return LeftoverScanResult.Empty(name, Now);
        var fingerprint = new UninstalledAppFingerprint("query:" + LeftoverMatcher.Compact(name), name, "", "", "", "", "", "", "", [], DateTimeOffset.MinValue);
        return ScanForApp(fingerprint);
    }

    /// <summary>Whether a program called this is installed right now.</summary>
    public bool IsInstalled(string appName)
    {
        system.BeginScan();
        var index = new InstalledFootprintIndex(system.Footprint(), system);
        return index.IsInstalled(LeftoverMatcher.Compact(appName));
    }

    /// <summary>The whole-PC sweep: recently removed apps that are still gone, then folders, keys, startup entries and shortcuts whose own paths prove they are orphans.</summary>
    public LeftoverScanResult ScanOrphans(IReadOnlyList<UninstalledAppFingerprint>? recentUninstalls = null)
    {
        system.BeginScan();
        var footprint = system.Footprint();
        var findings = new List<LeftoverFinding>();
        foreach (var app in (recentUninstalls ?? []).DistinctBy(x => x.Id))
            findings.AddRange(new Scan(this, footprint, targeted: true).ForApp(app));
        findings.AddRange(new Scan(this, footprint, targeted: false).Orphans());
        return new(Order(Distinct(findings)), null, Now);
    }

    public Task<LeftoverScanResult> ScanForAppAsync(UninstalledAppFingerprint app, CancellationToken cancellationToken = default) =>
        Task.Run(() => ScanForApp(app), cancellationToken);

    public Task<LeftoverScanResult> ScanForQueryAsync(string appName, CancellationToken cancellationToken = default) =>
        Task.Run(() => ScanForQuery(appName), cancellationToken);

    public Task<LeftoverScanResult> ScanOrphansAsync(IReadOnlyList<UninstalledAppFingerprint>? recentUninstalls = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => ScanOrphans(recentUninstalls), cancellationToken);

    private static IReadOnlyList<LeftoverFinding> Distinct(IEnumerable<LeftoverFinding> findings) =>
        [.. findings.GroupBy(x => x.Id).Select(x => x.OrderByDescending(y => y.Score).First())];

    private static IReadOnlyList<LeftoverFinding> Order(IEnumerable<LeftoverFinding> findings) =>
        [.. findings.OrderBy(x => x.Confidence).ThenBy(x => x.AppName, StringComparer.OrdinalIgnoreCase).ThenByDescending(x => x.Score).ThenByDescending(x => x.SizeBytes).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase)];

    // ---- One scan: caches, candidates and the final rules ----

    private sealed class Candidate(LeftoverKind kind, LeftoverArea area, string path, string? value, string appName)
    {
        public readonly LeftoverKind Kind = kind;
        public readonly LeftoverArea Area = area;
        public readonly string Path = path;
        public readonly string? Value = value;
        public readonly string AppName = appName;
        public readonly List<ConfidenceSignal> Signals = [];
        public bool Capped, Former, Vendor, Absorbed;
        /// <summary>The only evidence is a name (a startup entry or a note Windows kept), so this is never more than Review.</summary>
        public bool HardCapped;
        /// <summary>A key that holds, or has under it, a value naming something that is there is in use: never offered.</summary>
        public bool GuardLive;
        /// <summary>Allowed by RegistryRepair's own narrow rules (App Paths, browser helpers) rather than by the program-key name check.</summary>
        public bool RuleOnly;
        public bool ShortcutMachine;
        public string Key => $"{(int)Kind}|{Path.ToLowerInvariant()}|{Value?.ToLowerInvariant()}";

        public void Add(ConfidenceSignal signal)
        {
            var index = Signals.FindIndex(x => x.Reason == signal.Reason);
            if (index < 0) Signals.Add(signal);
            else if (Signals[index].Score < signal.Score) Signals[index] = signal;
        }

        public void Add(int score, string reason) => Add(new(score, reason));
    }

    private sealed class Scan(LeftoverScanner owner, ActiveFootprint footprint, bool targeted)
    {
        private ILeftoverSystem Pc => owner.Host;
        private readonly LeftoverRoots roots = owner.Host.Roots();
        private readonly Dictionary<string, FolderFacts?> facts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyList<string>> children = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyList<string>> keys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyList<RegistryText>> registryValues = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyList<string>> valuePaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> liveKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Compact, string Spaced, string Plain)> prepared = new(StringComparer.OrdinalIgnoreCase);
        private int liveBudget;
        private InstalledFootprintIndex index = null!;
        private UninstalledAppFingerprint? app;
        private AppTokens tokens = new([], "", "", "");
        private string? location;
        private readonly List<Candidate> found = [];

        private FolderFacts? Facts(string path)
        {
            if (!facts.TryGetValue(path, out var value)) facts[path] = value = Pc.Folder(path);
            return value;
        }

        private IReadOnlyList<string> Folders(string path)
        {
            if (!children.TryGetValue(path, out var value)) children[path] = value = Pc.Folders(path);
            return value;
        }

        private IReadOnlyList<string> SubKeys(string key)
        {
            if (!keys.TryGetValue(key, out var value)) keys[key] = value = Pc.RegistrySubKeys(key);
            return value;
        }

        // The values of a key, read once per scan: several apps are tried against the same keys.
        private IReadOnlyList<RegistryText> Values(string key)
        {
            if (!registryValues.TryGetValue(key, out var value)) registryValues[key] = value = Pc.RegistryValues(key);
            return value;
        }

        // The full paths a key's values name (a file or a command line), expanded; values that are not paths are left out.
        private IReadOnlyList<string> ValuePaths(string key)
        {
            if (valuePaths.TryGetValue(key, out var cached)) return cached;
            var paths = new List<string>();
            foreach (var value in Values(key))
            {
                var data = value.Data.AsSpan().Trim();
                if (data.Length < 4) continue;
                var rooted = data[1] == ':' || (data[0] == '"' && data.Length > 3 && data[2] == ':') || data[0] == '%';
                if (rooted && LeftoverSafety.FileIn(value.Data, Pc.Expand) is { } file) paths.Add(file);
            }
            valuePaths[key] = paths;
            return paths;
        }

        // A name reduced the ways matching asks for it, once per name.
        private (string Compact, string Spaced, string Plain) Prepared(string name)
        {
            if (!prepared.TryGetValue(name, out var value)) prepared[name] = value = (LeftoverMatcher.Compact(name), LeftoverMatcher.Spaced(name), LeftoverMatcher.PublisherCompact(name));
            return value;
        }

        private bool IsPublisherName(string name)
        {
            if (tokens.Publisher.Length < 3) return false;
            var p = Prepared(name);
            return LeftoverMatcher.IsPublisher(p.Compact, p.Plain, tokens.Publisher);
        }

        // Whether this key, or anything under it, has a value that names a file or folder that is there. Such a key is in use, so it is never offered whatever else it says.
        // A key too big to look through counts as in use.
        private bool HoldsLive(string key)
        {
            liveBudget = MaxLiveKeys;
            return HoldsLive(key, LiveDepth);
        }

        private bool HoldsLive(string key, int levels)
        {
            var cacheKey = key + "|" + levels;
            if (liveKeys.TryGetValue(cacheKey, out var known)) return known;
            var live = --liveBudget < 0;
            if (!live)
                foreach (var file in ValuePaths(key))
                    if (!LeftoverSafety.IsRoot(file) && (Pc.FileExists(file) || Pc.FolderExists(file))) { live = true; break; }
            if (!live)
            {
                var inner = SubKeys(key);
                if (inner.Count > 0 && (levels <= 1 || inner.Count > MaxSubKeys)) live = true;
                else foreach (var child in inner) if (HoldsLive(key + "\\" + child, levels - 1)) { live = true; break; }
            }
            liveKeys[cacheKey] = live;
            return live;
        }

        private IEnumerable<(string Root, LeftoverArea Area)> FolderRoots()
        {
            foreach (var root in roots.ProgramFiles) yield return (root, LeftoverArea.ProgramFiles);
            yield return (roots.LocalPrograms, LeftoverArea.ProgramFiles);
            yield return (roots.AppDataRoaming, LeftoverArea.AppDataRoaming);
            yield return (roots.AppDataLocal, LeftoverArea.AppDataLocal);
            yield return (roots.AppDataLocalLow, LeftoverArea.AppDataLocalLow);
            yield return (roots.ProgramData, LeftoverArea.ProgramData);
        }

        private LeftoverArea AreaOf(string path)
        {
            // The longer root wins: LocalPrograms sits inside AppData\Local.
            var best = FolderRoots().Where(x => LeftoverSafety.Under(path, LeftoverSafety.Norm(x.Root))).OrderByDescending(x => x.Root.Length).FirstOrDefault();
            return best.Root is null ? LeftoverArea.ProgramFiles : best.Area;
        }

        // ---- Targeted: one removed app ----

        public IReadOnlyList<LeftoverFinding> ForApp(UninstalledAppFingerprint fingerprint)
        {
            app = fingerprint;
            tokens = LeftoverMatcher.TokensOf(fingerprint);
            location = LeftoverSafety.Norm(Pc.Expand(fingerprint.InstallLocation));
            if (location is not null && Base(location)) location = null;
            if (!tokens.HasNames && location is null && tokens.ProductCode.Length == 0 && fingerprint.UninstallKey.Length == 0) return [];

            // The app's own list entry: dead once its uninstaller is gone, and then it is itself a leftover. A live one means it is not uninstalled.
            var own = footprint.Entries.Where(OwnEntry).ToList();
            if (own.Any(Alive)) return [];
            index = new(footprint, Pc, entry => own.Contains(entry));
            if (index.Apps.Any(x => tokens.Compact.Length >= 4 && (x.NameCompact == tokens.Compact || (x.NameWithoutPublisherCompact.Length >= 4 && x.NameWithoutPublisherCompact == tokens.Compact)))) return [];

            InstallFolder();
            Roots();
            Shortcuts();
            SoftwareKeys();
            StartupValues();
            UninstallRecord(own);
            return Finish();
        }

        private bool Base(string path) =>
            roots.ProgramFiles.Any(x => LeftoverSafety.Same(LeftoverSafety.Norm(x), path)) || LeftoverSafety.Same(path, LeftoverSafety.Norm(roots.LocalPrograms))
            || LeftoverSafety.Same(path, LeftoverSafety.Norm(roots.AppDataRoaming)) || LeftoverSafety.Same(path, LeftoverSafety.Norm(roots.AppDataLocal))
            || LeftoverSafety.Same(path, LeftoverSafety.Norm(roots.AppDataLocalLow)) || LeftoverSafety.Same(path, LeftoverSafety.Norm(roots.ProgramData))
            || LeftoverSafety.IsRoot(path);

        private bool OwnEntry(UninstallEntry entry)
        {
            if (app is null) return false;
            if (app.UninstallKey.Length > 0 && string.Equals(entry.Key, app.UninstallKey, StringComparison.OrdinalIgnoreCase)) return true;
            if (tokens.ProductCode.Length > 0 && LeftoverMatcher.GuidOf(entry.KeyName) == tokens.ProductCode) return true;
            return false;
        }

        private bool Alive(UninstallEntry entry)
        {
            var uninstaller = LeftoverSafety.FileIn(entry.UninstallString, Pc.Expand);
            if (uninstaller is not null && Path.GetFileName(uninstaller).Equals("MsiExec.exe", StringComparison.OrdinalIgnoreCase)) uninstaller = null;
            if (uninstaller is not null && Pc.FileExists(uninstaller)) return true;
            var folder = LeftoverSafety.Norm(Pc.Expand(entry.InstallLocation));
            return folder is not null && Facts(folder) is { HasExecutables: true };
        }

        private bool IsOwn(ActiveApp active) =>
            app is not null && ((app.UninstallKey.Length > 0 && string.Equals(active.Key, app.UninstallKey, StringComparison.OrdinalIgnoreCase)) || (tokens.ProductCode.Length > 0 && active.ProductCode == tokens.ProductCode));

        // Names alone are the evidence for an app inferred from a startup entry or from a note Windows kept, so what such a sweep finds is only ever offered for review.
        private bool HardCap => correlating && app is { } inferred && (inferred.Id.StartsWith("tomb:", StringComparison.Ordinal) || inferred.Id.StartsWith("startup:", StringComparison.Ordinal));

        private Candidate Folder(string path, LeftoverArea? area = null)
        {
            var candidate = new Candidate(LeftoverKind.Folder, area ?? AreaOf(path), path, null, app?.Name ?? Path.GetFileName(path)) { Capped = correlating, HardCapped = correlating };
            found.Add(candidate);
            return candidate;
        }

        private void InstallFolder()
        {
            if (location is null || Facts(location) is null) return;
            var candidate = Folder(location);
            candidate.Former = true;
            candidate.Add(8, "The folder the app was installed in is still there");
        }

        private void Roots(bool dataOnly = false)
        {
            foreach (var (root, area) in FolderRoots())
            {
                var rootPath = LeftoverSafety.Norm(root);
                if (rootPath is null) continue;
                // A program's data sits in AppData or ProgramData either straight under the root or one level down, inside a vendor's folder, so those are always looked into.
                var dataRoot = area is LeftoverArea.AppDataRoaming or LeftoverArea.AppDataLocal or LeftoverArea.AppDataLocalLow or LeftoverArea.ProgramData;
                if (dataOnly && !dataRoot) continue;
                foreach (var folder in Folders(rootPath))
                {
                    var name = Path.GetFileName(folder);
                    if (LeftoverSafety.IsProtectedFolderName(name)) continue;
                    var signals = MatchName(name);
                    if (signals.Count > 0) { var c = Folder(folder, area); foreach (var s in signals) c.Add(s); }
                    var publisher = IsPublisherName(name);
                    if (!publisher && !dataRoot) continue;
                    var inside = Folders(folder);
                    var matched = 0;
                    foreach (var inner in inside)
                    {
                        var innerName = Path.GetFileName(inner);
                        if (LeftoverSafety.IsProtectedFolderName(innerName)) continue;
                        var innerSignals = MatchName(innerName);
                        if (innerSignals.Count == 0) continue;
                        var c = Folder(inner, area);
                        foreach (var s in innerSignals) c.Add(s);
                        if (publisher) c.Add(4, "Inside the publisher's folder");
                        matched++;
                    }
                    // Nothing else of the publisher's is in its folder: the folder goes too, so no empty vendor folder is left behind.
                    if (publisher && matched > 0 && matched == inside.Count) Folder(folder, area).Add(4, "The publisher's folder, with nothing else in it");
                }
            }
        }

        // The signals a folder or key called this earns on its name alone.
        private List<ConfidenceSignal> MatchName(string name)
        {
            var signals = new List<ConfidenceSignal>();
            if (tokens.ProductCode.Length > 0 && LeftoverMatcher.GuidOf(name) == tokens.ProductCode) signals.Add(new(10, "Named after the app's product code"));
            var reduced = Prepared(name);
            if (LeftoverMatcher.BestMatch(reduced.Compact, reduced.Spaced, tokens) is { } match) signals.Add(match.Signal);
            return signals;
        }

        private void Shortcuts()
        {
            foreach (var root in Pc.ShortcutRoots())
                foreach (var link in Pc.ShortcutsIn(root))
                {
                    var target = Dead(link);
                    if (target is null) continue;
                    var candidate = new Candidate(LeftoverKind.Shortcut, LeftoverArea.Shortcuts, link.Path, null, app?.Name ?? Path.GetFileNameWithoutExtension(link.Path)) { ShortcutMachine = root.Machine };
                    if (location is not null && (LeftoverSafety.Same(target, location) || LeftoverSafety.Under(target, location))) candidate.Add(8, "Points into the folder the app was installed in, which is gone");
                    if (LeftoverMatcher.BestMatch(Path.GetFileNameWithoutExtension(link.Path), tokens) is { } match) candidate.Add(match.Signal);
                    if (candidate.Signals.Count > 0) { candidate.Add(0, "Its target no longer exists"); found.Add(candidate); }
                }
        }

        // The file a shortcut points at when that file is certainly gone (its drive is there and nothing is at that place).
        private string? Dead(ShortcutFile link)
        {
            if (link.Unreadable || link.ShellTarget || link.Unparsed || link.Target.Length == 0) return null;
            if (!link.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && !link.Path.EndsWith(".url", StringComparison.OrdinalIgnoreCase)) return null;
            var target = LeftoverSafety.FileIn(link.Target, Pc.Expand);
            if (target is null || link.Target.Contains('%') && target.Contains('%')) return null;
            if (!Pc.DriveAvailable(target) || Pc.FileExists(target) || Pc.FolderExists(target)) return null;
            return target;
        }

        private void SoftwareKeys()
        {
            foreach (var baseKey in SoftwareBases)
            {
                foreach (var name in SubKeys(baseKey))
                {
                    if (LeftoverSafety.IsProtectedKeyName(name)) continue;
                    var key = baseKey + "\\" + name;
                    var signals = MatchName(name);
                    var publisher = IsPublisherName(name);
                    var refersToFolder = location is not null && ValuesReach(key);
                    if (signals.Count > 0 || refersToFolder)
                    {
                        var c = Key(key);
                        foreach (var s in signals) c.Add(s);
                        if (refersToFolder) c.Add(6, "A value in it points into the folder the app was installed in");
                    }
                    // One level down is always looked into: HKCU\SOFTWARE\Epic Games\EpicGamesLauncher belongs to the app called Epic Games Launcher whoever its publisher is.
                    var inside = SubKeys(key);
                    var matched = 0;
                    foreach (var inner in inside)
                    {
                        if (LeftoverSafety.IsProtectedKeyName(inner)) continue;
                        var innerKey = key + "\\" + inner;
                        var innerSignals = MatchName(inner);
                        var innerRefers = location is not null && ValuesReach(innerKey);
                        if (innerSignals.Count == 0 && !innerRefers) continue;
                        var c = Key(innerKey);
                        foreach (var s in innerSignals) c.Add(s);
                        if (innerRefers) c.Add(6, "A value in it points into the folder the app was installed in");
                        if (publisher) c.Add(4, "Inside the publisher's key");
                        matched++;
                    }
                    if (publisher && matched > 0 && matched == inside.Count) Key(key).Add(4, "The publisher's key, with nothing else in it");
                }
            }
        }

        private Candidate Key(string key)
        {
            var candidate = new Candidate(LeftoverKind.RegistryKey, LeftoverArea.RegistrySoftware, key, null, app?.Name ?? key[(key.LastIndexOf('\\') + 1)..]) { Capped = correlating, HardCapped = HardCap, GuardLive = correlating };
            found.Add(candidate);
            return candidate;
        }

        private bool ValuesReach(string key)
        {
            if (location is null) return false;
            foreach (var file in ValuePaths(key))
                if (LeftoverSafety.Same(file, location) || LeftoverSafety.Under(file, location)) return true;
            return false;
        }

        private void StartupValues()
        {
            foreach (var key in RunKeys)
                foreach (var value in Values(key))
                {
                    var signals = new List<ConfidenceSignal>();
                    var file = LeftoverSafety.FileIn(value.Data, Pc.Expand);
                    if (file is not null && location is not null && (LeftoverSafety.Same(file, location) || LeftoverSafety.Under(file, location))) signals.Add(new(6, "Starts a program from the folder the app was installed in"));
                    if (LeftoverMatcher.BestMatch(value.Name, tokens) is { } match && file is not null && !Pc.FileExists(file) && Pc.DriveAvailable(file)) signals.Add(match.Signal);
                    if (signals.Count == 0) continue;
                    AddValue(key, value.Name, LeftoverArea.RegistryStartup, signals);
                }
            foreach (var value in Values(AppCompatStore))
            {
                var file = LeftoverSafety.FileIn(value.Name, Pc.Expand);
                if (file is null || location is null || !(LeftoverSafety.Same(file, location) || LeftoverSafety.Under(file, location))) continue;
                AddValue(AppCompatStore, value.Name, LeftoverArea.RegistryAppCompat, [new(6, "A compatibility note for a program in the folder the app was installed in")]);
            }
        }

        private void AddValue(string key, string name, LeftoverArea area, IEnumerable<ConfidenceSignal> signals)
        {
            var candidate = new Candidate(LeftoverKind.RegistryValue, area, key, name, app?.Name ?? name) { Capped = correlating, HardCapped = HardCap };
            foreach (var signal in signals) candidate.Add(signal);
            found.Add(candidate);
        }

        private void UninstallRecord(List<UninstallEntry> own)
        {
            foreach (var entry in own)
            {
                if (!Pc.RegistryKeyExists(entry.Key)) continue;
                var candidate = new Candidate(LeftoverKind.RegistryKey, LeftoverArea.RegistryUninstall, entry.Key, null, app?.Name ?? entry.Name);
                candidate.Add(10, "Still listed in the installed programs, but its uninstaller is gone");
                found.Add(candidate);
            }
        }

        // ---- General: orphans whose own paths prove it ----

        public IReadOnlyList<LeftoverFinding> Orphans()
        {
            app = null;
            tokens = new([], "", "", "");
            index = new(footprint, Pc);
            var correlated = new List<UninstalledAppFingerprint>();
            DeadSoftwareKeys(correlated);
            DeadStartupValues();
            StartupApprovedOrphans(correlated);
            EmptyProgramFolders();
            DeadProgramShortcuts(correlated);
            var results = Finish().ToList();
            found.Clear();
            // What Windows kept about programs that ran from places that are gone (compatibility notes, cached names) leads to the data those programs left.
            correlated.AddRange(Tombstones());
            correlating = true;
            // What was found by its own path stands as it is: the sweeps that follow only add what the paths could not show.
            var direct = results.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var inferred in correlated)
            {
                if (!tried.Add(LeftoverMatcher.Compact(inferred.Name) + "|" + inferred.InstallLocation)) continue;
                results.AddRange(ForCorrelated(inferred).Where(x => !direct.Contains(x.Id)));
                found.Clear();
            }
            return DropRedundantChildren(Distinct(results));
        }

        // When one pass found a parent key or folder and another found a child inside it at the same or weaker confidence, keep the outer one so the list does not show both.
        private static IReadOnlyList<LeftoverFinding> DropRedundantChildren(IReadOnlyList<LeftoverFinding> items) =>
            [.. items.Where(item => !(item.Kind is LeftoverKind.RegistryKey or LeftoverKind.Folder && item.ValueName is null
                && items.Any(other => other.Id != item.Id && other.Kind == item.Kind && other.ValueName is null
                    && other.Confidence <= item.Confidence && LeftoverSafety.Under(item.Path, other.Path))))];

        private bool correlating;

        // The same targeted sweep, for an app inferred from a dead key, a broken shortcut, a startup entry or a note Windows kept: capped at Review unless the match is exact and nothing disagrees.
        private IReadOnlyList<LeftoverFinding> ForCorrelated(UninstalledAppFingerprint inferred)
        {
            app = inferred;
            tokens = LeftoverMatcher.TokensOf(inferred);
            location = LeftoverSafety.Norm(inferred.InstallLocation);
            if (!tokens.HasNames || index.IsInstalled(tokens.Compact)) return [];
            var tombstone = inferred.Id.StartsWith("tomb:", StringComparison.Ordinal);
            var why = location is null ? "Windows still lists a startup entry for it" : tombstone ? $"Windows still remembers the missing {Path.GetFileName(location)} program" : $"The registry still points at the missing {Path.GetFileName(location)} folder";
            var before = found.Count;
            Roots(dataOnly: true);
            foreach (var candidate in found.Skip(before)) candidate.Add(0, why);
            SoftwareKeys();
            StartupValues();
            return Finish();
        }

        private void DeadSoftwareKeys(List<UninstalledAppFingerprint> correlated)
        {
            foreach (var baseKey in SoftwareBases)
            {
                DeadHosts(baseKey + @"\Microsoft\Edge");
                foreach (var name in SubKeys(baseKey))
                {
                    if (LeftoverSafety.IsProtectedKeyName(name)) continue;
                    var key = baseKey + "\\" + name;
                    Dead(key, name, "", correlated);
                    DeadHosts(key);
                    foreach (var inner in SubKeys(key))
                    {
                        if (LeftoverSafety.IsProtectedKeyName(inner)) continue;
                        var innerKey = key + "\\" + inner;
                        Dead(innerKey, inner, name, correlated);
                        DeadHosts(innerKey);
                    }
                }
            }
            DeadAppPaths();
        }

        // A program's key whose own values name a folder of the program that is gone. The seven values programs use for their folder are judged wherever the folder was;
        // any other value only counts when it names a program's folder in Program Files, the per-user Programs folder or AppData\Local.
        private void Dead(string key, string leaf, string vendor, List<UninstalledAppFingerprint> correlated)
        {
            foreach (var value in Values(key))
            {
                if (value.Data.Length < 4) continue;
                var named = DeadPathValues.Contains(value.Name, StringComparer.OrdinalIgnoreCase);
                var text = Pc.Expand(value.Data.Trim());
                // A list of paths, a pattern or a variable that did not expand names nothing certain.
                if (text.Contains('%') || text.Contains('*') || text.Contains('?') || text.Contains(';')) continue;
                var file = LeftoverSafety.FileIn(text, Pc.Expand) ?? LeftoverSafety.Norm(text);
                if (file is null || file.Length < 5 || file[1] != ':' || LeftoverSafety.IsRoot(file)) continue;
                var isFile = Path.HasExtension(file);
                var folder = isFile ? Path.GetDirectoryName(file) : file;
                if (folder is null || Base(folder) || !Pc.DriveAvailable(folder)) continue;
                if (Pc.FolderExists(folder) || Pc.FileExists(file) || (isFile ? Pc.FolderExists(file) : false)) continue;
                if (index.Blocks(folder) || LeftoverSafety.Under(folder, LeftoverSafety.Norm(roots.Windows))) continue;
                if (!named && (NotInstalledThere(file) || !InProgramFolder(folder))) continue;
                if (index.IsInstalled(LeftoverMatcher.Compact(leaf))) continue;
                // Whatever in the key, or under it, still names something that is there means the key is in use.
                if (HoldsLive(key)) return;
                var candidate = Key(key);
                candidate.GuardLive = true;
                candidate.Add(4, $"Points to {folder}, which no longer exists");
                if (LeftoverMatcher.Compact(leaf) == LeftoverMatcher.Compact(Path.GetFileName(folder)) && LeftoverMatcher.Compact(leaf).Length >= 4) candidate.Add(6, "Named after the missing folder");
                correlated.Add(new("dead:" + key, leaf, vendor, folder, "", "", "", "", "", isFile ? [LeftoverMatcher.StemOf(file)] : [], DateTimeOffset.MinValue));
                return;
            }
        }

        // Whether a folder is a program's own: inside Program Files, the per-user Programs folder, or AppData\Local\<App>.
        private bool InProgramFolder(string folder)
        {
            if (roots.ProgramFiles.Any(x => LeftoverSafety.Under(folder, LeftoverSafety.Norm(x))) || LeftoverSafety.Under(folder, LeftoverSafety.Norm(roots.LocalPrograms))) return true;
            var local = LeftoverSafety.Norm(roots.AppDataLocal);
            return LeftoverSafety.Under(folder, local) && folder[(local!.Length + 1)..].Split('\\')[0] is { Length: > 0 } app && !LeftoverSafety.IsProtectedFolderName(app);
        }

        // The file a path value names when it is certainly gone: a full path of the kind asked for, its drive there, and nothing at that place.
        // Windows' own places and Store apps' (which a normal account cannot list) are never judged.
        private string? DeadFile(string? data, string extension)
        {
            if (string.IsNullOrWhiteSpace(data)) return null;
            var text = Pc.Expand(data.Trim());
            if (text.Contains('%') || text.Contains('*') || text.Contains('?') || text.Contains(';')) return null;
            var file = LeftoverSafety.FileIn(text, Pc.Expand) ?? LeftoverSafety.Norm(text);
            if (file is null || file.Length < 5 || file[1] != ':' || !string.Equals(Path.GetExtension(file), extension, StringComparison.OrdinalIgnoreCase)) return null;
            if (file.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) || file.Contains(@"\SystemApps\", StringComparison.OrdinalIgnoreCase)) return null;
            if (LeftoverSafety.Under(file, LeftoverSafety.Norm(roots.Windows)) || !Pc.DriveAvailable(file)) return null;
            return Pc.FileExists(file) || Pc.FolderExists(file) ? null : file;
        }

        // <holder>\NativeMessagingHosts\<host> whose manifest (its default value) is a file that is gone: the browser would start a helper that no longer exists.
        private void DeadHosts(string holder)
        {
            if (!SubKeys(holder).Contains("NativeMessagingHosts", StringComparer.OrdinalIgnoreCase)) return;
            var hosts = holder + @"\NativeMessagingHosts";
            foreach (var host in SubKeys(hosts))
            {
                var key = hosts + "\\" + host;
                if (host.StartsWith("com.microsoft.", StringComparison.OrdinalIgnoreCase)) continue;
                if (DeadFile(Values(key).FirstOrDefault(x => x.Name.Length == 0)?.Data, ".json") is not { } manifest || HoldsLive(key)) continue;
                // A helper's file that went missing from the folder of a program that is still installed is that program's to put back.
                if (Path.GetDirectoryName(manifest) is not { } folder || index.Blocks(folder) || MicrosoftOwned(manifest)) continue;
                var candidate = Key(key);
                candidate.RuleOnly = true;
                candidate.GuardLive = true;
                candidate.Add(6, $"The browser helper it names ({Path.GetFileName(manifest)}) no longer exists");
            }
        }

        // Microsoft's and Windows' own programs and helpers are never judged here, whatever their registrations say.
        private static bool MicrosoftOwned(string path) =>
            path.Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(x => x.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) || x.StartsWith("Windows", StringComparison.OrdinalIgnoreCase));

        // App Paths\<program>.exe whose default value is a program that is gone: Windows would still offer to start it by name.
        private void DeadAppPaths()
        {
            if (Pc.InstallerBusy()) return;
            foreach (var hive in new[] { "HKCU", "HKLM" })
                foreach (var sub in new[] { AppPaths, AppPaths.Replace(@"SOFTWARE\", @"SOFTWARE\WOW6432Node\", StringComparison.Ordinal) })
                {
                    var holder = hive + "\\" + sub;
                    foreach (var exe in SubKeys(holder))
                    {
                        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                        var key = holder + "\\" + exe;
                        if (DeadFile(Values(key).FirstOrDefault(x => x.Name.Length == 0)?.Data, ".exe") is not { } file) continue;
                        if (Path.GetDirectoryName(file) is not { } folder || index.Blocks(folder) || MicrosoftOwned(file)) continue;
                        if (Pc.FolderExists(folder) && Facts(folder) is not { Complete: true, HasExecutables: false }) continue;
                        if (index.IsInstalled(LeftoverMatcher.Compact(Path.GetFileNameWithoutExtension(exe))) || HoldsLive(key)) continue;
                        var candidate = Key(key);
                        candidate.RuleOnly = true;
                        candidate.GuardLive = true;
                        candidate.Add(6, $"Windows is set to start {exe} from a place where it no longer exists");
                    }
                }
        }

        // The "enabled or disabled" notes Windows keeps for startup entries, kept after the entry itself was removed. Names of apps that are installed, and Windows' own, are never judged.
        private void StartupApprovedOrphans(List<UninstalledAppFingerprint> correlated)
        {
            if (Pc.InstallerBusy()) return;
            var runNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var run in RunKeys) foreach (var value in Values(run)) runNames.Add(value.Name);
            var startup = new[]
            {
                Path.Combine(roots.AppDataRoaming, "Microsoft", "Windows", "Start Menu", "Programs", "Startup"),
                Path.Combine(roots.ProgramData, "Microsoft", "Windows", "Start Menu", "Programs", "Startup")
            };
            foreach (var hive in new[] { "HKCU", "HKLM" })
                foreach (var kind in new[] { "Run", "Run32", "StartupFolder" })
                {
                    var key = $@"{hive}\{StartupApproved}\{kind}";
                    foreach (var value in Values(key))
                    {
                        var name = value.Name;
                        if (name.Length == 0 || IsSystemStartup(name)) continue;
                        var present = kind == "StartupFolder"
                            ? startup.Any(x => Pc.FileExists(Path.Combine(x, name)) || Pc.FolderExists(Path.Combine(x, name)))
                            : runNames.Contains(name);
                        if (present) continue;
                        var clean = StartupAppName(name);
                        var compact = LeftoverMatcher.Compact(clean);
                        if (index.IsInstalled(compact) || index.IsInstalled(LeftoverMatcher.Compact(name)) || index.Similar(compact).Count > 0 || HasProgramFolder(compact)) continue;
                        AddValue(key, name, LeftoverArea.RegistryStartup, [new(6, "Windows still remembers a startup choice for an entry that is gone")]);
                        correlated.Add(new("startup:" + name, clean, "", "", "", "", "", "", "", [], DateTimeOffset.MinValue));
                    }
                }
        }

        // Whether a folder called this (or whose name this one begins with), with programs in it, is in Program Files, the Programs folder or AppData, also one vendor folder down:
        // the app is there whether or not any list says so.
        private bool HasProgramFolder(string compact)
        {
            if (compact.Length < 4) return false;
            bool Holds(string folder)
            {
                var name = Prepared(Path.GetFileName(folder)).Compact;
                return (name == compact || (name.Length >= 8 && compact.StartsWith(name, StringComparison.Ordinal))) && Facts(folder) is { } look && (look.HasExecutables || !look.Complete);
            }
            foreach (var (root, area) in FolderRoots())
            {
                if (LeftoverSafety.Norm(root) is not { } rootPath) continue;
                foreach (var folder in Folders(rootPath))
                {
                    if (Holds(folder)) return true;
                    if (area != LeftoverArea.ProgramFiles && !LeftoverSafety.IsProtectedFolderName(Path.GetFileName(folder)) && Folders(folder).Any(Holds)) return true;
                }
            }
            return false;
        }

        private static bool IsSystemStartup(string name)
        {
            var compact = name.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
            return SystemStartupNames.Any(x => compact.StartsWith(x, StringComparison.Ordinal)) || PackageFamily.IsMatch(name) || name.Contains("TidyWindow", StringComparison.OrdinalIgnoreCase);
        }

        // "NortonUI.exe" is Norton's, "Discord.lnk" is Discord's: the name of the app the entry started.
        private static string StartupAppName(string name)
        {
            var text = name.Trim();
            foreach (var extension in new[] { ".exe", ".lnk", ".url" })
                if (text.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) { text = text[..^extension.Length]; break; }
            var trimmed = StartupSuffix.Replace(text, "");
            return trimmed.Length >= 5 ? trimmed : text;
        }

        // ---- Tombstones: what Windows remembers of programs that ran from places that are gone ----

        private static bool NotInstalledThere(string file) =>
            file.Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(x => NotAnInstall.Contains(x) || x.Contains("TidyWindow", StringComparison.OrdinalIgnoreCase)) || BuildOutput.IsMatch(file);

        // The apps behind the compatibility notes (full paths of programs that were run) whose own folder is gone, named as well as Windows' cached names for them allow.
        private List<UninstalledAppFingerprint> Tombstones()
        {
            var inferred = new Dictionary<string, UninstalledAppFingerprint>(StringComparer.OrdinalIgnoreCase);
            void Offer(UninstalledAppFingerprint? candidate)
            {
                if (candidate is null) return;
                if (inferred.TryGetValue(candidate.Id, out var known))
                    inferred[candidate.Id] = known with { Publisher = known.Publisher.Length > 0 ? known.Publisher : candidate.Publisher, ExecutableNames = [.. known.ExecutableNames.Union(candidate.ExecutableNames, StringComparer.OrdinalIgnoreCase)] };
                else if (inferred.Count < MaxInferred) inferred[candidate.Id] = candidate;
            }

            var friendly = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var company = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in Values(MuiCache))
            {
                const string nameSuffix = ".FriendlyAppName", companySuffix = ".ApplicationCompany";
                if (value.Name.EndsWith(nameSuffix, StringComparison.OrdinalIgnoreCase) && LeftoverSafety.Norm(value.Name[..^nameSuffix.Length]) is { } named) friendly[named] = value.Data;
                else if (value.Name.EndsWith(companySuffix, StringComparison.OrdinalIgnoreCase) && LeftoverSafety.Norm(value.Name[..^companySuffix.Length]) is { } owned) company[owned] = value.Data;
            }

            foreach (var value in Values(AppCompatStore))
            {
                if (LeftoverSafety.Norm(Pc.Expand(value.Name)) is not { Length: >= 5 } file || file[1] != ':') continue;
                Offer(InferApp(file, "tomb:", friendly.GetValueOrDefault(file, ""), company.GetValueOrDefault(file, "")));
            }

            // A game folder Steam no longer has a manifest for, and which holds no program: what is left of an uninstalled game.
            foreach (var common in footprint.SteamCommon ?? [])
                foreach (var game in Folders(common))
                {
                    var name = Path.GetFileName(game);
                    if (name.Equals("Steamworks Shared", StringComparison.OrdinalIgnoreCase) || index.Blocks(game) || index.IsInstalled(LeftoverMatcher.Compact(name))) continue;
                    if (Facts(game) is not { Complete: true, HasExecutables: false, FileCount: > 0 }) continue;
                    Offer(new("tomb:" + game.ToLowerInvariant(), name, "", game, "", "", "", "", "", [], DateTimeOffset.MinValue));
                }
            return [.. inferred.Values];
        }

        // The program a dead path belonged to, when the path was in a real install place (Program Files, the per-user Programs folder, AppData\Local, Common Files, a Steam library),
        // the program's own folder is gone (or holds nothing that runs), nothing installed uses that folder, and nothing installed goes by its name. Null otherwise.
        private UninstalledAppFingerprint? InferApp(string file, string idPrefix, string friendly, string company)
        {
            if (NotInstalledThere(file) || LeftoverSafety.Under(file, LeftoverSafety.Norm(roots.Windows)) || !Pc.DriveAvailable(file)) return null;
            string root, name, vendor = "";
            if (SteamGame.Match(file) is { Success: true } steam)
            {
                name = steam.Groups["game"].Value;
                root = steam.Groups["lib"].Value + @"\steamapps\common\" + name;
            }
            else if (!ProgramRoot(file, out root, out name, out vendor)) return null;
            if (name.Length == 0 || LeftoverSafety.IsProtectedFolderName(name) || LeftoverMatcher.IsGeneric(LeftoverMatcher.Compact(name))) return null;
            if (Pc.FolderExists(root) && Facts(root) is not { Complete: true, HasExecutables: false }) return null;
            if (index.Blocks(root)) return null;
            if (index.IsInstalled(LeftoverMatcher.Compact(name)) || (friendly.Length > 0 && index.IsInstalled(LeftoverMatcher.Compact(friendly)))) return null;
            // The name Windows cached for the program is used when it is the same name in fuller words ("Epic Games Launcher" for "Epic Games").
            var display = name;
            var nameCompact = LeftoverMatcher.Compact(name);
            var friendlyCompact = LeftoverMatcher.Compact(friendly);
            if (friendlyCompact.Length > nameCompact.Length && friendlyCompact.StartsWith(nameCompact, StringComparison.Ordinal) && !LeftoverMatcher.IsGeneric(friendlyCompact)) display = friendly;
            var stem = LeftoverMatcher.StemOf(file);
            IReadOnlyList<string> exes = IsHelperExecutable(stem) ? [] : [stem];
            return new(idPrefix + root.ToLowerInvariant(), display, company.Length > 0 ? company : vendor, root, "", "", "", "", "", exes, DateTimeOffset.MinValue);
        }

        // An installer, uninstaller or bundled redistributable helper (EasyAntiCheat_Setup, InstallChainer, unins000) is not the app's own name and must not match shared components.
        private static bool IsHelperExecutable(string stem) =>
            stem.Length == 0
            || stem.StartsWith("unins", StringComparison.OrdinalIgnoreCase)
            || stem.Contains("uninstall", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("_setup", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("-setup", StringComparison.OrdinalIgnoreCase)
            || stem.Contains("installer", StringComparison.OrdinalIgnoreCase)
            || stem.Contains("chainer", StringComparison.OrdinalIgnoreCase)
            || stem.Contains("redist", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("setup", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("updater", StringComparison.OrdinalIgnoreCase);

        // The program's own folder for a path under an install place: Program Files\<App>, Program Files\<Vendor>\<App>, Common Files\<Vendor>, Programs\<App> or AppData\Local\<App>.
        private bool ProgramRoot(string file, out string root, out string name, out string vendor)
        {
            root = name = vendor = "";
            static bool AppLike(string segment) => LeftoverMatcher.Compact(segment) is { Length: >= 3 } compact && !LeftoverMatcher.IsGeneric(compact);
            foreach (var program in roots.ProgramFiles.Select(LeftoverSafety.Norm).Append(LeftoverSafety.Norm(roots.LocalPrograms)))
            {
                if (program is null || !LeftoverSafety.Under(file, program)) continue;
                var dirs = file[(program.Length + 1)..].Split('\\').SkipLast(1).ToArray();
                if (dirs.Length == 0) return false;
                if (dirs[0].Equals("Common Files", StringComparison.OrdinalIgnoreCase))
                {
                    if (dirs.Length < 2 || Shared(dirs[1])) return false;
                    root = Path.Combine(program, dirs[0], dirs[1]);
                    name = dirs[1];
                    return true;
                }
                if (Shared(dirs[0])) return false;
                var first = Path.Combine(program, dirs[0]);
                if (dirs.Length > 1 && AppLike(dirs[1]) && (!Pc.FolderExists(first) || !Pc.FolderExists(Path.Combine(first, dirs[1]))))
                {
                    vendor = dirs[0];
                    name = dirs[1];
                    root = Path.Combine(first, dirs[1]);
                }
                else { name = dirs[0]; root = first; }
                return true;
            }
            var local = LeftoverSafety.Norm(roots.AppDataLocal);
            if (local is null || !LeftoverSafety.Under(file, local)) return false;
            var below = file[(local.Length + 1)..].Split('\\').SkipLast(1).ToArray();
            if (below.Length == 0 || LeftoverSafety.IsProtectedFolderName(below[0])) return false;
            name = below[0];
            root = Path.Combine(local, name);
            return true;
        }

        private void DeadStartupValues()
        {
            foreach (var key in RunKeys)
                foreach (var value in Values(key))
                {
                    var file = LeftoverSafety.FileIn(value.Data, Pc.Expand);
                    if (file is null || file.Length < 5 || file[1] != ':' || value.Data.Contains('%') && file.Contains('%')) continue;
                    if (!Pc.DriveAvailable(file) || Pc.FileExists(file) || Pc.FolderExists(file)) continue;
                    if (Path.GetDirectoryName(file) is not { } folder || index.Blocks(folder) || LeftoverSafety.Under(folder, LeftoverSafety.Norm(roots.Windows))) continue;
                    AddValue(key, value.Name, LeftoverArea.RegistryStartup, [new(6, "Starts a program that no longer exists")]);
                }
        }

        private void EmptyProgramFolders()
        {
            if (Pc.InstallerBusy()) return;
            foreach (var (root, area) in FolderRoots().Where(x => x.Area == LeftoverArea.ProgramFiles))
            {
                var rootPath = LeftoverSafety.Norm(root);
                if (rootPath is null) continue;
                foreach (var folder in Folders(rootPath))
                {
                    if (Shared(Path.GetFileName(folder))) continue;
                    Orphan(folder, area);
                    // Only a vendor folder (one that holds nothing but other folders) has programs of its own inside it. A program's own subfolders are never judged one by one.
                    if (Facts(folder) is { Complete: true } look && !look.ChildFiles.Any(x => !x.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase) && !x.EndsWith("thumbs.db", StringComparison.OrdinalIgnoreCase)))
                        foreach (var inner in Folders(folder)) Orphan(inner, area);
                }
            }
        }

        // Windows' and Microsoft's own folders, and the shared ones: not judged at all, nor anything in them.
        private static bool Shared(string name) =>
            LeftoverSafety.IsProtectedFolderName(name) || name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Windows", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Common", StringComparison.OrdinalIgnoreCase);

        private void Orphan(string folder, LeftoverArea area)
        {
            if (Shared(Path.GetFileName(folder)) || Facts(folder) is not { Complete: true, HasExecutables: false } look) return;
            if (look.IsReparsePoint || index.FolderVeto(folder, look) is not null) return;
            var candidate = Folder(folder, area);
            if (look.FileCount == 0) candidate.Add(6, "An empty folder in Program Files that no installed app uses");
            else candidate.Add(2, "Holds no programs, and no installed app uses it");
        }

        private void DeadProgramShortcuts(List<UninstalledAppFingerprint> correlated)
        {
            var programRoots = roots.ProgramFiles.Select(LeftoverSafety.Norm).Append(LeftoverSafety.Norm(roots.LocalPrograms)).Where(x => x is not null).ToList();
            foreach (var root in Pc.ShortcutRoots())
                foreach (var link in Pc.ShortcutsIn(root))
                {
                    var target = Dead(link);
                    if (target is null || !programRoots.Any(x => LeftoverSafety.Under(target, x))) continue;
                    if (Path.GetDirectoryName(target) is not { } folder || Pc.FolderExists(folder) || index.Blocks(folder)) continue;
                    var candidate = new Candidate(LeftoverKind.Shortcut, LeftoverArea.Shortcuts, link.Path, null, Path.GetFileNameWithoutExtension(link.Path)) { ShortcutMachine = root.Machine };
                    candidate.Add(6, "Points into a Program Files folder that no longer exists");
                    found.Add(candidate);
                    // The program the shortcut started: what it left in AppData and the registry goes by its name.
                    if (InferApp(target, "link:", "", "") is { } inferred) correlated.Add(inferred);
                }
        }

        // ---- The final rules ----

        private IReadOnlyList<LeftoverFinding> Finish()
        {
            var merged = new Dictionary<string, Candidate>();
            foreach (var candidate in found)
            {
                if (!merged.TryGetValue(candidate.Key, out var existing)) merged[candidate.Key] = candidate;
                else { foreach (var signal in candidate.Signals) existing.Add(signal); existing.Former |= candidate.Former; existing.Capped &= candidate.Capped; existing.HardCapped |= candidate.HardCapped; existing.GuardLive |= candidate.GuardLive; existing.RuleOnly &= candidate.RuleOnly; }
            }
            var kept = merged.Values.Where(Allowed).ToList();
            kept = Nest(kept);
            var now = owner.Now;
            var results = new List<LeftoverFinding>();
            foreach (var candidate in kept)
            {
                var look = candidate.Kind == LeftoverKind.Folder ? Facts(candidate.Path) : null;
                Penalise(candidate, look, now);
                var score = candidate.Signals.Sum(x => x.Score);
                if (score <= -2) continue;
                var confidence = score >= 6 ? LeftoverConfidence.High : score >= 2 ? LeftoverConfidence.Review : LeftoverConfidence.Low;
                if (candidate.Capped && confidence == LeftoverConfidence.High && !(candidate.Signals.Any(x => x.Score >= 5) && candidate.Signals.All(x => x.Score >= 0))) confidence = LeftoverConfidence.Review;
                if (candidate.HardCapped && confidence == LeftoverConfidence.High) confidence = LeftoverConfidence.Review;
                results.Add(Build(candidate, look, score, confidence));
            }
            return Order(results);
        }

        private LeftoverFinding Build(Candidate candidate, FolderFacts? look, int score, LeftoverConfidence confidence)
        {
            var admin = candidate.Kind switch
            {
                LeftoverKind.Folder => RepairFolders.IsMachine(candidate.Path, Pc.Env),
                LeftoverKind.Shortcut => candidate.ShortcutMachine,
                _ => candidate.Path.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase)
            };
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(candidate.Key)))[..16].ToLowerInvariant();
            var signals = candidate.Signals.OrderByDescending(x => x.Score).ToList();
            return new(id, candidate.AppName, candidate.Kind, candidate.Area, candidate.Path, candidate.Value, look?.SizeBytes ?? 0, look?.FileCount ?? 0, look?.LastWrite, confidence, score, signals, admin, targeted && !correlating);
        }

        private bool Allowed(Candidate candidate)
        {
            switch (candidate.Kind)
            {
                case LeftoverKind.Folder:
                {
                    var look = Facts(candidate.Path);
                    if (look is null || index.FolderVeto(candidate.Path, look) is not null) return false;
                    if (RepairFolders.Classify(candidate.Path, Pc.Env) == FolderKind.None) return false;
                    var leaf = Path.GetFileName(candidate.Path);
                    if (app is not null && tokens.Publisher.Length >= 3 && LeftoverMatcher.IsPublisher(leaf, tokens.Publisher) && !IsAppName(leaf))
                    {
                        candidate.Vendor = true;
                        if (index.OtherAppBy(tokens.Publisher, IsOwn)) return false;
                    }
                    return true;
                }
                case LeftoverKind.RegistryKey:
                {
                    var isUninstall = candidate.Area == LeftoverArea.RegistryUninstall;
                    // A rule-only key (App Paths, a browser's helper) sits under Microsoft or a browser's key: only RegistryRepair's narrow rules decide it, and TidyWindow's own keys never.
                    if (!isUninstall && (candidate.RuleOnly ? candidate.Path.Contains("TidyWindow", StringComparison.OrdinalIgnoreCase) : InstalledFootprintIndex.KeyVeto(candidate.Path) is not null)) return false;
                    if (!Pc.RegistryKeyExists(candidate.Path) || !KeyAllowed(candidate.Path)) return false;
                    if (candidate.GuardLive && HoldsLive(candidate.Path)) return false;
                    var leaf = candidate.Path[(candidate.Path.LastIndexOf('\\') + 1)..];
                    if (!isUninstall && app is not null && tokens.Publisher.Length >= 3 && LeftoverMatcher.IsPublisher(leaf, tokens.Publisher) && !IsAppName(leaf))
                    {
                        candidate.Vendor = true;
                        if (index.OtherAppBy(tokens.Publisher, IsOwn)) return false;
                    }
                    return true;
                }
                case LeftoverKind.RegistryValue:
                    return candidate.Value is { Length: > 0 } name && ValueAllowed(candidate.Path, name) && Values(candidate.Path).Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                default:
                    return Pc.ShortcutRoots().Any(x => ShortcutPlaces.Under(candidate.Path, x.Path)) && Pc.FileExists(candidate.Path);
            }
        }

        // A name that is one of the app's own (its name, its install folder's name) is not the publisher's even when the publisher goes by the same word.
        private bool IsAppName(string name)
        {
            var compact = LeftoverMatcher.Compact(name);
            return compact == tokens.Compact || tokens.Names.Any(x => x.Compact == compact);
        }

        private static bool KeyAllowed(string key) => key.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase) ? RegistryRepair.Machine.IsAllowed(key) : RegistryRepair.User.IsAllowed(key);
        private static bool ValueAllowed(string key, string name) => key.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase) ? RegistryRepair.Machine.IsValueRemovable(key, name) : RegistryRepair.User.IsValueRemovable(key, name);

        // A folder or key and something inside it were both found: the outer one goes only when nothing else is in it, so one program never takes another's data with it.
        private List<Candidate> Nest(List<Candidate> all)
        {
            var live = all.ToDictionary(x => x.Key);
            foreach (var parent in all.Where(x => x.Kind is LeftoverKind.Folder or LeftoverKind.RegistryKey).OrderByDescending(x => x.Path.Length))
            {
                if (!live.ContainsKey(parent.Key)) continue;
                var inside = live.Values.Where(x => x.Kind == parent.Kind && x.Value is null && LeftoverSafety.Under(x.Path, parent.Path)).ToList();
                if (inside.Count == 0 && !parent.Vendor) continue;
                if (Whole(parent, inside))
                {
                    // The outer one stands for everything inside it, so it takes on what made each of them a leftover.
                    foreach (var child in inside) { foreach (var signal in child.Signals) parent.Add(signal); live.Remove(child.Key); }
                    parent.Absorbed = inside.Count > 0;
                }
                else live.Remove(parent.Key);
            }
            return [.. live.Values];
        }

        // Whether everything in this folder or key is itself a leftover found here.
        private bool Whole(Candidate parent, List<Candidate> inside)
        {
            var direct = new HashSet<string>(inside.Select(x => x.Path), StringComparer.OrdinalIgnoreCase);
            if (parent.Kind == LeftoverKind.Folder)
            {
                if (Facts(parent.Path) is not { Complete: true } look) return false;
                var loose = look.ChildFiles.Where(x => !x.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase) && !x.EndsWith("thumbs.db", StringComparison.OrdinalIgnoreCase));
                return !loose.Any() && look.ChildFolders.All(direct.Contains);
            }
            var values = Values(parent.Path).Where(x => x.Name.Length > 0 || x.Data.Length > 0);
            return !values.Any() && SubKeys(parent.Path).All(x => direct.Contains(parent.Path + "\\" + x));
        }

        private void Penalise(Candidate candidate, FolderFacts? look, DateTimeOffset now)
        {
            var leaf = candidate.Kind switch
            {
                LeftoverKind.RegistryValue => candidate.Value ?? "",
                LeftoverKind.Shortcut => Path.GetFileNameWithoutExtension(candidate.Path),
                _ => candidate.Path[(candidate.Path.LastIndexOfAny(['\\']) + 1)..]
            };
            var strong = candidate.Signals.Any(x => x.Score >= 8);
            if (app is not null && candidate.Vendor && !candidate.Absorbed) candidate.Add(-4, "Named after the publisher, not the app");
            if (!strong && candidate.Kind != LeftoverKind.RegistryValue)
            {
                var compact = LeftoverMatcher.Compact(leaf);
                if (index.Similar(compact, IsOwn).Count > 0) candidate.Add(-5, "Another installed app has a similar name");
            }
            else if (!strong && candidate.Kind == LeftoverKind.RegistryValue && index.IsInstalled(LeftoverMatcher.Compact(leaf))) candidate.Add(-5, "An installed app has this name");
            if (look is not null && look.FileCount > 0 && (look.HasExecutables || !look.Complete) && !candidate.Former) candidate.Add(-4, "Still holds program files");
            if (look is { LastWrite: { } changed } && !targeted && !candidate.Former && now - changed < TimeSpan.FromHours(24)) candidate.Add(-3, "Changed in the last day");
            if (candidate.Kind is LeftoverKind.Folder or LeftoverKind.RegistryKey && LeftoverMatcher.IsQuestionable(leaf) && !candidate.Former && !candidate.Signals.Any(x => x.Score >= 6)) candidate.Add(-3, "A very general name");
            if (app is not null && targeted && app.UninstalledAt != DateTimeOffset.MinValue && now - app.UninstalledAt < TimeSpan.FromMinutes(30) && candidate.Signals.Any(x => x.Score >= 4)) candidate.Add(1, "The app was uninstalled just now");
        }
    }
}
