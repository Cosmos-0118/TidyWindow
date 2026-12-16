using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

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
            if (index.Apps.Any(x => tokens.Compact.Length >= 4 && x.NameCompact == tokens.Compact)) return [];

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

        private Candidate Folder(string path, LeftoverArea? area = null)
        {
            var candidate = new Candidate(LeftoverKind.Folder, area ?? AreaOf(path), path, null, app?.Name ?? Path.GetFileName(path));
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

        private void Roots()
        {
            foreach (var (root, area) in FolderRoots())
            {
                var rootPath = LeftoverSafety.Norm(root);
                if (rootPath is null) continue;
                foreach (var folder in Folders(rootPath))
                {
                    var name = Path.GetFileName(folder);
                    if (LeftoverSafety.IsProtectedFolderName(name)) continue;
                    var signals = MatchName(name);
                    if (signals.Count > 0) { var c = Folder(folder, area); foreach (var s in signals) c.Add(s); }
                    if (tokens.Publisher.Length >= 3 && LeftoverMatcher.IsPublisher(name, tokens.Publisher))
                    {
                        var inside = Folders(folder);
                        var matched = 0;
                        foreach (var inner in inside)
                        {
                            var innerSignals = MatchName(Path.GetFileName(inner));
                            if (innerSignals.Count == 0 || LeftoverSafety.IsProtectedFolderName(Path.GetFileName(inner))) continue;
                            var c = Folder(inner, area);
                            foreach (var s in innerSignals) c.Add(s);
                            c.Add(4, "Inside the publisher's folder");
                            matched++;
                        }
                        // Nothing else of the publisher's is in its folder: the folder goes too, so no empty vendor folder is left behind.
                        if (matched > 0 && matched == inside.Count) Folder(folder, area).Add(4, "The publisher's folder, with nothing else in it");
                    }
                }
            }
        }

        // The signals a folder or key called this earns on its name alone.
        private List<ConfidenceSignal> MatchName(string name)
        {
            var signals = new List<ConfidenceSignal>();
            if (tokens.ProductCode.Length > 0 && LeftoverMatcher.GuidOf(name) == tokens.ProductCode) signals.Add(new(10, "Named after the app's product code"));
            if (LeftoverMatcher.BestMatch(name, tokens) is { } match) signals.Add(match.Signal);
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
                    var publisher = tokens.Publisher.Length >= 3 && LeftoverMatcher.IsPublisher(name, tokens.Publisher);
                    var refersToFolder = location is not null && ValuesReach(key);
                    if (signals.Count > 0 || refersToFolder)
                    {
                        var c = Key(key);
                        foreach (var s in signals) c.Add(s);
                        if (refersToFolder) c.Add(6, "A value in it points into the folder the app was installed in");
                    }
                    if (publisher || signals.Count > 0 || location is not null)
                    {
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
        }

        private Candidate Key(string key)
        {
            var candidate = new Candidate(LeftoverKind.RegistryKey, LeftoverArea.RegistrySoftware, key, null, app?.Name ?? key[(key.LastIndexOf('\\') + 1)..]);
            found.Add(candidate);
            return candidate;
        }

        private bool ValuesReach(string key)
        {
            foreach (var value in Pc.RegistryValues(key))
            {
                if (value.Data.Length < 4) continue;
                var file = LeftoverSafety.FileIn(value.Data, Pc.Expand);
                if (file is not null && location is not null && (LeftoverSafety.Same(file, location) || LeftoverSafety.Under(file, location))) return true;
            }
            return false;
        }

        private void StartupValues()
        {
            foreach (var key in RunKeys)
                foreach (var value in Pc.RegistryValues(key))
                {
                    var signals = new List<ConfidenceSignal>();
                    var file = LeftoverSafety.FileIn(value.Data, Pc.Expand);
                    if (file is not null && location is not null && (LeftoverSafety.Same(file, location) || LeftoverSafety.Under(file, location))) signals.Add(new(6, "Starts a program from the folder the app was installed in"));
                    if (LeftoverMatcher.BestMatch(value.Name, tokens) is { } match && file is not null && !Pc.FileExists(file) && Pc.DriveAvailable(file)) signals.Add(match.Signal);
                    if (signals.Count == 0) continue;
                    AddValue(key, value.Name, LeftoverArea.RegistryStartup, signals);
                }
            foreach (var value in Pc.RegistryValues(AppCompatStore))
            {
                var file = LeftoverSafety.FileIn(value.Name, Pc.Expand);
                if (file is null || location is null || !(LeftoverSafety.Same(file, location) || LeftoverSafety.Under(file, location))) continue;
                AddValue(AppCompatStore, value.Name, LeftoverArea.RegistryAppCompat, [new(6, "A compatibility note for a program in the folder the app was installed in")]);
            }
        }

        private void AddValue(string key, string name, LeftoverArea area, IEnumerable<ConfidenceSignal> signals)
        {
            var candidate = new Candidate(LeftoverKind.RegistryValue, area, key, name, app?.Name ?? name);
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
            EmptyProgramFolders();
            DeadProgramShortcuts();
            var results = Finish().ToList();
            found.Clear();
            correlating = true;
            foreach (var inferred in correlated) { results.AddRange(ForCorrelated(inferred)); found.Clear(); }
            return Distinct(results);
        }

        private bool correlating;

        // The same targeted sweep, for an app inferred from a dead key: capped at Review unless the match is exact and nothing disagrees.
        private IReadOnlyList<LeftoverFinding> ForCorrelated(UninstalledAppFingerprint inferred)
        {
            app = inferred;
            tokens = LeftoverMatcher.TokensOf(inferred);
            location = LeftoverSafety.Norm(inferred.InstallLocation);
            if (!tokens.HasNames || index.IsInstalled(tokens.Compact)) return [];
            foreach (var (root, area) in FolderRoots().Where(x => x.Area is LeftoverArea.AppDataRoaming or LeftoverArea.AppDataLocal or LeftoverArea.AppDataLocalLow or LeftoverArea.ProgramData))
            {
                var rootPath = LeftoverSafety.Norm(root);
                if (rootPath is null) continue;
                foreach (var folder in Folders(rootPath))
                {
                    var name = Path.GetFileName(folder);
                    if (LeftoverSafety.IsProtectedFolderName(name)) continue;
                    var signals = MatchName(name);
                    if (signals.Count == 0) continue;
                    var c = Folder(folder, area);
                    c.Capped = true;
                    foreach (var s in signals) c.Add(s);
                    c.Add(0, $"The registry still points at the missing {Path.GetFileName(location)} folder");
                }
            }
            return Finish();
        }

        private void DeadSoftwareKeys(List<UninstalledAppFingerprint> correlated)
        {
            foreach (var baseKey in SoftwareBases)
                foreach (var name in SubKeys(baseKey))
                {
                    if (LeftoverSafety.IsProtectedKeyName(name)) continue;
                    var key = baseKey + "\\" + name;
                    Dead(key, name, "", correlated);
                    foreach (var inner in SubKeys(key))
                        if (!LeftoverSafety.IsProtectedKeyName(inner)) Dead(key + "\\" + inner, inner, name, correlated);
                }
        }

        private void Dead(string key, string leaf, string vendor, List<UninstalledAppFingerprint> correlated)
        {
            foreach (var value in Pc.RegistryValues(key))
            {
                if (!DeadPathValues.Contains(value.Name, StringComparer.OrdinalIgnoreCase) || value.Data.Length < 4) continue;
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
                if (index.IsInstalled(LeftoverMatcher.Compact(leaf))) continue;
                var candidate = Key(key);
                candidate.Add(4, $"Points to {folder}, which no longer exists");
                if (LeftoverMatcher.Compact(leaf) == LeftoverMatcher.Compact(Path.GetFileName(folder)) && LeftoverMatcher.Compact(leaf).Length >= 4) candidate.Add(6, "Named after the missing folder");
                correlated.Add(new("dead:" + key, leaf, vendor, folder, "", "", "", "", "", isFile ? [LeftoverMatcher.StemOf(file)] : [], DateTimeOffset.MinValue));
                return;
            }
        }

        private void DeadStartupValues()
        {
            foreach (var key in RunKeys)
                foreach (var value in Pc.RegistryValues(key))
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

        private void DeadProgramShortcuts()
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
                }
        }

        // ---- The final rules ----

        private IReadOnlyList<LeftoverFinding> Finish()
        {
            var merged = new Dictionary<string, Candidate>();
            foreach (var candidate in found)
            {
                if (!merged.TryGetValue(candidate.Key, out var existing)) merged[candidate.Key] = candidate;
                else { foreach (var signal in candidate.Signals) existing.Add(signal); existing.Former |= candidate.Former; existing.Capped &= candidate.Capped; }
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
                    if (app is not null && tokens.Publisher.Length >= 3 && LeftoverMatcher.IsPublisher(leaf, tokens.Publisher) && LeftoverMatcher.Compact(leaf) != tokens.Compact)
                    {
                        candidate.Vendor = true;
                        if (index.OtherAppBy(tokens.Publisher, IsOwn)) return false;
                    }
                    return true;
                }
                case LeftoverKind.RegistryKey:
                {
                    var isUninstall = candidate.Area == LeftoverArea.RegistryUninstall;
                    if (!isUninstall && InstalledFootprintIndex.KeyVeto(candidate.Path) is not null) return false;
                    if (!Pc.RegistryKeyExists(candidate.Path) || !KeyAllowed(candidate.Path)) return false;
                    var leaf = candidate.Path[(candidate.Path.LastIndexOf('\\') + 1)..];
                    if (!isUninstall && app is not null && tokens.Publisher.Length >= 3 && LeftoverMatcher.IsPublisher(leaf, tokens.Publisher) && LeftoverMatcher.Compact(leaf) != tokens.Compact)
                    {
                        candidate.Vendor = true;
                        if (index.OtherAppBy(tokens.Publisher, IsOwn)) return false;
                    }
                    return true;
                }
                case LeftoverKind.RegistryValue:
                    return candidate.Value is { Length: > 0 } name && ValueAllowed(candidate.Path, name) && Pc.RegistryValues(candidate.Path).Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                default:
                    return Pc.ShortcutRoots().Any(x => ShortcutPlaces.Under(candidate.Path, x.Path)) && Pc.FileExists(candidate.Path);
            }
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
            var values = Pc.RegistryValues(parent.Path).Where(x => x.Name.Length > 0 || x.Data.Length > 0);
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
