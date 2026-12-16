using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>Turns catalog paths into real folders and refuses any that could harm Windows or the user's own files.</summary>
public static partial class CleanupPaths
{
    [GeneratedRegex("%([^%]+)%")]
    private static partial Regex Variables();

    private static readonly EnumerationOptions Folders = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, MatchType = MatchType.Win32 };
    private static readonly EnumerationOptions Shallow = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, MatchType = MatchType.Win32, RecurseSubdirectories = false, ReturnSpecialDirectories = false };

    /// <summary>Expands variables and wildcard folders. Missing folders, unknown variables and unsafe results are dropped.</summary>
    public static string[] Roots(CleanupRule rule, CleanupContext context)
    {
        var protectedPaths = Protected(context);
        var listings = new Listings();
        var found = Roots(rule, context, protectedPaths, ChromiumDataFolders(rule, context, listings).ToList(), listings);
        if (string.Equals(rule.Discover, "chromium", StringComparison.OrdinalIgnoreCase))
        {
            var load = CleanupLoad.ForContext(context);
            var discovered = DiscoverChromium(context, new HashSet<string>(), load.Workers, load.Background, default);
            found = found.Concat(discovered.Select(folder => Accept(folder, rule, protectedPaths)).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return found;
    }

    /// <summary>The roots a rule names itself: its paths, its Chromium data folders and the folders of its Windows handlers. Discovery is added separately, because it is by far the slowest part.</summary>
    private static string[] Roots(CleanupRule rule, CleanupContext context, IReadOnlyList<string> protectedPaths, IReadOnlyList<string> dataFolders, Listings listings)
    {
        var found = new List<string>();
        void Add(string folder)
        {
            if (Accept(folder, rule, protectedPaths) is { } root) found.Add(root);
        }
        foreach (var pattern in rule.Paths)
        {
            var expanded = Expand(pattern, context);
            if (expanded is null) continue;
            foreach (var folder in Wildcards(expanded, listings)) Add(folder);
        }
        foreach (var dataFolder in dataFolders)
            foreach (var folder in ChromiumCacheFolders(dataFolder)) Add(folder);
        // Folders Windows lists for its own cleanup handlers. They only count inside the places Windows keeps its temporary data.
        foreach (var handler in rule.Handlers)
            foreach (var pattern in context.HandlerFolders(handler) ?? [])
            {
                var expanded = Expand(pattern, context);
                if (expanded is not null && IsWindowsDataFolder(expanded, context)) Add(expanded);
            }
        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The normalized folder when it is a safe, plain folder for the rule; otherwise null.</summary>
    private static string? Accept(string folder, CleanupRule rule, IReadOnlyList<string> protectedPaths) =>
        IsSafeRoot(folder, rule, protectedPaths) && IsPlainFolder(folder) ? Normalize(folder) : null;

    /// <summary>The existing data folders a rule names in <see cref="CleanupRule.ChromiumData"/>.</summary>
    private static IEnumerable<string> ChromiumDataFolders(CleanupRule rule, CleanupContext context, Listings listings)
    {
        foreach (var pattern in rule.ChromiumData)
        {
            var expanded = Expand(pattern, context);
            if (expanded is null) continue;
            foreach (var folder in Wildcards(expanded, listings))
                if (IsPlainFolder(folder)) yield return folder;
        }
    }

    private static bool IsWindowsDataFolder(string path, CleanupContext context)
    {
        string full;
        try { full = Normalize(path); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        // Windows lists its whole log folders among the temporary files, but event, firewall and web server logs are never cleaned as a whole: servicing-logs names the safe subfolders.
        if (context.Variable("WINDIR") is { Length: > 0 } windows && Path.IsPathRooted(windows))
        {
            var home = Normalize(windows);
            if (full.Equals(Path.Combine(home, "Logs"), StringComparison.OrdinalIgnoreCase) || full.Equals(Path.Combine(home, "System32", "LogFiles"), StringComparison.OrdinalIgnoreCase)) return false;
        }
        foreach (var name in new[] { "WINDIR", "PROGRAMDATA", "LOCALAPPDATA" })
            if (context.Variable(name) is { Length: > 0 } baseFolder && Path.IsPathRooted(baseFolder) && IsInside(full, Normalize(baseFolder))) return true;
        return false;
    }

    /// <summary>Cache folders directly inside a Chromium data folder or one of its profiles.</summary>
    private static readonly string[] LiteralCaches =
    [
        "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GraphiteDawnCache", "GrShaderCache", "ShaderCache", "GPUPersistentCache",
        "component_crx_cache", "extensions_crx_cache", "Crashpad", "Crash Reports", "Media Cache", "System Cache"
    ];
    /// <summary>The cache folders an Electron partition (<c>Partitions\*</c>) can hold.</summary>
    private static readonly string[] PartitionCaches =
    [
        "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GraphiteDawnCache", "GrShaderCache", "ShaderCache", "GPUPersistentCache", "Media Cache"
    ];
    /// <summary>Folders of a data folder that are never a profile, so looking inside them for caches is wasted work.</summary>
    private static readonly HashSet<string> NotProfiles = new(LiteralCaches.Concat(
    [
        "Partitions", "WebStorage", "Service Worker", "Shared Dictionary", "Extensions", "IndexedDB", "Local Storage", "Session Storage", "blob_storage", "Dictionaries", "Snapshots", "hyphen-data"
    ]), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Folders the Chromium search never goes into: huge trees of other software (dev tools, game launchers, drivers) and the insides of an app's own data that can
    /// hold no other app. <c>Steam</c>, <c>Roblox</c>, <c>Packages</c>, <c>LocalState</c> and <c>LocalCache</c> must stay out of this list: Steam's htmlcache, Roblox's WebView2 and every
    /// Store app's WebView2 live below them.
    /// </summary>
    private static readonly HashSet<string> DiscoverSkips = new(StringComparer.OrdinalIgnoreCase)
    {
        "Temp", "node_modules", ".git", ".svn", ".hg", "Programs", "WinGet", "Windows", "Android", ".minecraft", "NuGet", "npm-cache", "pnpm", "pnpm-cache", "Yarn", "pip", "uv", "pypoetry", "go-build",
        "ms-playwright", "Cypress", "JetBrains", "Unity", "UnrealEngine", "D3DSCache", "CrashDumps", "NVIDIA", "AMD", "Intel", "__pycache__", ".venv", "venv", "rbx-storage", "Versions", "TempState", "AC",
        "SystemAppData", "Settings", "RoamingState", "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GraphiteDawnCache",
        "GPUPersistentCache", "CacheStorage", "ScriptCache", "Service Worker", "IndexedDB", "Local Storage", "Session Storage", "blob_storage", "Crashpad", "Crash Reports", "Extensions", "logs", "Logs", "dumps"
    };
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SkipLookup = DiscoverSkips.GetAlternateLookup<ReadOnlySpan<char>>();
    private const int DiscoverDepth = 9;
    /// <summary>How far below an app that has its own rule to keep looking for apps nested in its data (WebView2 hosts such as Edge's sign-in component).</summary>
    private const int OwnedNesting = 4;

    /// <summary>The names of the folders directly inside one folder, links excluded. One directory listing; a folder that cannot be read has none.</summary>
    private static string[] ListNames(string folder)
    {
        try
        {
            return new FileSystemEnumerable<string>(folder, static (ref FileSystemEntry entry) => entry.FileName.ToString(), Folders)
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => entry.IsDirectory
            }.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static HashSet<string> NameSet(string folder) => new(ListNames(folder), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Directory listings made during one planning run, so a parent that many patterns start from (<c>Packages\*</c> has nine, a Firefox <c>Profiles\*</c> six per browser)
    /// is read once. Patterns are matched against the cached names.
    /// </summary>
    private sealed class Listings
    {
        private readonly ConcurrentDictionary<string, Lazy<string[]>> cache = new(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<string> Match(string parent, string pattern)
        {
            var names = cache.GetOrAdd(parent, static key => new Lazy<string[]>(() => ListNames(key))).Value;
            foreach (var name in names)
                if (pattern == "*" || FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)) yield return Path.Combine(parent, name);
        }
    }

    private static void AddExisting(string parent, string[] children, List<string> into)
    {
        foreach (var child in children)
        {
            var path = Path.Combine(parent, child);
            if (Directory.Exists(path)) into.Add(path);
        }
    }

    /// <summary>
    /// The cache folders inside one data folder or profile. Its subfolders are listed once; plain caches are looked up in that list (nothing more is asked of the disk
    /// for a name that is absent), and the folders that hold caches of their own are only entered when they exist.
    /// </summary>
    private static void CachesIn(string folder, HashSet<string> names, List<string> into)
    {
        foreach (var cache in LiteralCaches)
            if (names.Contains(cache)) into.Add(Path.Combine(folder, cache));
        if (names.Contains("Service Worker")) AddExisting(Path.Combine(folder, "Service Worker"), ["CacheStorage", "ScriptCache"], into);
        if (names.Contains("Shared Dictionary")) AddExisting(Path.Combine(folder, "Shared Dictionary"), ["cache"], into);
        if (names.Contains("WebStorage"))
        {
            var storage = Path.Combine(folder, "WebStorage");
            foreach (var id in ListNames(storage))
            {
                var path = Path.Combine(storage, id, "CacheStorage");
                if (Directory.Exists(path)) into.Add(path);
            }
        }
        if (names.Contains("Partitions"))
        {
            var partitions = Path.Combine(folder, "Partitions");
            foreach (var id in ListNames(partitions))
            {
                var partition = Path.Combine(partitions, id);
                var inner = NameSet(partition);
                foreach (var cache in PartitionCaches)
                    if (inner.Contains(cache)) into.Add(Path.Combine(partition, cache));
                if (inner.Contains("Service Worker")) AddExisting(Path.Combine(partition, "Service Worker"), ["CacheStorage", "ScriptCache"], into);
                if (inner.Contains("Shared Dictionary")) AddExisting(Path.Combine(partition, "Shared Dictionary"), ["cache"], into);
            }
        }
    }

    /// <summary>Every well-known cache folder directly inside a Chromium data folder or inside one of its profiles, never the profiles themselves, so sign-ins, history and settings are not reachable.</summary>
    internal static IEnumerable<string> ChromiumCacheFolders(string dataFolder)
    {
        var into = new List<string>();
        var children = ListNames(dataFolder);
        CachesIn(dataFolder, new HashSet<string>(children, StringComparer.OrdinalIgnoreCase), into);
        foreach (var name in children)
        {
            // Cache and storage folders are never profiles (Default, Profile 1, Guest Profile, System Profile or a custom name are).
            if (NotProfiles.Contains(name)) continue;
            var profile = Path.Combine(dataFolder, name);
            CachesIn(profile, NameSet(profile), into);
        }
        return into;
    }

    /// <summary>One look into a folder: whether it holds a "Local State" file, and which subfolders are worth entering. One directory listing answers both.</summary>
    private sealed class FolderScan(string folder, bool collect) : FileSystemEnumerator<byte>(folder, Shallow)
    {
        public bool HasLocalState;
        public List<string>? Children;

        /// <summary>Null when the folder cannot be read at all.</summary>
        public static FolderScan? Of(string folder, bool collect)
        {
            try
            {
                var scan = new FolderScan(folder, collect);
                try { while (scan.MoveNext()) { } }
                finally { scan.Dispose(); }
                return scan;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        protected override byte TransformEntry(ref FileSystemEntry entry) => 0;

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            if (entry.IsDirectory)
            {
                if (collect && !SkipLookup.Contains(entry.FileName)) (Children ??= []).Add(entry.ToFullPath());
            }
            else if (!HasLocalState && entry.FileName.Equals("Local State", StringComparison.OrdinalIgnoreCase)) HasLocalState = true;
            return false;
        }

        protected override bool ContinueOnError(int error) => true;
    }

    /// <summary>The data folders that rules clean through <see cref="CleanupRule.ChromiumData"/>.</summary>
    private static HashSet<string> OwnedDataFolders(IReadOnlyList<IReadOnlyList<string>> dataFolders)
    {
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folders in dataFolders)
            foreach (var folder in folders) owned.Add(Normalize(folder));
        return owned;
    }

    internal static IReadOnlyList<string> DiscoverChromium(CleanupContext context, IReadOnlySet<string> owned)
    {
        var load = CleanupLoad.ForContext(context);
        return DiscoverChromium(context, owned, load.Workers, load.Background, default);
    }

    /// <summary>
    /// Finds the cache folders of every Chromium based app in the profile. A folder counts as an app's data folder only when it holds
    /// a "Local State" file, which Chromium, Electron, WebView2 and CEF all write. Apps that a rule of their own cleans (<paramref name="owned"/>)
    /// are left to that rule, so unticking it really keeps that app's caches out of this one. Each folder is read once (one directory listing finds the file and the
    /// subfolders), trees that cannot hold an app are not entered (<see cref="DiscoverSkips"/>), and the walk follows <paramref name="workers"/> and <paramref name="background"/> and stops when asked.
    /// </summary>
    internal static IReadOnlyList<string> DiscoverChromium(CleanupContext context, IReadOnlySet<string> owned, int workers, bool background, CancellationToken cancellationToken)
    {
        var found = new ConcurrentBag<string>();
        var tops = new List<string>();
        foreach (var name in new[] { "LOCALAPPDATA", "APPDATA" })
            if (context.Variable(name) is { Length: > 0 } start && Path.IsPathRooted(start) && Directory.Exists(start)) tops.Add(Normalize(start));
        // WebView2 and CEF hosts that run sandboxed keep their data in LocalLow.
        if (context.Variable("USERPROFILE") is { Length: > 0 } profile && Path.IsPathRooted(profile))
        {
            var low = Path.Combine(profile, "AppData", "LocalLow");
            if (Directory.Exists(low)) tops.Add(Normalize(low));
        }

        void Walk(string folder, int depth, int limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FolderScan.Of(folder, collect: depth < limit) is not { } scan) return;
            if (scan.HasLocalState)
            {
                if (!owned.Contains(Normalize(folder)))
                {
                    foreach (var cache in ChromiumCacheFolders(folder)) found.Add(cache);
                    return;
                }
                limit = Math.Min(limit, depth + OwnedNesting);
            }
            if (depth >= limit || scan.Children is null) return;
            foreach (var child in scan.Children) Walk(child, depth + 1, limit);
        }

        var work = new List<string>();
        foreach (var top in tops)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FolderScan.Of(top, collect: true) is not { HasLocalState: false, Children: { } children }) continue;
            work.AddRange(children);
        }
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workers), CancellationToken = cancellationToken };
        // The background mode is set once per worker thread, not per folder.
        Parallel.ForEach(work, options, () => CleanupIo.Background.Begin(background), (folder, _, scope) => { Walk(folder, 1, DiscoverDepth); return scope; }, scope => scope.Dispose());
        return found.ToArray();
    }

    /// <summary>Roots for every rule, in rule order. A folder that another rule already cleans whole, or that sits inside one, is dropped, so no file is counted or removed twice.</summary>
    public static string[][] Plan(IReadOnlyList<CleanupRule> rules, CleanupContext context) => Plan(rules, context, default);

    /// <inheritdoc cref="Plan(IReadOnlyList{CleanupRule}, CleanupContext)"/>
    /// <param name="cancellationToken">Stops the planning, which on a big profile can take a while.</param>
    public static string[][] Plan(IReadOnlyList<CleanupRule> rules, CleanupContext context, CancellationToken cancellationToken)
    {
        var load = CleanupLoad.ForContext(context);
        return Plan(rules, context, load.Workers, load.Background, cancellationToken);
    }

    internal static string[][] Plan(IReadOnlyList<CleanupRule> rules, CleanupContext context, int workers, bool background, CancellationToken cancellationToken)
    {
        var plan = new RootPlan(rules, context, workers, background, cancellationToken);
        if (plan.DiscoverRules.Count > 0)
        {
            var discovered = DiscoverChromium(context, plan.Owned, workers, background, cancellationToken);
            foreach (var rule in plan.DiscoverRules) plan.AddDiscovered(rule, discovered);
        }
        return plan.Roots;
    }

    private static bool IsWhole(CleanupRule rule) => rule.Action == CleanupAction.Files && rule.Masks.Length == 0 && rule.Recurse;

    /// <summary>
    /// The roots of every rule that do not need the Chromium search, ready at once, with the search's own results added later by <see cref="AddDiscovered"/>. The scanner starts
    /// scanning what is ready while the search is still running, and the same overlap rules apply to what it finds: nothing is counted twice.
    /// </summary>
    internal sealed class RootPlan
    {
        private readonly IReadOnlyList<CleanupRule> rules;
        private readonly IReadOnlyList<string> protectedPaths;
        /// <summary>Folders cleaned whole by some rule; anything equal to or inside one is already covered.</summary>
        private readonly HashSet<string> kept = new(StringComparer.OrdinalIgnoreCase);

        public string[][] Roots { get; }
        public IReadOnlySet<string> Owned { get; }
        /// <summary>Indexes of the rules that ask for the Chromium search.</summary>
        public IReadOnlyList<int> DiscoverRules { get; }

        public RootPlan(IReadOnlyList<CleanupRule> rules, CleanupContext context, int workers, bool background, CancellationToken cancellationToken)
        {
            this.rules = rules;
            protectedPaths = Protected(context);
            Roots = new string[rules.Count][];
            DiscoverRules = Enumerable.Range(0, rules.Count).Where(i => string.Equals(rules[i].Discover, "chromium", StringComparison.OrdinalIgnoreCase)).ToArray();
            var listings = new Listings();
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workers), CancellationToken = cancellationToken };
            // Each rule's data folders are looked up once, and serve both the "owned" set and the rule's own roots.
            var data = new IReadOnlyList<string>[rules.Count];
            // Wildcard folders (browser profiles) make this the slowest of the quick steps, so rules are resolved side by side, in the worker budget.
            Parallel.For(0, rules.Count, options, () => CleanupIo.Background.Begin(background), (i, _, scope) =>
            {
                data[i] = rules[i].ChromiumData.Length > 0 ? ChromiumDataFolders(rules[i], context, listings).ToList() : [];
                return scope;
            }, scope => scope.Dispose());
            Owned = DiscoverRules.Count > 0 ? OwnedDataFolders(data) : new HashSet<string>();
            Parallel.For(0, rules.Count, options, () => CleanupIo.Background.Begin(background), (i, _, scope) =>
            {
                Roots[i] = rules[i].Action is CleanupAction.Files or CleanupAction.PreviousWindows ? CleanupPaths.Roots(rules[i], context, protectedPaths, data[i], listings) : [];
                return scope;
            }, scope => scope.Dispose());
            Deduplicate();
        }

        /// <summary>The shortest folder wins: one that equals or sits inside a folder another rule cleans whole is dropped.</summary>
        private void Deduplicate()
        {
            var whole = new List<(int Rule, string Root)>();
            for (var i = 0; i < rules.Count; i++)
                if (IsWhole(rules[i])) whole.AddRange(Roots[i].Select(root => (i, root)));
            var drop = new HashSet<(int, string)>();
            foreach (var (rule, root) in whole.OrderBy(x => x.Root.Length))
            {
                if (Covered(root)) drop.Add((rule, root));
                else kept.Add(root);
            }
            if (drop.Count == 0) return;
            for (var i = 0; i < Roots.Length; i++) Roots[i] = Roots[i].Where(root => !drop.Contains((i, root))).ToArray();
        }

        /// <summary>Whether a folder is, lies inside, or holds a folder that a rule of the catalog already cleans whole. Project folders use it so nothing is counted or removed twice.</summary>
        public bool Overlaps(string folder) => Covered(folder) || kept.Any(parent => IsInside(parent, folder));

        /// <summary>Whether the folder is, or lies inside, a folder that is already cleaned whole.</summary>
        private bool Covered(string root)
        {
            if (kept.Contains(root)) return true;
            for (var parent = Path.GetDirectoryName(root); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (kept.Contains(parent)) return true;
            return false;
        }

        /// <summary>
        /// Adds the Chromium search's folders to a rule and returns the ones that are new: safe, plain, and not already covered by a folder cleaned whole (the scanner has
        /// counted those already). A folder that would contain one that is already being scanned is skipped as well, rather than counting its files twice.
        /// Not thread safe: call it from one place.
        /// </summary>
        public string[] AddDiscovered(int index, IReadOnlyList<string> folders)
        {
            var rule = rules[index];
            var have = new HashSet<string>(Roots[index], StringComparer.OrdinalIgnoreCase);
            var added = new List<string>();
            var whole = IsWhole(rule);
            foreach (var folder in folders.Select(x => Accept(x, rule, protectedPaths)).OfType<string>().OrderBy(x => x.Length))
            {
                if (have.Contains(folder)) continue;
                if (whole)
                {
                    if (Covered(folder) || kept.Any(parent => IsInside(parent, folder))) continue;
                    kept.Add(folder);
                }
                have.Add(folder);
                added.Add(folder);
            }
            if (added.Count > 0) Roots[index] = [.. Roots[index], .. added];
            return [.. added];
        }
    }

    public static bool IsInside(string path, string parent) =>
        path.Length > parent.Length && path.StartsWith(parent, StringComparison.OrdinalIgnoreCase) && path[parent.Length] == Path.DirectorySeparatorChar;

    public static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static string? Expand(string pattern, CleanupContext context)
    {
        var missing = false;
        var text = Variables().Replace(pattern, match =>
        {
            var value = context.Variable(match.Groups[1].Value);
            if (string.IsNullOrWhiteSpace(value)) { missing = true; return ""; }
            return value;
        });
        return missing || !Path.IsPathRooted(text) ? null : text;
    }

    private static IEnumerable<string> Wildcards(string path, Listings listings)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) yield break;
        var segments = path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = new List<string> { root };
        foreach (var segment in segments)
        {
            var next = new List<string>(current.Count);
            if (segment.AsSpan().IndexOfAny('*', '?') >= 0)
            {
                foreach (var parent in current) next.AddRange(listings.Match(parent, segment));
            }
            else foreach (var parent in current) next.Add(Path.Combine(parent, segment));
            current = next;
            if (current.Count == 0) yield break;
        }
        foreach (var folder in current) yield return Path.TrimEndingDirectorySeparator(folder);
    }

    internal static bool IsPlainFolder(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            return info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A root is unsafe when it is a drive, a protected folder or something that contains one.
    /// Only a rule that matches specific file names, without recursing, may sit directly in a protected folder (old installers in Downloads, the memory dump in Windows).</summary>
    internal static bool IsSafeRoot(string folder, CleanupRule rule, IReadOnlyList<string> protectedPaths)
    {
        string full;
        try { full = Normalize(folder); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || string.Equals(full, Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)) return false;
        // The installer's datastore (_Instances, _Channels) and package cache: nothing may be cleaned from it, not even a file or a folder deep inside.
        if (InVisualStudioDatastore(full)) return false;
        var filesOnly = !rule.Recurse && rule.Masks.Length > 0 && rule.Masks.All(mask => mask != "*" && mask != "*.*");
        // Such a rule only ever touches matching files directly in the folder, never anything below it.
        if (filesOnly) return true;
        foreach (var guarded in protectedPaths)
            if (full.Equals(guarded, StringComparison.OrdinalIgnoreCase) || IsInside(guarded, full)) return false;
        return true;
    }

    /// <summary>
    /// Visual Studio Installer's <c>Microsoft\VisualStudio\Packages</c> (in ProgramData, or in the user's local data), or anything inside it. Deleting from it is unsupported:
    /// it breaks the installer, vswhere and the install source of modify, repair and uninstall.
    /// </summary>
    internal static bool InVisualStudioDatastore(string full)
    {
        var parts = full.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 2 < parts.Length; i++)
            if (parts[i].Equals("Microsoft", StringComparison.OrdinalIgnoreCase) && parts[i + 1].Equals("VisualStudio", StringComparison.OrdinalIgnoreCase) && parts[i + 2].Equals("Packages", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Folders that must never be cleaned as a whole, and never contain a cleanable folder's parent.</summary>
    internal static IReadOnlyList<string> Protected(CleanupContext context)
    {
        var list = new List<string>();
        void Add(string? path) { if (!string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path)) list.Add(Normalize(path)); }
        var profile = context.Variable("USERPROFILE");
        var windows = context.Variable("WINDIR") ?? context.Variable("SystemRoot");
        Add(profile); Add(windows); Add(context.Variable("LOCALAPPDATA")); Add(context.Variable("APPDATA")); Add(context.Variable("PROGRAMDATA"));
        Add(context.Variable("ProgramFiles")); Add(context.Variable("ProgramFiles(x86)")); Add(context.Variable("ProgramW6432"));
        // Their insides are refused by IsSafeRoot; listing them here also refuses a rule that would take them along as part of a parent.
        foreach (var name in new[] { "PROGRAMDATA", "LOCALAPPDATA" })
            if (context.Variable(name) is { Length: > 0 } baseFolder && Path.IsPathRooted(baseFolder)) Add(Path.Combine(baseFolder, "Microsoft", "VisualStudio", "Packages"));
        if (!string.IsNullOrWhiteSpace(profile) && Path.IsPathRooted(profile))
        {
            Add(Path.GetDirectoryName(Normalize(profile)));
            foreach (var name in new[] { "Desktop", "Documents", "Pictures", "Music", "Videos", "Downloads", "OneDrive", "AppData" }) Add(Path.Combine(profile, name));
        }
        // The same folders after the user moved them to another drive or into OneDrive.
        foreach (var name in CleanupNative.KnownFolders.Keys) Add(context.Variable(name));
        if (!string.IsNullOrWhiteSpace(windows) && Path.IsPathRooted(windows))
            foreach (var name in new[] { "System32", "SysWOW64", "WinSxS", "Installer", "Fonts", "assembly", "Boot" }) Add(Path.Combine(windows, name));
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
